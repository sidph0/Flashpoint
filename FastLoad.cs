using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Terraria.ModLoader;

public static class FastLoad
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(Mod).Assembly, "Flashpoint");

    public static void Mark(string phase) => Log.Info(phase);

    // Test weak references in a separate frame so a probe cannot keep an assembly
    // alive across Collect. Retain tML's ten-cycle limit for slow or leaked contexts.
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int CollectionLimit(List<WeakReference<AssemblyLoadContext>> contexts)
    {
        foreach (var context in contexts)
            if (context.TryGetTarget(out _)) return 10;
        return 0;
    }

    // MetadataLoadContext creates separate Type objects for every mod's dependency
    // graph. Reuse a completed check only within that graph, never across reloads.
    private static readonly ConditionalWeakTable<Type, Box> Eligibility = new();
    private sealed record Box(bool Value);
    private static readonly Box Allowed = new(true), Excluded = new(false);

    public static bool KnownEligibility(Type type, out bool value)
    {
        bool found = Eligibility.TryGetValue(type, out var result);
        value = found && result.Value;
        return found;
    }

    public static bool RememberEligibility(Type type, bool value)
    {
        Eligibility.AddOrUpdate(type, value ? Allowed : Excluded);
        return value;
    }

    // Ignore types for which TryAutoload would have no work. Keep the original
    // attribute, side, stable sort and multi-interface dispatch in tML.
    public static bool HasAutoloader(Type type)
    {
        if (type.IsAbstract || type.ContainsGenericParameters) return false;
        if (typeof(ILoadable).IsAssignableFrom(type)) return true;
        foreach (var contract in type.GetInterfaces())
            if (contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(IAutoload<>)) return true;
        return false;
    }

    // The same autoloader handles thousands of types. Weak keys let a mod-defined
    // implementation and its delegate disappear when the load context unloads.
    private static readonly ConditionalWeakTable<Type, Action<Mod, Type>> Invokers = new();
    private static readonly MethodInfo Invoke = typeof(Mod).GetMethod("AutoloadInvoker", BindingFlags.NonPublic | BindingFlags.Static);

    public static void Register(Type contract, Mod mod, Type type)
    {
        if (!Invokers.TryGetValue(contract, out var action))
            action = Invokers.GetValue(contract, static key => Invoke.MakeGenericMethod(key.GetGenericArguments())
                .CreateDelegate<Action<Mod, Type>>());
        try { action(mod, type); }
        catch (Exception ex) { throw new TargetInvocationException(ex); } // Match MethodInfo.Invoke.
    }

    private static readonly ConditionalWeakTable<Assembly, Type[]> ResizeTargets = new();
    private static readonly Func<Assembly, IEnumerable<Type>> FindResizeTargets = typeof(SystemLoader)
        .GetMethod("TypesWithResizeArraysAttribute", BindingFlags.NonPublic | BindingFlags.Static)
        .CreateDelegate<Func<Assembly, IEnumerable<Type>>>();

    public static IEnumerable<Type> ResizeTypes(Assembly assembly) =>
        ResizeTargets.GetValue(assembly, static a => FindResizeTargets(a).ToArray());

    // Reflection returns inherited methods once per derived type. Keep closed generic
    // instantiations and overrides distinct, but only prepare each handle once.
    public static IEnumerable<MethodInfo> EngineMethods(IEnumerable<Type> types, ref int total)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var seen = new HashSet<RuntimeMethodHandle>();
        var result = new List<MethodInfo>();
        foreach (Type type in types) {
            // Only HookPreparation knows which generated originals this pack uses.
            if (type.Module == typeof(Mod).Module && type.IsNestedPrivate && type.Name is "<Flashpoint>" or "<OnLinks>") continue;
            foreach (MethodInfo method in type.GetMethods(flags))
                if (!method.IsAbstract && !method.ContainsGenericParameters && seen.Add(method.MethodHandle) && method.GetMethodBody() != null)
                    result.Add(method);
        }
        total = result.Count;
        return result;
    }

    // Preserve tML's filter calls (including inherited properties) and enumeration
    // order without building a separate LINQ pipeline for each content type.
    public static IEnumerable<MethodBase> SelectMethods(Type type, PreJITFilter filter)
    {
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        bool Accept(MethodBase method) => !method.IsAbstract && !method.ContainsGenericParameters &&
            method.DeclaringType == type && filter.ShouldJIT(method);

        foreach (var method in type.GetMethods(all | BindingFlags.DeclaredOnly))
            if (!method.IsSpecialName && Accept(method)) yield return method;
        foreach (var ctor in type.GetConstructors(all))
            if (Accept(ctor)) yield return ctor;
        foreach (var property in type.GetProperties(all)) {
            if (!filter.ShouldJIT(property)) continue;
            foreach (var accessor in property.GetAccessors())
                if (Accept(accessor)) yield return accessor;
        }
    }

    // JITModsAsync and the registration pass both visit mods in pack order.
    private static int registering = -1, compiling = -1;
    public static void Registering(Mod mod)
    {
        PackIndex.RegisteredOrder = -1;
        var mods = ModLoader.Mods;
        int index = Array.IndexOf(mods, mod);
        Volatile.Write(ref registering, index);
        if (StartupCache.Current?.Registration is { } schedule) {
            schedule.Begin();
            // Keep even the final worker drain inside the first LoadModContent.
            if (index == mods.Length - 1) schedule.Stop();
        }
    }
    public static void Compiling(Mod mod) => Volatile.Write(ref compiling, Array.IndexOf(ModLoader.Mods, mod));
    public static void RegistrationDone() => Volatile.Write(ref registering, int.MaxValue);
    internal static void ResetProgress() => registering = compiling = -1;

    internal static int Width(int cores, int registration, int jit, long pending, bool hooks, bool assets)
    {
        int width = registration == int.MaxValue ? cores :
            registration < 0 || jit < 0 ? cores * 3 / 4 :
            jit > registration + 1 ? cores / 2 : cores - 1;
        if (pending >= cores) width = Math.Min(width, cores / 2);
        if (hooks) width -= Math.Clamp(cores / 4, 1, 3);
        if (assets) width--;
        return Math.Max(1, width);
    }

    private const int BatchSize = 8;
    private const int WindowSize = 256;

    private sealed class Window
    {
        public readonly MethodBase[] Methods;
        public readonly int[] Costs;
        public readonly int Constructors;
        public Window(MethodBase[] methods, int constructors)
        {
            Methods = methods;
            Constructors = constructors;
            Costs = new int[(methods.Length + BatchSize - 1) / BatchSize];
        }

        public int Signature()
        {
            // Hints are useful only for the same ordered selection, including library DLLs.
            Module current = null;
            int signature = Methods.Length;
            foreach (var method in Methods) {
                if (method.Module != current) {
                    current = method.Module;
                    signature = unchecked(signature * 31 + current.ModuleVersionId.GetHashCode());
                }
                signature = unchecked(signature * 31 + method.MetadataToken);
            }
            return signature;
        }
    }

    private sealed class Plan
    {
        private readonly List<(int Signature, int[] Costs)> windows = new();
        private string file;
        private string name;
        private BinaryReader reader;
        private int hits;
        private int count;
        private int minimum = int.MaxValue, maximum, last, changes;
        private int samples, busy, contended, hookOverlap, assetOverlap, both;

        public int Sample()
        {
            int cores = Environment.ProcessorCount;
            long pending = ThreadPool.PendingWorkItemCount;
            bool hooks = StartupCache.Current?.Hooks?.Completion.IsCompleted == false;
            bool assets = AssetPrediction.Reading;
            int width = Width(cores, Volatile.Read(ref registering), Volatile.Read(ref compiling), pending, hooks, assets);
            if (StartupCache.Current?.Registration is { } prep) width = Math.Max(1, width - prep.Width);
            samples++;
            if (pending >= cores) {
                busy++;
                if (hooks || assets) contended++;
            }
            if (hooks) hookOverlap++;
            if (assets) assetOverlap++;
            if (hooks && assets) both++;
            if (last != 0 && width != last) changes++;
            minimum = Math.Min(minimum, width);
            maximum = Math.Max(maximum, width);
            last = width;
            return width;
        }

        private bool ReadCosts(int signature, int[] costs)
        {
            try {
                if (windows.Count == 0 && File.Exists(file))
                    reader = new BinaryReader(File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
                if (reader == null) return false;
                if (reader.ReadInt32() == signature) {
                    for (int i = 0; i < costs.Length; i++) costs[i] = reader.ReadInt32();
                    hits++;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
                Log.Warn($"Cannot read JIT plan: {ex.Message}");
            }
            reader?.Dispose();
            reader = null;
            return false;
        }

        public IEnumerable<(Window Window, int Index)> Schedule(IEnumerable<MethodBase> candidates, CancellationToken token)
        {
            PriorityQueue<(Window, int), (int, int)> queue = null;
            PriorityQueue<MethodBase, (uint, int)> constructors = null;
            int cursor = -1;
            // Keep signatures and cost slots in their original v1 order. Only substitute
            // approved constructors in their reserved slots, after matching the plan.
            (Window, int) Dispatch(Window window, int index)
            {
                int end = Math.Min(window.Constructors, (index + 1) * BatchSize);
                for (int i = index * BatchSize; i < end; i++) window.Methods[i] = constructors.Dequeue();
                return (window, index);
            }

            // One producer evaluates tML's filters in order. Start the first window
            // immediately; only a matching plan permits up to four windows of lookahead.
            foreach (var methods in candidates.Chunk(WindowSize)) {
                token.ThrowIfCancellationRequested();
                if (queue == null || queue.Count == 0) {
                    int mod = Volatile.Read(ref compiling);
                    cursor = mod >= 0 && mod == Volatile.Read(ref registering) ? PackIndex.RegisteredOrder : -1;
                }
                int first = 0;
                for (int i = 0; i < methods.Length; i++) {
                    if (methods[i] is ConstructorInfo ctor && !ctor.IsStatic && typeof(ILoadable).IsAssignableFrom(ctor.DeclaringType)) {
                        int order = PackIndex.RegistrationOrder(ctor.DeclaringType);
                        // Wrap already visited types behind upcoming and unindexed ones.
                        constructors ??= new();
                        constructors.Enqueue(ctor, (unchecked((uint)(order - cursor - 1)), count + i));
                        (methods[i], methods[first]) = (methods[first], methods[i]);
                        first++;
                    }
                }
                var window = new Window(methods, first);
                if (count == 0 && methods.Length == WindowSize) {
                    name = methods[0].Module.Assembly.GetName().Name;
                    string root = Path.GetDirectoryName(Assembly.GetEntryAssembly().Location);
                    file = Path.Combine(root, "JitPlans", "v1", methods[0].Module.ModuleVersionId + ".bin");
                }
                count += methods.Length;
                bool planned = false;
                if (file != null) {
                    int signature = window.Signature();
                    planned = ReadCosts(signature, window.Costs);
                    windows.Add((signature, window.Costs));
                }
                if (!planned && !(queue?.Count > 0)) {
                    for (int i = 0; i < window.Costs.Length; i++) yield return Dispatch(window, i);
                    continue;
                }
                queue ??= new();
                for (int i = 0; i < window.Costs.Length; i++) {
                    int priority = i * BatchSize < first ? -1 : int.MaxValue - Math.Max(0, window.Costs[i]);
                    queue.Enqueue((window, i), (priority, count + i));
                }
                if (!planned || hits == 1 || queue.Count >= 4 * WindowSize / BatchSize)
                    while (queue.TryDequeue(out var batch, out _)) yield return Dispatch(batch.Item1, batch.Item2);
            }
            while (queue?.Count > 0) {
                var (window, index) = queue.Dequeue();
                yield return Dispatch(window, index);
            }
        }

        public void Close() => reader?.Dispose();

        public void Finish(TimeSpan elapsed)
        {
            if (file == null) return;
            Log.Info($"{name}: {count} methods in {elapsed.TotalMilliseconds:F0} ms; JIT plan {hits}/{windows.Count} windows reused; " +
                $"JIT workers {minimum}-{maximum}, {changes} changes; {samples} window samples: pool busy {busy} " +
                $"({contended} with background work), hooks {hookOverlap}, assets {assetOverlap}, both {both}");
            if (hits == windows.Count) return;
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            string temp = file + "." + Guid.NewGuid().ToString("N");
            try {
                using (var writer = new BinaryWriter(File.Open(temp, FileMode.CreateNew, FileAccess.Write))) {
                    foreach (var window in windows) {
                        writer.Write(window.Signature);
                        foreach (int cost in window.Costs) writer.Write(cost);
                    }
                }
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }

    public static async Task Prepare(IEnumerable<MethodBase> methods, Action<MethodBase> compile, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        var plan = new Plan();
        try {
            token.ThrowIfCancellationRequested();
            var options = new ParallelOptions { CancellationToken = token };
            using var batches = plan.Schedule(methods, token).GetEnumerator();
            int width = plan.Sample(), issued = 0;
            // ForEachAsync serializes MoveNext. Keep the same workers across steady
            // windows; only drain and restart the loop when its width must change.
            IEnumerable<(Window, int)> UntilResize()
            {
                if (issued != 0) yield return batches.Current; // Held across a resize.
                while (batches.MoveNext()) {
                    issued++;
                    if (issued > 1 && (issued - 1) % (WindowSize / BatchSize) == 0) {
                        width = plan.Sample();
                        if (width != options.MaxDegreeOfParallelism) yield break;
                    }
                    yield return batches.Current;
                }
                width = 0;
            }
            var hooks = StartupCache.Current?.Hooks is { HasRequests: true } planHooks ? planHooks : null;
            ValueTask Compile((Window, int) work, CancellationToken cancel)
            {
                var (window, index) = work;
                int end = Math.Min(window.Methods.Length, (index + 1) * BatchSize);
                long begin = Stopwatch.GetTimestamp();
                Module owner = null;
                HashSet<int> targets = null;
                for (int i = index * BatchSize; i < end; i++) {
                    cancel.ThrowIfCancellationRequested();
                    var method = window.Methods[i];
                    compile(method);
                    if (hooks == null || method is not MethodInfo info) continue;
                    if (owner != info.Module) targets = hooks.Targets(owner = info.Module);
                    if (targets != null && targets.Contains(info.MetadataToken)) hooks.PrepareApproved(info);
                }
                window.Costs[index] = (int)Math.Min(int.MaxValue, Stopwatch.GetTimestamp() - begin);
                return ValueTask.CompletedTask;
            }
            while (width != 0) {
                options.MaxDegreeOfParallelism = width;
                await Parallel.ForEachAsync(UntilResize(), options, Compile).ConfigureAwait(false);
            }
        }
        finally { plan.Close(); }
        try { plan.Finish(Stopwatch.GetElapsedTime(start)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.Warn($"Cannot save JIT plan: {ex.Message}");
        }
    }
}
