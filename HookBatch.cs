using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Terraria.ModLoader.Core;
using System.Threading;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Registry = System.Collections.Concurrent.ConcurrentDictionary<(System.Reflection.MethodBase, System.Delegate), MonoMod.RuntimeDetour.ILHook>;

public static class HookBatch
{
    // Only verified adjacent subscriptions with no intervening calls to game code.
    // A new build, a different delegate or a different target takes the normal path.
    private static readonly Guid Calamity = new("7614607c-68d0-4303-b15c-f81f41595072");
    private static readonly Guid Tempest = new("4eab4274-e65d-47e8-bcca-b88d1232f847");
    private sealed class Sequence
    {
        internal readonly List<ILHook> Hooks = new();
        internal Registry Endpoints;
        internal Dictionary<int, (string Target, int Next)> Links;
        internal Module Module;
        internal int Next;
    }
    [ThreadStatic] private static Sequence pending;
    [ThreadStatic] private static bool staging;
    [ThreadStatic] private static Queue<object> staged;
    [ThreadStatic] private static object owner;
    private static int batches;
    public static int Count => Volatile.Read(ref batches);

    private static readonly ConditionalWeakTable<Assembly, Dictionary<int, (string Target, int Next)>> Pairs = new();

    // Each omitted rebuild would have invoked every preceding manipulator.
    // Only the terminal callback may contain arbitrary code.
    private static bool CursorOnly(MethodDefinition edit)
    {
        if (!edit.HasBody || edit.Body.HasExceptionHandlers) return false;
        bool emits = false;
        foreach (var op in edit.Body.Instructions) {
            switch (op.OpCode.Code) {
                case Code.Nop: case Code.Ldarg_0: case Code.Dup: case Code.Pop: case Code.Ret:
                case Code.Ldloc_0: case Code.Stloc_0: break;
                case Code.Ldsfld when op.Operand is FieldReference field && field.DeclaringType.Scope?.Name == "Mono.Cecil" &&
                    field.DeclaringType.FullName == "Mono.Cecil.Cil.OpCodes": break;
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
        if (op.OpCode == OpCodes.Ldsfld && op.Next?.OpCode == OpCodes.Dup && op.Next.Next?.Operand == second &&
            op.Next.Next.OpCode.Code is Code.Brtrue or Code.Brtrue_S && op.Next.Next.Next?.OpCode == OpCodes.Pop && second.Previous.Operand == op.Operand)
            op = op.Next.Next.Next.Next;
        return op?.OpCode == OpCodes.Ldnull && (op.Next.Next.Next == second || op.Next.Next.Next?.OpCode == OpCodes.Dup &&
            op.Next.Next.Next.Next?.OpCode == OpCodes.Stsfld && op.Next.Next.Next.Next.Next == second);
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
        var pairs = new Dictionary<MethodDefinition, (MethodDefinition Next, string Target)>();
        foreach (var type in mod.GetTypes()) foreach (var method in type.Methods) {
            if (!method.HasBody || method.Body.CodeSize < 17) continue;
            Instruction last = null;
            foreach (var op in method.Body.Instructions) {
                if (Subscription(op) is not { } edit) continue;
                if (!seen.Add(edit)) {
                    pairs.Remove(edit);
                    last = null;
                    continue;
                }
                // Keep the existing pair format: an uninterrupted run is a chain of verified edges.
                if (last != null && Adjacent(last, op) && Subscription(last) is { } prior && prior != edit && CursorOnly(prior))
                    pairs[prior] = (edit, ((MethodReference)op.Operand).Name[4..]);
                last = op;
            }
        }
        if (pairs.Count == 0) return;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var (first, pair) in pairs) {
            writer.Write(first.MetadataToken.ToInt32());
            writer.Write(pair.Next.MetadataToken.ToInt32());
            writer.Write(pair.Target);
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".pairs", stream.GetBuffer().AsSpan(0, (int)stream.Length), key);
    }

    internal static void Bind(Assembly assembly, TmodFile file, byte[] key)
    {
        var data = StartupCache.Current.Read(Forge.Slot(file) + ".pairs", 1 << 20, key);
        if (data == null) return;
        using var reader = new BinaryReader(new MemoryStream(data, false));
        var map = new Dictionary<int, (string, int)>();
        while (reader.BaseStream.Position < data.Length) {
            int token = reader.ReadInt32();
            int next = reader.ReadInt32();
            map.Add(token, (reader.ReadString(), next));
        }
        Pairs.Add(assembly, map);
    }

    public static ILHook Register(MethodBase method, ILContext.Manipulator callback, Registry endpoints)
    {
        if (pending != null) {
            if (method == pending.Hooks[0].Method && callback.Target == null && callback.GetInvocationList().Length == 1 &&
                callback.Method.Module == pending.Module && callback.Method.MetadataToken == pending.Next) {
                var hook = new ILHook(method, callback, false);
                pending.Hooks.Add(hook);
                if (pending.Links != null && pending.Links.TryGetValue(pending.Next, out var edge) && edge.Target == method.Name)
                    pending.Next = edge.Next;
                else Flush();
                return hook;
            }
            Flush();
        }
        if (LoadProfile.InCallback && staged == null && callback.Target == null && method.Module == typeof(Terraria.ModLoader.Mod).Module) {
            var entry = callback.Method;
            string next = null;
            if (method.Name == "Damage" && entry.Name == "PreventVanillaWhipTagCrits" && entry.Module.ModuleVersionId == Calamity)
                next = "VanillaBossResistChanges";
            if (method.Name == "DoDraw" && entry.Name == "Main_DoDraw_WaterTargetReuse_IL" && entry.Module.ModuleVersionId == Tempest)
                next = "Main_DoDraw_BackgroundTargetReuse_IL";
            Dictionary<int, (string Target, int Next)> links = null;
            int token = 0;
            if (next != null)
                token = entry.DeclaringType.GetMethod(next, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.MetadataToken ?? 0;
            else if (Pairs.TryGetValue(entry.Module.Assembly, out links) && links.TryGetValue(entry.MetadataToken, out var pair) && method.Name == pair.Target)
                token = pair.Next;
            if (token != 0 && callback.GetInvocationList().Length == 1 && !DetourManager.GetDetourInfo(method).ILHooks.GetEnumerator().MoveNext()) {
                var first = new ILHook(method, callback, false);
                pending = new Sequence { Module = entry.Module, Next = token, Links = links, Endpoints = endpoints };
                pending.Hooks.Add(first);
                return first;
            }
        }
        return new ILHook(method, callback);
    }

    public static void Flush()
    {
        var batch = pending;
        if (batch == null) return;
        pending = null;
        try {
            if (batch.Hooks.Count == 1) batch.Hooks[0].Apply();
            else Apply(batch.Hooks);
        }
        catch {
            // HookGen already owns the earlier handles. Remove only these exact
            // registrations so a failed subscription can be retried normally.
            foreach (var hook in batch.Hooks) {
                batch.Endpoints.TryRemove(new KeyValuePair<(MethodBase, Delegate), ILHook>((hook.Method, hook.Manipulator), hook));
                hook.Dispose();
            }
            throw;
        }
    }

    public static void ApplyPair(ILHook first, ILHook second)
    {
        if (first == second || first.Method != second.Method || first.IsApplied || second.IsApplied || staged != null)
            throw new ArgumentException("A batch requires two new hooks for one target");
        Apply(new[] { first, second });
    }

    // RuntimeDetour 25.3.2's ILHookInfo cores perform the normal checked graph
    // operations without reacquiring the spin lock held across the whole run.
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "ApplyCore")]
    private static extern void ApplyCore(ILHookInfo hook);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "UndoCore")]
    private static extern void UndoCore(ILHookInfo hook);

    private static void Apply(IReadOnlyList<ILHook> hooks)
    {
        var info = hooks[0].HookInfo.Method;
        using var held = info.WithLock();
        // A competing install must never lose a callback to a skipped rebuild.
        bool combine = !info.ILHooks.GetEnumerator().MoveNext();
        if (combine) staged = new Queue<object>(hooks.Count - 1);
        try {
            for (int i = 0; i < hooks.Count; i++) {
                staging = combine && i + 1 < hooks.Count;
                ApplyCore(hooks[i].HookInfo);
            }
            if (staged != null && staged.Count != 0) throw new InvalidOperationException("Incomplete IL hook batch");
            if (combine) Interlocked.Increment(ref batches);
        }
        catch {
            staging = false;
            for (int i = hooks.Count - 1; i >= 0; i--)
                if (hooks[i].IsApplied) UndoCore(hooks[i].HookInfo);
            throw;
        }
        finally { staging = false; staged = null; owner = null; }
    }

    // Called by the pinned RuntimeDetour build under its original detour lock.
    public static bool Stage(object state, object hook)
    {
        if (!staging) return false;
        staging = false;
        owner = state;
        staged.Enqueue(hook);
        return true;
    }

    public static object TakeEvent(object state)
    {
        return ReferenceEquals(state, owner) && staged != null && staged.TryDequeue(out var hook) ? hook : null;
    }
}
