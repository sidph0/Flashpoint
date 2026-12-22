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
    // Warm the small sync proxies as well as the large bodies. A mutable IL
    // clone costs much more, so increasing proxy coverage must not raise its cap.
    internal const int Limit = 896;
    private const int CopyLimit = 384;
    private static readonly Module Engine = typeof(Mod).Module;
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    private sealed record Prepared(MethodInfo Method, long Ticks);
    private sealed class Usage
    {
        internal long Installs, Rebuilds, Prepared, FirstInstall;
        internal int Copies;
        // Installs include rebuilds. Don't charge them twice, or demote a hot
        // target just because its original was already prepared this time.
        internal long Cost => Math.Max(Installs, Rebuilds) + Prepared;
        internal long LatestStart => FirstInstall == 0 ? long.MaxValue : FirstInstall - Cost;
    }
    private static readonly ConditionalWeakTable<DynamicMethodDefinition, Prepared> Generated = new();
    private readonly ConcurrentDictionary<MethodBase, DynamicMethodDefinition> ready = new();
    private readonly ConcurrentDictionary<int, Usage> costs = new();
    // Only hints from the same fixed pack. Intersect them with tML's live
    // approved method stream instead of resolving arbitrary cached tokens.
    private const int ModLimit = 192, RecordSize = 20;
    private readonly Dictionary<Guid, HashSet<int>> requested = new();
    private readonly ConcurrentDictionary<MethodInfo, long> observed = new();
    private int modHits;
    private volatile bool recording;
    private readonly ConcurrentDictionary<(DynamicMethodDefinition Source, int Copy), DynamicMethodDefinition> edits = new();
    private int installed, rebuilds, updates;
    private long installTicks, rebuildTicks, updateTicks;
    private (int Count, int Bindings, long Ticks) registration;
    internal void BeginRegistration()
    {
        registration = (Installed, NativeLink.Bindings, Interlocked.Read(ref installTicks));
        recording = FixedPack.Active();
    }
    public static void RegistrationComplete()
    {
        if (StartupCache.Current?.Hooks is not { } plan) return;
        plan.recording = false;
        var (count, bindings, ticks) = plan.registration;
        double ms = (Interlocked.Read(ref plan.installTicks) - ticks) * 1000.0 / Stopwatch.Frequency;
        FastLoad.Mark($"Registration hooks: {plan.Installed - count} installs, {NativeLink.Bindings - bindings} linked, {ms:F1} ms inclusive");
    }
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
        if (FixedPack.Active() && cache.ReadEntryPlan("mod-hooks", ModLimit * RecordSize) is { } hints)
            ReadTargets(hints);
        byte[] saved = cache.Read("hooks", Limit * sizeof(int));
        byte[] prior = cache.Read("il-edits", CopyLimit * sizeof(int));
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
                    if (seed[i + 4] != 0 && predicted.Count < CopyLimit) predicted.TryAdd(token, 1);
                }
                FastLoad.Mark($"Using {seed.Length / 5} Forge hook hints");
            }
        }
        workers = saved == null || saved.Length % sizeof(int) != 0 ? Task.CompletedTask :
            // Distribute the most urgent inputs across workers rather than
            // partitioning the ranked array into contiguous ranges.
            Task.Run(() => Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(
                System.Linq.Enumerable.Range(0, saved.Length / sizeof(int)), EnumerablePartitionerOptions.NoBuffering),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 3) }, i => {
                    if (stop.IsCancellationRequested) return;
                    int token = BitConverter.ToInt32(saved, i * sizeof(int));
                    if ((token >> 24) != 6) return; // Only MethodDef tokens in this exact engine module.
                    try {
                        var target = Engine.ResolveMethod(token);
                        if (!Eligible(target)) return;
                        // MonoMod creates the sync proxy on the first state lookup.
                        // The pinned engine never unloads; no hook is applied here.
                        if (FixedPack.Active()) MonoMod.RuntimeDetour.DetourManager.GetDetourInfo(target);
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

    internal void ReadTargets(ReadOnlySpan<byte> hints)
    {
        if (hints.Length % RecordSize != 0 || hints.Length > ModLimit * RecordSize) return;
        while (!hints.IsEmpty) {
            var id = new Guid(hints[..16]);
            if (!requested.TryGetValue(id, out var tokens)) requested[id] = tokens = new();
            tokens.Add(BitConverter.ToInt32(hints[16..]));
            hints = hints[RecordSize..];
        }
    }

    private readonly ConcurrentDictionary<Module, HashSet<int>> byModule = new();
    internal bool HasRequests => requested.Count != 0;
    internal HashSet<int> Targets(Module module) => byModule.GetOrAdd(module, static (m, index) =>
        m.Assembly.IsDynamic ? null : index.GetValueOrDefault(m.ModuleVersionId), requested);

    private static bool Concrete(MethodInfo method) => !method.IsGenericMethod && !method.IsAbstract &&
        method.DeclaringType is { IsGenericType: false, IsValueType: false } && !method.Module.Assembly.IsDynamic;

    internal void PrepareApproved(MethodInfo method)
    {
        if (!Concrete(method) || method.GetMethodBody() == null || stop.IsCancellationRequested) return;
        try {
            if (MonoMod.RuntimeDetour.DetourManager.GetDetourInfo(method).IsDetoured) return;
            var definition = new DynamicMethodDefinition(method);
            try {
                var generated = definition.Generate();
                MonoMod.Core.Platforms.PlatformTriple.Current.Compile(generated);
                Generated.Add(definition, new Prepared(generated, 0));
                if (!ready.TryAdd(method, definition)) definition.Dispose();
            }
            catch { definition.Dispose(); throw; }
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidProgramException or ArgumentException or TypeLoadException or BadImageFormatException) {
            FastLoad.Mark($"Deferred mod hook input: {ex.GetType().Name}");
        }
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
            if (install) {
                Interlocked.CompareExchange(ref cost.FirstInstall, start, 0);
                Interlocked.Add(ref cost.Installs, elapsed);
            }
            else Interlocked.Add(ref cost.Rebuilds, elapsed);
        }
        else if (plan.recording && install && target is MethodInfo m && Concrete(m) &&
            System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(m.Module.Assembly) is { IsCollectible: false } owner &&
            owner != System.Runtime.Loader.AssemblyLoadContext.Default)
            plan.observed.TryAdd(m, elapsed);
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
        if (TempestPlan.TryClone(target, out var tempest)) return tempest;
        var plan = StartupCache.Current?.Hooks;
        if (plan == null) return new DynamicMethodDefinition(target);
        if (!Eligible(target)) {
            if (!plan.ready.TryRemove(target, out var modBody)) return new DynamicMethodDefinition(target);
            Interlocked.Increment(ref plan.modHits);
            return modBody;
        }
        // Do not block a detour lock on another thread in the runtime/JIT.
        if (plan.ready.TryRemove(target, out var prepared)) Interlocked.Increment(ref plan.used);
        else prepared = new DynamicMethodDefinition(target);
        CalamityPlan.Capture(target, prepared);
        return prepared;
    }

    public static MethodInfo Generate(DynamicMethodDefinition definition)
    {
        if (TempestPlan.TryGenerate(definition, out var tempest)) return tempest;
        if (!Generated.TryGetValue(definition, out var result)) return definition.Generate();
        Generated.Remove(definition);
        var plan = StartupCache.Current?.Hooks;
        if (plan != null && result.Ticks != 0) Interlocked.Add(ref plan.For(definition.OriginalMethod).Prepared, result.Ticks);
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
        // Preserve the token stream format and the existing total copy budget.
        // A repeated token requests another independent, never-mutated body.
        int n = 0;
        for (int i = 0; i < count && n < CopyLimit; i++) {
            var entry = entries[i];
            for (int j = 0; j < entry.Value.Copies && n < CopyLimit; j++)
                BitConverter.TryWriteBytes(data[(n++ * sizeof(int))..], entry.Key);
        }
        cache.Save("il-edits", data[..(n * sizeof(int))]);
        // Still admit the highest-cost targets and copies. Within that budget
        // start expensive near-term inputs first, regardless of install owner.
        if (cache.Registration != null) entries.Sort(0, count, Comparer<KeyValuePair<int, Usage>>.Create(static (a, b) => {
            int due = a.Value.LatestStart.CompareTo(b.Value.LatestStart);
            return due != 0 ? due : b.Value.Cost.CompareTo(a.Value.Cost);
        }));
        for (int i = 0; i < count; i++) BitConverter.TryWriteBytes(data[(i * sizeof(int))..], entries[i].Key);
        cache.Save("hooks", data[..(count * sizeof(int))]);
        if (!observed.IsEmpty) {
            var mods = new List<KeyValuePair<MethodInfo, long>>(observed);
            mods.Sort((a, b) => b.Value.CompareTo(a.Value));
            int admitted = Math.Min(ModLimit, mods.Count);
            Span<byte> hints = stackalloc byte[ModLimit * RecordSize];
            for (int i = 0; i < admitted; i++) {
                var method = mods[i].Key;
                var record = hints.Slice(i * RecordSize, RecordSize);
                method.Module.ModuleVersionId.TryWriteBytes(record);
                BitConverter.TryWriteBytes(record[16..], method.MetadataToken);
            }
            cache.Save("mod-hooks", hints[..(admitted * RecordSize)]);
            FastLoad.Mark($"Mod hook inputs: {modHits} reused; {admitted} recorded");
        }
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
