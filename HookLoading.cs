using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;
using Terraria.ModLoader;

public static class OperandCache
{
    public static Type ResolveType(Module module, int token, Type[] types, Type[] methods, ref Dictionary<int, Type> cache)
    {
        cache ??= new();
        if (!cache.TryGetValue(token, out var value)) cache[token] = value = module.ResolveType(token, types, methods);
        return value;
    }

    public static MethodBase ResolveMethod(Module module, int token, Type[] types, Type[] methods, ref Dictionary<int, MethodBase> cache)
    {
        cache ??= new();
        if (!cache.TryGetValue(token, out var value)) cache[token] = value = module.ResolveMethod(token, types, methods);
        return value;
    }

    public static FieldInfo ResolveField(Module module, int token, Type[] types, Type[] methods, ref Dictionary<int, FieldInfo> cache)
    {
        cache ??= new();
        if (!cache.TryGetValue(token, out var value)) cache[token] = value = module.ResolveField(token, types, methods);
        return value;
    }

    // The caller owns this local for one Generate invocation. Cecil operands can
    // change between emits, and equal names can refer to different assemblies.
    public static MemberInfo ResolveOperand(MemberReference operand, ref Dictionary<MemberReference, MemberInfo> resolved)
    {
        resolved ??= new(ReferenceEqualityComparer.Instance);
        if (resolved.TryGetValue(operand, out var member)) return member;
        member = ReflectionHelper.ResolveReflection(operand);
        if (member != null) resolved.Add(operand, member);
        return member;
    }
}

public static class HookLoading
{
    // Only this Daybreak build uses these exact method queries with inherit:false.
    // Other releases continue to use Daybreak's original discovery path.
    internal static readonly Guid DaybreakBuild = new("bb5aaef1-e0dd-4d8e-bd26-7370d1bace50");
    private static readonly List<ILHook> Scans = new();
    private static HookIndex index;

    public static void Install()
    {
        if (!ModLoader.TryGetMod("Daybreak", out var daybreak) || daybreak.Code.ManifestModule.ModuleVersionId != DaybreakBuild)
            return;
        const string prefix = "Daybreak.Common.Features.Hooks.";
        var loader = daybreak.Code.GetType(prefix + "HookLoader", throwOnError: true);
        index = new HookIndex(daybreak.Code.GetType(prefix + "BaseHookAttribute", throwOnError: true));
        foreach (var method in loader.GetMethods(BindingFlags.Static | BindingFlags.NonPublic)) {
            if (method.Name is "ResolveInstancedHooks" or "ResolveStaticHooks" or "CallOnLoads" or "CallOnUnloads")
                Scans.Add(new ILHook(method, FilterScan));
        }
        FastLoad.Mark($"Daybreak: indexed {Scans.Count} hook discovery paths");
    }

    private static void FilterScan(ILContext il)
    {
        foreach (var op in il.Instrs) {
            if (op.OpCode != OpCodes.Callvirt || op.Operand is not MethodReference method ||
                method.FullName != "System.Reflection.MethodInfo[] System.Type::GetMethods(System.Reflection.BindingFlags)") continue;
            op.OpCode = OpCodes.Call;
            op.Operand = il.Import(typeof(HookLoading).GetMethod(nameof(Candidates)));
        }
    }

    public static MethodInfo[] Candidates(Type type, BindingFlags flags) => index.Get(type, flags);

    public static void Uninstall()
    {
        Presentation.Clear();
        foreach (var hook in Scans) hook.Dispose();
        Scans.Clear();
        index = null;
    }

    internal sealed class HookIndex
    {
        private readonly Type attribute;
        private readonly ConditionalWeakTable<Type, MethodInfo[]> instances = new();
        private readonly ConditionalWeakTable<Type, MethodInfo[]> statics = new();
        private const BindingFlags Visibility = BindingFlags.Public | BindingFlags.NonPublic;

        internal HookIndex(Type attribute) => this.attribute = attribute;

        internal MethodInfo[] Get(Type type, BindingFlags flags)
        {
            var cache = flags == (Visibility | BindingFlags.Instance) ? instances : statics;
            if (cache.TryGetValue(type, out var found)) return found;

            // A base class without hooks need not be scanned once per item. When
            // it has hooks, ask the CLR for the real inherited order and hiding.
            var query = flags;
            if (flags == (Visibility | BindingFlags.Instance) && type.BaseType != null && Get(type.BaseType, flags).Length == 0)
                query |= BindingFlags.DeclaredOnly;
            bool instance = (flags & BindingFlags.Instance) != 0;
            bool declaredOnly = !instance || type.BaseType == null || (query & BindingFlags.DeclaredOnly) != 0;
            var matches = declaredOnly && Forge.NoDeclaredHooks(type, instance) ? Array.Empty<MethodInfo>() :
                type.GetMethods(query).Where(m => m.IsDefined(attribute, inherit: false)).ToArray();
            cache.AddOrUpdate(type, matches);
            return matches;
        }
    }
}
