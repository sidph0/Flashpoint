using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MonoMod.Utils;
using Terraria.ModLoader;

// Prepare the original, unmodified method bodies only. MonoMod still installs
// every detour and executes its manipulators synchronously in registration order.
public sealed class HookPreparation : IDisposable
{
    private const int Limit = 96;
    private static readonly Module Engine = typeof(Mod).Module;
    private static readonly ConditionalWeakTable<DynamicMethodDefinition, MethodInfo> Generated = new();
    private readonly ConcurrentDictionary<MethodBase, DynamicMethodDefinition> ready = new();
    private readonly ConcurrentDictionary<int, long> costs = new();
    private readonly CancellationTokenSource stop = new();
    private readonly Task workers;
    private int used;
    public int Used => used;
    public Task Completion => workers;

    internal HookPreparation(StartupCache cache)
    {
        byte[] saved = cache.Read("hooks", Limit * sizeof(int));
        workers = saved == null || saved.Length % sizeof(int) != 0 ? Task.CompletedTask :
            Task.Run(() => Parallel.For(0, saved.Length / sizeof(int),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 3) }, i => {
                    if (stop.IsCancellationRequested) return;
                    int token = BitConverter.ToInt32(saved, i * sizeof(int));
                    if ((token >> 24) != 6) return; // Only MethodDef tokens in this exact engine module.
                    try {
                        var target = Engine.ResolveMethod(token);
                        if (!Eligible(target) || target.GetMethodBody() == null) return;
                        var start = Stopwatch.GetTimestamp();
                        var definition = new DynamicMethodDefinition(target);
                        try {
                            Generated.Add(definition, definition.Generate());
                            costs.TryAdd(token, Stopwatch.GetTimestamp() - start);
                            if (!ready.TryAdd(target, definition)) definition.Dispose();
                        }
                        catch { definition.Dispose(); throw; }
                    }
                    catch (Exception ex) when (ex is ArgumentException or BadImageFormatException or NotSupportedException or InvalidProgramException) {
                        // Invalid hints are not required for loading. The real call still
                        // goes through MonoMod and reports its original error, if any.
                        FastLoad.Mark($"Hook preparation skipped: {ex.GetType().Name}");
                    }
                }));
    }

    private static bool Eligible(MethodBase method) => method is MethodInfo && method.Module == Engine &&
        !method.IsGenericMethod && !method.DeclaringType.IsGenericType && !method.IsAbstract;

    public static DynamicMethodDefinition Clone(MethodBase target)
    {
        var plan = StartupCache.Current?.Hooks;
        if (plan == null || !Eligible(target)) return new DynamicMethodDefinition(target);
        // Do not block a detour lock on another thread in the runtime/JIT.
        if (plan.ready.TryRemove(target, out var prepared)) {
            Interlocked.Increment(ref plan.used);
            return prepared;
        }
        return new DynamicMethodDefinition(target);
    }

    public static MethodInfo Generate(DynamicMethodDefinition definition)
    {
        if (Generated.TryGetValue(definition, out var result)) {
            Generated.Remove(definition);
            return result;
        }
        var plan = StartupCache.Current?.Hooks;
        if (plan == null || !Eligible(definition.OriginalMethod)) return definition.Generate();
        long start = Stopwatch.GetTimestamp();
        var generated = definition.Generate();
        long elapsed = Stopwatch.GetTimestamp() - start;
        if (elapsed >= Stopwatch.Frequency / 1000)
            plan.costs[definition.OriginalMethod.MetadataToken] = elapsed;
        return generated;
    }

    internal void Finish(StartupCache cache)
    {
        var entries = new List<KeyValuePair<int, long>>(costs);
        entries.Sort((a, b) => b.Value.CompareTo(a.Value));
        int count = Math.Min(Limit, entries.Count);
        byte[] data = new byte[count * sizeof(int)];
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(data.AsSpan(i * sizeof(int)), entries[i].Key);
        cache.Save("hooks", data);
        FastLoad.Mark($"Original hook bodies: {used} reused, {count} scheduled for next load");
    }

    public void Dispose()
    {
        stop.Cancel();
        workers.GetAwaiter().GetResult();
        foreach (var target in ready.Keys) {
            if (!ready.TryRemove(target, out var unused)) continue;
            costs.TryRemove(target.MetadataToken, out _);
            unused.Dispose();
        }
        stop.Dispose();
    }
}
