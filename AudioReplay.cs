using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework.Audio;
using MonoMod.RuntimeDetour;
using NVorbis;
using Terraria.ModLoader;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;

public static class AudioReplay
{
    private const string Ambience = "Assets/Sounds/Custom/Avatar/Ambience.ogg";
    private const string Voice = "Assets/Sounds/ExoMechs/VoiceActing/";
    private static readonly Guid Crossmod = new("c5a125de-7be7-4269-b099-6bece24f1e3a");
    private static readonly ConditionalWeakTable<Stream, Sound> requests = new();
    private sealed record Sound(TmodFile File, int Offset);
    private static readonly Dictionary<int, double> durations = new();
    private static Hook dialogue;
    private static int hits;
    private static readonly string[] Loops = { Ambience, "Assets/Sounds/Custom/Avatar/ElectricityAmbience.ogg",
        "Assets/Sounds/Custom/Avatar/RiftAmbientLoop.ogg", "Assets/Sounds/Custom/Avatar/SuctionLoop.ogg" };
    private static readonly System.Threading.Tasks.Task<byte[]>[] pcmReads = new System.Threading.Tasks.Task<byte[]>[Loops.Length];
    private static string Slot(int index) => index == 0 ? "avatar.pcm" : $"avatar-{index}.pcm";
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    private const int MaxPcm = 64 << 20;

    // Use the same reader and PCM conversion as tML. Cache only the long loop
    // requested by AvatarOfEmptiness.SetStaticDefaults, never a live audio device.
    private static byte[] Decode(Stream stream)
    {
        using var vorbis = new VorbisReader(stream, false);
        long samples = checked(vorbis.TotalSamples * vorbis.Channels);
        if (samples <= 0 || samples > MaxPcm / 2 || vorbis.Channels is not (1 or 2)) return null;
        var pcm = new byte[samples * 2 + 8];
        var buffer = new float[samples];
        vorbis.ReadSamples(buffer, 0, buffer.Length);
        OggReader.Convert(buffer, pcm);
        BitConverter.TryWriteBytes(pcm.AsSpan(pcm.Length - 8), vorbis.SampleRate);
        BitConverter.TryWriteBytes(pcm.AsSpan(pcm.Length - 4), vorbis.Channels);
        return pcm;
    }

    internal static void Compile(TmodFile file, Guid version, StartupCache cache, byte[] key)
    {
        if (version == Presentation.Wrath) {
            for (int i = 0; i < Loops.Length; i++) {
                if (!file.HasFile(Loops[i]) || cache.Read(Slot(i), MaxPcm + 8, key) != null) continue;
                using var stream = file.GetStream(Loops[i], true);
                var pcm = Decode(stream);
                if (pcm != null) cache.Save(Slot(i), pcm, key);
            }
        }
        if (version != Crossmod || cache.Read("voice.lengths", 1 << 20, key) != null) return;
        using var table = new MemoryStream();
        using var output = new BinaryWriter(table);
        foreach (var entry in file) {
            if (!entry.Name.StartsWith(Voice, StringComparison.Ordinal) || !entry.Name.EndsWith(".wav", StringComparison.Ordinal)) continue;
            using var stream = file.GetStream(entry, true);
            if (Duration(stream, entry.Length) is not double seconds) continue;
            output.Write(entry.Offset);
            output.Write(seconds);
        }
        cache.Save("voice.lengths", table.ToArray(), key);
    }

