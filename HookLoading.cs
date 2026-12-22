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
    // Branches and switches in a single MonoMod clone refer to the same
    // instruction list. Do not scan that entire list for each branch target.
    public static int Position(Mono.Collections.Generic.Collection<Instruction> source, Instruction target,
        ref Dictionary<Instruction, int> positions)
    {
        if (source.Count < 128 || target == null) return source.IndexOf(target);
        if (positions == null) {
            positions = new(source.Count, ReferenceEqualityComparer.Instance);
            for (int i = 0; i < source.Count; i++) positions.TryAdd(source[i], i);
        }
        return positions.GetValueOrDefault(target, -1);
    }

    public static void NormalizeBranches(MethodDefinition method)
    {
        ArgumentNullException.ThrowIfNull(method);
        if (!method.HasBody) return;
        var ops = method.Body.Instructions;
        int offset = 0;
        foreach (var op in ops) {
            if (op.Operand is Instruction) op.OpCode = LongForm(op.OpCode);
            op.Offset = offset;
            offset += op.GetSize();
        }
        // This MonoMod release retains the long-layout offsets. Further passes
        // see the same distances for every branch that was not already short.
        foreach (var op in ops) {
            if (op.Operand is not Instruction target) continue;
            int delta = target.Offset - (op.Offset + op.GetSize());
            if (delta is >= sbyte.MinValue and <= sbyte.MaxValue) op.OpCode = ShortBranch(op.OpCode);
        }
    }

    // FixShortLongOps calls this only for instruction targets, never locals.
    public static OpCode ShortBranch(OpCode opcode) => opcode.Code switch {
        Code.Br => OpCodes.Br_S, Code.Brfalse => OpCodes.Brfalse_S, Code.Brtrue => OpCodes.Brtrue_S,
        Code.Beq => OpCodes.Beq_S, Code.Bge => OpCodes.Bge_S, Code.Bgt => OpCodes.Bgt_S,
        Code.Ble => OpCodes.Ble_S, Code.Blt => OpCodes.Blt_S, Code.Bne_Un => OpCodes.Bne_Un_S,
        Code.Bge_Un => OpCodes.Bge_Un_S, Code.Bgt_Un => OpCodes.Bgt_Un_S,
        Code.Ble_Un => OpCodes.Ble_Un_S, Code.Blt_Un => OpCodes.Blt_Un_S, Code.Leave => OpCodes.Leave_S,
        _ => opcode
    };

    public static OpCode LongForm(OpCode opcode) => opcode.Code switch {
        Code.Br_S => OpCodes.Br, Code.Brfalse_S => OpCodes.Brfalse, Code.Brtrue_S => OpCodes.Brtrue,
        Code.Beq_S => OpCodes.Beq, Code.Bge_S => OpCodes.Bge, Code.Bgt_S => OpCodes.Bgt,
        Code.Ble_S => OpCodes.Ble, Code.Blt_S => OpCodes.Blt, Code.Bne_Un_S => OpCodes.Bne_Un,
        Code.Bge_Un_S => OpCodes.Bge_Un, Code.Bgt_Un_S => OpCodes.Bgt_Un,
        Code.Ble_Un_S => OpCodes.Ble_Un, Code.Blt_Un_S => OpCodes.Blt_Un, Code.Leave_S => OpCodes.Leave,
        Code.Ldarg_S => OpCodes.Ldarg, Code.Ldarga_S => OpCodes.Ldarga, Code.Starg_S => OpCodes.Starg,
        Code.Ldloc_S => OpCodes.Ldloc, Code.Ldloca_S => OpCodes.Ldloca, Code.Stloc_S => OpCodes.Stloc,
        Code.Ldc_I4_S => OpCodes.Ldc_I4,
        _ => opcode
    };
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
        if (DiscoveryIndex.Install() is { } discovery) Scans.Add(discovery);
        if (!ModLoader.TryGetMod("Daybreak", out var daybreak) || daybreak.Code.ManifestModule.ModuleVersionId != DaybreakBuild)
            return;
        const string prefix = "Daybreak.Common.Features.Hooks.";
        var loader = daybreak.Code.GetType(prefix + "HookLoader", throwOnError: true);
        FargoRegistration.Install(loader, Scans);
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
