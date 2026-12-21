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
    internal const int Limit = 384;
    private static readonly Module Engine = typeof(Mod).Module;
    private static readonly ConditionalWeakTable<DynamicMethodDefinition, MethodInfo> Generated = new();
    private readonly ConcurrentDictionary<MethodBase, DynamicMethodDefinition> ready = new();
    private readonly ConcurrentDictionary<int, long> costs = new();
    private readonly ConcurrentDictionary<DynamicMethodDefinition, DynamicMethodDefinition> edits = new();
    private readonly ConcurrentDictionary<int, long> editCosts = new();
    private int editHits;
    public int EditHits => editHits;
    private readonly CancellationTokenSource stop = new();
    private readonly Task workers;
    private int used;
    public int Used => used;
    public Task Completion => workers;

    internal static byte[] SeedKey(IEnumerable<Terraria.ModLoader.Core.TmodFile> files)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        hash.AppendData(Engine.ModuleVersionId.ToByteArray());
        foreach (var file in System.Linq.Enumerable.OrderBy(files, f => f.Name, StringComparer.Ordinal)) hash.AppendData(file.Hash);
        return hash.GetHashAndReset();
    }

    internal HookPreparation(StartupCache cache)
    {
        byte[] saved = cache.Read("hooks", Limit * sizeof(int));
        byte[] prior = cache.Read("il-edits", Limit * sizeof(int));
        var predicted = new HashSet<int>();
        if (prior != null && prior.Length % sizeof(int) == 0)
            for (int i = 0; i < prior.Length; i += sizeof(int)) predicted.Add(BitConverter.ToInt32(prior, i));
        if (saved == null) {
            byte[] seed = cache.Read("hook-seed", Limit * 5, SeedKey(cache.Files));
            if (seed != null && seed.Length % 5 == 0) {
                saved = new byte[seed.Length / 5 * sizeof(int)];
                for (int i = 0; i < seed.Length; i += 5) {
                    int token = BitConverter.ToInt32(seed, i);
                    BitConverter.TryWriteBytes(saved.AsSpan(i / 5 * sizeof(int)), token);
                    if (seed[i + 4] != 0) predicted.Add(token);
                }
                FastLoad.Mark($"Using {seed.Length / 5} Forge hook hints");
            }
        }
        workers = saved == null || saved.Length % sizeof(int) != 0 ? Task.CompletedTask :
            // The plan is sorted by cost. Distribute its expensive head across
            // workers instead of partitioning the array into contiguous ranges.
            Task.Run(() => Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(
                System.Linq.Enumerable.Range(0, saved.Length / sizeof(int)), EnumerablePartitionerOptions.NoBuffering),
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
                            var method = definition.Generate();
                            // Generate emits IL but the detour thread otherwise pays for
                            // the dynamic method's first native compilation synchronously.
                            if (FixedPack.Active()) MonoMod.Core.Platforms.PlatformTriple.Current.Compile(method);
                            Generated.Add(definition, method);
                            costs.TryAdd(token, Stopwatch.GetTimestamp() - start);
                            if (predicted.Contains(token)) {
                                long begin = Stopwatch.GetTimestamp();
                                edits[definition] = new DynamicMethodDefinition(definition);
                                editCosts[token] = Stopwatch.GetTimestamp() - begin;
                            }
                            if (!ready.TryAdd(target, definition)) {
                                if (edits.TryRemove(definition, out var extra)) extra.Dispose();
                                definition.Dispose();
                            }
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
        if (elapsed >= Stopwatch.Frequency / 10000)
            plan.costs[definition.OriginalMethod.MetadataToken] = elapsed;
        return generated;
    }

    // A chain update needs a pristine, mutable copy. Never share a transformed
    // body: manipulators can capture this process's objects and configuration.
    public static DynamicMethodDefinition Editable(DynamicMethodDefinition source)
    {
        var plan = StartupCache.Current?.Hooks;
        if (plan == null || !Eligible(source.OriginalMethod)) return new DynamicMethodDefinition(source);
        if (plan.edits.TryRemove(source, out var copy)) {
            Interlocked.Increment(ref plan.editHits);
            return copy;
        }
        long start = Stopwatch.GetTimestamp();
        var result = new DynamicMethodDefinition(source);
        plan.editCosts.TryAdd(source.OriginalMethod.MetadataToken, Stopwatch.GetTimestamp() - start);
        return result;
    }

    internal void Finish(StartupCache cache)
    {
        var entries = new List<KeyValuePair<int, long>>(costs);
        long Cost(KeyValuePair<int, long> entry) => entry.Value + editCosts.GetValueOrDefault(entry.Key);
        entries.Sort((a, b) => Cost(b).CompareTo(Cost(a)));
        int count = Math.Min(Limit, entries.Count);
        byte[] data = new byte[count * sizeof(int)];
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(data.AsSpan(i * sizeof(int)), entries[i].Key);
        cache.Save("hooks", data);
        int n = 0;
        for (int i = 0; i < count; i++) {
            int token = entries[i].Key;
            if (editCosts.ContainsKey(token)) BitConverter.TryWriteBytes(data.AsSpan(n++ * sizeof(int)), token);
        }
        cache.Save("il-edits", data.AsSpan(0, n * sizeof(int)));
        FastLoad.Mark($"Editable hook bodies: {editHits} reused, {n} scheduled");
        FastLoad.Mark($"Original hook bodies: {used} reused, {count} scheduled for next load");
    }

    public void Dispose()
    {
        stop.Cancel();
        workers.GetAwaiter().GetResult();
        foreach (var source in edits.Keys) {
            if (!edits.TryRemove(source, out var unusedCopy)) continue;
            editCosts.TryRemove(source.OriginalMethod.MetadataToken, out _);
            unusedCopy.Dispose();
        }
        foreach (var target in ready.Keys) {
            if (!ready.TryRemove(target, out var unused)) continue;
            costs.TryRemove(target.MetadataToken, out _);
            unused.Dispose();
        }
        stop.Dispose();
    }
}
