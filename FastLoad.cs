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

    public static void LoadContent(Action<Mod> load, Mod mod)
    {
        long start = Stopwatch.GetTimestamp();
        load(mod);
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (elapsed.TotalMilliseconds >= 100)
            Log.Info($"{mod.Name}: content callback {elapsed.TotalMilliseconds:F0} ms");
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
        foreach (Type type in types)
            foreach (MethodInfo method in type.GetMethods(flags))
                if (!method.IsAbstract && !method.ContainsGenericParameters && seen.Add(method.MethodHandle) && method.GetMethodBody() != null)
                    result.Add(method);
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

    private const int BatchSize = 8;
    private const int WindowSize = 256;

    private sealed class Window
    {
        public readonly MethodBase[] Methods;
        public readonly int[] Costs;
        public Window(MethodBase[] methods)
        {
            Methods = methods;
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

        public IEnumerable<(Window Window, int Index)> Schedule(IEnumerable<MethodBase> candidates)
        {
            // Keep the cold path streaming. With a matching plan, use a bounded
            // lookahead to start expensive batches before nearby cheap ones.
            PriorityQueue<(Window, int), (int, int)> queue = null;
            // One producer evaluates tML's filters in order. Workers can start on the
            // first window while the producer discovers the rest of the mod.
            foreach (var methods in candidates.Chunk(WindowSize)) {
                // Prioritize content constructors without stopping workers to scan
                // ahead or changing the order in which tML filters candidates.
                int first = 0;
                for (int i = 0; i < methods.Length; i++) {
                    if (methods[i] is ConstructorInfo ctor && !ctor.IsStatic && typeof(ILoadable).IsAssignableFrom(ctor.DeclaringType)) {
                        (methods[i], methods[first]) = (methods[first], methods[i]);
                        first++;
                    }
                }
                var window = new Window(methods);
                if (count == 0 && methods.Length == WindowSize) {
                    name = methods[0].Module.Assembly.GetName().Name;
                    string root = Path.GetDirectoryName(Assembly.GetEntryAssembly().Location);
                    file = Path.Combine(root, "JitPlans", "v1", methods[0].Module.ModuleVersionId + ".bin");
                }
                count += methods.Length;
                if (file != null) {
                    int signature = window.Signature();
                    bool planned = ReadCosts(signature, window.Costs);
                    windows.Add((signature, window.Costs));
                    if (planned) {
                        queue ??= new();
                        for (int i = 0; i < window.Costs.Length; i++) {
                            int priority = i * BatchSize < first ? int.MinValue : ~window.Costs[i];
                            queue.Enqueue((window, i), (priority, count + i));
                        }
                        // Drain the first window immediately, then schedule in groups of four.
                        if (hits == 1 || queue.Count >= 4 * WindowSize / BatchSize)
                            while (queue.Count > 0) yield return queue.Dequeue();
                        continue;
                    }
                }
                while (queue?.Count > 0) yield return queue.Dequeue();
                for (int i = 0; i < window.Costs.Length; i++) yield return (window, i);
            }
            while (queue?.Count > 0) yield return queue.Dequeue();
        }

        public void Close() => reader?.Dispose();

        public void Finish(TimeSpan elapsed)
        {
            if (file == null) return;
            Log.Info($"{name}: {count} methods in {elapsed.TotalMilliseconds:F0} ms; JIT plan {hits}/{windows.Count} windows reused");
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
            // Leave CPU time for the single registration thread, runtime hooks and asset uploads.
            var options = new ParallelOptions {
                CancellationToken = token,
                MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount * 3 / 4)
            };
            await Parallel.ForEachAsync(plan.Schedule(methods), options, (work, cancel) => {
                var (window, index) = work;
                int end = Math.Min(window.Methods.Length, (index + 1) * BatchSize);
                long begin = Stopwatch.GetTimestamp();
                for (int i = index * BatchSize; i < end; i++) {
                    cancel.ThrowIfCancellationRequested();
                    compile(window.Methods[i]);
                }
                window.Costs[index] = (int)Math.Min(int.MaxValue, Stopwatch.GetTimestamp() - begin);
                return ValueTask.CompletedTask;
            }).ConfigureAwait(false);
        }
        finally { plan.Close(); }
        try { plan.Finish(Stopwatch.GetElapsedTime(start)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            Log.Warn($"Cannot save JIT plan: {ex.Message}");
        }
    }
}
