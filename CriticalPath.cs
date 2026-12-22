using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Terraria.Localization;
using Terraria.ModLoader.Core;
using Translations = System.Collections.Generic.List<(string Key, string Value)>;

// Only independent preparation work runs here. Terraria retains its ordered
// construction, content registration, network IDs and graphics thread.
internal static class CriticalPath
{
    // Assembly dependencies have all committed before the first Registering.
    // A worker receives only immutable section names and keys. It must never
    // resolve types, call a mod, open an archive or mutate an asset repository.
    internal sealed class Registration
    {
        private const string History = "registration-prep.linked";
        private sealed class Job
        {
            internal int Index;
            internal byte[] Key;
            internal Lazy<Translations> Text;
            internal Lazy<List<(int Token, string[] Paths)>> Demand;
        }

        private readonly StartupCache cache;
        private volatile Dictionary<TmodFile, Job> jobs;
        private readonly int[] timing; // (first asset binding, preparation cost) per pack file
        private readonly bool learned;
        private volatile Task workers = Task.CompletedTask;
        private long started, busy, drain;
        private int languages, resources;
        private string culture;
        private volatile bool stopped;
        private int width;
        internal int Width => workers.IsCompleted ? 0 : width;

        internal Registration(StartupCache cache, int count)
        {
            this.cache = cache;
            timing = new int[count * 2];
            var bytes = cache.ReadEntryPlan(History, timing.Length * sizeof(int));
            if (bytes?.Length != timing.Length * sizeof(int)) return;
            bytes.AsSpan().CopyTo(MemoryMarshal.AsBytes(timing.AsSpan()));
            learned = true;
        }

        internal int Deadline(int index) => Math.Max(0, timing[2 * index]);
        private int Slack(int index) => Deadline(index) - Math.Max(0, timing[2 * index + 1]);
        private static int Ticks(long begin) => (int)Math.Min(int.MaxValue, Stopwatch.GetTimestamp() - begin);

        internal void Begin()
        {
            if (started != 0) return;
            started = Stopwatch.GetTimestamp();
            culture = GameCulture.DefaultCulture.Name;
            var queue = new List<Job>(timing.Length / 2);
            var owners = new Dictionary<TmodFile, Job>(timing.Length / 2);
            int index = 0;
            foreach (var file in cache.Files) {
                if (Forge.Key(file) is { } key) {
                    var job = new Job { Index = index, Key = key };
                    var name = Forge.Slot(file);
                    job.Demand = new(() => ResourcePlan.ReadDemand(cache, name, key));
                    job.Text = new(() => Forge.ReadTranslations(cache, name + "." + culture + ".lang", key));
                    owners.Add(file, job);
                    queue.Add(job);
                }
                index++;
            }
            if (learned) queue.Sort((a, b) => {
                int order = Slack(a.Index).CompareTo(Slack(b.Index));
                return order != 0 ? order : a.Index.CompareTo(b.Index);
            });
            // Each section has a single producer. If the loader catches up it
            // can claim an unstarted read without waiting for unrelated work.
            for (int i = 0; i < timing.Length; i += 2) timing[i] = 0;
            int next = -1;
            void Worker()
            {
                while (!stopped) {
                    int i = Interlocked.Increment(ref next);
                    if (i >= queue.Count) return;
                    var job = queue[i];
                    int slot = 2 * job.Index;
                    if (Volatile.Read(ref timing[slot]) != 0) continue;
                    long start = Stopwatch.GetTimestamp();
                    try {
                        _ = Volatile.Read(ref job.Demand)?.Value;
                        if (stopped) return;
                        if (Volatile.Read(ref timing[slot]) == 0) _ = Volatile.Read(ref job.Text)?.Value;
                    }
                    catch (Exception ex) when (ex is IOException or InvalidDataException or FormatException or ArgumentException) {
                        // Lazy rethrows the original exception at point of use.
                    }
                    timing[slot + 1] = Ticks(start);
                    Interlocked.Add(ref busy, timing[slot + 1]);
                }
            }
            if (queue.Count == 0) return;
            jobs = owners;
            width = queue.Count > 1 && Environment.ProcessorCount >= 12 ? 2 : 1;
            workers = width == 2 ? Task.WhenAll(Task.Run(Worker), Task.Run(Worker)) : Task.Run(Worker);
        }

        internal void Visit(int index) => Volatile.Write(ref timing[2 * index], Ticks(started));

        internal Translations TakeText(TmodFile file, GameCulture language)
        {
            if (jobs == null || !jobs.TryGetValue(file, out var job) || language.Name != culture || Forge.Key(file) != job.Key) return null;
            var text = Interlocked.Exchange(ref job.Text, null);
            if (text == null) return null;
            bool ready = text.IsValueCreated;
            var result = text.Value;
            if (ready && result != null) Interlocked.Increment(ref languages);
            return result;
        }

        internal List<(int Token, string[] Paths)> TakeDemand(TmodFile file)
        {
            if (jobs == null || !jobs.TryGetValue(file, out var job) || Forge.Key(file) != job.Key) return null;
            var demand = Interlocked.Exchange(ref job.Demand, null);
            if (demand == null) return null;
            bool ready = demand.IsValueCreated;
            var result = demand.Value;
            if (ready && result != null) resources++;
            return result;
        }

