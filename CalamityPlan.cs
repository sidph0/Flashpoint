using System;
using System.Collections;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.Utils;
using Terraria.ModLoader.Core;

// The engine image contains the variants, not the writable Forge cache.
// Mixed chains and edits using live balance settings run all callbacks and
// qualify for native code only by matching the resulting IL, not by mod ID.
internal static class CalamityPlan
{
    internal static readonly Guid Version = new("7614607c-68d0-4303-b15c-f81f41595072");
    internal static bool Bound { get; private set; }
    private const string Owner = "CalamityMod.ILEditing.ILChanges";
    private readonly record struct Edit(string Name, string Type, string Method, int Before = 0, int After = 0, bool Float = false);
    private static readonly Edit[] Edits = {
        new("RemoveExpertHardmodeScaling", "Terraria.NPC", "ScaleStats_ApplyExpertTweaks", 1000, -1),
        new("AdjustChlorophyteSpawnRate", "Terraria.WorldGen", "hardUpdateWorld", 300, 150),
        new("PreventFossilShattering", "Terraria.WorldGen", "AttemptFossilShattering", 404, 40000),
        new("DecreaseSandstormWindSpeedRequirement", "Terraria.GameContent.Events.Sandstorm", "HasSufficientWind",
            BitConverter.SingleToInt32Bits(0.6f), BitConverter.SingleToInt32Bits(0.2f), true),
        new("AdjustChlorophyteSpawnLimits", "Terraria.WorldGen", "Chlorophyte"),
        new("RemoveSoaringInsigniaInfiniteWingTime", "Terraria.Player", "WingMovement"),
        new("RemoveExpertBrainRandomDebuffs", "Terraria.Player", "StatusFromNPC"),
        new("RemoveFrozenInflictionFromDeerclopsIceSpikes", "Terraria.Projectile", "StatusPlayer"),
        new("DisableFledglingWingsSecondary", "Terraria.WorldGen", "AddBuriedChest"),
        new("RemovePowerCellPlanteraLock", "Terraria.Player", "TileInteractionsUse"),
        new("SwapSmallDescriptionKey", "Terraria.GameContent.UI.States.UIWorldCreation", "AddWorldSizeOptions"),
        new("IncreaseFlowerPowRetSpeed", "Terraria.Projectile", "AI_015_Flails")
    };
    private sealed record Link(MethodBase Target, MethodInfo Edit, MethodInfo Body, MethodInfo[] Predicates);
    private static readonly ConcurrentDictionary<MethodBase, Link> Links = new();
    private static readonly ConcurrentDictionary<MethodBase, MethodInfo> States = new();
    private static readonly ConditionalWeakTable<MethodDefinition, MethodInfo> Live = new();
    private static readonly ConditionalWeakTable<MethodDefinition, Link> Candidates = new(), Prepared = new();
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");

    private static MethodInfo Target(Edit edit)
    {
        var type = typeof(Terraria.Main).Assembly.GetType(edit.Type, true);
        return edit.Method == "AddBuriedChest" ? type.GetMethod(edit.Method, Any | BindingFlags.Static, null,
            new[] { typeof(int), typeof(int), typeof(int), typeof(bool), typeof(int), typeof(bool), typeof(ushort) }, null) :
            type.GetMethod(edit.Method, Any | BindingFlags.Static);
    }

