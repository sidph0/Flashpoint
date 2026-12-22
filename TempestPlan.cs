using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.Utils;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

// Tempest tries an ILHook on every declared method of nine Noxus types and
// every Calamity particle draw. Most probes are immediately undone. Keep the
// live callbacks, events and undo; speculate only on the code MonoMod emits.
internal sealed class TempestPlan
{
    private static readonly Guid Noxus = new("90c999de-75fd-46fe-aa1b-fbfc3e5f4dbe");
    private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic;
    private sealed record Variant(MethodInfo Helper, MethodInfo Body, List<int> Sites);
    private sealed record Row(DynamicMethodDefinition Source, DynamicMethodDefinition Copy, MethodInfo Body,
        MethodInfo Callback, FieldInfo Changed, MethodInfo Predicate, Variant Edited)
    {
        // Ownership moves once: neither (0), source (1), both (2), cleanup (3).
        internal int Claimed;
        internal MethodInfo Result;
    }
    private static TempestPlan current;
    private readonly ConcurrentDictionary<MethodBase, Row> ready = new();
    private readonly ConcurrentDictionary<MethodDefinition, Row> editing = new();
    private Task worker;
    private volatile bool stopped;
    private int used, reused, linked;

    internal static void Start(Assembly tempest)
    {
        if (current != null || Terraria.Main.dedServ || StartupCache.Current?.Hooks == null) return;
        static Type[] Types(string name, Guid version)
        {
            try {
                return ModLoader.TryGetMod(name, out var mod) && mod.Code?.ManifestModule.ModuleVersionId == version
                    ? AssemblyManager.GetLoadableTypes(mod.Code) : null;
            }
            catch (Exception ex) when (DiscoveryIndex.Unavailable(ex)) { return null; }
        }
        var noxus = Types("NoxusBoss", Noxus);
        var calamity = Types("CalamityMod", CalamityPlan.Version);
        if (noxus == null && calamity == null) return;
        var plan = new TempestPlan();
        // Particle bodies are larger. Don't serialize their JIT behind the
        // Noxus queue or wait for either worker inside a detour lock.
        Task Queue(Type[] types, bool particles) => types == null ? Task.CompletedTask : Task.Run(() => {
            try { plan.Warm(tempest, types, particles); }
            catch (Exception ex) when (DiscoveryIndex.Unavailable(ex)) { }
        });
        plan.worker = Task.WhenAll(Queue(noxus, false), Queue(calamity, true));
        current = plan;
    }

    private void Warm(Assembly tempest, Type[] types, bool particles)
    {
        var owner = tempest.GetType(DiscoveryIndex.Name + (particles ? ".CalamityParticleOptimizationSystem" : ".LuminanceAndNoxusOptimizationSystem"));
        var closure = owner?.GetNestedType(particles ? "<>c__DisplayClass16_0" : "<>c__DisplayClass24_1", BindingFlags.NonPublic);
        var callback = closure?.GetMethod(particles ? "<TryPatchTextureRequests>b__0" : "<InstallNoxusDelegateCacheHooks>b__0", Declared);
        var changed = closure?.GetField(particles ? "replaced" : "patched", Declared);
        var predicate = particles ? owner?.GetMethod("IsModContentRequestTexture2D", Declared) : null;
        var helper = owner?.GetMethod(particles ? "RequestTextureCached" : "GetCachedInvocationList", Declared);
        if (callback == null || changed == null || particles && predicate == null) return;
        // Only tML's eligible types: AudioReversingSystem can extend an absent MonoStereoMod type.
        int remaining = particles ? 96 : 222;
        foreach (var type in types) {
            if (stopped) return;
            if (particles ? type.Namespace is not ("CalamityMod.Particles" or "CalamityMod.CalPlayer") :
                type.FullName is not ("NoxusBoss.Core.GlobalInstances.GlobalItemEventHandlers" or
                    "NoxusBoss.Core.GlobalInstances.GlobalNPCEventHandlers" or "NoxusBoss.Core.GlobalInstances.GlobalProjectileEventHandlers" or
                    "NoxusBoss.Core.GlobalInstances.GlobalTileEventHandlers" or "NoxusBoss.Core.GlobalInstances.GlobalWallEventHandlers" or
                    "NoxusBoss.Core.GlobalInstances.PlayerDataManager" or "NoxusBoss.Core.Graphics.UI.CellPhoneInfoModificationSystem" or
                    "NoxusBoss.Core.SoundSystems.AudioReversingSystem" or "NoxusBoss.Core.DialogueSystem.ConversationSelector")) continue;
            try {
                string name = null;
                if (particles) {
                    if (type.FullName == "CalamityMod.CalPlayer.CalamityPlayer") name = "ModifyDrawInfo";
                    else if (!type.IsAbstract && type.BaseType?.FullName == "CalamityMod.Particles.Particle") name = "CustomDraw";
                    else continue;
                }
                foreach (var method in type.GetMethods(Declared)) {
                    if (stopped || remaining == 0) return;
                    if (name != null && (method.Name != name || method.IsStatic) || method.IsAbstract || method.ContainsGenericParameters) continue;
                    if (method.Module.ModuleVersionId != (particles ? CalamityPlan.Version : Noxus)) continue;
                    remaining--;
                    Prepare(method, callback, changed, predicate, helper);
                }
            }
            catch (Exception ex) when (DiscoveryIndex.Unavailable(ex)) {
                // Missing optional integration. The installer still makes its live query.
            }
        }
    }

