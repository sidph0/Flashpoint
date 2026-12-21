using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria.ModLoader;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;

public sealed class AssetPrediction
{
    private const int MaxCount = 2048;
    private const int Budget = 96 * 1024 * 1024;
    private readonly ConcurrentDictionary<AssetRepository, int> owners = new();
    private readonly HashSet<long> previous = new();
    private readonly HashSet<(int, string)> observed = new();
    private readonly HashSet<long> queued = new();
    private int bytes;

    internal AssetPrediction(StartupCache cache)
    {
        byte[] data = cache.Read("requests", MaxCount * sizeof(long));
        if (data == null || data.Length % sizeof(long) != 0) return;
        foreach (long id in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, long>(data)) previous.Add(id);
    }

    // Never request a path from a file on disk. A matching packed offset must
    // identify an actual texture in the currently selected mod's content source.
    internal void Prepare(Mod mod, TmodFile file, int index)
    {
        if (mod.RootContentSource is not TModContentSource) return;
        var assets = mod.Assets;
        if (previous.Count != 0) {
            foreach (var entry in file) {
                long id = ((long)index << 32) | (uint)entry.Offset;
                if (!previous.Contains(id) || !Eligible(entry) || entry.Length > Budget - bytes) continue;
                string path = entry.Name[..^7];
                assets.Request<Texture2D>(path, AssetRequestMode.AsyncLoad);
                queued.Add(id);
                bytes += entry.Length;
            }
        }
        owners.TryAdd(assets, index);
    }

    private static bool Eligible(TmodFile.FileEntry entry) => entry.Length is >= 12 and <= 4194304 &&
        entry.Name.EndsWith(".rawimg", StringComparison.Ordinal);

    // Only successful immediate requests train the following run. An async
    // prefetch alone cannot keep an obsolete prediction alive.
    public static void Requested(AssetRepository repository, IAsset asset)
    {
        var cache = StartupCache.Current;
        if (cache?.Prediction == null || asset is not Asset<Texture2D> || !asset.IsLoaded) return;
        var prediction = cache.Prediction;
        if (!prediction.owners.TryGetValue(repository, out var index)) return;
        lock (prediction.observed) {
            if (prediction.observed.Count < MaxCount)
                prediction.observed.Add((index, asset.Name.Replace('\\', '/') + ".rawimg"));
        }
    }

    internal void Finish(StartupCache cache, Dictionary<TmodFile, int> files)
    {
        int hits = 0, reused = 0;
        using var output = new MemoryStream();
        using var writer = new BinaryWriter(output);
        lock (observed) {
            foreach (var (file, index) in files) {
                foreach (var entry in file) {
                    if (!Eligible(entry) || !observed.Contains((index, entry.Name))) continue;
                    long id = ((long)index << 32) | (uint)entry.Offset;
                    writer.Write(id);
                    if (previous.Contains(id)) reused++;
                    if (queued.Contains(id)) hits++;
                }
            }
        }
        if (reused != previous.Count || output.Length != previous.Count * sizeof(long))
            cache.Save("requests", output.GetBuffer().AsSpan(0, (int)output.Length));
        FastLoad.Mark($"Texture prediction: {queued.Count} queued, {hits} repeated requests, {output.Length / 8} learned");
    }
}
