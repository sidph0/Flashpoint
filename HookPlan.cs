using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

// This version's camera edit only inserts one static call after the first
// SystemLoader.ModifyScreenPosition call. Other manipulators still run verbatim.
public static class HookPlan
{
    private static readonly Guid Version = new("4eab4274-e65d-47e8-bcca-b88d1232f847");
    private const string Owner = "TempestHighFPSAndPerformance.MotionInterpolationSystem";
    private const string Edit = "Main_DoDraw_UpdateCameraPosition_IL";
    private const string Capture = "CapturePreTruncateScreenPosition";
    private static readonly ConditionalWeakTable<Assembly, Plan> Plans = new();
    private sealed record Plan(MethodInfo Edit, MethodInfo Call, int Position, MethodInfo Second = null);
    private static readonly string[] Lighting = { "PreRenderPhase", "DoColors" };
    private static readonly ConditionalWeakTable<Assembly, Plan[]> LightEdits = new();

    internal static void Compile(ModuleDefinition mod, ModuleDefinition engine, TmodFile file, byte[] key)
    {
        if (mod.Mvid == CalamityPlan.Version) {
            CalamityPlan.Compile(engine, file, key);
            return;
        }
        if (mod.Mvid != Version) return;
        var owner = mod.GetType(Owner);
        var edit = owner.Methods.Single(m => m.Name == Edit);
        var capture = owner.Methods.Single(m => m.Name == Capture && m.IsStatic && !m.HasParameters);
        var target = engine.GetType("Terraria.Main").Methods.Single(m => m.Name == "DoDraw_UpdateCameraPosition");
        var instructions = target.Body.Instructions;
        var position = instructions.IndexOf(instructions.First(i => i.OpCode == OpCodes.Call &&
            i.Operand is MethodReference method && method.DeclaringType.FullName == typeof(SystemLoader).FullName && method.Name == "ModifyScreenPosition"));
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(edit.MetadataToken.ToInt32());
        writer.Write(capture.MetadataToken.ToInt32());
        writer.Write(position);
        foreach (string name in Lighting) {
            var body = engine.GetType("Terraria.Graphics.Light.LegacyLighting").Methods.Single(m => m.Name == name).Body.Instructions;
            var start = body.First(i => i.MatchNewobj<System.Diagnostics.Stopwatch>());
            writer.Write(body.IndexOf(start));
        }
        var draw = engine.GetType("Terraria.Main").Methods.Single(m => m.Name == "DoDraw").Body.Instructions;
        var timers = draw.Where(i => i.MatchNewobj<System.Diagnostics.Stopwatch>()).Take(2).ToArray();
        if (timers.Length != 2) throw new InvalidDataException("Changed DoDraw timers");
        writer.Write(draw.IndexOf(timers[1]));
        StartupCache.Current.Save(Forge.Slot(file) + ".edit", data.ToArray(), key);
    }

    internal static void Bind(Assembly assembly, TmodFile file, byte[] key)
    {
        if (FixedPack.Active()) PlayerLinks.Bind(assembly);
        if (assembly.ManifestModule.ModuleVersionId == CalamityPlan.Version) {
            CalamityPlan.Bind(assembly, file, key);
            if (FixedPack.Active()) NativeCells.BindLava(assembly);
            return;
        }
        if (assembly.ManifestModule.ModuleVersionId != Version) return;
        var bytes = StartupCache.Current.Read(Forge.Slot(file) + ".edit", 24, key);
        if (bytes?.Length != 24) return;
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var memory = assembly.GetType("TempestHighFPSAndPerformance.MemoryOptimizationSystem", true);
        var lights = new Plan[Lighting.Length + 1];
        for (int i = 0; i < Lighting.Length; i++) {
            var patch = memory.GetMethod("Patch" + Lighting[i] + "Stopwatch", flags);
            var shared = memory.GetMethod(i == 0 ? "GetSharedPreRenderStopwatch" : "GetSharedDoColorsStopwatch", flags);
            lights[i] = new Plan(patch, shared, BitConverter.ToInt32(bytes, 12 + i * 4));
        }
        lights[^1] = new Plan(memory.GetMethod("PatchDoDrawStopwatches", flags), memory.GetMethod("GetSharedDoDrawStopwatch0", flags),
            BitConverter.ToInt32(bytes, 20), memory.GetMethod("GetSharedDoDrawStopwatch20", flags));
        LightEdits.Add(assembly, lights);
        Type owner = assembly.GetType(Owner, true);
        var edit = owner.GetMethod(Edit, flags);
        var capture = owner.GetMethod(Capture, flags);
        if (edit.MetadataToken == BitConverter.ToInt32(bytes) && capture.MetadataToken == BitConverter.ToInt32(bytes, 4))
            Plans.Add(assembly, new Plan(edit, capture, BitConverter.ToInt32(bytes, 8)));
    }

    private static int mixed, fallback, single, singleFallback, native;

