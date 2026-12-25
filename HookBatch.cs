using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Terraria.ModLoader.Core;
using System.Threading;
using MonoMod.Cil;
using MonoMod.Core;
using MonoMod.RuntimeDetour;
using Registry = System.Collections.Concurrent.ConcurrentDictionary<(System.Reflection.MethodBase, System.Delegate), MonoMod.RuntimeDetour.ILHook>;

public static class HookBatch
{
    private readonly record struct Edge(int Next, string Owner, string Target, bool Pure);
    private static readonly ConditionalWeakTable<Assembly, Dictionary<int, Edge>> Plans = new();
    private sealed class Sequence
    {
        internal readonly List<ILHook> Hooks = new();
        internal Registry Endpoints;
        internal Module Module;
        internal int Next;
        internal bool Pure = true;

        internal void Discard()
        {
            foreach (var hook in Hooks) {
                Endpoints.TryRemove(new KeyValuePair<(MethodBase, Delegate), ILHook>((hook.Method, hook.Manipulator), hook));
                hook.Dispose();
            }
        }
    }
    [ThreadStatic] private static Sequence pending;
    [ThreadStatic] private static Transaction active;
    private static int batches;
    public static int Count => Volatile.Read(ref batches);

    // Only a verified side-effect-free prefix on an empty chain can omit
    // manipulator passes. All other prefixes omit just emission/publication.
    private static bool CursorOnly(MethodDefinition edit)
    {
        if (!edit.HasBody || edit.Body.HasExceptionHandlers) return false;
        bool emits = false;
        foreach (var op in edit.Body.Instructions) {
            switch (op.OpCode.Code) {
                case Code.Nop: case Code.Ldarg_0: case Code.Dup: case Code.Pop: case Code.Ret:
                case Code.Ldloc_0: case Code.Stloc_0: break;
                case Code.Ldsfld when op.Operand is FieldReference field && field.DeclaringType.Scope?.Name == "Mono.Cecil" &&
                    field.DeclaringType.FullName == "Mono.Cecil.Cil.OpCodes" && field.Name == "Nop": break;
                case Code.Newobj when op.Operand is MethodReference ctor && ctor.DeclaringType.Scope?.Name == "MonoMod.Utils" &&
                    ctor.DeclaringType.FullName == typeof(ILCursor).FullName: break;
                case Code.Callvirt: case Code.Call:
                    if (op.Operand is not MethodReference call || call.DeclaringType.Scope?.Name != "MonoMod.Utils" ||
                        call.DeclaringType.FullName != typeof(ILCursor).FullName ||
                        call.Name != "Emit" || call.Parameters.Count != 1 || call.Parameters[0].ParameterType.FullName != typeof(OpCode).FullName) return false;
                    emits = true;
                    break;
                default: return false;
            }
        }
        return emits;
    }

    private static MethodDefinition Subscription(Instruction call)
    {
        if (call.OpCode != OpCodes.Call || call.Operand is not MethodReference add || add.DeclaringType.Scope?.Name != "TerrariaHooks" ||
            !add.DeclaringType.Name.StartsWith("IL_", StringComparison.Ordinal) || !add.Name.StartsWith("add_", StringComparison.Ordinal)) return null;
        var ctor = call.Previous;
        if (ctor?.OpCode == OpCodes.Stsfld && ctor.Previous?.OpCode == OpCodes.Dup) ctor = ctor.Previous.Previous;
        if (ctor?.OpCode != OpCodes.Newobj || ctor.Operand is not MethodReference make || make.DeclaringType.FullName != "MonoMod.Cil.ILContext/Manipulator" ||
            ctor.Previous?.OpCode != OpCodes.Ldftn || ctor.Previous.Previous?.OpCode != OpCodes.Ldnull) return null;
        return ctor.Previous.Operand is MethodDefinition { IsStatic: true, IsPrivate: true, HasGenericParameters: false } method &&
            !method.DeclaringType.HasGenericParameters ? method : null;
    }

