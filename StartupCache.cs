using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Terraria.ModLoader.Core;

// One replaceable generation per installation. Only data, never executable code.
public sealed class StartupCache
{
    public static StartupCache Current { get; private set; }
    private static readonly string Root = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "StartupCache");
    // Physical availability and the GC's process/container limit can differ.
    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct MemoryStatus
    {
        [FieldOffset(0)] public int Size;
        [FieldOffset(16)] public long AvailablePhysical;
    }
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    private static int MemoryBudget()
    {
        var info = GC.GetGCMemoryInfo();
        long available = info.TotalAvailableMemoryBytes - GC.GetTotalMemory(false);
        var status = new MemoryStatus { Size = 64 };
        if (OperatingSystem.IsWindows() && GlobalMemoryStatusEx(ref status)) available = Math.Min(available, status.AvailablePhysical);
        else if (info.MemoryLoadBytes > 0) available = Math.Min(available, info.HighMemoryLoadThresholdBytes - info.MemoryLoadBytes);
        // Allow room for decoded assets alongside the retained image cache.
        return (int)Math.Clamp(available / 32, 0, 256 << 20);
    }

    internal const int MaxAssetSize = 32 << 20;
    internal readonly int AssetBudget;
    internal long InflateTicks;
    private readonly HashSet<long> reserved = new();
    private readonly string folder;
    private readonly Snapshot snapshot;
    public static void BeginRead()
    {
        Snapshot.Begin(Root);
        if (!FixedPack.Collectible()) PrepareImages();
    }

    private static Task imageWrite;
    private static readonly CancellationTokenSource exiting = new();

    static StartupCache()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) => {
            exiting.Cancel();
            Volatile.Read(ref imageWrite)?.GetAwaiter().GetResult();
        };
    }

    // A second load must not consume the previous generation or race its rename.
    // On the first load there is no writer, and no wait at the menu barrier.
    private static void JoinImages() => Interlocked.Exchange(ref imageWrite, null)?.GetAwaiter().GetResult();

    // Validate during graphics startup but bind only after checking the pack key.
    private static Task<(byte[] Key, byte[] Data)> pendingImages;
    private static void PrepareImages()
    {
        pendingImages ??= Task.Run(() => {
            JoinImages();
            var path = Path.Combine(Root, "textures");
            if (!File.Exists(path)) return default;
            try {
                using var file = File.OpenRead(path);
                if (file.Length < 64 || file.Length > MemoryBudget() + 64L) return default;
                var key = new byte[32];
                file.ReadExactly(key);
                var data = ReadPayload(file);
                return (key, data);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
        });
    }
    private readonly byte[] key;
    private readonly Dictionary<TmodFile, int> ids = new();
    internal IEnumerable<TmodFile> Files => ids.Keys;
    internal readonly bool HasDiscovery;
    private readonly ConcurrentDictionary<long, ArraySegment<byte>> images = new();
    private int bytes, hits, indexes, dirty;
    internal readonly AssetPrediction Prediction;
    internal CriticalPath.Registration Registration;
    public HookPreparation Hooks { get; private set; }
    public static void Predict(Terraria.ModLoader.Mod mod)
    {
        var cache = Current;
        if (cache?.Prediction == null || Terraria.Main.dedServ) return;
        if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(mod.Code) is not { } context || context == System.Runtime.Loader.AssemblyLoadContext.Default) return;
        var file = Loading.FileOf(context);
        int index = cache.ids[file];
        cache.Registration?.Visit(index);
        AssetIndex.Bind(mod.RootContentSource, file);
        Presentation.Prepare(mod);
        AudioReplay.Bind(mod, file, cache);
        ResourcePlan.Bind(mod, file, cache);
        cache.Prediction.Prepare(mod, file, index);
    }
    public int TextureHits => hits;
    public int IndexHits => indexes;

    public static void Start(TmodFile[] files, bool offline = false)
    {
        Registrar.Reset();
        FastLoad.ResetProgress();
        PackIndex.Restored = PackIndex.Indexed = 0;
        Current = new StartupCache(Root, files, offline);
        if (!offline && LoadProfile.Audit) LoadProfile.Start();
        if (!offline) {
            if (FixedPack.Active() && files.Length > 1 && Environment.ProcessorCount >= 4)
                Current.Registration = new CriticalPath.Registration(Current, files.Length);
            Current.Hooks = new HookPreparation(Current);
            WorldEntry.Prepare(Current, Current.key);
            Current.Prediction.Start(Current);
        }
    }
    public static void Reset()
    {
        WorldEntry.ResetGraphics();
        var cache = Current;
        if (LoadProfile.Audit) LoadProfile.Finish(save: false);
        Stop(cache);
        cache?.snapshot?.Dispose();
    }

    private static void Stop(StartupCache cache)
    {
        TempestPlan.Stop();
        Current = null;
        FastLoad.ResetProgress();
        ArrayPreparation.Reset();
        AudioReplay.Finish();
        FargoRegistration.Clear();
        MusicBooks.Finish();
        cache?.Registration?.Stop();
        cache?.Prediction?.Stop();
        cache?.Hooks?.Dispose();
    }

    public StartupCache(string folder, TmodFile[] files, bool offline = false)
    {
        this.folder = folder;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(typeof(StartupCache).Module.ModuleVersionId.ToByteArray());
        hash.AppendData(typeof(TmodFile).Module.ModuleVersionId.ToByteArray());
        foreach (var file in files) {
            ids.Add(file, ids.Count);
            if (file.Name == DiscoveryIndex.Name) HasDiscovery = true;
            hash.AppendData(file.Hash);
        }
        key = hash.GetHashAndReset();
        if (!offline) {
            snapshot = Snapshot.Acquire();
            AssetBudget = MemoryBudget();
            ReadImages();
            Prediction = new AssetPrediction(this);
        }
    }

    private static byte[] ReadPayload(FileStream file)
    {
        Span<byte> checksum = stackalloc byte[32];
        file.ReadExactly(checksum);
        var data = GC.AllocateUninitializedArray<byte>((int)file.Length - 64);
        file.ReadExactly(data);
        return checksum.SequenceEqual(SHA256.HashData(data)) ? data : null;
    }

    internal Stream OpenSection(string name, int max, byte[] artifactKey)
    {
        var stream = snapshot?.Open(name, max, artifactKey ?? key);
        if (stream != null) return stream;
        return ReadFile(name, max, artifactKey) is { } data ? new MemoryStream(data, false) : null;
    }

    internal byte[] Read(string name, int max, byte[] artifactKey = null) =>
        snapshot?.Find(name, max, artifactKey ?? key) ?? ReadFile(name, max, artifactKey);

    internal byte[] ReadEntryPlan(string name, int max) => ReadFile(name, max, null, includeInSnapshot: false);

    private byte[] ReadFile(string name, int max, byte[] artifactKey, bool includeInSnapshot = true)
    {
        string path = Path.Combine(folder, name);
        if (!File.Exists(path)) return null;
        try {
            using var file = File.OpenRead(path);
            if (file.Length < 64 || file.Length > max + 64L) return null;
            Span<byte> header = stackalloc byte[32];
            file.ReadExactly(header);
            if (!header.SequenceEqual(artifactKey ?? key)) return null;
            var data = ReadPayload(file);
            if (data == null) return null;
            if (includeInSnapshot) snapshot?.Keep(name, artifactKey ?? key, data);
            return data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Startup cache unavailable; using original mod files.");
            return null;
        }
    }

    internal void Save(string name, ReadOnlySpan<byte> data, byte[] artifactKey = null) => Write(folder, name, data, artifactKey ?? key);

    internal static void SaveEntry(string name, ReadOnlySpan<byte> data, byte[] key) => Write(Root, name, data, key);

    private static void Write(string folder, string name, ReadOnlySpan<byte> data, byte[] key)
    {
        var path = Path.Combine(folder, name);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try {
            Directory.CreateDirectory(folder);
            try {
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write)) {
                    output.Write(key);
                    output.Write(SHA256.HashData(data));
                    output.Write(data);
                }
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Startup cache not writable; continuing without persistence.");
        }
    }

    // Only classify types admitted by this run's dependency checks. Persist their
    // module-local identities, never objects, constructors or live config values.
    public byte[] Classify(TmodFile file, Type[] types, byte[] artifactKey, Func<Type> hookType)
    {
        var slot = Forge.Slot(file) + ".types";
        var data = Read(slot, types.Length * 5, artifactKey);
        if (data?.Length == types.Length * 5) {
            int i = 0;
            while (i < types.Length && data[i * 5 + 4] <= 63 &&
                BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i * 5)) == types[i].MetadataToken) i++;
            if (i == types.Length) {
                Interlocked.Increment(ref indexes);
                return data;
            }
        }
        data = new byte[types.Length * 5];
        var hook = hookType();
        for (int i = 0; i < types.Length; i++) {
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * 5), types[i].MetadataToken);
            data[i * 5 + 4] = Forge.Describe(types[i], hook);
        }
        Save(slot, data, artifactKey);
        return data;
    }

    private void ReadImages()
    {
        var early = folder == Root ? Interlocked.Exchange(ref pendingImages, null) : null;
        byte[] data;
        if (early == null) {
            if (folder == Root) JoinImages();
            data = Read("textures", AssetBudget);
        }
        else {
            var prepared = early.GetAwaiter().GetResult();
            if (prepared.Data == null || prepared.Data.Length > AssetBudget || !key.AsSpan().SequenceEqual(prepared.Key)) return;
            data = prepared.Data;
        }
        if (data == null) return;
        for (int pos = 0; pos < data.Length;) {
            if (data.Length - pos < 12) { images.Clear(); return; }
            long id = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(pos));
            int length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(pos + 8));
            pos += 12;
            if (length < 12 || length > data.Length - pos) { images.Clear(); return; }
            images[id] = new ArraySegment<byte>(data, pos, length);
            pos += length;
        }
        bytes = data.Length;
    }

    public static Stream Open(TmodFile file, TmodFile.FileEntry entry, bool independent)
    {
        var cache = Current;
        if (cache != null && FixedPack.Active() && (entry.Name.EndsWith(".ogg", StringComparison.Ordinal) || entry.Name.EndsWith(".wav", StringComparison.Ordinal)))
            return AudioReplay.Track(file, entry, file.GetStream(entry, independent));
        if (cache == null || !independent || !file.IsOpen || !entry.IsCompressed ||
            entry.Length is < 12 or > MaxAssetSize || !entry.Name.EndsWith(".rawimg", StringComparison.Ordinal) ||
            !cache.ids.TryGetValue(file, out int index)) return file.GetStream(entry, independent);
        return cache.Image(file, entry, ((long)index << 32) | (uint)entry.Offset);
    }

    internal bool ReserveImages(List<(long Id, TmodFile.FileEntry Entry)> warm)
    {
        // All historical segments share one byte[]. Drop it as a unit only if
        // stale entries would displace one of this run's higher-priority images.
        int needed = 0;
        foreach (var (id, entry) in warm)
            if (!images.TryGetValue(id, out var old) || old.Count != entry.Length) needed += entry.Length + 12;
        if (needed == 0) return false;
        if (needed > AssetBudget - bytes) {
            images.Clear();
            bytes = 0;
            dirty = 1;
        }
        foreach (var (id, entry) in warm) {
            if (images.TryGetValue(id, out var old)) {
                if (old.Count == entry.Length) continue;
                images.TryRemove(id, out _);
            }
            reserved.Add(id);
            bytes += entry.Length + 12;
        }
        return true;
    }

    internal bool NeedsImage(TmodFile.FileEntry entry, long id) => reserved.Contains(id) && !images.ContainsKey(id);

    internal void WarmImage(TmodFile file, TmodFile.FileEntry entry, long id)
    {
        if (NeedsImage(entry, id)) Image(file, entry, id).Dispose();
    }

    private Stream Image(TmodFile file, TmodFile.FileEntry entry, long id)
    {
        if (images.TryGetValue(id, out var data) && data.Count == entry.Length) {
            Interlocked.Increment(ref hits);
            return new MemoryStream(data.Array, data.Offset, data.Count, writable: false);
        }
        int cost = reserved.Contains(id) ? 0 : entry.Length + 12;
        if (cost != 0 && Interlocked.Add(ref bytes, cost) > AssetBudget) {
            Interlocked.Add(ref bytes, -cost);
            return file.GetStream(entry, true);
        }
        try {
            using var input = file.GetStream(entry, true);
            long start = System.Diagnostics.Stopwatch.GetTimestamp();
            var raw = Loading.ReadEntry(input, entry.Length);
            Interlocked.Add(ref InflateTicks, System.Diagnostics.Stopwatch.GetTimestamp() - start);
            if (images.TryAdd(id, new ArraySegment<byte>(raw))) {
                cost = 0;
                Interlocked.Exchange(ref dirty, 1);
            }
            return new MemoryStream(raw, writable: false);
        }
        finally { if (cost != 0) Interlocked.Add(ref bytes, -cost); }
    }

    private void QueueImages()
    {
        // The byte segments are immutable. Do not retain the cache (and all its mod
        // objects) while the background worker drains them to disk.
        var segments = images.ToArray();
        var directory = folder;
        var identity = key;
        Volatile.Write(ref imageWrite, Task.Run(() => WriteImages(directory, identity, segments, exiting.Token)));
    }

    internal static void WriteImages(string directory, byte[] identity, KeyValuePair<long, ArraySegment<byte>>[] segments, CancellationToken token)
    {
        string path = Path.Combine(directory, "textures");
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try {
            Directory.CreateDirectory(directory);
            try {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536)) {
                    file.Write(identity);
                    file.Position = 64;
                    using var checksum = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    Span<byte> header = stackalloc byte[12];
                    foreach (var (id, image) in segments) {
                        if (token.IsCancellationRequested) return;
                        BinaryPrimitives.WriteInt64LittleEndian(header, id);
                        BinaryPrimitives.WriteInt32LittleEndian(header[8..], image.Count);
                        checksum.AppendData(header);
                        file.Write(header);
                        checksum.AppendData(image.AsSpan());
                        file.Write(image.AsSpan());
                    }
                    file.Position = 32;
                    file.Write(checksum.GetHashAndReset());
                }
                if (!token.IsCancellationRequested) File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Cannot save prepared textures; continuing without an updated texture cache.");
        }
    }

    public static void Finish()
    {
        var cache = Current;
        using var mapped = cache?.snapshot;
        // A repair rebuilds a live chain, which still needs the current plans.
        if (cache != null) HookCompiler.Finish(cache);
        Stop(cache);
        if (cache == null) return;
        if (LoadProfile.Audit) LoadProfile.Finish(save: true);
        ItemTemplates.Finish();
        Replay.Finish(cache);
        Registrar.Remember(cache);
        GlobalPlan.Finish();
        Ingredients.Clear();
        ContentDatabase.Finish();
        if (FixedPack.Active() && !Terraria.Main.dedServ && Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0) {
            var page = Terraria.Main.BestiaryUI;
            bool deferred = !page.Children.Any();
            page.Initialize();
            if (!page.Children.Any()) throw new InvalidOperationException("Bestiary page failed to initialize");
            FastLoad.Mark(deferred ? "Deferred bestiary controls verified" : "Bestiary previously opened by mod");
        }
        cache.Registration?.Finish();
        cache.Hooks?.Finish(cache);
        try { cache.snapshot?.Finish(cache.folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Cannot persist startup snapshot; using individual artifacts.");
        }
        cache.Prediction?.Finish(cache);
        HookPlan.Finish();
        if (cache.dirty != 0) cache.QueueImages();
        FastLoad.Mark($"Startup reuse: {cache.indexes}/{cache.ids.Count} type indexes, {cache.hits} texture reads, {cache.images.Count} prepared textures");
        FastLoad.Mark($"Direct registrations: {Registrar.Count}");
        FastLoad.Mark($"Manifest: {PackIndex.Restored} assemblies, {PackIndex.Indexed} method selections");
        WorldEntry.WatchMenu();
    }
}