    private static bool Match(Instruction op, bool particles) => particles
        ? op.Operand is GenericInstanceMethod { Name: "Request", GenericArguments.Count: 1, Parameters.Count: 2 } request &&
            request.DeclaringType.FullName == typeof(ModContent).FullName &&
            request.GenericArguments[0].FullName == typeof(Microsoft.Xna.Framework.Graphics.Texture2D).FullName
        : op.OpCode == OpCodes.Callvirt && op.Operand is MethodReference { Name: "GetInvocationList" } call &&
            call.DeclaringType.FullName == typeof(Delegate).FullName;

    private static Variant Compile(DynamicMethodDefinition source, MethodInfo helper, bool particles)
    {
        if (helper == null || !helper.IsStatic) return null;
        var body = source.Definition.Body;
        List<int> sites = null;
        for (int i = 0; i < body.Instructions.Count; i++) {
            var op = body.Instructions[i];
            if (Match(op, particles)) (sites ??= new()).Add(i);
            // The texture cursor removes and reinserts a call, unlike the in-place
            // Noxus rewrite. Don't predict where incoming labels or EH edges move.
            if (particles && (op.Operand is Instruction[] || op.Operand is Instruction target && Match(target, true))) return null;
        }
        if (sites == null || particles && body.HasExceptionHandlers) return null;
        // Import only the pinned static helper. No mod callbacks, closure reads,
        // delegate cells or modifications to the live editable copy on this thread.
        using var edited = new DynamicMethodDefinition(source);
        var replacement = edited.Definition.Module.ImportReference(helper);
        foreach (int index in sites) {
            var op = edited.Definition.Body.Instructions[index];
            op.OpCode = OpCodes.Call;
            op.Operand = replacement;
        }
        var method = edited.Generate();
        MonoMod.Core.Platforms.PlatformTriple.Current.Compile(method);
        return new Variant(helper, method, sites);
    }

    private static bool Unsupported(Exception ex) => DiscoveryIndex.Unavailable(ex) ||
        ex is ArgumentException or InvalidProgramException or BadImageFormatException;

    private void Prepare(MethodInfo target, MethodInfo callback, FieldInfo changed, MethodInfo predicate, MethodInfo helper)
    {
        DynamicMethodDefinition source = null, copy = null;
        try {
            source = new DynamicMethodDefinition(target);
            var body = source.Generate();
            MonoMod.Core.Platforms.PlatformTriple.Current.Compile(body);
            copy = new DynamicMethodDefinition(source);
            Variant edited = null;
            try { edited = Compile(source, helper, predicate != null); }
            catch (Exception ex) when (Unsupported(ex)) { } // The original is still usable.
            if (ready.TryAdd(target, new Row(source, copy, body, callback, changed, predicate, edited))) source = copy = null;
        }
        catch (Exception ex) when (Unsupported(ex)) {
            // Speculation only; MonoMod reports any actual failure on the original path.
        }
        finally { copy?.Dispose(); source?.Dispose(); }
    }

