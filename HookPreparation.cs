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

// MonoMod still owns every subscription, the live chain and its undo handles.
public sealed class HookPreparation : IDisposable
{
    internal const int Limit = 384;
    private static readonly Module Engine = typeof(Mod).Module;
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    private sealed record Prepared(MethodInfo Method, long Ticks);
    private sealed class Usage
    {
        internal long Installs, Rebuilds, Prepared;
        internal int Copies;
        // Installs include rebuilds. Don't charge them twice, or demote a hot
        // target just because its original was already prepared this time.
        internal long Cost => Math.Max(Installs, Rebuilds) + Prepared;
    }
    private static readonly ConditionalWeakTable<DynamicMethodDefinition, Prepared> Generated = new();
    private readonly ConcurrentDictionary<MethodBase, DynamicMethodDefinition> ready = new();
    private readonly ConcurrentDictionary<int, Usage> costs = new();
    private readonly ConcurrentDictionary<(DynamicMethodDefinition Source, int Copy), DynamicMethodDefinition> edits = new();
    private int installed, rebuilds, updates;
    private long installTicks, rebuildTicks, updateTicks;
    public int Installed => installed;
    public int Rebuilds => rebuilds;
    public int ChainUpdates => updates;
    private int editHits, originals;
    public int EditHits => editHits;
    public int Originals => originals;
    private readonly CancellationTokenSource stop = new();
    private readonly Task workers;
    private int used;
    public int Used => used;
    public Task Completion => workers;

