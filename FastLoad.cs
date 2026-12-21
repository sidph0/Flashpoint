using System;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using log4net;
using Terraria.ModLoader;

public static class FastLoad
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(Mod).Assembly, "Flashpoint");

    public static void Mark(string phase) => Log.Info(phase);

    public static void LoadContent(Action<Mod> load, Mod mod)
    {
        long start = Stopwatch.GetTimestamp();
        load(mod);
        var elapsed = Stopwatch.GetElapsedTime(start);
        if (elapsed.TotalMilliseconds >= 100)
            Log.Info($"{mod.Name}: content callback {elapsed.TotalMilliseconds:F0} ms");
    }

    // tML already materializes this array and supplies its own per-method error collector.
    public static async Task Prepare(MethodBase[] methods, Action<MethodBase> compile, CancellationToken token)
    {
        if (methods.Length == 0) return;
        long start = Stopwatch.GetTimestamp();
        const int batch = 8;
        await Parallel.ForAsync(0, (methods.Length - 1) / batch + 1, token, (index, cancel) => {
            int end = Math.Min(methods.Length, (index + 1) * batch);
            for (int i = index * batch; i < end; i++) {
                cancel.ThrowIfCancellationRequested();
                compile(methods[i]);
            }
            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        var elapsed = Stopwatch.GetElapsedTime(start);
        if (elapsed.TotalMilliseconds >= 100)
            Log.Info($"{methods[0].Module.Assembly.GetName().Name}: JIT batch {methods.Length} methods in {elapsed.TotalMilliseconds:F0} ms");
    }
}
