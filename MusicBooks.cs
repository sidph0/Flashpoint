using System;
using System.Collections.Generic;
using System.Reflection;
using NVorbis;
using NVorbis.Contracts;

// The pinned decoder never writes a codebook after Init. Floor, residue,
// mapping, block size, playback position and loop points remain per stream.
public static class MusicBooks
{
    private sealed record Header(byte[] Bytes, int Bits, Array Books);
    [ThreadStatic] private static List<Header> headers;
    [ThreadStatic] private static int reused;

    public static void Begin()
    {
        if (FixedPack.Active() && StartupCache.Current != null) Start();
    }

    internal static void Start() => headers = new();

    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static readonly Assembly Library = typeof(VorbisReader).Assembly;
    private static readonly Type Packet = Library.GetType("NVorbis.Ogg.Packet", true);
    private static readonly Type Factory = Library.GetType("NVorbis.Factory", true);
    private static readonly FieldInfo Parts = Packet.GetField("_dataParts", Fields);
    private static readonly FieldInfo Data = Packet.GetField("_data", Fields);
    private static readonly FieldInfo Buffer = Data.FieldType.GetField("arr", Fields);
    private static readonly FieldInfo Offset = Data.FieldType.GetField("start", Fields);
    private static readonly FieldInfo Length = Data.FieldType.GetField("length", Fields);
    private static readonly MethodInfo Initialize = Library.GetType("NVorbis.Codebook", true).GetMethod("Init", Fields);
    private static readonly MethodInfo Create = Factory.GetMethod("CreateCodebook", Fields);

    // A multi-page packet can replace _data as bits are read. Only inspect the
    // single contiguous packet. Never seek, replay a stream, or trust just a hash.
    private static ReadOnlySpan<byte> Bytes(IPacket packet)
    {
        if (packet.GetType() != Packet || packet.IsShort || Parts.GetValue(packet) is not IList<int> { Count: 1 }) return default;
        var data = Data.GetValue(packet);
        return ((byte[])Buffer.GetValue(data)).AsSpan((int)Offset.GetValue(data), (int)Length.GetValue(data));
    }

    public static bool Restore(IPacket packet, object factory, Array books)
    {
        if (headers == null || factory.GetType() != Factory || packet.BitsRead != 64 || PackPrograms.Hooked(Initialize) || PackPrograms.Hooked(Create)) return false;
        var bytes = Bytes(packet);
        if (bytes.IsEmpty) return false;
        foreach (var row in headers) {
            if (books.Length != row.Books.Length || !bytes.SequenceEqual(row.Bytes)) continue;
            packet.SkipBits(row.Bits - 64);
            Array.Copy(row.Books, books, books.Length);
            reused++;
            return true;
        }
        return false;
    }

    public static void Remember(IPacket packet, object factory, Array books)
    {
        if (headers == null || headers.Count >= 64 || factory.GetType() != Factory || PackPrograms.Hooked(Initialize) || PackPrograms.Hooked(Create)) return;
        var bytes = Bytes(packet);
        if (bytes.IsEmpty || packet.BitsRead <= 64 || packet.BitsRead >= bytes.Length * 8) return;
        headers.Add(new Header(bytes.ToArray(), packet.BitsRead, books));
    }

    public static void Finish()
    {
        if (reused != 0) FastLoad.Mark($"Music: {reused} decoder table hits, {headers.Count} distinct Vorbis setups");
        reused = 0;
        headers = null;
    }
}