    private static bool Adjacent(Instruction first, Instruction second)
    {
        if (first.Operand != second.Operand) return false;
        var op = first.Next;
        var ctor = second.Previous;
        if (op?.OpCode == OpCodes.Ldsfld) {
            // Roslyn's static method-group cache. A different field or a type
            // initializer could run user code between the two subscriptions.
            if (op.Operand is not FieldDefinition { IsStatic: true } field || field.DeclaringType.Name != "<>O" ||
                !field.DeclaringType.IsNestedPrivate || field.DeclaringType.HasMethods || op.Next?.OpCode != OpCodes.Dup ||
                op.Next.Next?.Operand != second || op.Next.Next.OpCode.Code is not (Code.Brtrue or Code.Brtrue_S) ||
                op.Next.Next.Next?.OpCode != OpCodes.Pop || second.Previous.OpCode != OpCodes.Stsfld || second.Previous.Operand != field)
                return false;
            op = op.Next.Next.Next.Next;
            ctor = ctor.Previous.Previous;
        }
        return ctor.OpCode == OpCodes.Newobj && op == ctor.Previous.Previous;
    }

    internal static void Compile(ModuleDefinition mod, TmodFile file, byte[] key)
    {
        bool hasEvents = false;
        foreach (var member in mod.GetMemberReferences()) {
            if (member.DeclaringType.Scope?.Name == "TerrariaHooks" && member.DeclaringType.Name.StartsWith("IL_", StringComparison.Ordinal) &&
                member.Name.StartsWith("add_", StringComparison.Ordinal)) { hasEvents = true; break; }
        }
        if (!hasEvents) return;
        var seen = new HashSet<MethodDefinition>();
        var ambiguous = new HashSet<MethodDefinition>();
        var links = new Dictionary<MethodDefinition, Edge>();
        foreach (var type in mod.GetTypes()) foreach (var method in type.Methods) {
            if (!method.HasBody) continue;
            Instruction last = null;
            foreach (var op in method.Body.Instructions) {
                // A callback also passed to a helper or stored in a local is
                // not proof of adjacency. Direct -= sites do not register it.
                if (op.OpCode == OpCodes.Ldftn && op.Operand is MethodDefinition candidate && candidate.IsPrivate &&
                    candidate.IsStatic && candidate.Parameters.Count == 1 && candidate.Parameters[0].ParameterType.FullName == "MonoMod.Cil.ILContext") {
                    var use = op.Next?.Next;
                    if (use?.OpCode == OpCodes.Dup && use.Next?.OpCode == OpCodes.Stsfld) use = use.Next.Next;
                    if (use?.OpCode == OpCodes.Call && use.Operand is MethodReference remove && remove.DeclaringType.Scope?.Name == "TerrariaHooks" &&
                        remove.Name.StartsWith("remove_", StringComparison.Ordinal)) continue;
                    if (!seen.Add(candidate)) ambiguous.Add(candidate);
                }
                if (Subscription(op) is not { } edit) continue;
                if (last != null && Adjacent(last, op) && Subscription(last) is { } prior && prior != edit) {
                    var add = (MethodReference)op.Operand;
                    string owner = add.DeclaringType.Namespace + "." + add.DeclaringType.Name[3..];
                    links[prior] = new Edge(edit.MetadataToken.ToInt32(), owner, add.Name[4..], CursorOnly(prior));
                }
                last = op;
            }
        }
        if (links.Count == 0) return;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var (first, edge) in links) {
            if (ambiguous.Contains(first)) continue;
            writer.Write(first.MetadataToken.ToInt32());
            writer.Write(edge.Next);
            writer.Write(edge.Owner);
            writer.Write(edge.Target);
            writer.Write(edge.Pure);
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".transactions", stream.GetBuffer().AsSpan(0, (int)stream.Length), key);
    }

    internal static void Bind(Assembly assembly, TmodFile file, byte[] key)
    {
        var data = StartupCache.Current.Read(Forge.Slot(file) + ".transactions", 1 << 20, key);
        if (data == null) return;
        using var reader = new BinaryReader(new MemoryStream(data, false));
        var map = new Dictionary<int, Edge>();
        while (reader.BaseStream.Position < data.Length)
            map.Add(reader.ReadInt32(), new Edge(reader.ReadInt32(), reader.ReadString(), reader.ReadString(), reader.ReadBoolean()));
        Plans.Add(assembly, map);
    }

    // Own the HookGen TryAdd too: even the terminal handle must be reserved
    // before publication. A duplicate must never steal or leak a registration.
    public static bool Register(MethodBase method, ILContext.Manipulator callback, Registry endpoints)
    {
        Dictionary<int, Edge> links = null;
        bool eligible = active == null && LoadProfile.InCallback && callback is { Target: null } &&
            method?.Module == typeof(Terraria.ModLoader.Mod).Module && !method.IsGenericMethod &&
            method.DeclaringType is { IsGenericType: false } && DetourContext.Current == null &&
            ReferenceEquals(DetourFactory.Current, DetourFactory.Default) && callback.Method.DeclaringType != null &&
            Plans.TryGetValue(callback.Method.Module.Assembly, out links) && callback.GetInvocationList().Length == 1;
        if (pending != null && (!eligible || pending.Endpoints != endpoints || method != pending.Hooks[0].Method ||
            callback.Method.Module != pending.Module || callback.Method.MetadataToken != pending.Next)) Flush();

        if (eligible) {
            bool more = links.TryGetValue(callback.Method.MetadataToken, out var edge) &&
                edge.Owner == method.DeclaringType.FullName && edge.Target == method.Name;
            if (pending != null || more) {
                var batch = pending ??= new Sequence { Module = callback.Method.Module, Endpoints = endpoints };
                bool reserved = false;
                try {
                    var hook = new ILHook(method, callback, false);
                    batch.Hooks.Add(hook);
                    reserved = endpoints.TryAdd((method, callback), hook);
                    if (!reserved) return false;
                    if (more) {
                        batch.Pure &= edge.Pure && !PackPrograms.Hooked(callback.Method);
                        batch.Next = edge.Next;
                    }
                    else Flush();
                    return true;
                }
                finally {
                    if (!reserved) { pending = null; batch.Discard(); }
                }
            }
        }
        if (endpoints.ContainsKey((method, callback))) return false;
        var ordinary = new ILHook(method, callback);
        if (endpoints.TryAdd((method, callback), ordinary)) return true;
        ordinary.Dispose();
        return false;
    }

    public static void Flush()
    {
        var batch = pending;
        if (batch == null) return;
        pending = null;
        try {
            if (batch.Hooks.Count == 1) batch.Hooks[0].Apply();
            else Apply(batch.Hooks, batch.Pure);
        }
        catch { batch.Discard(); throw; }
    }

    public static void ApplyPair(ILHook first, ILHook second)
    {
        if (first == second || first.Method != second.Method || first.IsApplied || second.IsApplied || active != null)
            throw new ArgumentException("A batch requires two new hooks for one target");
        Apply(new[] { first, second }, true);
    }

    // A deferred body failed after its install returned. Rebuild the same live
    // chain with immediate validation, which selects the stock emitter.
    internal static void Repair(MethodBase target, MethodInfo broken)
    {
        var info = DetourManager.GetDetourInfo(target);
        using var held = info.WithLock();
        Transaction.Repair(info, broken);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ApplyCore")]
    private static extern void ApplyCore(ILHookInfo hook);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UndoCore")]
    private static extern void UndoCore(ILHookInfo hook);

    private static void Apply(IReadOnlyList<ILHook> hooks, bool pure)
    {
        var info = hooks[0].HookInfo.Method;
        using var held = info.WithLock();
        for (int i = 0; i < hooks.Count; i++)
            if (hooks[i].IsApplied || !hooks[i].IsValid) throw new InvalidOperationException("IL hook no longer available");
        var transaction = new Transaction(info);
        if (!transaction.Eligible(info, hooks)) {
            try {
                for (int i = 0; i < hooks.Count; i++) ApplyCore(hooks[i].HookInfo);
            }
            catch {
                for (int i = hooks.Count - 1; i >= 0; i--)
                    if (hooks[i].IsApplied) UndoCore(hooks[i].HookInfo);
                throw;
            }
            return;
        }
        active = transaction;
        try {
            transaction.Commit(hooks, pure);
            Interlocked.Increment(ref batches);
        }
        finally { active = null; }
    }

    // Invoked under the pinned RuntimeDetour lock, after graph insertion and
    // PrepareEndOfChain. Nested edits must use their own ordinary IL pipeline.
    public static bool Stage(object state, object hook)
    {
        if (active == null || active.State != state || active.Expected != hook) return false;
        active.Expected = null;
        return true;
    }

    public static bool Transient(object state) => active != null && active.State == state && active.Intermediate;

    // RuntimeDetour 25.3.2. Reuse its actual graph, pristine editable clone,
    // manipulator traversal, native switch, context cleanup and event dispatcher.
    // All access to the private state below is scoped to one MethodDetourInfo lock.
    private sealed class Transaction
    {
        private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo StateField = typeof(MethodDetourInfo).GetField("state", Instance);
        private static readonly Type StateType = StateField.FieldType;
        private static readonly FieldInfo Root = StateType.GetField("detourList", Instance);
        private static readonly FieldInfo End = StateType.GetField("EndOfChain", Instance);
        private static readonly FieldInfo HasIL = Root.FieldType.GetField("HasILHook", Instance);
        private static readonly FieldInfo Hook = typeof(ILHookInfo).GetField("hook", Instance);
        private static readonly FieldInfo Detour = typeof(DetourInfo).GetField("detour", Instance);
        private static readonly FieldInfo Factory = Hook.FieldType.BaseType.GetField("Factory", Instance);
        private static readonly FieldInfo Data = Hook.FieldType.BaseType.GetField("ManagerData", Instance);
        private static readonly FieldInfo Unconfigured = StateType.GetField("noConfigIlhooks", Instance);
        private static readonly FieldInfo Version = StateType.GetField("ilhookVersion", Instance);
        private static readonly Type Entry = Unconfigured.FieldType.GetGenericArguments()[0];
        private static readonly FieldInfo Current = Entry.GetField("CurrentContext", Instance);
        private static readonly FieldInfo Last = Entry.GetField("LastContext", Instance);
        private static readonly FieldInfo Applied = Entry.GetField("IsApplied", Instance);
        private static readonly MethodInvoker Rebuild = MethodInvoker.Create(StateType.GetMethod("UpdateEndOfChain", Instance));
        private static readonly MethodInvoker Publish = MethodInvoker.Create(StateType.GetMethod("UpdateChain", Instance));
        private static readonly MethodInvoker Clean = MethodInvoker.Create(StateType.GetMethod("CleanILContexts", Instance));
        private static readonly MethodInvoker Notify = MethodInvoker.Create(StateType.GetMethod("InvokeILHookEvent", Instance));

        internal readonly object State;
        internal object Expected;
        internal bool Intermediate;
        private readonly object root;
        private readonly List<object> entries = new();

        internal Transaction(MethodDetourInfo info)
        {
            State = StateField.GetValue(info);
            root = Root.GetValue(State);
        }

        internal static void Repair(MethodDetourInfo info, MethodInfo broken)
        {
            object state = StateField.GetValue(info);
            if (!ReferenceEquals(End.GetValue(state), broken)) return; // A later edit replaced it.
            Rebuild.Invoke(state);
            Publish.Invoke(state, new object[] { DetourFactory.Default, false }.AsSpan());
            Clean.Invoke(state);
        }

        private static bool Standard(object single) => ReferenceEquals(Factory.GetValue(single), DetourFactory.Default);

        internal bool Eligible(MethodDetourInfo info, IReadOnlyList<ILHook> hooks)
        {
            var sync = Root.FieldType.GetField("syncDetour", Instance).GetValue(root);
            if (sync is ICoreDetourWithClone || sync != null && sync.GetType().Assembly != typeof(DetourFactory).Assembly) return false;
            for (int i = 0; i < hooks.Count; i++)
                if (hooks[i].Config != null || !Standard(Hook.GetValue(hooks[i].HookInfo))) return false;
            foreach (var detour in info.Detours)
                if (!Standard(Detour.GetValue(detour))) return false;
            foreach (var hook in info.ILHooks) {
                var single = Hook.GetValue(hook);
                if (!Standard(single)) return false;
                object data = Data.GetValue(single);
                if (!Entry.IsInstanceOfType(data)) {
                    var node = data.GetType().GetField("ListNode", Instance).GetValue(data);
                    data = node.GetType().GetField("ChainNode", Instance).GetValue(node);
                }
                entries.Add(data);
            }
            return true;
        }

        private void Event(ILHook hook, string name) => Notify.Invoke(State,
            typeof(DetourManager).GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null),
            StateType.GetField(name, Instance).GetValue(State), Hook.GetValue(hook.HookInfo));

        internal void Commit(IReadOnlyList<ILHook> hooks, bool pure)
        {
            int prior = entries.Count, notified = 0;
            bool publishing = false;
            object[] publication = { DetourFactory.Default, false }; // UpdateChain's second argument is byref.
            object original = null, hadIL = HasIL.GetValue(root);
            var transient = pure && prior == 0 ? null : new List<ILContext>(prior + hooks.Count - 1);
            try {
                for (int i = 0; i < hooks.Count; i++) {
                    var info = hooks[i].HookInfo;
                    var single = Expected = Hook.GetValue(info);
                    ApplyCore(info);
                    if (Expected != null) throw new InvalidOperationException("Missing IL hook stage");
                    entries.Add(Data.GetValue(single));
                    if (i == 0) original = End.GetValue(State);
                    bool last = i + 1 == hooks.Count;
                    if (!last && transient == null) continue;
                    Intermediate = !last;
                    try { Rebuild.Invoke(State); }
                    finally { Intermediate = false; }
                    if (last) {
                        publishing = true;
                        Publish.Invoke(State, publication.AsSpan());
                    }
                    if (transient == null) continue;
                    // LastContext still backs the installed chain. Only retire
                    // scratch contexts after the next pass has replaced them.
                    foreach (var context in transient) context.Dispose();
                    transient.Clear();
                    if (!last) foreach (var entry in entries) transient.Add((ILContext)Current.GetValue(entry));
                }
                while (notified < hooks.Count) Event(hooks[notified++], "ILHookApplied");
                Clean.Invoke(State);
            }
            catch {
                // Never replay a failed callback while undoing an unpublished
                // prefix. Only unconfigured entries we appended belong to us.
                var list = (IList)Unconfigured.GetValue(State);
                for (int i = entries.Count - 1; i >= prior; i--) {
                    list.Remove(entries[i]);
                    Applied.SetValue(entries[i], false);
                    Data.SetValue(Hook.GetValue(hooks[i - prior].HookInfo), null);
                }
                if (entries.Count > prior) Version.SetValue(State, (int)Version.GetValue(State) + 1);
                HasIL.SetValue(root, hadIL);
                if (original != null) End.SetValue(State, original);
                if (publishing) Publish.Invoke(State, publication.AsSpan());
                foreach (var entry in entries) {
                    var context = (ILContext)Current.GetValue(entry);
                    var saved = (ILContext)Last.GetValue(entry);
                    Current.SetValue(entry, saved);
                    if (context != saved) context?.Dispose();
                }
                if (transient != null) foreach (var context in transient) context.Dispose();
                while (notified > 0) Event(hooks[--notified], "ILHookUndone");
                throw;
            }
        }
    }
}