        internal void Stop()
        {
            stopped = true;
            long start = Stopwatch.GetTimestamp();
            workers.GetAwaiter().GetResult();
            drain += Stopwatch.GetTimestamp() - start;
        }

        internal void Finish()
        {
            if (started == 0) return;
            cache.Save(History, MemoryMarshal.AsBytes(timing.AsSpan()));
            double ms = 1000.0 / Stopwatch.Frequency;
            FastLoad.Mark($"Registration preparation: {languages} language tables, {resources} resource plans reused; {width} workers, {busy * ms:F2} worker-ms, {drain * ms:F2} ms drain, measured deadlines: {learned}");
        }
    }

    public static void Run(int[][] parents, int start, Action<int> prepare, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int n = parents.Length;
        if (start == n) return;
        var cache = StartupCache.Current;
        byte[] data = cache?.Read("critical", n * sizeof(int));
        var cost = data?.Length == n * sizeof(int) ? MemoryMarshal.Cast<byte, int>(data).ToArray() : new int[n];
        var children = new List<int>[n];
        var remaining = new int[n];
        var path = new long[n];
        // Modpack order can include forward weak references (Daybreak ->
        // Luminance). Compute longest paths from the leaves, not by array index.
        var tails = new Queue<int>();
        var outstanding = new int[n];
        for (int i = start; i < n; i++) {
            foreach (int p in parents[i]) {
                if (p < start) continue;
                (children[p] ??= new()).Add(i);
                remaining[i]++;
                outstanding[p]++;
            }
        }
        for (int i = start; i < n; i++) if (outstanding[i] == 0) tails.Enqueue(i);
        int visited = 0;
        while (tails.TryDequeue(out int node)) {
            visited++;
            path[node] += Math.Max(1, cost[node]);
            foreach (int p in parents[node]) {
                if (p < start) continue;
                path[p] = Math.Max(path[p], path[node]);
                if (--outstanding[p] == 0) tails.Enqueue(p);
            }
        }
        if (visited != n - start) {
            // Do not deadlock on a cycle of optional references. Keep tML's
            // original behavior in this case, including its error reporting.
            for (int j = start; j < n; j++) { token.ThrowIfCancellationRequested(); prepare(j); }
            return;
        }
        var ready = new PriorityQueue<int, (long, int)>();
        void Enqueue(int id) => ready.Enqueue(id, (-path[id], id));
        for (int i = start; i < n; i++) if (remaining[i] == 0) Enqueue(i);
        int pending = n - start;
        long waiting = 0;
        long busy = 0;
        long started = Stopwatch.GetTimestamp();
        bool failed = false;
        void Wake() { lock (ready) Monitor.PulseAll(ready); }
        using var cancel = token.Register(Wake);
        void Worker()
        {
            try {
                while (true) {
                    int id;
                    lock (ready) {
                        while (pending != 0 && !failed && !token.IsCancellationRequested && ready.Count == 0) {
                            long pause = Stopwatch.GetTimestamp();
                            Monitor.Wait(ready);
                            waiting += Stopwatch.GetTimestamp() - pause;
                        }
                        token.ThrowIfCancellationRequested();
                        if (failed || pending == 0) return;
                        id = ready.Dequeue();
                    }
                    long begin = Stopwatch.GetTimestamp();
                    prepare(id);
                    cost[id] = (int)Math.Min(int.MaxValue, Stopwatch.GetTimestamp() - begin);
                    lock (ready) {
                        busy += cost[id];
                        pending--;
                        if (children[id] != null)
                            foreach (int child in children[id]) {
                                if (--remaining[child] != 0) continue;
                                Enqueue(child);
                                Monitor.Pulse(ready);
                            }
                        if (pending == 0) Monitor.PulseAll(ready);
                    }
                }
            }
            catch {
                lock (ready) { failed = true; Monitor.PulseAll(ready); }
                throw;
            }
        }
        int width = Math.Min(n - start, Math.Clamp(Environment.ProcessorCount / 2, 1, 8));
        // Bound the first run as well; offline factory binding shares the CPU
        // with metadata, hooks and graphics. Grow only on measured demand.
        var history = cache?.Read("parallelism", sizeof(int));
        width = Math.Min(width, history?.Length == sizeof(int) ? Math.Max(2, BitConverter.ToInt32(history)) : 4);
        var workers = new Task[width - 1];
        for (int i = 0; i < workers.Length; i++) workers[i] = Task.Run(Worker);
        try { Worker(); }
        finally { Task.WhenAll(workers).GetAwaiter().GetResult(); }
        cache?.Save("critical", MemoryMarshal.AsBytes(cost.AsSpan()));
        double average = (double)busy / Math.Max(1, Stopwatch.GetTimestamp() - started);
        cache?.Save("parallelism", BitConverter.GetBytes((int)Math.Ceiling(average) + 1));
        FastLoad.Mark($"Workers: {width}, effective concurrency {average:F2}, dependency waits {waiting * 1000.0 / Stopwatch.Frequency:F0} thread-ms");
        FastLoad.Mark($"Critical path: {n-start} assemblies, {width} workers, measured priorities: {data != null}");
    }
}
