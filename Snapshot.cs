using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

// The map owns only immutable data. A consumer must still supply its live key.
internal sealed class Snapshot : IDisposable
{
    private const int Limit = 64 << 20;
    private sealed class Section
    {
        public readonly byte[] Key, Checksum;
        public readonly int Offset, Length;
        public byte[] Data;
        public Section(byte[] key, int offset, int length, byte[] checksum, byte[] data) =>
            (Key, Offset, Length, Checksum, Data) = (key, offset, length, checksum, data);
    }
    private readonly Dictionary<string, Section> entries = new(StringComparer.Ordinal);
    private MemoryMappedViewStream map;
    private FileStream pin;
    private int size, hits;
    private bool changed;
    private static Task<Snapshot> pending;

    public static void Begin(string folder)
    {
        if (FixedPack.Collectible()) return;
        pending ??= Task.Run(() => Read(Path.Combine(folder, "warm.bin")));
    }

    public static Snapshot Acquire() => Interlocked.Exchange(ref pending, null)?.GetAwaiter().GetResult();
    public void Dispose()
    {
        map?.Dispose();
        pin?.Dispose();
    }

    private static Snapshot Read(string path)
    {
        var state = new Snapshot();
        if (!File.Exists(path)) return state;
        try {
            var file = state.pin = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length < 4 || file.Length > Limit) throw new InvalidDataException();
            using var mapped = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, true);
            var stream = state.map = mapped.CreateViewStream(0, file.Length, MemoryMappedFileAccess.Read);
            using var input = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (input.ReadInt32() != 1) throw new InvalidDataException();
            while (stream.Position < stream.Length) {
                int n = input.ReadByte();
                var slot = System.Text.Encoding.ASCII.GetString(input.ReadBytes(n));
                int length = input.ReadInt32();
                if (n == 0 || length < 0 || length + 64L > stream.Length - stream.Position || state.entries.Count >= 4096)
                    throw new InvalidDataException();
                var key = input.ReadBytes(32);
                var checksum = input.ReadBytes(32);
                state.entries[slot] = new(key, (int)stream.Position, length, checksum, null);
                stream.Position += length;
                state.size += length + n + 69;
            }
            var verified = Parallel.ForEach(state.entries.Values,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount) }, (entry, loop) => {
                    using var view = state.View(entry);
                    if (!SHA256.HashData(view).AsSpan().SequenceEqual(entry.Checksum)) loop.Stop();
                });
            if (!verified.IsCompleted) throw new InvalidDataException();
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) {
            state.Dispose();
            return new Snapshot();
        }
    }

    // Each reader has an independent position. The file stays pinned read-only
    // from verification through the last consumer of the immutable map.
    private Stream View(Section entry) => entry.Data == null
        ? new UnmanagedMemoryStream(map.SafeMemoryMappedViewHandle, entry.Offset, entry.Length, FileAccess.Read)
        : new MemoryStream(entry.Data, false);

    public Stream Open(string slot, int max, byte[] key)
    {
        Section entry;
        lock (entries) {
            if (!entries.TryGetValue(slot, out entry) || entry.Length > max || !entry.Key.AsSpan().SequenceEqual(key)) return null;
        }
        Interlocked.Increment(ref hits);
        return View(entry);
    }

    public byte[] Find(string slot, int max, byte[] key)
    {
        Section entry;
        lock (entries) {
            if (!entries.TryGetValue(slot, out entry) || entry.Length > max || !entry.Key.AsSpan().SequenceEqual(key)) return null;
        }
        lock (entry) {
            if (entry.Data == null) {
                var data = GC.AllocateUninitializedArray<byte>(entry.Length);
                using var stream = View(entry);
                stream.ReadExactly(data);
                entry.Data = data;
            }
            Interlocked.Increment(ref hits);
            return entry.Data;
        }
    }

    public void Keep(string slot, byte[] key, byte[] data)
    {
        if (slot.Length > 255 || key.Length != 32 || slot is "textures" or "avatar.pcm" or "hooks" or "il-edits" or "requests" or "critical" or "parallelism" or "recipe-index" or "registration" || slot.EndsWith(".linked", StringComparison.Ordinal)) return;
        lock (entries) {
            if (size + data.Length + slot.Length + 73 > Limit) return;
            if (entries.Remove(slot, out var old)) size -= old.Length + slot.Length + 69;
            size += data.Length + slot.Length + 69;
            entries.Add(slot, new(key, 0, data.Length, SHA256.HashData(data), data));
            changed = true;
        }
    }

    public void Finish(string folder)
    {
        FastLoad.Mark($"Snapshot: {hits} sections restored, {entries.Count} indexed");
        if (!changed) return;
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "warm.bin");
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try {
            using (var writer = new BinaryWriter(File.Open(temp, FileMode.CreateNew, FileAccess.Write))) {
                writer.Write(1);
                foreach (var (slot, entry) in entries) {
                    using var data = View(entry);
                    writer.Write((byte)slot.Length);
                    writer.Write(System.Text.Encoding.ASCII.GetBytes(slot));
                    writer.Write(entry.Length);
                    writer.Write(entry.Key);
                    writer.Write(entry.Checksum);
                    data.CopyTo(writer.BaseStream);
                }
            }
            // Windows cannot replace a file while the old view is mapped. All
            // retained sections have now been copied into the completed image.
            Dispose();
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