    internal static byte[] SeedKey(IEnumerable<Terraria.ModLoader.Core.TmodFile> files)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        // Adding private trampoline types can renumber engine MethodDefs.
        hash.AppendData(typeof(HookPreparation).Module.ModuleVersionId.ToByteArray());
        hash.AppendData(Engine.ModuleVersionId.ToByteArray());
        foreach (var file in System.Linq.Enumerable.OrderBy(files, f => f.Name, StringComparer.Ordinal)) hash.AppendData(file.Hash);
        return hash.GetHashAndReset();
    }

    internal HookPreparation(StartupCache cache)
    {
        byte[] saved = cache.Read("hooks", Limit * sizeof(int));
        byte[] prior = cache.Read("il-edits", Limit * sizeof(int));
        var predicted = new Dictionary<int, int>();
        if (prior != null && prior.Length % sizeof(int) == 0) {
            for (int i = 0; i < prior.Length; i += sizeof(int)) {
                int token = BitConverter.ToInt32(prior, i);
                predicted[token] = predicted.GetValueOrDefault(token) + 1;
            }
        }
        if (saved == null) {
            byte[] seed = cache.Read("hook-seed", Limit * 5, SeedKey(cache.Files));
            if (seed != null && seed.Length % 5 == 0) {
                saved = new byte[seed.Length / 5 * sizeof(int)];
                for (int i = 0; i < seed.Length; i += 5) {
                    int token = BitConverter.ToInt32(seed, i);
                    BitConverter.TryWriteBytes(saved.AsSpan(i / 5 * sizeof(int)), token);
                    if (seed[i + 4] != 0) predicted.TryAdd(token, 1);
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
                        if (!Eligible(target)) return;
                        int copies = predicted.GetValueOrDefault(token);
                        var compiled = Original(target);
                        if (compiled != null) {
                            // Crossgen2 can leave a very large body for the JIT.
                            if (FixedPack.Active()) MonoMod.Core.Platforms.PlatformTriple.Current.Compile(compiled);
                            if (copies == 0) return;
                        }
                        else if (target.GetMethodBody() == null) return;
                        var start = Stopwatch.GetTimestamp();
                        var definition = new DynamicMethodDefinition(target);
                        try {
                            if (compiled == null) {
                                var method = definition.Generate();
                                if (FixedPack.Active()) MonoMod.Core.Platforms.PlatformTriple.Current.Compile(method);
                                Generated.Add(definition, new Prepared(method, Stopwatch.GetTimestamp() - start));
                            }
                            for (int n = 1; n <= copies && !stop.IsCancellationRequested; n++)
                                edits[(definition, n)] = new DynamicMethodDefinition(definition);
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
        !method.IsGenericMethod && method.DeclaringType is { IsGenericType: false } && !method.IsAbstract;

    private Usage For(MethodBase target) => costs.GetOrAdd(target.MetadataToken, static _ => new Usage());

    public static long Begin() => StartupCache.Current?.Hooks == null ? 0 : Stopwatch.GetTimestamp();

    public static void Record(long start, MethodBase target, string operation, object callback)
    {
        if (start == 0 || StartupCache.Current?.Hooks is not { } plan) return;
        long elapsed = Stopwatch.GetTimestamp() - start;
        bool install = operation is "AddDetour" or "AddILHook";
        if (install) {
            Interlocked.Increment(ref plan.installed);
            Interlocked.Add(ref plan.installTicks, elapsed);
        }
        else if (operation == "UpdateEndOfChain") {
            Interlocked.Increment(ref plan.rebuilds);
            Interlocked.Add(ref plan.rebuildTicks, elapsed);
        }
        else {
            Interlocked.Increment(ref plan.updates);
            Interlocked.Add(ref plan.updateTicks, elapsed);
        }
        if (Eligible(target)) {
            var cost = plan.For(target);
            if (install) Interlocked.Add(ref cost.Installs, elapsed);
            else Interlocked.Add(ref cost.Rebuilds, elapsed);
        }
        if (Audit) {
            LoadProfile.Hook(start, elapsed);
            var method = callback is Delegate edit ? edit.Method : callback as MethodInfo;
            string by = method == null ? "" : $" by {method.DeclaringType?.FullName}.{method.Name}";
            FastLoad.Mark($"MonoMod {operation} {target.DeclaringType?.FullName}.{target.Name}{by}: {elapsed * 1000.0 / Stopwatch.Frequency:F3} ms");
        }
    }

    // The build emits one private static copy for each unambiguous hot method,
    // with an explicit receiver. No token or executable input comes from a hint.
    private static MethodInfo Original(MethodBase target) => target.DeclaringType
        .GetNestedType("<Flashpoint>", BindingFlags.NonPublic)?.GetMethod(target.Name, BindingFlags.Static | BindingFlags.NonPublic);

    // Called only on the factory's standard IL-clone fallback. On-only detours
    // never need a Cecil graph, including for the very large vanilla AI bodies.
    public static bool TryOriginal(ref DynamicMethodDefinition il, MethodBase target, ref MethodInfo saved, ref MethodInfo result)
    {
        if (saved != null || StartupCache.Current?.Hooks is not { } plan || !Eligible(target) ||
            Original(target) is not { } body || PackPrograms.Hooked(body)) return false;
        result = saved = body;
        il = null;
        Interlocked.Increment(ref plan.originals);
        return true;
    }

    // Late ILHook after an ordinary Hook: materialize once, from the actual
    // source (never from a detour), and retain it in both MonoMod owners.
    public static bool Materialize(MethodBase target, MethodInfo method, ref DynamicMethodDefinition saved, ref DynamicMethodDefinition result)
    {
        if (!Eligible(target) || method == null || method != Original(target)) return false;
        result = saved = Clone(target);
        return true;
    }

    public static DynamicMethodDefinition Clone(MethodBase target)
    {
        var plan = StartupCache.Current?.Hooks;
        if (plan == null || !Eligible(target)) return new DynamicMethodDefinition(target);
        // Do not block a detour lock on another thread in the runtime/JIT.
        if (plan.ready.TryRemove(target, out var prepared)) Interlocked.Increment(ref plan.used);
        else prepared = new DynamicMethodDefinition(target);
        CalamityPlan.Capture(target, prepared);
        return prepared;
    }

    public static MethodInfo Generate(DynamicMethodDefinition definition)
    {
        if (!Generated.TryGetValue(definition, out var result)) return definition.Generate();
        Generated.Remove(definition);
        var plan = StartupCache.Current?.Hooks;
        if (plan != null) Interlocked.Add(ref plan.For(definition.OriginalMethod).Prepared, result.Ticks);
        return result.Method;
    }

    // A chain update needs a pristine, mutable copy. Never share a transformed
    // body: manipulators can capture this process's objects and configuration.
    public static DynamicMethodDefinition Editable(DynamicMethodDefinition source)
    {
        var plan = StartupCache.Current?.Hooks;
        if (plan == null || !Eligible(source.OriginalMethod)) return new DynamicMethodDefinition(source);
        int n = Interlocked.Increment(ref plan.For(source.OriginalMethod).Copies);
        if (!plan.edits.TryRemove((source, n), out var copy)) return new DynamicMethodDefinition(source);
        Interlocked.Increment(ref plan.editHits);
        return copy;
    }

    internal void Finish(StartupCache cache)
    {
        var entries = new List<KeyValuePair<int, Usage>>(costs);
        entries.Sort((a, b) => b.Value.Cost.CompareTo(a.Value.Cost));
        int count = Math.Min(Limit, entries.Count);
        Span<byte> data = stackalloc byte[Limit * sizeof(int)];
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(data[(i * sizeof(int))..], entries[i].Key);
        cache.Save("hooks", data[..(count * sizeof(int))]);
        // Preserve the token stream format and the existing total copy budget.
        // A repeated token requests another independent, never-mutated body.
        int n = 0;
        for (int i = 0; i < count && n < Limit; i++) {
            var entry = entries[i];
            for (int j = 0; j < entry.Value.Copies && n < Limit; j++)
                BitConverter.TryWriteBytes(data[(n++ * sizeof(int))..], entry.Key);
        }
        cache.Save("il-edits", data[..(n * sizeof(int))]);
        double ms = 1000.0 / Stopwatch.Frequency;
        FastLoad.Mark($"MonoMod: {installed} installs {installTicks * ms:F1} ms inclusive; {rebuilds} IL rebuilds {rebuildTicks * ms:F1} ms; {updates} chain updates {updateTicks * ms:F1} ms");
        FastLoad.Mark($"Editable hook bodies: {editHits} reused, {n} scheduled");
        FastLoad.Mark($"Original hook bodies: {originals} precompiled, {used} prepared IL reused, {count} scheduled for next load");
    }

    public void Dispose()
    {
        stop.Cancel();
        workers.GetAwaiter().GetResult();
        foreach (var entry in edits)
            if (edits.TryRemove(entry.Key, out var unusedCopy)) unusedCopy.Dispose();
        foreach (var entry in ready)
            if (ready.TryRemove(entry.Key, out var unused)) unused.Dispose();
        stop.Dispose();
    }
}
