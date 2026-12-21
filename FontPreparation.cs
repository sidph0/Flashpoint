using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework.Content;

// Only the CPU part of XNB loading can run on workers. FNA still reads the
// selected source, creates the SpriteFont and owns the texture on its thread.
public static class FontPreparation
{
    private sealed record Font(byte[] Source, MemoryStream Decoded);
    private static readonly ConcurrentDictionary<int, Task<Font>> jobs = new();
    private static int hits;

    internal static void Start(string content)
    {
        foreach (string name in new[] { "Death_Text", "Item_Stack", "Mouse_Text", "Combat_Text", "Combat_Crit" }) {
            string path = Path.Combine(content, "Fonts", name + ".xnb");
            var file = new FileInfo(path);
            if (file.Exists && file.Length is > 14 and <= 16777216)
                jobs.TryAdd((int)file.Length - 14, Task.Run(() => Prepare(path)));
        }
    }

    private static Font Prepare(string path)
    {
        try {
            byte[] source = File.ReadAllBytes(path);
            if (source.Length < 14 || !source.AsSpan(0, 3).SequenceEqual("XNB"u8) || (source[5] & 128) == 0 ||
                BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(6)) != source.Length) return null;
            int size = BinaryPrimitives.ReadInt32LittleEndian(source.AsSpan(10));
            if (size is <= 0 or > 134217728) return null;
            var decoder = typeof(ContentManager).Assembly.GetType("Microsoft.Xna.Framework.Content.LzxDecoder", true);
            var decompress = decoder.GetMethod("Decompress").CreateDelegate<Func<Stream, int, Stream, int, int>>(
                Activator.CreateInstance(decoder, 16));
            using var input = new MemoryStream(source, 14, source.Length - 14, false);
            var output = new MemoryStream(GC.AllocateUninitializedArray<byte>(size), 0, size, true, true);
            while (input.Position < input.Length) {
                int length = input.ReadByte() << 8 | input.ReadByte();
                int frame = 32768;
                if (length >> 8 == 255) {
                    frame = (length & 255) << 8 | input.ReadByte();
                    length = input.ReadByte() << 8 | input.ReadByte();
                }
                if (length == 0 || frame == 0) break;
                long end = input.Position + length;
                if (length < 0 || frame < 0 || end > input.Length || frame > size - output.Position ||
                    decompress(input, length, output, frame) != 0) return null;
                input.Position = end;
            }
            return output.Position == size ? new Font(source, output) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) {
            return null; // FNA remains responsible for reporting a failed asset load.
        }
    }

    public static MemoryStream Restore(MemoryStream compressed, int size)
    {
        if (!jobs.TryRemove((int)compressed.Length, out var job)) return null;
        var font = job.GetAwaiter().GetResult();
        if (font == null || font.Decoded.Length != size || !font.Source.AsSpan(14).SequenceEqual(compressed.GetBuffer())) return null;
        Interlocked.Increment(ref hits);
        return font.Decoded;
    }

    public static void Finish()
    {
        jobs.Clear();
        FastLoad.Mark($"Predecoded {hits} matching fonts");
    }
}
