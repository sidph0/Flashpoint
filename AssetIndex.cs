using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using ReLogic.Content.Sources;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;

// One archive pass for all consumers. Resource readers still decide which paths
// are visible, and custom content sources retain their own enumeration semantics.
public sealed class AssetIndex
{
    private static readonly ConditionalWeakTable<TmodFile, AssetIndex> Archives = new();
    private static readonly ConditionalWeakTable<IContentSource, List<string>[]> Sources = new();
    private readonly Dictionary<string, byte> categories = new(StringComparer.Ordinal);
    public IReadOnlyList<TmodFile.FileEntry> Textures { get; }
    public IReadOnlyList<TmodFile.FileEntry> Effects { get; }
    public IReadOnlyList<string> Languages { get; }

    // tML builds these together in TmodFile.Read. Offsets are cumulative; a
    // zero-length entry may share the following entry's offset.
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fileTable")]
    private static extern ref TmodFile.FileEntry[] Table(TmodFile file);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "files")]
    internal static extern ref IDictionary<string, TmodFile.FileEntry> Entries(TmodFile file);

    internal static TmodFile.FileEntry AtOffset(TmodFile file, int offset)
    {
        var table = Table(file);
        int low = 0, high = table.Length;
        while (low < high) {
            int middle = low + ((high - low) >> 1);
            if (table[middle].Offset <= offset) low = middle + 1;
            else high = middle;
        }
        return low > 0 && table[low - 1].Offset == offset ? table[low - 1] : null;
    }

    public static AssetIndex For(TmodFile file) => Archives.GetValue(file, static f => new AssetIndex(f));
    private AssetIndex(TmodFile file)
    {
        var textures = new List<TmodFile.FileEntry>();
        var effects = new List<TmodFile.FileEntry>();
        var languages = new List<string>();
        Textures = textures;
        Effects = effects;
        Languages = languages;
        var cache = StartupCache.Current;
        string slot = Forge.Slot(file) + ".assets-v1";
        var stored = cache?.Read(slot, file.Count, file.Hash);
        bool build = stored?.Length != file.Count;
        byte[] flags = build ? new byte[file.Count] : stored;
        int i = 0;
        foreach (var entry in file) {
            string path = entry.Name;
            byte mask = build ? Classify(path) : flags[i];
            if (build) flags[i] = mask;
            i++;
            if ((mask & 16) != 0) textures.Add(entry);
            if ((mask & 32) != 0) effects.Add(entry);
            if ((mask & 64) != 0) languages.Add(path);
            if ((mask & 15) != 0) categories.Add(path, mask);
        }
        if (build) cache?.Save(slot, flags, file.Hash);
    }

    private static byte Classify(string path)
    {
        byte mask = 0;
        if (path.Contains("Gores/")) mask |= 1;
        if (path.Contains("Clouds/")) mask |= 2;
        if (path.Contains("Backgrounds/")) mask |= 4;
        if (path.StartsWith("Music/") || path.Contains("/Music/")) mask |= 8;
        if (path.EndsWith(".rawimg", StringComparison.Ordinal)) mask |= 16;
        if (Loading.IsEffect(path)) mask |= 32;
        if (path.EndsWith(".hjson", StringComparison.Ordinal)) mask |= 64;
        return mask;
    }

    public static void Bind(IContentSource source, TmodFile file)
    {
        if (source.GetType() != typeof(TModContentSource)) return;
        // ReLogic may exclude unrecognized file extensions at creation time.
        var index = For(file);
        List<string>[] snapshot = { new(), new(), new(), new() };
        foreach (var path in source.EnumerateAssets()) {
            if (!index.categories.TryGetValue(path, out byte mask)) continue;
            for (int i = 0; i < snapshot.Length; i++)
                if ((mask & (1 << i)) != 0) snapshot[i].Add(path);
        }
        Sources.Add(source, snapshot);
    }

    public static IEnumerable<string> Assets(IContentSource source, int group) => Sources.TryGetValue(source, out var index)
        ? index[group] : source.EnumerateAssets();
}
