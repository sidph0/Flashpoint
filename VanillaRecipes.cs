using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Build-only. Compile straight-line declarations, not Item or Recipe snapshots.
// Each record holds a handler and one unsigned literal. The handler repeats the
// original loads (even after SetDefaults), calls and stores on the live recipe.
public static class VanillaRecipes
{
    private static int Literal(Instruction op) => op.OpCode.Code switch {
        Code.Ldc_I4 => (int)op.Operand,
        Code.Ldc_I4_S => (sbyte)op.Operand,
        >= Code.Ldc_I4_0 and <= Code.Ldc_I4_8 => op.OpCode.Code - Code.Ldc_I4_0,
        _ => -1
    };

    private static bool Member(Instruction op, Code code, string name) =>
        op.OpCode.Code == code && op.Operand is MemberReference member && member.FullName == name;

    // Return the final instruction of a complete stack-neutral statement.
    private static Instruction Match(Instruction start, out int slot)
    {
        slot = -1;
        if (Member(start, Code.Call, "System.Void Terraria.Recipe::AddRecipe()")) return start;
        if (!Member(start, Code.Ldsfld, "Terraria.Recipe Terraria.Recipe::currentRecipe")) return null;
        var field = start.Next;
        if (Literal(field) >= 0 && field.Next.OpCode.Code == Code.Stfld && field.Next.Operand is FieldDefinition flag &&
            flag.DeclaringType.FullName == "Terraria.Recipe" && flag.FieldType.MetadataType == MetadataType.Boolean) return field.Next;
        var value = field.Next;
        if (Member(field, Code.Ldfld, "System.Collections.Generic.List`1<Terraria.Item> Terraria.Recipe::requiredItem")) {
            slot = Literal(value);
            if (slot < 0 || !Member(value.Next, Code.Callvirt, "!0 System.Collections.Generic.List`1<Terraria.Item>::get_Item(System.Int32)")) return null;
            value = value.Next.Next;
        }
        else if (Member(field, Code.Ldfld, "System.Collections.Generic.List`1<System.Int32> Terraria.Recipe::requiredTile")) {
            slot = Literal(value);
            return slot >= 0 && Member(value.Next.Next, Code.Callvirt, "System.Void System.Collections.Generic.List`1<System.Int32>::set_Item(System.Int32,!0)") ? value.Next.Next : null;
        }
        else if (!Member(field, Code.Ldfld, "Terraria.Item Terraria.Recipe::createItem")) return null;
        return Member(value.Next, Code.Callvirt, "System.Void Terraria.Item::SetDefaults(System.Int32)") ||
            Member(value.Next, Code.Stfld, "System.Int32 Terraria.Item::stack") ? value.Next : null;
    }

    private static Instruction Copy(Instruction source)
    {
        var op = Instruction.Create(OpCodes.Nop);
        op.OpCode = source.OpCode;
        op.Operand = source.Operand;
        return op;
    }

