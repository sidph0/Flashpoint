using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using Pairs = System.Collections.Generic.List<(string Key, string Value)>;

public static class Forge
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly ConditionalWeakTable<Assembly, Dictionary<Type, byte>> Hooks = new();
    private static readonly ConditionalWeakTable<TmodFile, byte[]> Keys = new();
    private static int built, reused, tables;

    // Key by the actual loaded dependency closure (including present weak references),
    // not by pack order. The engine still decides which types are loadable.
    internal static byte[] Bind(AssemblyLoadContext root)
    {
        var seen = new HashSet<AssemblyLoadContext>();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(typeof(Forge).Module.ModuleVersionId.ToByteArray());
        hash.AppendData(typeof(Mod).Module.ModuleVersionId.ToByteArray());
        void Visit(AssemblyLoadContext context) {
            if (!seen.Add(context)) return;
            hash.AppendData(Loading.FileOf(context).Hash);
            foreach (var dep in Loading.Parents(context)) Visit(dep);
        }
        Visit(root);
        byte[] key = hash.GetHashAndReset();
        Keys.AddOrUpdate(Loading.FileOf(root), key);
        return key;
    }

    internal static byte[] Key(TmodFile file) => Keys.TryGetValue(file, out var key) ? key : null;
    public static string Slot(TmodFile file) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(file.Name)));

    internal static byte Describe(Type type, Type hook)
    {
        byte flags = Loading.Classification(type);
        if ((flags & 2) != 0 && type.IsVisible && !type.IsValueType && typeof(ILoadable).IsAssignableFrom(type) &&
            type.GetConstructor(Type.EmptyTypes) != null) flags |= 4;
        if (hook != null) {
            flags |= 8;
            foreach (var method in type.GetMethods(Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                if (method.IsDefined(hook, false)) flags |= (byte)(method.IsStatic ? 16 : 32);
        }
        return flags;
    }

    internal static bool NoDeclaredHooks(Type type, bool instance) =>
        Hooks.TryGetValue(type.Assembly, out var map) && map.TryGetValue(type, out byte flags) &&
        (flags & 8) != 0 && (flags & (instance ? 32 : 16)) == 0;

    internal static byte[] Index(AssemblyLoadContext context, Assembly assembly, Type[] types, bool offline)
    {
        var file = Loading.FileOf(context);
        var key = Bind(context);
        var cache = StartupCache.Current;
        var data = cache.Classify(file, types, key, () => {
            foreach (var dep in Loading.Parents(context).Prepend(context)) {
                if (dep.Name != "Daybreak") continue;
                var daybreak = Loading.CodeOf(dep);
                if (daybreak?.ManifestModule.ModuleVersionId == HookLoading.DaybreakBuild)
                    return daybreak.GetType("Daybreak.Common.Features.Hooks.BaseHookAttribute", true);
            }
            return null;
        });
        if (!offline) {
            if (FixedPack.Active() && cache.HasDiscovery) DiscoveryIndex.Bind(file, types, key);
            FargoRegistration.Prepare(assembly, types);
            HookPlan.Bind(assembly, file, key);
            HookBatch.Bind(assembly, file, key);
            ContentDatabase.Bind(assembly, file, key);
            var map = new Dictionary<Type, byte>();
            for (int i = 0; i < types.Length; i++) {
                byte flags = data[i * 5 + 4];
                if ((flags & 8) != 0) map.Add(types[i], flags);
            }
            if (map.Count != 0) Hooks.Add(assembly, map);
            Registrar.Install(assembly, types, data);
        }
        return data;
    }

    internal static Pairs ReadTranslations(StartupCache cache, string slot, byte[] key)
    {
        using var data = cache?.OpenSection(slot, 64 * 1024 * 1024, key);
        if (data == null) return null;
        using var input = new BinaryReader(data);
        var result = new Pairs();
        while (data.Position < data.Length) result.Add((input.ReadString(), input.ReadString()));
        return result;
    }

    internal static Pairs Translate(TmodFile file, GameCulture culture, Func<TmodFile, GameCulture, Pairs> parse)
    {
        if (!Keys.TryGetValue(file, out var key)) return parse(file, culture);
        string slot = Slot(file) + "." + culture.Name + ".lang";
        if (ReadTranslations(StartupCache.Current, slot, key) is { } cached) return cached;
        var entries = parse(file, culture);
        if (StartupCache.Current != null) {
            using var stream = new MemoryStream();
            using var output = new BinaryWriter(stream);
            foreach (var pair in entries) { output.Write(pair.Key); output.Write(pair.Value); }
            StartupCache.Current.Save(slot, stream.GetBuffer().AsSpan(0, (int)stream.Length), key);
            Interlocked.Increment(ref tables);
        }
        return entries;
    }

    // Inspect metadata, never execute a hook offline. Only target real engine
    // methods referenced by the installed HookGen accessors. Runtime detours
    // still decide which of these candidates actually run, and in what order.
    private static void PrepareHooks(IEnumerable<TmodFile> files)
    {
        using var hooks = Mono.Cecil.ModuleDefinition.ReadModule(Assembly.Load("TerrariaHooks").Location);
        var accessors = new Dictionary<string, Mono.Cecil.MethodReference>();
        foreach (var type in hooks.GetTypes()) {
            if (!type.Name.StartsWith("IL_", StringComparison.Ordinal) && !type.Name.StartsWith("On_", StringComparison.Ordinal)) continue;
            foreach (var method in type.Methods) {
                if (method.Name.StartsWith("add_", StringComparison.Ordinal) && method.HasBody &&
                    method.Body.Instructions[0].Operand is Mono.Cecil.MethodReference target)
                    accessors.TryAdd(method.FullName, target);
            }
        }
        using var engine = Mono.Cecil.ModuleDefinition.ReadModule(typeof(Mod).Assembly.Location);
        ItemTemplates.Compile(engine);
        var targets = new Dictionary<int, (int Size, bool Edit)>();
        foreach (var file in files) {
            var key = Key(file);
            var slot = Slot(file) + ".hook-targets";
            var stored = StartupCache.Current.Read(slot, 1 << 20, key);
            void Merge(int token, int size, bool edit) => targets[token] = (size, edit || targets.GetValueOrDefault(token).Edit);
            if (stored != null && stored.Length % 9 == 0) {
                for (int i = 0; i < stored.Length; i += 9)
                    Merge(BitConverter.ToInt32(stored, i), BitConverter.ToInt32(stored, i + 4), stored[i + 8] != 0);
                continue;
            }
            using var handle = file.Open();
            using var bytes = new MemoryStream(file.GetModAssembly(), writable: false);
            using var mod = Mono.Cecil.ModuleDefinition.ReadModule(bytes);
            if (key != null) {
                ContentDatabase.Compile(mod, file, key);
                Presentation.Compile(mod.Mvid, file, key);
                AudioReplay.Compile(file, mod.Mvid, StartupCache.Current, key);
                ResourcePlan.Compile(mod, file, key);
                HookPlan.Compile(mod, engine, file, key);
                HookBatch.Compile(mod, file, key);
            }
            using var hints = new MemoryStream();
            using var writer = new BinaryWriter(hints);
            foreach (var member in mod.GetMemberReferences()) {
                if (member.DeclaringType.Scope?.Name != "TerrariaHooks" || !member.Name.StartsWith("add_", StringComparison.Ordinal) ||
                    !accessors.TryGetValue(member.FullName, out var target)) continue;
                var owner = engine.GetType(target.DeclaringType.FullName);
                var method = owner?.Methods.FirstOrDefault(m => m.Name == target.Name && m.FullName == target.FullName);
                if (method == null || !method.HasBody || method.HasGenericParameters || owner.HasGenericParameters) continue;
                int token = method.MetadataToken.ToInt32();
                bool edit = member.DeclaringType.Name.StartsWith("IL_", StringComparison.Ordinal);
                Merge(token, method.Body.CodeSize, edit);
                writer.Write(token);
                writer.Write(method.Body.CodeSize);
                writer.Write(edit);
            }
            StartupCache.Current.Save(slot, hints.GetBuffer().AsSpan(0, (int)hints.Length), key);
        }
        var selected = targets.OrderByDescending(e => e.Value.Size).Take(HookPreparation.Limit).ToArray();
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream);
        foreach (var entry in selected) {
            output.Write(entry.Key);
            output.Write(entry.Value.Edit);
        }
        StartupCache.Current.Save("hook-seed", stream.GetBuffer().AsSpan(0, (int)stream.Length), HookPreparation.SeedKey(files));
        Console.WriteLine($"Forge: {selected.Length} first-launch engine hook hints");
    }

    // Offline builds are explicit: only local archives with the requested names,
    // normal origin and integrity checks, and no developer hot-reload overrides.
    public static void Build(string folder, string enabled, string profile, string compiler)
    {
        var names = System.Text.Json.JsonSerializer.Deserialize<string[]>(File.ReadAllText(enabled));
        var files = new Dictionary<string, TmodFile>(StringComparer.OrdinalIgnoreCase);
        var contexts = new Dictionary<string, AssemblyLoadContext>(StringComparer.OrdinalIgnoreCase);
        var local = typeof(Mod).Assembly.GetType("Terraria.ModLoader.Core.LocalMod", true);
        var trusted = typeof(Mod).Assembly.GetType("Terraria.ModLoader.Core.ModOrganizer", true)
            .GetMethod("EnsureFileIsTrusted", BindingFlags.Static | BindingFlags.NonPublic);
        var verify = typeof(TmodFile).GetMethod("VerifyHash", BindingFlags.NonPublic | BindingFlags.Instance);
        var contextType = typeof(AssemblyManager).GetNestedType("ModLoadContext", BindingFlags.NonPublic);
        var references = new Dictionary<string, object>();
        foreach (string name in names) {
            if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) throw new InvalidDataException("Invalid mod name");
            var path = Path.Combine(folder, name + ".tmod");
            using var pin = File.OpenRead(path);
            using var header = new BinaryReader(pin);
            if (header.ReadUInt32() != 0x444F4D54 || new Version(header.ReadString()) < new Version(0, 11))
                throw new InvalidDataException("Update legacy mods through tModLoader before preparing the pack");
            var file = Startup.Archive(path);
            using var opened = file.Open();
            if (file.Name != name || !(bool)verify.Invoke(file, null)) throw new InvalidDataException($"Archive mismatch: {name}");
            var mod = Activator.CreateInstance(local, Enum.ToObject(local.GetField("location").FieldType, 0), file);
            var list = Array.CreateInstance(local, 1);
            list.SetValue(mod, 0);
            trusted.Invoke(null, new object[] { list });
            files.Add(name, file);
            references[name] = local.GetField("properties").GetValue(mod);
            contexts.Add(name, (AssemblyLoadContext)Activator.CreateInstance(contextType, mod));
        }
        foreach (var (name, properties) in references) {
            IEnumerable<string> Refs(bool weak) => (IEnumerable<string>)properties.GetType().GetMethod("RefNames").Invoke(properties, new object[] { weak });
            foreach (var dep in Refs(false))
                if (!contexts.ContainsKey(dep)) throw new InvalidDataException($"Missing dependency: {name} needs {dep}");
            foreach (var dep in Refs(true))
                if (contexts.TryGetValue(dep, out var parent)) contextType.GetMethod("AddDependency").Invoke(contexts[name], new object[] { parent });
        }
        StartupCache.Start(files.Values.ToArray(), offline: true);
        var done = new HashSet<AssemblyLoadContext>();
        var visiting = new HashSet<AssemblyLoadContext>();
        void Prepare(AssemblyLoadContext context) {
            if (done.Contains(context)) return;
            if (!visiting.Add(context)) throw new InvalidDataException("Dependency cycle in requested pack");
            foreach (var dep in Loading.Parents(context)) Prepare(dep);
            var file = files[context.Name];
            byte[] key = Bind(context);
            var slot = Slot(file) + ".types";
            if (StartupCache.Current.Read(slot, 16 * 1024 * 1024, key) == null ||
                !PackIndex.Complete(file, key)) {
                EnsureCode(context);
                var asm = Loading.CodeOf(context);
                var types = AssemblyManager.GetLoadableTypes(asm);
                Index(context, asm, types, true);
                PackPrograms.Compile(file, types, key);
                if (StartupCache.Current.HasDiscovery)
                    StartupCache.Current.Save(Slot(file) + ".discovery", DiscoveryIndex.Compile(types), key);
                PackIndex.Build(context, file, key);
                built++;
            } else reused++;
            using (file.Open()) {
                var cultures = new HashSet<GameCulture> { GameCulture.DefaultCulture };
                foreach (var path in AssetIndex.For(file).Languages)
                    if (LocalizationLoader.TryGetCultureAndPrefixFromPath(path, out var language, out _))
                        cultures.Add(language);
                foreach (var culture in cultures) Loading.Translate(file, culture, new());
            }
            visiting.Remove(context);
            done.Add(context);
        }
        void EnsureCode(AssemblyLoadContext context) {
            if (Loading.CodeOf(context) != null) return;
            foreach (var dep in Loading.Parents(context)) EnsureCode(dep);
            contextType.GetMethod("LoadAssemblies").CreateDelegate<Action>(context)();
        }
        foreach (var ctx in contexts.Values) Prepare(ctx);
        PrepareHooks(files.Values);
        if (compiler != null) FixedPack.Prepare(profile, compiler, files);
        Console.WriteLine($"Forge: {built} rebuilt, {reused} unchanged, {tables} language tables compiled");
    }
}
