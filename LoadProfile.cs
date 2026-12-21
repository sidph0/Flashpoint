using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using ReLogic.Content;
using Terraria.ModLoader;

public static class LoadProfile
{
    [ThreadStatic] private static Dictionary<string, (int Count, long Ticks)> phases;
    internal static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    private static readonly string Trace = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "registration.local.log");
    private static bool first = true;

    [ThreadStatic] private static bool inCallback;
    internal static bool InCallback => inCallback;
    private static readonly long[] Frames = Array.IndexOf(Environment.GetCommandLineArgs(), "-frameprofile") >= 0 ? new long[120] : null;
    private static int frameCount;
    private static long lastDraw;
    private static uint lastUpdate, maxUpdates;

    // Render intervals, not update ticks. No frame limiting or extra work on join.
    public static void Draw()
    {
        WorldEntry.Draw();
        if (Frames == null || frameCount == Frames.Length) return;
        if (Terraria.Main.gameMenu) { lastDraw = frameCount = 0; maxUpdates = 0; return; }
        long now = Stopwatch.GetTimestamp();
        uint updates = Terraria.Main.GameUpdateCount;
        if (lastDraw != 0) {
            Frames[frameCount++] = now - lastDraw;
            maxUpdates = Math.Max(maxUpdates, updates - lastUpdate);
        }
        lastUpdate = updates;
        lastDraw = now;
        if (frameCount != Frames.Length) return;
        double Ms(int index) => Frames[index] * 1000.0 / Stopwatch.Frequency;
        double firstInterval = Ms(0);
        Array.Sort(Frames);
        FastLoad.Mark($"First 120 draw intervals: first {firstInterval:F2} ms, median {(Ms(59) + Ms(60)) / 2:F2} ms, p95 {Ms(113):F2} ms, max {Ms(119):F2} ms, peak {maxUpdates} updates");
    }
    private static volatile Methods methods;

    // TimeCalls runs synchronously on each loading thread. Only the rollup is shared;
    // neither callback objects nor their arguments escape the probe.
    private sealed class Methods
    {
        private struct Frame
        {
            internal int First;
            internal long Start, Children, Wait, Hook, Probe, ChildWait, ChildHook;
        }
        private sealed class Timeline
        {
            internal readonly List<Frame> Stack = new();
            internal readonly List<(long From, long To)> Covered = new();
            internal ref Frame Current => ref CollectionsMarshal.AsSpan(Stack)[^1];
        }
        private sealed class Total
        {
            internal int Calls;
            internal long Elapsed, Children, Wait, Hook, Probe, ChildWait, ChildHook;
            internal long Exclusive => Elapsed - Children - Wait - Hook - Probe;
        }
        private readonly ThreadLocal<Timeline> local = new(() => new());
        private readonly Dictionary<(string Type, string Label), Total> totals = new();

        internal void Begin(long start)
        {
            var t = local.Value;
            t.Stack.Add(new Frame { Start = start, First = t.Covered.Count });
        }

        // Completion events arrive inside-out (e.g. rebuild inside install). Charge
        // only the uncovered part to the innermost active method. Keep disjoint
        // ranges so an enclosing hook can't also claim a callback or an asset wait.
        private static long Uncovered(Timeline t, long start, long end)
        {
            ref var frame = ref t.Current;
            start = Math.Max(start, frame.Start);
            long ticks = end - start;
            if (ticks <= 0) return 0;
            var ranges = t.Covered;
            while (ranges.Count > frame.First && ranges[^1].To > start) {
                var (from, to) = ranges[^1];
                ticks -= to - Math.Max(start, from);
                start = Math.Min(start, from);
                ranges.RemoveAt(ranges.Count - 1);
            }
            ranges.Add((start, end));
            return ticks;
        }

        internal void Blocked(long start, long end, bool hook)
        {
            if (!local.IsValueCreated) return;
            var t = local.Value;
            if (t.Stack.Count == 0) return;
            long ticks = Uncovered(t, start, end);
            if (hook) t.Current.Hook += ticks;
            else t.Current.Wait += ticks;
        }

        internal void Probe(long start)
        {
            if (!local.IsValueCreated) return;
            var t = local.Value;
            if (t.Stack.Count == 0) return;
            t.Current.Probe += Uncovered(t, start, Stopwatch.GetTimestamp());
        }

        internal void End(long start, long end, string label, Type receiver)
        {
            var t = local.Value;
            int index = t.Stack.Count - 1;
            // A caught exception can bypass a nested call's injected return probe.
            while (index >= 0 && t.Stack[index].Start != start) index--;
            if (index < 0) return;
            var f = t.Stack[index];
            t.Stack.RemoveRange(index, t.Stack.Count - index);
            t.Covered.RemoveRange(f.First, t.Covered.Count - f.First);
            if (index > 0) {
                t.Current.Children += end - start;
                t.Current.ChildWait += f.Wait + f.ChildWait;
                t.Current.ChildHook += f.Hook + f.ChildHook;
                t.Covered.Add((start, end));
            }
            var key = (receiver?.FullName ?? "", label);
            lock (totals) {
                if (!totals.TryGetValue(key, out var sum)) totals.Add(key, sum = new Total());
                sum.Calls++;
                sum.Elapsed += end - start;
                sum.Children += f.Children;
                sum.Wait += f.Wait;
                sum.Hook += f.Hook;
                sum.Probe += f.Probe;
                sum.ChildWait += f.ChildWait;
                sum.ChildHook += f.ChildHook;
            }
        }

        internal void Write(TextWriter output)
        {
            static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
            output.WriteLine("rank\tcalls\telapsed_ms\texclusive_ms\tchildren_ms\tasset_wait_ms\thook_ms\tprobe_ms\ttree_wait_ms\ttree_hook_ms\ttype\tmethod");
            int rank = 0;
            lock (totals) {
                foreach (var (key, s) in totals.OrderByDescending(p => p.Value.Exclusive)
                    .ThenBy(p => p.Key.Type, StringComparer.Ordinal).ThenBy(p => p.Key.Label, StringComparer.Ordinal).Take(100)) {
                    string type = key.Type.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
                    output.WriteLine(FormattableString.Invariant($"{++rank}\t{s.Calls}\t{Ms(s.Elapsed):F6}\t{Ms(s.Exclusive):F6}\t{Ms(s.Children):F6}\t{Ms(s.Wait):F6}\t{Ms(s.Hook):F6}\t{Ms(s.Probe):F6}\t{Ms(s.Wait + s.ChildWait):F6}\t{Ms(s.Hook + s.ChildHook):F6}\t{type}\t{key.Label}"));
                }
            }
        }
    }

    internal static void Start()
    {
        if (methods == null) AssetRepository.OnBlockingLoadCompleted += AssetWait;
        methods = new Methods();
    }

    private static void AssetWait(TimeSpan duration)
    {
        long end = Stopwatch.GetTimestamp();
        methods?.Blocked(end - (long)(duration.TotalSeconds * Stopwatch.Frequency), end, false);
    }

    internal static void Hook(long start, long elapsed) => methods?.Blocked(start, start + elapsed, true);

    internal static void Finish(bool save)
    {
        var profile = methods;
        if (profile == null) return;
        methods = null;
        AssetRepository.OnBlockingLoadCompleted -= AssetWait;
        if (!save) return;
        try {
            using var output = new StreamWriter(Path.Combine(Path.GetDirectoryName(Trace), "initialization.local.log"));
            profile.Write(output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Cannot write initialization audit");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long Begin() => Audit ? BeginMethod() : inCallback ? 0 : Stopwatch.GetTimestamp();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long BeginMethod()
    {
        if (!Audit) return 0;
        long start = Stopwatch.GetTimestamp();
        methods?.Begin(start);
        return start;
    }

    // Additional probes never add keys to registration.local.log.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void EndMethod(long start, string label, object receiver)
    {
        if (Audit) Record(start, label, receiver);
    }

    private static void Record(long start, string label, object receiver)
    {
        if (methods is not { } profile) return;
        long end = Stopwatch.GetTimestamp();
        profile.End(start, end, label, receiver as Type ?? receiver?.GetType());
        profile.Probe(end);
    }

    public static void End(long start, string label)
    {
        if (start == 0) return;
        if (Audit) Record(start, label, null);
        Phase(start, label);
    }

    private static void Phase(long start, string label)
    {
        long ticks = Stopwatch.GetTimestamp() - start;
        if (phases == null) {
            if (ticks >= Stopwatch.Frequency / 100)
                FastLoad.Mark($"{label}: {ticks * 1000.0 / Stopwatch.Frequency:F1} ms");
            return;
        }
        var (count, sum) = phases.GetValueOrDefault(label);
        phases[label] = (count + 1, sum + ticks);
    }

    public static void EndInstance(long start, string label, object receiver)
    {
        if (!Audit) return;
        Record(start, label, receiver);
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (receiver is ModSystem && label.StartsWith("ModSystem.", StringComparison.Ordinal)) {
            FastLoad.Mark($"System {receiver.GetType().FullName}.{label[10..]}: {elapsed.TotalMilliseconds:F3} ms");
        }
        else {
            Phase(start, label);
            if (elapsed.TotalMilliseconds >= 10)
                FastLoad.Mark($"Slow callback {receiver.GetType().FullName}.{label}: {elapsed.TotalMilliseconds:F1} ms");
        }
    }

    public static void Callback(Action<Mod> load, Mod mod)
    {
        bool previous = inCallback;
        try {
            inCallback = true;
            if (Audit || FixedPack.Active() && mod.Name == "CalamityHunt") Measure(load, mod);
            else load(mod);
        }
        finally {
            inCallback = previous;
            HookBatch.Flush();
        }
    }

    private static void Measure(Action<Mod> load, Mod mod)
    {
        var measurements = Audit ? new Dictionary<string, (int Count, long Ticks)>() : null;
        TimeSpan waits = TimeSpan.Zero;
        void Blocked(TimeSpan duration) => waits += duration;
        phases = measurements;
        AssetRepository.OnBlockingLoadCompleted += Blocked;
        var start = Stopwatch.GetTimestamp();
        try { load(mod); }
        finally {
            AssetRepository.OnBlockingLoadCompleted -= Blocked;
            phases = null;
        }
        long end = Stopwatch.GetTimestamp();
        var elapsed = Stopwatch.GetElapsedTime(start, end);
        ResourcePlan.Record(mod, waits);
        if (!Audit) return;
        if (elapsed.TotalMilliseconds >= 10 || waits.TotalMilliseconds >= 1) {
            var text = new StringBuilder($"{mod.Name}: content callback {elapsed.TotalMilliseconds:F1} ms; blocking asset waits {waits.TotalMilliseconds:F1} ms");
            foreach (var (label, value) in measurements)
                text.Append($"; {label} x{value.Count}: {1000.0 * value.Ticks / Stopwatch.Frequency:F1} ms");
            FastLoad.Mark(text.ToString());
        }
        RegistrationTrace(mod, measurements);
        methods?.Probe(end);
    }

    private static void RegistrationTrace(Mod mod, Dictionary<string, (int Count, long Ticks)> measurements)
    {
        using var output = new StreamWriter(Trace, append: !first);
        first = false;
        output.WriteLine($"{mod.Name}:{string.Join(',', measurements.Keys)}");
        foreach (var item in mod.GetContent()) {
            var type = item.GetType();
            var api = type;
            while (api != null && api.Assembly != typeof(Mod).Assembly) api = api.BaseType;
            var id = api?.GetProperty("Type", BindingFlags.Instance | BindingFlags.Public);
            var number = id?.PropertyType == typeof(int) || id?.PropertyType == typeof(ushort) ? id.GetValue(item) : null;
            output.WriteLine($"{type.FullName}:{number}");
        }
    }
}
