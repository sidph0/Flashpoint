using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

// Forge stores module-relative tokens, never runtime handles or object instances.
// A context can contain a mod and several private libraries with overlapping tokens.
public sealed class PackIndex
{
    private const int LiveFilter = -1;
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    public static int Restored, Indexed;
    private static readonly ConditionalWeakTable<Assembly, PackIndex> Plans = new();
    private readonly Dictionary<Type, (int Offset, int Count)> methods = new();
    private readonly HashSet<Type> standard = new();
    private readonly HashSet<Type> conditional = new();
    private readonly int[] tokens;
    private readonly Type[] content;
    private static readonly Type[] Standard = { typeof(ILoadable).GetInterfaces().Single(IsAutoload) };
    private static bool IsAutoload(Type contract) => contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IAutoload<>);

    // An attribute can execute arbitrary code or depend on the current profile.
    // Do not run it in Forge. Leave that type's method filtering to the live loader.
    private sealed class StaticFilter : PreJITFilter
    {
        internal bool Dynamic;
        public override bool ShouldJIT(MemberInfo member)
        {
            Dynamic |= Attribute.IsDefined(member, typeof(MemberJitAttribute), true);
            return true;
        }
    }

    private static string Slot(TmodFile file, Assembly asm) => Forge.Slot(file) + "." + asm.ManifestModule.ModuleVersionId + ".plan";

    internal static bool Complete(TmodFile file, byte[] key)
    {
        var cache = StartupCache.Current;
        var modules = cache.Read(Forge.Slot(file) + ".modules", 65536, key);
        if (modules == null || modules.Length == 0 || modules.Length % 16 != 0) return false;
        for (int offset = 0; offset < modules.Length; offset += 16) {
            var module = new Guid(modules.AsSpan(offset, 16));
            if (cache.Read(Forge.Slot(file) + "." + module + ".plan", 64 << 20, key) == null) return false;
        }
        return true;
    }

    internal static void Build(AssemblyLoadContext context, TmodFile file, byte[] key)
    {
        using var modules = new MemoryStream();
        foreach (var assembly in context.Assemblies) {
            modules.Write(assembly.ManifestModule.ModuleVersionId.ToByteArray());
            var types = AssemblyManager.GetLoadableTypes(assembly);
            using var data = new MemoryStream();
            using var writer = new BinaryWriter(data);
            var ordered = new List<int>();
            writer.Write(types.Length);
            var filter = new StaticFilter();
            for (int i = 0; i < types.Length; i++) {
                Type type = types[i];
                writer.Write(type.MetadataToken);
                byte flags = 0;
                if (FastLoad.HasAutoloader(type)) {
                    var contracts = type.GetInterfaces().Where(IsAutoload).ToArray();
                    if (contracts.SequenceEqual(Standard)) flags |= 1;
                    if (Attribute.IsDefined(type, typeof(AutoloadAttribute), inherit: true)) flags |= 2;
                    ordered.Add(i);
                }
                writer.Write(flags);
                if (type.ContainsGenericParameters || Attribute.IsDefined(type, typeof(MemberJitAttribute), true)) {
                    writer.Write(LiveFilter);
                    continue;
                }
                filter.Dynamic = false;
                var candidates = FastLoad.SelectMethods(type, filter).ToArray();
                writer.Write(filter.Dynamic ? LiveFilter : candidates.Length);
                if (!filter.Dynamic)
                    foreach (var method in candidates) writer.Write(method.MetadataToken);
            }
            writer.Write(ordered.Count);
            foreach (var index in ordered.OrderBy(i => types[i].FullName, StringComparer.InvariantCulture)) writer.Write(index);
            StartupCache.Current.Save(Slot(file, assembly), data.GetBuffer().AsSpan(0, (int)data.Length), key);
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".modules", modules.ToArray(), key);
    }

    private PackIndex(Assembly assembly, byte[] data, out Type[] types)
    {
        using var reader = new BinaryReader(new MemoryStream(data, false));
        var module = assembly.ManifestModule;
        int count = reader.ReadInt32();
        if ((uint)count > data.Length / 9) throw new InvalidDataException("Invalid type count");
        types = new Type[count];
        var list = new List<int>();
        for (int i = 0; i < count; i++) {
            var type = types[i] = module.ResolveType(reader.ReadInt32());
            byte flags = reader.ReadByte();
            if ((flags & 1) != 0) standard.Add(type);
            if ((flags & 2) != 0) conditional.Add(type);
            int n = reader.ReadInt32();
            if (n == LiveFilter) continue;
            if ((uint)n > data.Length / 4) throw new InvalidDataException("Invalid method count");
            methods.Add(type, (list.Count, n));
            for (int j = 0; j < n; j++) list.Add(reader.ReadInt32());
        }
        tokens = list.ToArray();
        int size = reader.ReadInt32();
        if ((uint)size > types.Length) throw new InvalidDataException("Invalid content count");
        content = new Type[size];
        for (int i = 0; i < size; i++) content[i] = types[reader.ReadInt32()];
    }

    public static Dictionary<Assembly, Type[]> Restore(AssemblyLoadContext context)
    {
        if (context.IsCollectible || StartupCache.Current == null || System.Diagnostics.Debugger.IsAttached ||
            Terraria.Program.LaunchParameters.ContainsKey("-dumpasm")) return null;
        var key = Forge.Bind(context);
        var result = new Dictionary<Assembly, Type[]>();
        var pending = new Dictionary<Assembly, PackIndex>();
        foreach (var assembly in context.Assemblies) {
            var data = StartupCache.Current.Read(Slot(Loading.FileOf(context), assembly), 64 << 20, key);
            if (data == null) return null;
            var plan = new PackIndex(assembly, data, out var types);
            result.Add(assembly, types);
            pending.Add(assembly, plan);
        }
        foreach (var pair in pending) Plans.Add(pair.Key, pair.Value);
        System.Threading.Interlocked.Add(ref Restored, result.Count);
        return result;
    }

    public static IEnumerable<Type> Ordered(Assembly assembly)
    {
        if (Plans.TryGetValue(assembly, out var plan)) {
            if (Audit && !plan.content.SequenceEqual(Loading.ContentTypes(assembly).OrderBy(t => t.FullName, StringComparer.InvariantCulture)))
                throw new InvalidDataException($"Registration manifest differs for {assembly.GetName().Name}");
            if (plan.conditional.Count == 0) return plan.content;
            return plan.content.Where(t => !plan.conditional.Contains(t) || Enabled(t));
        }
        return Loading.ContentTypes(assembly).Where(Enabled).OrderBy(t => t.FullName, StringComparer.InvariantCulture);
        static bool Enabled(Type type) => AutoloadAttribute.GetValue(type).NeedsAutoloading;
    }

    // Use the original tML implementation, including any detours, without
    // constructing an enumerator and resolving a generic dispatch per type.
    public static bool TryStandard(Mod mod, Type type)
    {
        if (!Plans.TryGetValue(type.Assembly, out var plan) || !plan.standard.Contains(type)) return false;
        try { ILoadable.AutoloadImpl.Autoload(mod, type); }
        catch (Exception e) { throw new TargetInvocationException(e); }
        return true;
    }

    public static IEnumerable<Type> Contracts(Type type) => type.GetInterfaces().Where(IsAutoload);

    public static IEnumerable<MethodBase> Methods(Type type, PreJITFilter filter)
    {
        if (filter.GetType() != typeof(PreJITFilter) || !Plans.TryGetValue(type.Assembly, out var plan) ||
            !plan.methods.TryGetValue(type, out var range)) return FastLoad.SelectMethods(type, filter);
        var methods = plan.Resolve(type.Module, range.Offset, range.Count);
        if (Audit && !methods.SequenceEqual(FastLoad.SelectMethods(type, filter)))
            throw new InvalidDataException($"JIT manifest differs for {type.FullName}");
        System.Threading.Interlocked.Add(ref Indexed, range.Count);
        return methods;
    }

    private IEnumerable<MethodBase> Resolve(Module module, int offset, int count)
    {
        for (int i = 0; i < count; i++) yield return module.ResolveMethod(tokens[offset + i]);
    }
}
