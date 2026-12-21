using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

// Only independent preparation work runs here. Terraria retains its ordered
// construction, content registration, network IDs and graphics thread.
internal static class CriticalPath
{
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