    internal static bool TryClone(MethodBase target, out DynamicMethodDefinition source)
    {
        source = null;
        var plan = current;
        if (plan == null || !plan.ready.TryGetValue(target, out var row) || Interlocked.CompareExchange(ref row.Claimed, 1, 0) != 0) return false;
        source = row.Source;
        Interlocked.Increment(ref plan.used);
        return true;
    }

    internal static bool TryGenerate(DynamicMethodDefinition source, out MethodInfo result)
    {
        result = null;
        if (source.OriginalMethod is not { } target || current?.ready.TryGetValue(target, out var row) != true || row.Source != source) return false;
        result = row.Body;
        return true;
    }

    internal static DynamicMethodDefinition Editable(DynamicMethodDefinition source)
    {
        var plan = current;
        if (plan == null || source.OriginalMethod is not { } target || !plan.ready.TryGetValue(target, out var row) ||
            row.Source != source || Interlocked.CompareExchange(ref row.Claimed, 2, 1) != 1) return null;
        plan.editing.TryAdd(row.Copy.Definition, row);
        return row.Copy;
    }

    internal static bool Invoke(ILContext context, ILContext.Manipulator apply)
    {
        var plan = current;
        if (plan == null || !plan.editing.TryGetValue(context.Method, out var row)) return false;
        // A foreign or second callback permanently disqualifies this copy, in either order.
        if (row.Result != null || apply.Method != row.Callback || apply.Target?.GetType() != row.Changed.DeclaringType ||
            apply.GetInvocationList().Length != 1 || PackPrograms.Hooked(row.Callback) || row.Predicate != null && PackPrograms.Hooked(row.Predicate)) {
            plan.editing.TryRemove(context.Method, out _);
            return false;
        }
        context.Invoke(apply);
        // Both pinned manipulators set their closure field on every successful edit.
        var changed = row.Changed.GetValue(apply.Target);
        if (changed is false or 0) row.Result = row.Body;
        else if (row.Edited is { } edit && Matches(context, row, edit, changed)) row.Result = edit.Body;
        else plan.editing.TryRemove(context.Method, out _);
        return true;
    }

    private static bool Matches(ILContext context, Row row, Variant edit, object changed)
    {
        // EmitDelegate emits a single call only for a static, single-cast delegate.
        // Check the actual imported MethodBase, not just its name or assembly text.
        if (context.Instrs.Count != row.Source.Definition.Body.Instructions.Count ||
            changed is int count && count != edit.Sites.Count || PackPrograms.Hooked(edit.Helper)) return false;
        try {
            foreach (int index in edit.Sites) {
                var op = context.Instrs[index];
                if (op.OpCode != OpCodes.Call || op.Operand is not MethodReference call ||
                    ReflectionHelper.ResolveReflection(call) != edit.Helper) return false;
            }
            return true;
        }
        catch (Exception ex) when (Unsupported(ex)) { return false; }
    }

    internal static MethodInfo Applied(DynamicMethodDefinition copy)
    {
        var plan = current;
        if (plan == null || !plan.editing.TryRemove(copy.Definition, out var row) || row.Result == null) return null;
        if (row.Result == row.Body) Interlocked.Increment(ref plan.reused);
        else Interlocked.Increment(ref plan.linked);
        return row.Result;
    }

    internal static void Stop()
    {
        TempestRegistration.Stop();
        var plan = Interlocked.Exchange(ref current, null);
        if (plan == null) return;
        plan.stopped = true;
        plan.worker?.GetAwaiter().GetResult();
        foreach (var (_, row) in plan.ready) {
            int claimed = Interlocked.Exchange(ref row.Claimed, 3);
            if (claimed < 2) row.Copy.Dispose();
            if (claimed == 0) row.Source.Dispose();
        }
        FastLoad.Mark($"Tempest: {plan.used}/{plan.ready.Count} prepared originals, {plan.reused} unchanged probes reused, {plan.linked} edited bodies linked");
    }
}