    public static void Emit(MethodDefinition source, MethodDefinition caller, MethodReference enabled)
    {
        var module = source.Module;
        var body = source.Body;
        if (body.CodeSize != 256553 || body.HasExceptionHandlers || source.HasThis || source.HasParameters ||
            body.Instructions.Any(i => i.Operand is Instruction[])) throw new InvalidOperationException("Unexpected vanilla recipe body");
        var setup = new MethodDefinition("SetupRecipeDeclarations", MethodAttributes.Static | MethodAttributes.Assembly, module.TypeSystem.Void);
        var run = new MethodDefinition("RunRecipeDeclarations", MethodAttributes.Static | MethodAttributes.Private, module.TypeSystem.Void);
        source.DeclaringType.Methods.Add(setup);
        source.DeclaringType.Methods.Add(run);
        setup.Body.InitLocals = body.InitLocals;
        foreach (var local in body.Variables) setup.Body.Variables.Add(new VariableDefinition(local.VariableType));
        run.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        run.Body.InitLocals = true;
        run.Body.Variables.Add(new VariableDefinition(module.TypeSystem.Int32));
        var strings = module.GetMemberReferences().OfType<MethodReference>().Where(m => m.DeclaringType.FullName == "System.String").ToArray();
        var chars = strings.Single(m => m.Name == "get_Chars");
        var length = strings.Single(m => m.Name == "get_Length");
        var decoder = run.Body.GetILProcessor();
        var advance = Instruction.Create(OpCodes.Ldloc_0);
        var loop = Instruction.Create(OpCodes.Ldarg_0);
        var cases = new List<Instruction>();
        var keys = new Dictionary<(string Field, int Slot, string Effect), char>();
        var targets = body.Instructions.Select(i => i.Operand).OfType<Instruction>().ToHashSet();
        var labels = new Dictionary<Instruction, Instruction>();
        var il = setup.Body.GetILProcessor();
        var records = new StringBuilder();
        int defaults = 0, lookups = 0, registrations = 0;
        for (var op = body.Instructions[0]; op != null;) {
            var first = op;
            records.Clear();
            do {
                var end = Match(op, out int slot);
                if (end == null) break;
                int literal = op == end ? 0 : Literal(end.Previous);
                if ((uint)literal >= 0xd800) break;
                bool split = false;
                for (var i = op; i != end; i = i.Next) if (targets.Contains(i.Next)) split = true;
                if (split) break;
                // Equivalent generic set_Item references are separate Cecil objects.
                var key = (op == end || slot < 0 ? null : ((MemberReference)op.Next.Operand).FullName,
                    slot, ((MemberReference)end.Operand).FullName);
                if (!keys.TryGetValue(key, out char code)) {
                    code = checked((char)cases.Count);
                    keys.Add(key, code);
                    var entry = Copy(op);
                    cases.Add(entry);
                    decoder.Append(entry);
                    if (op != end) {
                        for (var i = op.Next; i != end.Previous; i = i.Next) decoder.Append(Copy(i));
                        decoder.Emit(OpCodes.Ldarg_0);
                        decoder.Emit(OpCodes.Ldloc_0);
                        decoder.Emit(OpCodes.Ldc_I4_1);
                        decoder.Emit(OpCodes.Add);
                        decoder.Emit(OpCodes.Callvirt, chars);
                        decoder.Append(Copy(end));
                    }
                    decoder.Emit(OpCodes.Br, advance);
                }
                records.Append(code).Append((char)literal);
                if (op == end) registrations++;
                else if (((MemberReference)end.Operand).Name == "SetDefaults") defaults++;
                if (slot >= 0 && ((MemberReference)op.Next.Operand).Name == "requiredItem") lookups++;
                op = end.Next;
            } while (op != null && !targets.Contains(op));
            Instruction emitted;
            if (records.Length != 0) {
                emitted = il.Create(OpCodes.Ldstr, records.ToString());
                il.Append(emitted);
                il.Emit(OpCodes.Call, run);
            }
            else {
                emitted = Copy(op);
                if (emitted.Operand is VariableDefinition local) emitted.Operand = setup.Body.Variables[local.Index];
                if (emitted.OpCode.OperandType == OperandType.ShortInlineBrTarget)
                    emitted.OpCode = (OpCode)typeof(OpCodes).GetField(emitted.OpCode.Code.ToString()[..^2]).GetValue(null);
                il.Append(emitted);
                op = op.Next;
            }
            if (targets.Contains(first)) labels.Add(first, emitted);
        }
        foreach (var op in setup.Body.Instructions) if (op.Operand is Instruction branch) op.Operand = labels[branch];
        if (defaults < 5900 || lookups < 5600 || registrations != 2311) throw new InvalidOperationException("Vanilla declaration coverage changed");
        var head = cases[0];
        decoder.InsertBefore(head, loop);
        decoder.InsertBefore(head, decoder.Create(OpCodes.Ldloc_0));
        decoder.InsertBefore(head, decoder.Create(OpCodes.Callvirt, chars));
        decoder.InsertBefore(head, decoder.Create(OpCodes.Switch, cases.ToArray()));
        decoder.InsertBefore(head, decoder.Create(OpCodes.Ldnull));
        decoder.InsertBefore(head, decoder.Create(OpCodes.Throw));
        decoder.Append(advance);
        decoder.Emit(OpCodes.Ldc_I4_2);
        decoder.Emit(OpCodes.Add);
        decoder.Emit(OpCodes.Stloc_0);
        decoder.Emit(OpCodes.Ldloc_0);
        decoder.Emit(OpCodes.Ldarg_0);
        decoder.Emit(OpCodes.Callvirt, length);
        decoder.Emit(OpCodes.Blt, loop);
        decoder.Emit(OpCodes.Ret);

        // Keep the public method intact for IL edits and On hooks. Choose once,
        // before any effects; never restart the sequence on a callback failure.
        var original = caller.Body.Instructions.Single(i => i.Operand == source);
        il = caller.Body.GetILProcessor();
        il.InsertBefore(original, il.Create(OpCodes.Call, enabled));
        il.InsertBefore(original, il.Create(OpCodes.Brfalse, original));
        il.InsertBefore(original, il.Create(OpCodes.Call, setup));
        il.InsertBefore(original, il.Create(OpCodes.Br, original.Next));
        Console.WriteLine($"Vanilla recipes: {defaults}/6042 defaults, {lookups}/5809 ingredient lookups, {registrations} registrations in {cases.Count} handlers");
    }
}
