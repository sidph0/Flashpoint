using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Utils;
using DynamicILInfo = System.Reflection.Emit.DynamicILInfo;
using DynamicMethod = System.Reflection.Emit.DynamicMethod;
using SignatureHelper = System.Reflection.Emit.SignatureHelper;

// Lower the final, live IL graph. All tokens (including MonoMod's reference
// cells and delegate invokers) belong to this emit, never to a saved plan.
internal static class MixedCompiler
{
    internal static MethodInfo Compile(DynamicMethodDefinition body)
    {
        if (body.Debug || !DynamicMethodDefinition.IsDynamicILAvailable ||
            MonoMod.Switches.TryGetSwitchValue(MonoMod.Switches.DMDType, out var generator) && generator is string)
            return null;
        try {
            var result = Emit(body);
            if (result != null) MonoMod.Core.Platforms.PlatformTriple.Current.Compile(result);
            return result;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException or
            InvalidProgramException or BadImageFormatException or TypeLoadException or MemberAccessException or
            System.IO.FileNotFoundException or System.IO.FileLoadException or OverflowException) {
            return null; // Let the normal DMD generator handle it or report its own error.
        }
    }

    private static DynamicMethod Emit(DynamicMethodDefinition body)
    {
        var method = body.Definition;
        if (!method.HasBody || !method.IsStatic || method.HasThis || method.HasGenericParameters ||
            method.CallingConvention != MethodCallingConvention.Default || method.Parameters.Count > ushort.MaxValue) return null;
        var il = method.Body;
        if (il.Instructions.Count == 0 || il.Variables.Count > ushort.MaxValue) return null;
        var args = new Type[method.Parameters.Count];
        for (int i = 0; i < args.Length; i++) {
            args[i] = method.Parameters[i].ParameterType.ResolveReflection();
            if (args[i] == null || args[i].ContainsGenericParameters || args[i] == typeof(void)) return null;
        }
        var returns = method.ReturnType.ResolveReflection();
        if (returns == null || returns.ContainsGenericParameters) return null;
        if (body.OriginalMethod is { } source) {
            var parameters = source.GetParameters();
            int first = source.IsStatic ? 0 : 1;
            if (args.Length != first + parameters.Length || first != 0 && args[0] != source.GetThisParamType() ||
                source is not MethodInfo original || original.ReturnType != returns) return null;
            for (int i = 0; i < parameters.Length; i++) if (parameters[i].ParameterType != args[first + i]) return null;
        }
        // DMD copies already have an explicit receiver. Match the stock generator's
        // owner and initialized locals; DMD doesn't copy MethodBody.InitLocals.
        var result = new DynamicMethod(body.Name ?? $"DMD<{method.Name}>", returns, args,
            body.OriginalMethod?.DeclaringType ?? typeof(DynamicMethodDefinition), true);
        foreach (var parameter in method.Parameters)
            result.DefineParameter(parameter.Index + 1, (System.Reflection.ParameterAttributes)parameter.Attributes, parameter.Name);
        var info = result.GetDynamicILInfo();
        var locals = SignatureHelper.GetLocalVarSigHelper();
        foreach (var variable in il.Variables) {
            var type = (variable.VariableType is PinnedType pin ? pin.ElementType : variable.VariableType).ResolveReflection();
            if (type == null || type.ContainsGenericParameters || type == typeof(void)) return null;
            locals.AddArgument(type, variable.IsPinned);
        }
        info.SetLocalSignature(locals.GetSignature());

        // Only index labels, not all 12,000+ instructions in Player.Update.
        // ILContext's offsets can describe a previous, long-branch layout.
        var labels = new Dictionary<Instruction, (int Offset, int Depth)>(ReferenceEqualityComparer.Instance);
        bool Label(Instruction target)
        {
            if (target == null) return false;
            labels.TryAdd(target, (-1, -1));
            return true;
        }
        if (!Label(il.Instructions[0])) return null;
        foreach (var handler in il.ExceptionHandlers) {
            if (!Label(handler.TryStart) || !Label(handler.TryEnd) || !Label(handler.HandlerStart) ||
                handler.HandlerEnd != null && !Label(handler.HandlerEnd) ||
                handler.HandlerType == ExceptionHandlerType.Filter && !Label(handler.FilterStart)) return null;
        }
        foreach (var ins in il.Instructions) {
            switch (ins.OpCode.OperandType) {
                case OperandType.ShortInlineBrTarget:
                case OperandType.InlineBrTarget:
                    if (ins.Operand is not Instruction target || !Label(target)) return null;
                    break;
                case OperandType.InlineSwitch:
                    if (ins.Operand is not Instruction[] table) return null;
                    foreach (var item in table) if (!Label(item)) return null;
                    break;
            }
        }
        int length = 0;
        foreach (var ins in il.Instructions) {
            if (labels.TryGetValue(ins, out var label)) {
                if (label.Offset >= 0) return null;
                labels[ins] = (length, label.Depth);
            }
            // Expand short branches instead of truncating out-of-range edits.
            length = checked(length + (ins.OpCode.OperandType == OperandType.ShortInlineBrTarget ? 5 : ins.GetSize()));
        }
        foreach (var label in labels.Values) if (label.Offset < 0) return null;
        if (il.HasExceptionHandlers && !Exceptions(il, info, labels, length)) return null;

        var tokens = new Dictionary<MemberReference, Token>(ReferenceEqualityComparer.Instance);
        byte[] bytes = new byte[length];
        int pos = 0;
        void Int32(int value) { BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(pos), value); pos += 4; }
        void Int64(long value) { BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(pos), value); pos += 8; }
        foreach (var ins in il.Instructions) {
            var op = ins.OpCode.OperandType == OperandType.ShortInlineBrTarget ? OperandCache.LongForm(ins.OpCode) : ins.OpCode;
            if (op.Size == 2) bytes[pos++] = op.Op1;
            bytes[pos++] = op.Op2;
            object operand = ins.Operand;
            Token token = default;
            switch (op.OperandType) {
                case OperandType.InlineNone:
                    // MonoMod edits can change just the opcode to nop or a
                    // compact constant. InlineNone ignores the old operand.
                    if (op.Code is >= Code.Ldarg_0 and <= Code.Ldarg_3 && op.Code - Code.Ldarg_0 >= args.Length ||
                        op.Code is >= Code.Ldloc_0 and <= Code.Ldloc_3 && op.Code - Code.Ldloc_0 >= il.Variables.Count ||
                        op.Code is >= Code.Stloc_0 and <= Code.Stloc_3 && op.Code - Code.Stloc_0 >= il.Variables.Count) return null;
                    break;
                case OperandType.ShortInlineI when operand is sbyte small && op.Code == Code.Ldc_I4_S: bytes[pos++] = (byte)small; break;
                case OperandType.ShortInlineI when operand is byte align && op.Code == Code.Unaligned && align is 1 or 2 or 4: bytes[pos++] = align; break;
                case OperandType.InlineI when operand is int number: Int32(number); break;
                case OperandType.InlineI8 when operand is long wide: Int64(wide); break;
                case OperandType.ShortInlineR when operand is float single: Int32(BitConverter.SingleToInt32Bits(single)); break;
                case OperandType.InlineR when operand is double real: Int64(BitConverter.DoubleToInt64Bits(real)); break;
                case OperandType.InlineString when operand is string text: Int32(info.GetTokenFor(text)); break;
                case OperandType.InlineArg:
                case OperandType.ShortInlineArg:
                case OperandType.InlineVar:
                case OperandType.ShortInlineVar:
                    bool arg = op.OperandType is OperandType.InlineArg or OperandType.ShortInlineArg;
                    int index = arg ? (operand as ParameterDefinition)?.Index ?? -1 : (operand as VariableDefinition)?.Index ?? -1;
                    if ((uint)index >= (uint)(arg ? args.Length : il.Variables.Count)) return null;
                    if (op.OperandType is OperandType.ShortInlineArg or OperandType.ShortInlineVar) bytes[pos++] = checked((byte)index);
                    else { BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(pos), (ushort)index); pos += 2; }
                    break;
                case OperandType.InlineField:
                case OperandType.InlineMethod:
                case OperandType.InlineType:
                case OperandType.InlineTok:
                    if (operand is not MemberReference member) return null;
                    if (!tokens.TryGetValue(member, out token)) {
                        token = Resolve(info, member == method ? result : member.ResolveReflection());
                        if (token.Value == 0) return null;
                        tokens.Add(member, token);
                    }
                    if (!Compatible(op, token.Member)) return null;
                    Int32(token.Value);
                    break;
                case OperandType.InlineBrTarget:
                    Int32(labels[(Instruction)operand].Offset - (pos + 4));
                    break;
                case OperandType.InlineSwitch:
                    var table = (Instruction[])operand;
                    Int32(table.Length);
                    int end = pos + 4 * table.Length;
                    foreach (var target in table) Int32(labels[target].Offset - end);
                    break;
                default: return null; // e.g. calli or an unrecognized operand representation
            }
        }
        if (pos != length) return null;
        int maxStack = StackSize(il, labels, tokens, returns);
        if ((uint)maxStack > ushort.MaxValue) return null;
        info.SetCode(bytes, maxStack);
        return result;
    }

    private readonly record struct Token(int Value, MemberInfo Member, int Arguments = 0);

    private static Token Resolve(DynamicILInfo info, MemberInfo member)
    {
        if (member is Type type && !type.ContainsGenericParameters) return new(info.GetTokenFor(type.TypeHandle), type);
        if (member is DynamicMethod dynamic) return new(info.GetTokenFor(dynamic), dynamic, dynamic.GetParameters().Length);
        var owner = member?.DeclaringType;
        if (owner == null || owner.ContainsGenericParameters) return default;
        bool context = owner.IsGenericType || owner.IsArray;
        if (member is FieldInfo field)
            return new(context ? info.GetTokenFor(field.FieldHandle, owner.TypeHandle) : info.GetTokenFor(field.FieldHandle), field);
        if (member is MethodBase method && !method.ContainsGenericParameters && (method.CallingConvention & CallingConventions.VarArgs) == 0)
            return new(context ? info.GetTokenFor(method.MethodHandle, owner.TypeHandle) : info.GetTokenFor(method.MethodHandle), method, method.GetParameters().Length);
        return default;
    }

    private static bool Compatible(OpCode op, MemberInfo member) => member switch {
        DynamicMethod => op.Code == Code.Call,
        Type => op.OperandType is OperandType.InlineType or OperandType.InlineTok,
        FieldInfo field => op.Code == Code.Ldtoken || op.OperandType == OperandType.InlineField &&
            field.IsStatic == (op.Code is Code.Ldsfld or Code.Ldsflda or Code.Stsfld),
        ConstructorInfo ctor => !ctor.IsStatic && op.Code is Code.Call or Code.Newobj or Code.Ldtoken,
        MethodInfo method => op.Code is Code.Call or Code.Ldftn or Code.Ldtoken || !method.IsStatic && op.Code is Code.Callvirt or Code.Ldvirtftn,
        _ => false
    };

    // A backward edge can be the only way into a block, with values still
    // on the evaluation stack. Follow reachable edges rather than IL order.
    private static int StackSize(Mono.Cecil.Cil.MethodBody il, Dictionary<Instruction, (int Offset, int Depth)> labels,
        Dictionary<MemberReference, Token> tokens, Type returns)
    {
        var pending = new Stack<Instruction>();
        bool Visit(Instruction target, int depth)
        {
            var label = labels[target];
            if (label.Depth >= 0) return label.Depth == depth;
            labels[target] = (label.Offset, depth);
            pending.Push(target);
            return true;
        }
        Visit(il.Instructions[0], 0);
        foreach (var handler in il.ExceptionHandlers) {
            bool caught = handler.HandlerType is ExceptionHandlerType.Catch or ExceptionHandlerType.Filter;
            if (!Visit(handler.HandlerStart, caught ? 1 : 0) ||
                handler.HandlerType == ExceptionHandlerType.Filter && !Visit(handler.FilterStart, 1)) return -1;
        }
        int max = 0;
        while (pending.TryPop(out var ins)) {
            int depth = labels[ins].Depth;
            while (true) {
                max = Math.Max(max, depth);
                var op = ins.OpCode;
                var token = op.OperandType == OperandType.InlineMethod ? tokens[(MemberReference)ins.Operand] : default;
                if (!Step(op, token, returns, ref depth)) return -1;
                if (op.OperandType is OperandType.InlineBrTarget or OperandType.ShortInlineBrTarget) {
                    if (!Visit((Instruction)ins.Operand, depth)) return -1;
                }
                else if (op.OperandType == OperandType.InlineSwitch) {
                    foreach (var target in (Instruction[])ins.Operand) if (!Visit(target, depth)) return -1;
                }
                if (op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw) break;
                ins = ins.Next;
                if (ins == null) return -1;
                if (!labels.ContainsKey(ins)) continue;
                if (!Visit(ins, depth)) return -1;
                break;
            }
        }
        return max;
    }

    // A manipulator may increase maxstack, and DynamicMethodReference has a
    // placeholder Cecil signature. Count calls from the live runtime method.
    private static bool Step(OpCode op, Token token, Type returns, ref int depth)
    {
        int pop = op.StackBehaviourPop switch {
            StackBehaviour.Pop0 => 0,
            StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
            StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or
            StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
            StackBehaviour.PopAll => depth,
            StackBehaviour.Varpop when op.Code == Code.Ret => returns == typeof(void) ? 0 : 1,
            StackBehaviour.Varpop => token.Arguments + (op.Code != Code.Newobj && token.Member is MethodBase { IsStatic: false } ? 1 : 0),
            _ => 3
        };
        if (depth < pop) return false;
        depth -= pop;
        depth += op.StackBehaviourPush switch {
            StackBehaviour.Push0 => 0,
            StackBehaviour.Push1_push1 => 2,
            StackBehaviour.Varpush => token.Member is MethodInfo callee && callee.ReturnType != typeof(void) ? 1 : 0,
            _ => 1
        };
        return op.Code != Code.Ret || depth == 0;
    }

    private static bool Exceptions(Mono.Cecil.Cil.MethodBody il, DynamicILInfo info,
        Dictionary<Instruction, (int Offset, int Depth)> labels, int length)
    {
        // ECMA-335 II.25.4.6: fat EH section; all offsets relative to code start.
        int size = checked(4 + 24 * il.ExceptionHandlers.Count);
        if (size > 0xffffff) return false;
        byte[] data = new byte[size];
        int pos = 0;
        void Write(int value) { BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(pos), value); pos += 4; }
        Write((size << 8) | 0x41);
        foreach (var handler in il.ExceptionHandlers) {
            int start = labels[handler.TryStart].Offset, end = labels[handler.TryEnd].Offset;
            int entry = labels[handler.HandlerStart].Offset, exit = handler.HandlerEnd == null ? length : labels[handler.HandlerEnd].Offset;
            if (start >= end || entry >= exit || end > entry) return false;
            Write((int)handler.HandlerType);
            Write(start); Write(end - start);
            Write(entry); Write(exit - entry);
            switch (handler.HandlerType) {
                case ExceptionHandlerType.Catch:
                    var type = handler.CatchType?.ResolveReflection();
                    if (type == null || !type.IsClass || type.ContainsGenericParameters) return false;
                    Write(info.GetTokenFor(type.TypeHandle));
                    break;
                case ExceptionHandlerType.Filter:
                    int filter = labels[handler.FilterStart].Offset;
                    if (filter < end || filter >= entry) return false;
                    Write(filter);
                    break;
                case ExceptionHandlerType.Finally:
                case ExceptionHandlerType.Fault: Write(0); break;
                default: return false;
            }
        }
        info.SetExceptions(data);
        return true;
    }
}
