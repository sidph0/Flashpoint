using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Mono.Cecil;
using MonoMod.Core.Platforms;
using MonoMod.Utils;

// Adapted from FastStart's HookCompiler (github.com/khanhphxm/FastStart) with
// the author's permission. MonoMod compiles each generated method before an
// install returns, but the loader only needs its address. Workers compile it
// while registration continues; a call that comes first makes .NET compile it.
public static class HookCompiler
{
    private const int MaxBodies = 8192;
    private sealed class Session
    {
        internal readonly BlockingCollection<DynamicMethod> Queue = new();
        internal readonly ConcurrentQueue<(DynamicMethod Method, Exception Reason)> Failed = new();
        internal readonly ConcurrentDictionary<DynamicMethod, (MethodBase Target, ulong Key)> Edits = new();
        internal readonly ConcurrentDictionary<ulong, bool> Valid = new();
        internal readonly HashSet<ulong> Known = new();
        internal Task[] Workers;
        internal int Count;
    }
    private static readonly ConcurrentDictionary<DynamicMethod, bool> waiting = new();
    private static Session current;
    [ThreadStatic] private static bool atOnce;

    internal static void Start(StartupCache cache)
    {
        if (!FixedPack.Active()) return;
        var session = new Session();
        if (cache.Read("hook-bodies", MaxBodies * sizeof(ulong)) is { } saved && saved.Length % sizeof(ulong) == 0)
            foreach (ulong key in MemoryMarshal.Cast<byte, ulong>(saved)) session.Known.Add(key);
        session.Workers = new Task[Math.Clamp(Environment.ProcessorCount / 4, 1, 6)];
        for (int i = 0; i < session.Workers.Length; i++)
            session.Workers[i] = Task.Factory.StartNew(() => {
                foreach (var method in session.Queue.GetConsumingEnumerable()) {
                    try { CompileNow(method); }
                    catch (Exception e) { session.Failed.Enqueue((method, e)); }
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Volatile.Write(ref current, session);
    }

    // Start of PlatformTriple.Compile.
    public static bool Defer(MethodBase method)
    {
        if (atOnce || Volatile.Read(ref current) is not { } session || method is not DynamicMethod generated) return false;
        if (!waiting.TryAdd(generated, true)) return true;
        try { session.Queue.Add(generated); }
        catch (InvalidOperationException) { // Loading ended on another thread.
            waiting.TryRemove(generated, out _);
            return false;
        }
        Interlocked.Increment(ref session.Count);
        return true;
    }

    // Start of GetMethodHandle, which would otherwise compile the method.
    public static bool Pending(DynamicMethod method, out RuntimeMethodHandle handle)
    {
        bool pending = !atOnce && waiting.ContainsKey(method);
        handle = pending ? Descriptor(method) : default;
        return pending;
    }

    // MonoMod writes a jump into the machine code of a detour's source.
    public static void CompileSource(PlatformTriple triple, MethodBase method) => CompileNow(method);

    internal static void CompileNow(MethodBase method)
    {
        bool before = atOnce;
        atOnce = true;
        try { PlatformTriple.Current.Compile(method); }
        finally { atOnce = before; }
        if (method is DynamicMethod generated) waiting.TryRemove(generated, out _);
    }

    // An edit can produce a body that .NET rejects. The error must reach the mod
    // or select the stock emitter, so only a body that compiled in the previous
    // load of this exact pack can wait.
    internal static MethodInfo Edited(DynamicMethodDefinition body, MethodInfo result, MethodBase target, int edits, bool mixed)
    {
        if (Volatile.Read(ref current) is not { } session || result is not DynamicMethod method || target is DynamicMethod ||
            target.IsGenericMethod || target.DeclaringType is not { IsGenericType: false }) {
            CompileNow(result);
            return result;
        }
        ulong key = Key(body.Definition, target, edits, mixed);
        if (session.Known.Contains(key)) session.Edits[method] = (target, key);
        else {
            CompileNow(method);
            session.Valid[key] = true;
        }
        return result;
    }

    // Constants are left out: MonoMod numbers its delegate cells per process.
    private static ulong Key(MethodDefinition body, MethodBase target, int edits, bool mixed)
    {
        ulong hash = 14695981039346656037;
        void Add(ulong value) => hash = (hash ^ value) * 1099511628211;
        foreach (byte part in target.Module.ModuleVersionId.ToByteArray()) Add(part);
        Add((uint)target.MetadataToken);
        Add((uint)edits * 2 + (mixed ? 1u : 0u));
        foreach (var op in body.Body.Instructions) {
            Add((ushort)op.OpCode.Value);
            switch (op.Operand) {
                case MemberReference member: foreach (char c in member.Name) Add(c); break;
                case Mono.Cecil.Cil.VariableDefinition local: Add((uint)local.Index); break;
                case ParameterDefinition argument: Add((uint)argument.Index); break;
            }
        }
        return hash;
    }

    internal static void Finish(StartupCache cache)
    {
        long start = Stopwatch.GetTimestamp();
        if (Drain() is not { } session) return;
        double waited = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        foreach (var (method, reason) in session.Failed) {
            if (!session.Edits.TryRemove(method, out var edit))
                throw new InvalidOperationException($"Generated hook method does not compile: {method.Name}", reason);
            HookBatch.Repair(edit.Target, method);
        }
        foreach (var (_, key) in session.Edits.Values) session.Valid[key] = true;
        var keys = new List<ulong>(session.Valid.Keys);
        cache.Save("hook-bodies", MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(keys)[..Math.Min(keys.Count, MaxBodies)]));
        FastLoad.Mark($"Hook compiler: {session.Count} methods compiled aside, {session.Edits.Count} known edits, {session.Failed.Count} repaired, {waited:F1} ms residual wait");
    }

    // Also after a failed load: nothing may still work on code that is unloaded next.
    internal static void Stop() => Drain();

    private static Session Drain()
    {
        var session = Interlocked.Exchange(ref current, null);
        if (session == null) return null;
        session.Queue.CompleteAdding();
        Task.WaitAll(session.Workers);
        waiting.Clear();
        return session;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "GetMethodDescriptor")]
    private static extern RuntimeMethodHandle Descriptor(DynamicMethod method);
}
