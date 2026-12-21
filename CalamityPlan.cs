using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria.ModLoader.Core;

// These four manipulators in this exact release each replace the first literal
// matching a predicate. Keep their normal failure reporting and dynamic edits live.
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
    private static readonly ConditionalWeakTable<Assembly, Dictionary<int, Hint>> Hints = new();
    private sealed record Hint(Edit Edit, int Position);
    private static bool Match(Instruction op, Edit edit) => edit.Before == 0 ? op.MatchLdcR4(0.6f) : op.MatchLdcI4(edit.Before);

    internal static void Compile(ModuleDefinition engine, TmodFile file, byte[] key)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var edit in Edits) {
            var instructions = engine.GetType(edit.Type)?.Methods.SingleOrDefault(m => m.Name == edit.Method)?.Body.Instructions;
            var target = instructions?.FirstOrDefault(op => Match(op, edit));
            writer.Write(target == null ? -1 : instructions.IndexOf(target));
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".calamity", data.ToArray(), key);
    }

    internal static void Bind(Assembly assembly, TmodFile file, byte[] key)
    {
        var plan = StartupCache.Current.Read(Forge.Slot(file) + ".calamity", Edits.Length * 4, key);
        if (plan?.Length != Edits.Length * 4) return;
        var owner = assembly.GetType(Owner, true);
        var hints = new Dictionary<int, Hint>();
        for (int i = 0; i < Edits.Length; i++) {
            int position = BitConverter.ToInt32(plan, i * 4);
            if (position < 0) continue;
            var method = owner.GetMethod(Edits[i].Name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            hints.Add(method.MetadataToken, new Hint(Edits[i], position));
        }
        Hints.Add(assembly, hints);
    }

    internal static bool TryApply(ILContext context, ILContext.Manipulator apply)
    {
        if (!Hints.TryGetValue(apply.Method.Module.Assembly, out var hints) || apply.Target != null ||
            !hints.TryGetValue(apply.Method.MetadataToken, out var hint) || apply.GetInvocationList().Length != 1) return false;
        context.Invoke(il => {
            var edit = hint.Edit;
            // Earlier hooks may shift an anchor. Keep the exact first-match
            // rule and let the mod report missing anchors itself.
            int position = 0;
            while (position < il.Instrs.Count && !Match(il.Instrs[position], edit)) position++;
            if (position == il.Instrs.Count) { apply(il); return; }
            var cursor = new ILCursor(il).Goto(il.Instrs[position], MoveType.Before);
            cursor.Remove();
            if (edit.Before == 0) cursor.Emit(OpCodes.Ldc_R4, 0.2f);
            else if (edit.After == -1) cursor.Emit(OpCodes.Ldc_I4_M1);
            else cursor.Emit(OpCodes.Ldc_I4, edit.After);
            FastLoad.Mark($"Calamity plan: {edit.Name} at {position} (original {hint.Position})");
        });
        return true;
    }
}
