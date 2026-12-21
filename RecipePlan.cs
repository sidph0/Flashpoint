using System;
using System.IO;
using System.Runtime.InteropServices;
using Terraria;
using Terraria.ModLoader;

// Snapshot the finished buckets, not mutable recipe objects or mod callbacks.
// Verify every output against this run's recipe order and current disable flags.
public static class RecipePlan
{
    public static int[][] Build()
    {
        var output = new int[Recipe.numRecipes];
        for (int i = 0; i < output.Length; i++) {
            var r = Main.recipe[i];
            output[i] = r.DecraftDisabled || r.Disabled ? -1 : r.createItem.type;
        }
        return Compile(output, ItemLoader.ItemCount, StartupCache.Current);
    }

    public static int[][] Compile(int[] outputs, int itemCount, StartupCache cache)
    {
        int capacity = checked((itemCount + outputs.Length + 1) * sizeof(int));
        byte[] data = cache?.Read("recipe-index", capacity);
        if (data != null && Restore(data, outputs, itemCount) is { } restored) {
            FastLoad.Mark($"Snapshot recipes: restored {outputs.Length} slots");
            return restored;
        }
        var counts = new int[itemCount];
        foreach (int type in outputs) if (type != -1) counts[type]++;
        var result = new int[itemCount][];
        for (int i = 0; i < counts.Length; i++) result[i] = counts[i] == 0 ? Array.Empty<int>() : new int[counts[i]];
        for (int i = outputs.Length - 1; i >= 0; i--) {
            int type = outputs[i];
            if (type != -1) result[type][--counts[type]] = i;
        }
        if (cache != null) {
            using var stream = new MemoryStream(capacity);
            using var writer = new BinaryWriter(stream);
            writer.Write(outputs.Length);
            foreach (var group in result) {
                writer.Write(group.Length);
                stream.Write(MemoryMarshal.AsBytes(group.AsSpan()));
            }
            cache.Save("recipe-index", stream.GetBuffer().AsSpan(0, (int)stream.Length));
        }
        FastLoad.Mark($"Snapshot recipes: rebuilt {outputs.Length} slots");
        return result;
    }

    private static int[][] Restore(byte[] data, int[] outputs, int itemCount)
    {
        if (data.Length % sizeof(int) != 0) return null;
        var raw = MemoryMarshal.Cast<byte, int>(data);
        if (raw.Length < itemCount + 1 || raw[0] != outputs.Length) return null;
        int total = 0, pos = 1;
        foreach (int id in outputs) if (id != -1) total++;
        if (raw.Length != itemCount + total + 1) return null;
        var result = new int[itemCount][];
        for (int id = 0; id < itemCount; id++) {
            int n = raw[pos++];
            if ((uint)n > total) return null;
            var slots = raw.Slice(pos, n);
            int last = -1;
            foreach (int index in slots) {
                if (index <= last || index >= outputs.Length || outputs[index] != id) return null;
                last = index;
            }
            result[id] = slots.ToArray();
            pos += n;
            total -= n;
        }
        return total == 0 ? result : null;
    }
}