    public static MethodInfo GenerateApplied(MonoMod.Utils.DynamicMethodDefinition body, int edits, MethodBase target)
    {
        if (edits < 2 && (TempestPlan.Applied(body) ?? CalamityPlan.Applied(body)) is { } prepared) return prepared;
        if (edits == 0 || StartupCache.Current?.Hooks == null || !FixedPack.Active()) return body.Generate();
        // All callbacks have run on this exact body. The compiler binds their
        // live operands, including this process's captures and delegate cells.
        var state = CalamityPlan.State(body) ?? TempestRegistration.Select(target, edits) ?? NativeCells.Select(target, edits);
        // For small single edits MonoMod's stock emitter is cheaper than
        // walking the complete control-flow graph and rebuilding tokens.
        if (edits == 1 && state == null && body.Definition.Body.Instructions.Count < 128) return Stock(body, target, edits);
        var compiled = MixedCompiler.Compile(body, state, target, edits);
        if (compiled != null && state != null && (compiled == state || compiled.Name == state.Name)) {
            Interlocked.Increment(ref native);
            FastLoad.Mark($"Native IL state: {target.DeclaringType?.FullName}.{target.Name} ({edits} edits)");
            return compiled;
        }
        if (edits == 1) {
            if (compiled == null) Interlocked.Increment(ref singleFallback);
            else Interlocked.Increment(ref single);
        } else {
            if (compiled == null) Interlocked.Increment(ref fallback);
            else Interlocked.Increment(ref mixed);
        }
        if (LoadProfile.Audit)
            FastLoad.Mark($"{(edits == 1 ? "Single" : "Mixed")} IL {(compiled == null ? "fallback" : "compiled")}: {target.DeclaringType?.FullName}.{target.Name} ({edits} edits)");
        return compiled ?? Stock(body, target, edits);
    }

    private static MethodInfo Stock(MonoMod.Utils.DynamicMethodDefinition body, MethodBase target, int edits) =>
        HookCompiler.Edited(body, body.Generate(), target, edits, mixed: false);

    internal static void Finish()
    {
        FastLoad.Mark($"Native hook links: {NativeLink.Bindings} adapters, {NativeLink.Redirects} redirects");
        FastLoad.Mark($"Hook transactions: {HookBatch.Count} committed; mixed IL: {mixed} compiled, {fallback} stock fallbacks; single IL: {single} compiled, {singleFallback} stock fallbacks; {native} native states");
        mixed = fallback = single = singleFallback = native = 0;
        MixedCompiler.Clear();
    }
    public static MonoMod.Utils.DynamicMethodDefinition Editable(MonoMod.Utils.DynamicMethodDefinition source, object state) =>
        TempestPlan.Editable(source) ?? CalamityPlan.Editable(source, state);

    public static void Invoke(ILContext context, ILContext.Manipulator apply)
    {
        if (TempestPlan.Invoke(context, apply) || CalamityPlan.TryApply(context, apply)) return;
        if (apply.Target == null && LightEdits.TryGetValue(apply.Method.Module.Assembly, out var lights) &&
            lights.FirstOrDefault(entry => entry.Edit == apply.Method) is { } light &&
            apply.GetInvocationList().Length == 1 && !PackPrograms.Hooked(light.Edit)) {
            context.Invoke(il => {
                // Mixed chains can move either allocation. Resolve the first two
                // in the current body, never the offsets from a different chain.
                Instruction first = null, second = null;
                for (int i = 0; i < il.Instrs.Count; i++) {
                    var op = il.Instrs[i];
                    if (!op.MatchNewobj<System.Diagnostics.Stopwatch>()) continue;
                    if (first == null) first = op; else second = op;
                    if (light.Second == null || second != null) break;
                }
                if (first == null || light.Second != null && second == null) { apply(il); return; }
                if (PackPrograms.Audit) {
                    apply(il);
                    if (!first.MatchCall(light.Call) || second != null && !second.MatchCall(light.Second))
                        throw new InvalidDataException("Draw chain differs from compiled allocation plan");
                } else {
                    first.OpCode = OpCodes.Call;
                    first.Operand = il.Import(light.Call);
                    if (second != null) {
                        second.OpCode = OpCodes.Call;
                        second.Operand = il.Import(light.Second);
                    }
                }
                FastLoad.Mark($"Linked lighting: {light.Edit.Name} at {il.Instrs.IndexOf(second ?? first)} (original {light.Position})");
            });
            return;
        }
        if (apply.Target != null || !Plans.TryGetValue(apply.Method.Module.Assembly, out var plan) ||
            apply.Method != plan.Edit || apply.GetInvocationList().Length != 1 || PackPrograms.Hooked(plan.Edit)) {
            context.Invoke(apply);
            return;
        }
        context.Invoke(il => {
            // Other mods can move this instruction. Use the same first-match
            // semantics as the original edit, retaining MonoMod's label handling.
            for (int i = 0; i < il.Instrs.Count; i++) {
                if (il.Instrs[i].OpCode != OpCodes.Call || !il.Instrs[i].MatchCall(typeof(SystemLoader), "ModifyScreenPosition")) continue;
                new ILCursor(il).Goto(il.Instrs[i], MoveType.After).EmitCall(plan.Call);
                FastLoad.Mark($"Hook plan: applied validated camera insertion at {i} (original {plan.Position})");
                return;
            }
            apply(il);
        });
    }
}
