using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Terraria.ID;
using Terraria.ModLoader;

public static class ArrayPreparation
{
    private static Task<bool[][]> pending;
    private static volatile bool active;

    internal static void Start()
    {
        active = true;
        int tiles = Registrar.TileForecast;
        if (tiles > 0 && StartupCache.Current is { } cache)
            Queue(TileID.Count + tiles, cache.AssetBudget);
    }

    private static void Queue(int size, int budget)
    {
        // Include row headers, alignment and outer references. Never speculate a
        // quadratic allocation beyond the available headroom or 16 MiB.
        if (size <= 0 || size * (size + 40L) + 24 > Math.Min(budget, 16 << 20)) return;
        pending = Task.Run(() => {
            var rows = new bool[size][];
            for (int i = 0; i < size; i++) rows[i] = new bool[size];
            return rows;
        });
    }

    internal static void Reset()
    {
        active = false;
        pending = null;
    }

    // The outer Array.Resize and every intervening write have already run.
    // Only fresh storage crosses threads; copy the live prefix at publication.
    public static bool TryResizeMerge(bool[][] merge, int size, bool unloading)
    {
        var job = Interlocked.Exchange(ref pending, null);
        if (unloading || job?.IsCompletedSuccessfully != true || job.Result.Length != size || merge?.Length != size ||
            PackPrograms.Hooked(typeof(TileLoader).GetMethod("ResizeArrays", BindingFlags.Static | BindingFlags.NonPublic)) ||
            PackPrograms.Hooked(typeof(Array).GetMethod(nameof(Array.Resize)).MakeGenericMethod(typeof(bool)))) return false;

        var rows = job.Result;
        for (int i = 0; i < size; i++) {
            var live = merge[i];
            if (live != null) {
                if (live.Length == size) continue;
                live.AsSpan(0, Math.Min(size, live.Length)).CopyTo(rows[i]);
            }
            merge[i] = rows[i];
        }
        return true;
    }

    // SetFactory may return recycled (even differently sized) buffers. Fill
    // exactly the returned buffer, then let the original sparse writes run.
    public static bool TryFill<T>(T[] buffer, T value, RuntimeMethodHandle owner) where T : struct
    {
        if (!active || buffer == null || PackPrograms.Hooked((MethodInfo)MethodBase.GetMethodFromHandle(owner))) return false;
        buffer.AsSpan().Fill(value);
        return true;
    }
}
