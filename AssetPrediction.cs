using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework.Audio;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using ReLogic.Content.Readers;
using ReLogic.Content.Sources;
using ReLogic.Graphics;
using Terraria.ModLoader;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;

public sealed class AssetPrediction
{
    private const int MaxCount = 2048;
    private enum Kind : byte { Legacy, Texture, Sound, Shader, Font, DynamicFont }
    private readonly record struct Candidate(long Id, TmodFile.FileEntry Entry, Kind Type);
    private readonly ConcurrentDictionary<AssetRepository, (int Index, TmodFile File, IContentSource Source, AssetReaderCollection Readers)> owners = new();
    private readonly Dictionary<long, (int Rank, Kind Type)> previous = new();
    private readonly Dictionary<long, (long Wait, Kind Type)> observed = new();
    private readonly Dictionary<int, List<Candidate>> upcoming = new();
    private readonly HashSet<long> queued = new();
    private Task readAhead;
    private volatile bool stopped;
    internal static bool Reading => StartupCache.Current?.Prediction?.readAhead is { IsCompleted: false };
    [ThreadStatic] private static long waitStart;
    private long uploadTicks, queueTicks;
    private int uploads, plannedBytes;

    // The loading screen normally drains uploads only once per frame. Wake it
    // immediately for bursts of synchronous requests, within tML's 15 ms budget.
    private static readonly AutoResetEvent Pending = new(false);
    private static long lastWait;
    public static bool IsIdle(ConcurrentQueue<Action> queue) => StartupCache.Current != null && queue.IsEmpty;
    public static void Waiting() => Interlocked.Exchange(ref lastWait, waitStart = Stopwatch.GetTimestamp());
    public static void UploadQueued()
    {
        if (StartupCache.Current != null) Pending.Set();
    }

    // ReLogic publishes the same once-only continuation to the transfer queue
    // and the blocking waiter. Account for the winner, not a later no-op drain.
    public static Action UploadOnce(Action action, IAsset asset) =>
        StartupCache.Current?.Prediction is { } prediction && asset is Asset<Texture2D> or Asset<Effect> or Asset<SpriteFont> or Asset<DynamicSpriteFont>
            ? prediction.TimeUpload(action) : RunOnceAction.OnlyRunnableOnce(action);

    private Action TimeUpload(Action action)
    {
        long ready = Stopwatch.GetTimestamp();
        return () => {
            var run = Interlocked.Exchange(ref action, null);
            if (run == null) return;
            long start = Stopwatch.GetTimestamp();
            run();
            Interlocked.Add(ref uploadTicks, Stopwatch.GetTimestamp() - start);
            Interlocked.Add(ref queueTicks, start - ready);
            Interlocked.Increment(ref uploads);
        };
    }

    public static bool WaitForUpload(Func<bool> transfer, Stopwatch frame)
    {
        if (transfer()) return true;
        if (StartupCache.Current == null || Stopwatch.GetElapsedTime(Interlocked.Read(ref lastWait)).TotalMilliseconds > 32) return false;
        int remaining = 15 - (int)frame.ElapsedMilliseconds;
        if (remaining <= 0 || !Pending.WaitOne(remaining)) return false;
        // A vanilla request can also be the dependency blocking the loader.
        Terraria.Main.Assets?.TransferCompletedAssets();
        return true;
    }

    internal AssetPrediction(StartupCache cache)
    {
        byte[] data = cache.Read("requests", MaxCount * sizeof(long));
        if (data == null || data.Length % sizeof(long) != 0) return;
        // Preserve the ordered Int64 ID file. Bind the optional type vector to
        // that exact ordering: XNB does not identify its type by extension.
        byte[] kinds = cache.Read("requests.linked", MaxCount + 32);
        bool typed = kinds?.Length == data.Length / sizeof(long) + 32 && kinds.AsSpan(0, 32).SequenceEqual(SHA256.HashData(data));
        int rank = 0;
        foreach (long id in MemoryMarshal.Cast<byte, long>(data)) {
            previous.TryAdd(id, (rank, typed ? (Kind)kinds[32 + rank] : Kind.Legacy));
            rank++;
        }
    }

    internal void Start(StartupCache cache)
    {
        if (previous.Count == 0 || Terraria.Main.dedServ) return;
        var files = cache.Files.ToArray();
        var warm = Select(files, cache.AssetBudget);
        if (cache.ReserveImages(warm))
            readAhead = Task.Run(() => Warm(cache, files, warm));
    }