    internal static void Compile(ModuleDefinition engine, TmodFile file, byte[] key)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var edit in Edits) {
            if (edit.Before == 0) continue;
            var target = Target(edit);
            var method = (MethodDefinition)engine.LookupToken(target.MetadataToken);
            var body = target.GetMethodBody().GetILAsByteArray();
            var anchor = method.Body.Instructions.First(i => edit.Float ? i.MatchLdcR4(BitConverter.Int32BitsToSingle(edit.Before)) : i.MatchLdcI4(edit.Before));
            int offset = anchor.Offset + 1;
            if (anchor.GetSize() != 5 || BitConverter.ToInt32(body, offset) != edit.Before) throw new InvalidDataException("Changed literal encoding");
            BitConverter.TryWriteBytes(body.AsSpan(offset), edit.After);
            writer.Write(offset);
            writer.Write(body);
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".linked", data.ToArray(), key);
        Console.WriteLine($"Forge: {Edits.Length} precompiled Calamity hook candidates");
    }

    internal static void PrepareEngineStates()
    {
        foreach (var name in new[] { "UpdateBuffs", "UpdateLifeRegen", "UpdateManaRegen", "Update_NPCCollision", "DrawInfoAccs", "UpdateTime_StartNight" }) {
            var type = name is "DrawInfoAccs" or "UpdateTime_StartNight" ? typeof(Terraria.Main) : typeof(Terraria.Player);
            var variant = type.GetNestedType("<Flashpoint>", BindingFlags.NonPublic)?
                .GetMethod("Calamity_" + name, BindingFlags.Static | BindingFlags.NonPublic);
            if (variant == null) continue;
            MixedCompiler.Prepare(variant);
            States[type.GetMethod(name, Any | BindingFlags.Static)] = variant;
        }
    }

    internal static void Bind(Assembly assembly, TmodFile file, byte[] key)
    {
        if (!FixedPack.Active() || assembly.ManifestModule.ModuleVersionId != Version) return;
        Bound = true;
        byte[] data = StartupCache.Current.Read(Forge.Slot(file) + ".linked", 65536, key);
        if (data == null) return;
        var owner = assembly.GetType(Owner, true);
        var predicates = owner.GetNestedType("<>c", BindingFlags.NonPublic)?.GetMethods(Any | BindingFlags.DeclaredOnly);
        if (predicates == null) return;
        int cursor = 0;
        foreach (var edit in Edits) {
            var target = Target(edit);
            var body = target.DeclaringType.GetNestedType("<Flashpoint>", BindingFlags.NonPublic)?
                .GetMethod("Calamity_" + edit.Method, BindingFlags.Static | BindingFlags.NonPublic);
            if (body == null) return;
            // Preserve the four existing fixed-width Forge records. Compare with
            // the built image; no cache offset or opcode enters an emitter.
            if (edit.Before != 0) {
                var bytes = body.GetMethodBody().GetILAsByteArray();
                if (data.Length - cursor < 4 + bytes.Length) return;
                int offset = BitConverter.ToInt32(data, cursor);
                cursor += 4;
                if (offset < 1 || offset > bytes.Length - 4 || BitConverter.ToInt32(bytes, offset) != edit.After ||
                    !bytes.AsSpan().SequenceEqual(data.AsSpan(cursor, bytes.Length))) return;
                cursor += bytes.Length;
            }
            var method = owner.GetMethod(edit.Name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            string prefix = "<" + edit.Name + ">b__";
            var tests = predicates.Where(p => p.Name.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
            if (method != null && tests.Length != 0) Links[target] = new Link(target, method, body, tests);
        }
    }

    // Never substitute a body provided by a custom detour factory.
    internal static void Capture(MethodBase target, DynamicMethodDefinition original)
    {
        if (Links.TryGetValue(target, out var link)) Candidates.Add(original.Definition, link);
        else if (Bound && States.TryGetValue(target, out var variant)) Live.Add(original.Definition, variant);
    }

    // Only use a linked body if its original manipulator is the entire chain.
    // If another edit appears, MonoMod must reapply all callbacks in order.
    internal static DynamicMethodDefinition Editable(DynamicMethodDefinition source, object state)
    {
        var copy = HookPreparation.Editable(source);
        if (!Candidates.TryGetValue(source.Definition, out var link)) {
            if (Live.TryGetValue(source.Definition, out var variant)) Live.Add(copy.Definition, variant);
            return copy;
        }
        var type = state.GetType();
        var graph = type.GetField("ilhookGraph", Any).GetValue(state);
        var head = graph.GetType().GetField("ListHead", Any).GetValue(graph);
        var entries = (IList)type.GetField("noConfigIlhooks", Any).GetValue(state);
        if (head == null && entries.Count == 1) Candidates.Add(copy.Definition, link);
        return copy;
    }

    internal static MethodInfo Applied(DynamicMethodDefinition body) =>
        Prepared.TryGetValue(body.Definition, out var link) ? link.Body : null;

    internal static MethodInfo State(DynamicMethodDefinition body) =>
        Live.TryGetValue(body.Definition, out var variant) && !PackPrograms.Hooked(variant) ? variant : null;

    internal static bool TryApply(ILContext context, ILContext.Manipulator apply)
    {
        if (!Candidates.TryGetValue(context.Method, out var link) || apply.Target != null || link.Edit != apply.Method ||
            apply.GetInvocationList().Length != 1 || PackPrograms.Hooked(link.Edit) || PackPrograms.Hooked(link.Body) ||
            link.Predicates.Any(PackPrograms.Hooked)) return false;
        if (Audit) {
            using var original = new DynamicMethodDefinition(link.Target);
            using var control = new ILContext(original.Definition);
            control.Invoke(apply);
            var left = original.Definition.Body.Instructions;
            using var variant = new DynamicMethodDefinition(link.Body);
            var right = variant.Definition.Body.Instructions;
            if (left.Count != right.Count) throw new InvalidDataException("Linked instruction count differs");
            for (int i = 0; i < left.Count; i++) {
                var a = left[i];
                var b = right[i];
                if (a.MatchLdcI4(out int number) && b.MatchLdcI4(number)) continue;
                if (a.MatchStloc(out int local) && b.MatchStloc(local)) continue;
                if (a.Operand is Instruction branch && b.Operand is Instruction jump &&
                    a.OpCode.Name.Replace(".s", "") == b.OpCode.Name.Replace(".s", "") && left.IndexOf(branch) == right.IndexOf(jump)) continue;
                if (a.Operand is Instruction[] table && b.Operand is Instruction[] targets &&
                    table.Select(left.IndexOf).SequenceEqual(targets.Select(right.IndexOf))) continue;
                if (a.OpCode != b.OpCode || a.Operand?.ToString() != b.Operand?.ToString())
                    throw new InvalidDataException($"Linked {link.Edit.Name} differs at {i}: {a} vs {b}");
            }
        }
        Prepared.Add(context.Method, link);
        FastLoad.Mark($"Linked Calamity: {apply.Method.Name}");
        return true;
    }
}
