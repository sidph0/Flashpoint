using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

// One read of the previous fixed pack's hot data during the splash. No assembly,
// delegate, resource handle or save object is part of this snapshot. Each section
// must still match the key computed by the live consumer before it can be used.
internal sealed class Snapshot
{
    private const int Limit = 64 << 20;
    private readonly Dictionary<string, (byte[] Key, byte[] Data)> entries = new(StringComparer.Ordinal);
    private int size, hits;
    private bool changed;
    private static Task<Snapshot> pending;

    public static void Begin(string folder)
    {
        if (FixedPack.Collectible()) return;
        pending = Task.Run(() => Read(Path.Combine(folder, "warm.bin")));
    }

    public static Snapshot Acquire()
    {
        var task = Interlocked.Exchange(ref pending, null);
        return task?.GetAwaiter().GetResult();
    }

    private static Snapshot Read(string path)
    {
        var state = new Snapshot();
        if (!File.Exists(path)) return state;
        try {
            using var stream = File.OpenRead(path);
            if (stream.Length < 4 || stream.Length > Limit) return state;
            using var input = new BinaryReader(stream);
            if (input.ReadInt32() != 1) return state;
            while (stream.Position < stream.Length) {
                int n = input.ReadByte();
                var slot = System.Text.Encoding.ASCII.GetString(input.ReadBytes(n));
                int length = input.ReadInt32();
                if (n == 0 || length < 0 || length + 64L > stream.Length - stream.Position || state.entries.Count >= 4096)
                    return new Snapshot();
                var key = input.ReadBytes(32);
                var checksum = input.ReadBytes(32);
                var data = input.ReadBytes(length);
                if (!checksum.AsSpan().SequenceEqual(SHA256.HashData(data))) return new Snapshot();
                state.entries[slot] = (key, data);
                state.size += length + n + 69;
            }
            return state;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
            return new Snapshot();
        }
    }

    public byte[] Find(string slot, int max, byte[] key)
    {
        lock (entries) {
            if (!entries.TryGetValue(slot, out var value) || value.Data.Length > max || !value.Key.AsSpan().SequenceEqual(key)) return null;
            hits++;
            return value.Data;
        }
    }

    public void Keep(string slot, byte[] key, byte[] data)
    {
        if (slot.Length > 255 || key.Length != 32 || slot is "textures" or "avatar.pcm" or "hooks" or "il-edits" or "requests" or "critical" or "parallelism" or "recipe-index" or "registration" || slot.EndsWith(".linked", StringComparison.Ordinal)) return;
        lock (entries) {
            if (size + data.Length + slot.Length + 73 > Limit) return;
            if (entries.Remove(slot, out var old)) size -= old.Data.Length + slot.Length + 69;
            size += data.Length + slot.Length + 69;
            entries.Add(slot, (key, data));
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
                    writer.Write((byte)slot.Length);
                    writer.Write(System.Text.Encoding.ASCII.GetBytes(slot));
                    writer.Write(entry.Data.Length);
                    writer.Write(entry.Key);
                    writer.Write(SHA256.HashData(entry.Data));
                    writer.Write(entry.Data);
                }
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