    // Allocate before any mod's PrepareAssets. A low-wait early mod cannot
    // exhaust the budget before a high-wait late mod gets its repository.
    private List<(long Id, TmodFile.FileEntry Entry)> Select(TmodFile[] files, int budget)
    {
        var warm = new List<(long, TmodFile.FileEntry)>();
        foreach (var (id, hint) in previous) {
            int index = (int)(id >> 32);
            if ((uint)index >= files.Length || AssetIndex.AtOffset(files[index], (int)id) is not { Length: > 0 and <= StartupCache.MaxAssetSize } entry) continue;
            // Charge decoded data, not just the archive's compressed length.
            // Encoded formats have variable expansion; these are estimates.
            int factor = Path.GetExtension(entry.Name) switch {
                ".rawimg" when hint.Type is Kind.Texture or Kind.Legacy && entry.Length >= 12 => 1,
                ".png" when hint.Type == Kind.Texture => 8,
                ".wav" when hint.Type == Kind.Sound => 2,
                ".ogg" or ".mp3" when hint.Type == Kind.Sound => 32,
                ".fxc" when hint.Type == Kind.Shader => 3,
                ".xnb" when hint.Type is Kind.Texture or Kind.Shader or Kind.Font or Kind.DynamicFont => 8,
                _ => 0
            };
            int cost = entry.Length * factor + 12;
            if (factor == 0 || cost > budget - plannedBytes) continue;
            plannedBytes += cost;
            if (!upcoming.TryGetValue(index, out var entries)) upcoming.Add(index, entries = new());
            entries.Add(new Candidate(id, entry, hint.Type == Kind.Legacy ? Kind.Texture : hint.Type));
            if (factor == 1 && entry.IsCompressed) warm.Add((id, entry));
        }
        return warm;
    }

    private void Warm(StartupCache cache, TmodFile[] files, List<(long Id, TmodFile.FileEntry Entry)> warm)
    {
        // Never borrow the loader's non-atomic Open refcount or shared cursor.
        // Bound independent archive lifetimes even for interleaved priorities.
        var open = new Dictionary<int, (TmodFile Copy, IDisposable Lease)>();
        try {
            foreach (var (id, entry) in warm) {
                if (stopped) return;
                if (!cache.NeedsImage(entry, id)) continue;
                int index = (int)(id >> 32);
                var file = files[index];
                try {
                    if (!open.TryGetValue(index, out var archive)) {
                        if (open.Count == 8) {
                            var first = open.First();
                            first.Value.Lease.Dispose();
                            open.Remove(first.Key);
                        }
                        using var pin = File.OpenRead(file.path);
                        var copy = Startup.ReadCurrent(pin);
                        if (copy == null || !copy.Hash.AsSpan().SequenceEqual(file.Hash)) continue;
                        open.Add(index, archive = (copy, copy.Open()));
                    }
                    cache.WarmImage(archive.Copy, entry, id);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
                    FastLoad.Mark($"Texture preparation deferred for {file.Name}: {ex.GetType().Name}");
                }
            }
        }
        finally { foreach (var archive in open.Values) archive.Lease.Dispose(); }
    }

