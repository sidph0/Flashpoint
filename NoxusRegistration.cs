using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using MonoMod.Utils;
using Rows = System.Collections.Generic.List<(string Key, string Value)>;

public static class NoxusRegistration
{
    private delegate bool Select(string text, string prefix, Rows rows, out List<string> capture);

    // This constructor reads the same Solyn file for each conversation. Keep its
    // read and UTF-8 decode, and learn the ordered, normalized keys from its first
    // successful parse. Only Item1 is consumed by the original construction loop.
    internal static void Prepare(Assembly code, List<ILHook> hooks)
    {
        if (code.ManifestModule.ModuleVersionId != Presentation.Wrath) return;
        var ctor = code.GetType("NoxusBoss.Core.DialogueSystem.DialogueTree")?.GetConstructor(new[] { typeof(string), typeof(string) });
        if (ctor?.GetMethodBody() is not { } body || body.ExceptionHandlingClauses.Count != 2 ||
            Convert.ToHexString(SHA256.HashData(body.GetILAsByteArray())) != "DC4A700C9FCEA15339C3C743F306A1816EAA97FC5BDCA67DFD64E2EA5C0EA4EE") return;
        var chain = DetourManager.GetDetourInfo(ctor);
        if (chain.IsDetoured) return;
        hooks.Add(new ILHook(ctor, il => {
            var ops = il.Instrs;
            if (ops.Count != 161 || ops[12].Operand is not MethodReference { Name: "Parse" } ||
                ops[108].Operand is not MethodReference { Name: "Contains" } || ops[125].OpCode != OpCodes.Ldloc_0 ||
                ops[131].Operand is not FieldReference { Name: "Item1" } || ops[160].OpCode != OpCodes.Ret) return;
            var guards = ops.Skip(12).Take(113).Select(i => i.Operand).OfType<MethodReference>()
                .Where(m => m.DeclaringType?.Namespace is "Hjson" or "Newtonsoft.Json.Linq")
                .Select(m => (MethodBase)m.ResolveReflection()).Distinct().ToArray();
            if (guards.Length != 8 || guards.Contains(null)) return;
            string source = null;
            List<string> keys = null;
            bool Replay(string text, string prefix, Rows rows, out List<string> capture) {
                capture = null;
                if (!LoadProfile.InCallback || chain.FirstDetour != null || chain.ILHooks.Count() != 1 || guards.Any(PackPrograms.Hooked)) return false;
                if (source == null) {
                    if (text?.Length != 27778 || Convert.ToHexString(SHA256.HashData(MemoryMarshal.AsBytes(text.AsSpan()))) !=
                        "38FE113A582E05CDB4E4BD9FEA1478CA443687BEC67589EADC021EE69E307B81") return false;
                    source = text;
                }
                if (text != source) return false;
                if (keys == null) { capture = new(); return false; }
                foreach (string key in keys)
                    if (key.Contains(prefix)) rows.Add((key, null));
                return true;
            }

            var parse = ops[12];
            var filter = ops[106];
            var construct = ops[125];
            var done = ops[160];
            var recording = new VariableDefinition(il.Import(typeof(List<string>)));
            il.Body.Variables.Add(recording);
            var c = new ILCursor(il).Goto(parse);
            c.Emit(OpCodes.Dup);
            c.Emit(OpCodes.Ldarg_1);
            c.Emit(OpCodes.Ldloc_0);
            c.Emit(OpCodes.Ldloca, recording);
            c.EmitDelegate<Select>(Replay);
            c.Emit(OpCodes.Brfalse, parse);
            c.Emit(OpCodes.Pop);
            c.Emit(OpCodes.Br, construct);
            c.Goto(filter);
            c.Emit(OpCodes.Ldloc, recording);
            c.Emit(OpCodes.Brfalse, filter);
            c.Emit(OpCodes.Ldloc, recording);
            c.Emit(OpCodes.Ldloc, il.Body.Variables[4]);
            c.Emit(OpCodes.Callvirt, typeof(List<string>).GetMethod(nameof(List<string>.Add)));
            c.Goto(done);
            c.Emit(OpCodes.Ldloc, recording);
            c.EmitDelegate<Action<List<string>>>(captured => { if (captured != null) keys = captured; });
        }));
    }
}
