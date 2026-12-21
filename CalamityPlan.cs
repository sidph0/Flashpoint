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

// Only link the four pure literal replacements in this pinned mod release.
// Keeping operand width fixed preserves all jump targets, EH and metadata tokens.
internal static class CalamityPlan
{
    internal static readonly Guid Version = new("7614607c-68d0-4303-b15c-f81f41595072");
    private const string Owner = "CalamityMod.ILEditing.ILChanges";
    private readonly record struct Edit(string Name, string Type, string Method, int Before, int After);
    private static readonly Edit[] Edits = {
        new("RemoveExpertHardmodeScaling", "Terraria.NPC", "ScaleStats_ApplyExpertTweaks", 1000, -1),
        new("AdjustChlorophyteSpawnRate", "Terraria.WorldGen", "hardUpdateWorld", 300, 150),
        new("PreventFossilShattering", "Terraria.WorldGen", "AttemptFossilShattering", 404, 40000),
        new("DecreaseSandstormWindSpeedRequirement", "Terraria.GameContent.Events.Sandstorm", "HasSufficientWind", 0, 0)
    };
    private sealed record Link(MethodBase Target, MethodInfo Edit, byte[] Body);
    private static readonly ConcurrentDictionary<MethodBase, Link> Links = new();
    private static readonly ConditionalWeakTable<MethodDefinition, Link> Prepared = new();
    [ThreadStatic] private static Link reading;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");

    private static int From(Edit edit) => edit.Before == 0 ? BitConverter.SingleToInt32Bits(0.6f) : edit.Before;
    private static int To(Edit edit) => edit.Before == 0 ? BitConverter.SingleToInt32Bits(0.2f) : edit.After;
    private static MethodInfo Target(Edit edit) => typeof(Terraria.Main).Assembly.GetType(edit.Type, true).GetMethod(edit.Method, Any | BindingFlags.Static);

    internal static void Compile(ModuleDefinition engine, TmodFile file, byte[] key)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var edit in Edits) {
            var target = Target(edit);
            var method = (MethodDefinition)engine.LookupToken(target.MetadataToken);
            var body = target.GetMethodBody().GetILAsByteArray();
            var anchor = method.Body.Instructions.First(i => edit.Before == 0 ? i.MatchLdcR4(0.6f) : i.MatchLdcI4(edit.Before));
            int offset = anchor.Offset + 1;
            if (anchor.GetSize() != 5 || BitConverter.ToInt32(body, offset) != From(edit)) throw new InvalidDataException("Changed literal encoding");
            BitConverter.TryWriteBytes(body.AsSpan(offset), To(edit));
            writer.Write(offset);
            writer.Write(body);
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".linked", data.ToArray(), key);
        Console.WriteLine($"Forge: linked {Edits.Length} Calamity method bodies");
    }

    internal static void Bind(Assembly assembly, TmodFile file, byte[] key)
    {
        if (!FixedPack.Active() || assembly.ManifestModule.ModuleVersionId != Version) return;
        byte[] data = StartupCache.Current.Read(Forge.Slot(file) + ".linked", 65536, key);
        if (data == null) return;
        // Never trust instructions from a cache. Compare every byte against
        // the loaded engine, except for the exact allowed operand at an IL boundary.
        var owner = assembly.GetType(Owner, true);
        using var input = new BinaryReader(new MemoryStream(data, false));
        foreach (var edit in Edits) {
            var target = Target(edit);
            var original = target.GetMethodBody().GetILAsByteArray();
            if (input.BaseStream.Length - input.BaseStream.Position < 4 + original.Length) return;
            int offset = input.ReadInt32();
            var linked = input.ReadBytes(original.Length);
            using var definition = new DynamicMethodDefinition(target);
            var anchor = definition.Definition.Body.Instructions.FirstOrDefault(i => edit.Before == 0 ? i.MatchLdcR4(0.6f) : i.MatchLdcI4(edit.Before));
            if (anchor == null || anchor.Offset + 1 != offset || offset < 1 || offset > original.Length - 4 ||
                BitConverter.ToInt32(original, offset) != From(edit) || BitConverter.ToInt32(linked, offset) != To(edit) ||
                !original.AsSpan(0, offset).SequenceEqual(linked.AsSpan(0, offset)) || !original.AsSpan(offset + 4).SequenceEqual(linked.AsSpan(offset + 4))) continue;
            var method = owner.GetMethod(edit.Name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            Links[target] = new Link(target, method, linked);
        }
    }

    internal static byte[] SourceBytes(byte[] original, MethodBase source) => reading?.Target == source ? reading.Body : original;

    // Only use a linked body if its original manipulator is the entire chain.
    // If another edit appears, MonoMod must reapply all callbacks in order.
    internal static DynamicMethodDefinition Editable(DynamicMethodDefinition source, object state)
    {
        if (source.OriginalMethod == null || !Links.TryGetValue(source.OriginalMethod, out var link)) return HookPreparation.Editable(source);
        var type = state.GetType();
        var graph = type.GetField("ilhookGraph", Any).GetValue(state);
        var head = graph.GetType().GetField("ListHead", Any).GetValue(graph);
        var entries = (IList)type.GetField("noConfigIlhooks", Any).GetValue(state);
        if (head != null || entries.Count != 1) return HookPreparation.Editable(source);
        var apply = (ILContext.Manipulator)entries[0].GetType().GetProperty("Manip").GetValue(entries[0]);
        if (apply.Method != link.Edit || apply.Target != null || apply.GetInvocationList().Length != 1) return HookPreparation.Editable(source);
        try {
            reading = link;
            var clone = new DynamicMethodDefinition(link.Target);
            Prepared.Add(clone.Definition, link);
            return clone;
        }
        finally { reading = null; }
    }

    internal static bool TryApply(ILContext context, ILContext.Manipulator apply)
    {
        if (!Prepared.TryGetValue(context.Method, out var link) || link.Edit != apply.Method) return false;
        if (Audit) {
            using var original = new DynamicMethodDefinition(link.Target);
            using var control = new ILContext(original.Definition);
            control.Invoke(apply);
            var left = original.Definition.Body.Instructions;
            var right = context.Method.Body.Instructions;
            if (left.Count != right.Count) throw new InvalidDataException("Linked instruction count differs");
            for (int i = 0; i < left.Count; i++) {
                var a = left[i];
                var b = right[i];
                if (a.MatchLdcI4(out int number) && b.MatchLdcI4(number)) continue;
                if (a.Operand is Instruction branch && b.Operand is Instruction jump &&
                    a.OpCode.Name.Replace(".s", "") == b.OpCode.Name.Replace(".s", "") && left.IndexOf(branch) == right.IndexOf(jump)) continue;
                if (a.Operand is Instruction[] table && b.Operand is Instruction[] targets &&
                    table.Select(left.IndexOf).SequenceEqual(targets.Select(right.IndexOf))) continue;
                if (a.OpCode != b.OpCode || a.Operand?.ToString() != b.Operand?.ToString())
                    throw new InvalidDataException($"Linked {link.Edit.Name} differs at {i}: {a} vs {b}");
            }
        }
        FastLoad.Mark($"Linked Calamity: {apply.Method.Name}");
        return true;
    }
}