    internal void Stop()
    {
        stopped = true;
        readAhead?.GetAwaiter().GetResult();
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_readers")]
    private static extern ref AssetReaderCollection Readers(AssetRepository repository);
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get__sources")]
    private static extern IContentSource[] Sources(AssetRepository repository);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "file")]
    private static extern ref TmodFile Archive(TModContentSource source);

    private static bool Supports(AssetReaderCollection readers, string extension, Kind kind)
    {
        if (extension == null || !readers.TryGetReader(extension, out var reader)) return false;
        var type = reader.GetType();
        return (extension, kind) switch {
            (".rawimg", Kind.Texture) => type == typeof(RawImgReader),
            (".png", Kind.Texture) => type == typeof(PngReader),
            (".ogg", Kind.Sound) => type == typeof(OggReader),
            (".wav", Kind.Sound) => type == typeof(WavReader),
            (".mp3", Kind.Sound) => type == typeof(MP3Reader),
            (".fxc", Kind.Shader) => type == typeof(FxcReader),
            (".xnb", _) when type == typeof(XnbReader) => kind switch {
                Kind.Texture => XnbReader.LoadOnMainThread<Texture2D>.Value,
                Kind.Shader => XnbReader.LoadOnMainThread<Effect>.Value,
                Kind.Font => XnbReader.LoadOnMainThread<SpriteFont>.Value,
                Kind.DynamicFont => XnbReader.LoadOnMainThread<DynamicSpriteFont>.Value,
                _ => false
            },
            _ => false
        };
    }

    internal void Prepare(Mod mod, TmodFile file, int index)
    {
        var assets = mod.Assets;
        var source = mod.RootContentSource;
        if (source?.GetType() != typeof(TModContentSource) || Archive((TModContentSource)source) != file ||
            Sources(assets) is not [var only] || !ReferenceEquals(only, source) || Readers(assets) is not { } readers) return;
        owners.TryAdd(assets, (index, file, source, readers));
        if (!upcoming.Remove(index, out var entries)) return;
        // AudioReplay and presentation-specific requests run before this hook.
        var existing = assets.TotalAssets == 0 ? null : assets.GetLoadedAssets().Select(asset => asset.Name).ToHashSet();
        foreach (var (id, entry, kind) in entries) {
            string extension = Path.GetExtension(entry.Name);
            string path = entry.Name[..^extension.Length];
            if (Presentation.Defer(mod.Name, path) || !Supports(readers, extension, kind)) continue;
            string name = AssetPathHelper.CleanPath(path);
            if (source.GetExtension(name) != extension || source.Rejections.IsRejected(name) || existing?.Contains(name) == true) continue;
            switch (kind) {
                case Kind.Texture: assets.Request<Texture2D>(name, AssetRequestMode.AsyncLoad); break;
                case Kind.Sound: assets.Request<SoundEffect>(name, AssetRequestMode.AsyncLoad); break;
                case Kind.Shader: assets.Request<Effect>(name, AssetRequestMode.AsyncLoad); break;
                case Kind.Font: assets.Request<SpriteFont>(name, AssetRequestMode.AsyncLoad); break;
                case Kind.DynamicFont: assets.Request<DynamicSpriteFont>(name, AssetRequestMode.AsyncLoad); break;
            }
            queued.Add(id);
        }
    }

    // A completed prediction is retained only if the mod really requests it.
    public static void Blocked(AssetRepository repository, IAsset asset) =>
        Observe(repository, asset, Stopwatch.GetTimestamp() - waitStart);

    public static void Requested(AssetRepository repository, IAsset asset) => Observe(repository, asset, 0);

    public static long StartLoad(AssetRequestMode mode) => mode == AssetRequestMode.ImmediateLoad && StartupCache.Current != null
        ? Stopwatch.GetTimestamp() : 0;

    public static void Loaded(AssetRepository repository, IAsset asset, long started)
    {
        // Main-thread immediate loads can finish inline, before SafelyWaitForLoad.
        if (started != 0 && asset.IsLoaded) Observe(repository, asset, Stopwatch.GetTimestamp() - started);
    }

    private static void Observe(AssetRepository repository, IAsset asset, long elapsed)
    {
        var prediction = StartupCache.Current?.Prediction;
        if (prediction == null || !asset.IsLoaded || !prediction.owners.TryGetValue(repository, out var owner) ||
            !ReferenceEquals(owner.Source, asset.Source)) return;
        Kind? kind = asset switch {
            Asset<Texture2D> => Kind.Texture, Asset<SoundEffect> => Kind.Sound, Asset<Effect> => Kind.Shader,
            Asset<SpriteFont> => Kind.Font, Asset<DynamicSpriteFont> => Kind.DynamicFont, _ => null
        };
        if (kind == null) return;
        string extension = owner.Source.GetExtension(asset.Name);
        if (!Supports(owner.Readers, extension, kind.Value) || !AssetIndex.Entries(owner.File).TryGetValue(
            asset.Name.Replace('\\', '/') + extension, out var entry)) return;
        long id = ((long)owner.Index << 32) | (uint)entry.Offset;
        lock (prediction.observed) {
            prediction.observed.TryGetValue(id, out var prior);
            prediction.observed[id] = (prior.Wait + elapsed, kind.Value);
        }
    }

    internal void Finish(StartupCache cache)
    {
        long[] order;
        int missed = 0, hits = 0;
        long missedTicks = 0;
        lock (observed) {
            // Rank the whole pack before truncation, including late requests.
            order = observed.OrderByDescending(e => e.Value.Wait)
                .ThenBy(e => previous.TryGetValue(e.Key, out var prior) ? prior.Rank : int.MaxValue)
                .Take(MaxCount).Select(e => e.Key).ToArray();
            foreach (var (id, item) in observed) {
                if (queued.Contains(id)) hits++;
                else if (item.Wait > 0) { missed++; missedTicks += item.Wait; }
            }
            if (!order.SequenceEqual(previous.Keys) || order.Any(id => previous[id].Type != observed[id].Type)) {
                var data = MemoryMarshal.AsBytes(order.AsSpan());
                var kinds = new byte[32 + order.Length];
                SHA256.HashData(data, kinds);
                for (int i = 0; i < order.Length; i++) kinds[32 + i] = (byte)observed[order[i]].Type;
                cache.Save("requests.linked", kinds);
                cache.Save("requests", data);
            }
        }
        double ms = 1000.0 / Stopwatch.Frequency;
        FastLoad.Mark($"Asset prediction: {queued.Count} queued, {hits} repeated requests, {order.Length} learned, {missed} misses ({missedTicks * ms:F1} ms), {plannedBytes >> 20}/{cache.AssetBudget >> 20} MiB planned");
        FastLoad.Mark($"Asset timings (summed): {cache.InflateTicks * ms:F1} ms texture read/decompression, {uploads} graphics continuations, {queueTicks * ms:F1} ms queued, {uploadTicks * ms:F1} ms main-thread upload");
    }
}
