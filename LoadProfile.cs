using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using ReLogic.Content;
using Terraria.ModLoader;

public static class LoadProfile
{
    [ThreadStatic] private static Dictionary<string, (int Count, long Ticks)> phases;
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    private static readonly string Trace = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "registration.local.log");
    private static bool first = true;

    [ThreadStatic] private static bool inCallback;
    internal static bool InCallback => inCallback;
    public static long Begin() => !inCallback || Audit ? Stopwatch.GetTimestamp() : 0;

    public static void End(long start, string label)
    {
        if (start == 0) return;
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
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (receiver is ModSystem && label.StartsWith("ModSystem.", StringComparison.Ordinal)) {
            FastLoad.Mark($"System {receiver.GetType().FullName}.{label[10..]}: {elapsed.TotalMilliseconds:F3} ms");
        }
        else {
            End(start, label);
            if (elapsed.TotalMilliseconds >= 10)
                FastLoad.Mark($"Slow callback {receiver.GetType().FullName}.{label}: {elapsed.TotalMilliseconds:F1} ms");
        }
    }

    public static void Callback(Action<Mod> load, Mod mod)
    {
        try {
            inCallback = true;
            if (Audit || FixedPack.Active() && mod.Name == "CalamityHunt") Measure(load, mod);
            else load(mod);
        }
        finally {
            inCallback = false;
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
        var start = Begin();
        try { load(mod); }
        finally {
            AssetRepository.OnBlockingLoadCompleted -= Blocked;
            phases = null;
        }
        var elapsed = Stopwatch.GetElapsedTime(start);
        ResourcePlan.Record(mod, waits);
        if (!Audit) return;
        if (elapsed.TotalMilliseconds >= 10 || waits.TotalMilliseconds >= 1) {
            var text = new StringBuilder($"{mod.Name}: content callback {elapsed.TotalMilliseconds:F1} ms; blocking asset waits {waits.TotalMilliseconds:F1} ms");
            foreach (var (label, value) in measurements)
                text.Append($"; {label} x{value.Count}: {1000.0 * value.Ticks / Stopwatch.Frequency:F1} ms");
            FastLoad.Mark(text.ToString());
        }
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