    // The pinned bank appends a LIST metadata block after its PCM samples.
    // Preserve the parser's division order before the mod rounds to ticks.
    public static double? Duration(Stream input, int length)
    {
        if (length < 44) return null;
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, true);
        if (reader.ReadInt32() != 0x46464952 || reader.ReadInt32() != length - 8 || reader.ReadInt32() != 0x45564157 ||
            reader.ReadInt32() != 0x20746d66 || reader.ReadInt32() != 16 || reader.ReadInt16() != 1) return null;
        int channels = reader.ReadUInt16();
        uint rate = reader.ReadUInt32();
        reader.ReadUInt32();
        int alignment = reader.ReadUInt16(), bits = reader.ReadUInt16();
        if (channels is not (1 or 2) || rate == 0 || bits is not (8 or 16 or 24 or 32) || alignment != channels * (bits / 8) ||
            reader.ReadInt32() != 0x61746164) return null;
        int payload = reader.ReadInt32();
        if (payload <= 0 || payload > length - 44 || payload % alignment != 0) return null;
        int trailing = length - 44 - payload;
        if (trailing != 0) {
            if (trailing < 8) return null;
            Span<byte> scratch = stackalloc byte[4096];
            for (int left = payload; left > 0; left -= scratch.Length)
                input.ReadExactly(scratch[..Math.Min(left, scratch.Length)]);
            while (trailing > 0) {
                if (trailing < 8) return null;
                int tag = reader.ReadInt32();
                int size = reader.ReadInt32();
                if (tag == 0x61746164 || tag == 0x6c706d73 || size < 0 || size > trailing - 8) return null;
                for (int left = size; left > 0; left -= scratch.Length)
                    input.ReadExactly(scratch[..Math.Min(left, scratch.Length)]);
                trailing -= size + 8;
            }
        }
        return (double)payload / channels / (bits / 8) / rate;
    }

    internal static void Bind(Mod mod, TmodFile file, StartupCache cache)
    {
        if (!FixedPack.Active()) return;
        var version = mod.Code.ManifestModule.ModuleVersionId;
        if (version == Presentation.Wrath) {
            var key = Forge.Key(file);
            for (int i = 0; i < Loops.Length; i++) {
                if (!file.HasFile(Loops[i])) continue;
                string slot = Slot(i);
                pcmReads[i] = System.Threading.Tasks.Task.Run(() => cache.Read(slot, MaxPcm + 8, key));
                if (i != 0) mod.Assets.Request<SoundEffect>(Loops[i][..^4], ReLogic.Content.AssetRequestMode.AsyncLoad);
            }
        }
        if (version != Crossmod) return;
        var table = cache.Read("voice.lengths", 1 << 20, Forge.Key(file));
        if (table == null || table.Length == 0 || table.Length % 12 != 0) return;
        var method = mod.Code.GetType("FargowiltasCrossmod.Content.Calamity.Bosses.ExoMechs.Draedon.Dialogue.DraedonSubtitle", true)
            .GetMethod("CalculateSoundDataDuration", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (DetourManager.GetDetourInfo(method).IsDetoured) return;
        for (int i = 0; i < table.Length; i += 12) durations[BitConverter.ToInt32(table, i)] = BitConverter.ToDouble(table, i + 4);
        dialogue = new Hook(method, (Func<Func<Stream, double>, Stream, double>)ReplayDuration);
    }

    private static double ReplayDuration(Func<Stream, double> original, Stream stream)
    {
        if (!requests.TryGetValue(stream, out var request) || request.File.Name != "FargowiltasCrossmod" ||
            !durations.TryGetValue(request.Offset, out var seconds)) return original(stream);
        if (!double.IsFinite(seconds) || seconds <= 0) return original(stream);
        if (Audit && original(stream) != seconds) throw new InvalidDataException("Voice timing differs from mod parser");
        if (!Audit) stream.Dispose();
        hits++;
        return seconds;
    }

    internal static Stream Track(TmodFile file, TmodFile.FileEntry entry, Stream stream)
    {
        int loop = file.Name == "NoxusBoss" ? Array.IndexOf(Loops, entry.Name) : -1;
        if (loop >= 0) requests.Add(stream, new Sound(file, loop));
        else if (file.Name == "FargowiltasCrossmod" && durations.Count != 0 && entry.Name.StartsWith(Voice, StringComparison.Ordinal))
            requests.Add(stream, new Sound(file, entry.Offset));
        return stream;
    }

    public static SoundEffect Restore(Stream stream)
    {
        if (!requests.TryGetValue(stream, out var request) || request.File.Name != "NoxusBoss") return null;
        var pcm = pcmReads[request.Offset]?.GetAwaiter().GetResult();
        if (pcm == null || pcm.Length <= 8) return null;
        int size = pcm.Length - 8;
        int rate = BitConverter.ToInt32(pcm, size), channels = BitConverter.ToInt32(pcm, size + 4);
        if (channels is not (1 or 2) || rate is < 8000 or > 192000 || size % (channels * 2) != 0) return null;
        using (stream) {
            if (Audit && !pcm.AsSpan().SequenceEqual(Decode(stream))) throw new InvalidDataException("Ambience PCM mismatch");
            FastLoad.Mark($"Replayed {size} bytes of Avatar ambience");
            return new SoundEffect(pcm, 0, size, rate, (AudioChannels)channels, 0, 0);
        }
    }

    internal static void Finish()
    {
        Array.Clear(pcmReads);
        dialogue?.Dispose();
        dialogue = null;
        if (hits != 0) FastLoad.Mark($"Replayed {hits} dialogue durations");
        hits = 0;
        durations.Clear();
    }
}
