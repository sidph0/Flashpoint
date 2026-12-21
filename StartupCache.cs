using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading;
using Terraria.ModLoader.Core;

// One replaceable generation per installation. Only data, never executable code.
public sealed class StartupCache
{
    public static StartupCache Current { get; private set; }
    private static readonly string Root = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "StartupCache");
    private const int MaxAssets = 128 * 1024 * 1024;
    private readonly string folder;
    private readonly Snapshot snapshot;
    public static void BeginRead() => Snapshot.Begin(Root);
    private readonly byte[] key;
    private readonly Dictionary<TmodFile, int> ids = new();
    internal IEnumerable<TmodFile> Files => ids.Keys;
    private readonly ConcurrentDictionary<long, ArraySegment<byte>> images = new();
    private int bytes, hits, indexes, dirty;
    internal readonly AssetPrediction Prediction;
    public HookPreparation Hooks { get; private set; }
    public static void Predict(Terraria.ModLoader.Mod mod)
    {
        var cache = Current;
        if (cache?.Prediction == null || Terraria.Main.dedServ) return;
        if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(mod.Code) is not { } context || context == System.Runtime.Loader.AssemblyLoadContext.Default) return;
        var file = Loading.FileOf(context);
        AssetIndex.Bind(mod.RootContentSource, file);
        Presentation.Prepare(mod);
        AudioReplay.Bind(mod, file, cache);
        ResourcePlan.Bind(mod, file, cache);
        cache.Prediction.Prepare(mod, file, cache.ids[file]);
    }
    public int TextureHits => hits;
    public int IndexHits => indexes;

    public static void Start(TmodFile[] files, bool offline = false)
    {
        Registrar.Reset();
        PackIndex.Restored = PackIndex.Indexed = 0;
        Current = new StartupCache(Root, files, offline);
        if (!offline) Current.Hooks = new HookPreparation(Current);
    }
    public static void Reset()
    {
        var cache = Current;
        Current = null;
        AudioReplay.Finish();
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
            hash.AppendData(file.Hash);
        }
        key = hash.GetHashAndReset();
        if (!offline) {
            snapshot = Snapshot.Acquire();
            ReadImages();
            Prediction = new AssetPrediction(this);
        }
    }

    internal byte[] Read(string name, int max, byte[] artifactKey = null)
    {
        if (snapshot?.Find(name, max, artifactKey ?? key) is { } saved) return saved;
        string path = Path.Combine(folder, name);
        if (!File.Exists(path)) return null;
        try {
            using var file = File.OpenRead(path);
            if (file.Length < 64 || file.Length > max + 64L) return null;
            Span<byte> header = stackalloc byte[64];
            file.ReadExactly(header);
            if (!header[..32].SequenceEqual(artifactKey ?? key)) return null;
            byte[] data = GC.AllocateUninitializedArray<byte>((int)file.Length - 64);
            file.ReadExactly(data);
            if (!header[32..].SequenceEqual(SHA256.HashData(data))) return null;
            snapshot?.Keep(name, artifactKey ?? key, data);
            return data;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Startup cache unavailable; using original mod files.");
            return null;
        }
    }

    internal void Save(string name, ReadOnlySpan<byte> data, byte[] artifactKey = null)
    {
        var path = Path.Combine(folder, name);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try {
            Directory.CreateDirectory(folder);
            try {
                using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write)) {
                    output.Write(artifactKey ?? key);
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
        byte[] data = Read("textures", MaxAssets);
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
            entry.Length is < 12 or > 1048576 || !entry.Name.EndsWith(".rawimg", StringComparison.Ordinal) ||
            !cache.ids.TryGetValue(file, out int index)) return file.GetStream(entry, independent);
        return cache.Image(file, entry, ((long)index << 32) | (uint)entry.Offset);
    }

    private Stream Image(TmodFile file, TmodFile.FileEntry entry, long id)
    {
        if (images.TryGetValue(id, out var data) && data.Count == entry.Length) {
            Interlocked.Increment(ref hits);
            return new MemoryStream(data.Array, data.Offset, data.Count, writable: false);
        }
        int cost = entry.Length + 12;
        if (Interlocked.Add(ref bytes, cost) > MaxAssets) {
            Interlocked.Add(ref bytes, -cost);
            return file.GetStream(entry, true);
        }
        using var input = file.GetStream(entry, true);
        var raw = Loading.ReadEntry(input, entry.Length);
        if (images.TryAdd(id, new ArraySegment<byte>(raw))) Interlocked.Exchange(ref dirty, 1);
        else Interlocked.Add(ref bytes, -cost);
        return new MemoryStream(raw, writable: false);
    }

    public static void Finish()
    {
        var cache = Current;
        Reset();
        if (cache == null) return;
        ItemTemplates.Finish();
        Replay.Finish(cache);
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
        cache.Hooks?.Finish(cache);
        try { cache.snapshot?.Finish(cache.folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Cannot persist startup snapshot; using individual artifacts.");
        }
        cache.Prediction?.Finish(cache, cache.ids);
        FastLoad.Mark($"MonoMod IL batches: {HookBatch.Count}");
        if (cache.dirty != 0) {
            using var data = new MemoryStream(cache.bytes);
            using var writer = new BinaryWriter(data);
            foreach (var (id, image) in cache.images) {
                writer.Write(id);
                writer.Write(image.Count);
                writer.Write(image.AsSpan());
            }
            cache.Save("textures", data.GetBuffer().AsSpan(0, (int)data.Length));
        }
        FastLoad.Mark($"Startup reuse: {cache.indexes}/{cache.ids.Count} type indexes, {cache.hits} texture reads, {cache.images.Count} prepared textures");
        FastLoad.Mark($"Direct registrations: {Registrar.Count}");
        FastLoad.Mark($"Manifest: {PackIndex.Restored} assemblies, {PackIndex.Indexed} method selections");
    }
}
