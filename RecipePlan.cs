using System;
using System.IO;
using System.Runtime.InteropServices;
using Terraria;
using Terraria.ModLoader;

// Cache only the derived output -> recipe index. Conditions, ingredient groups,
// disabled state and mod callbacks remain authoritative on every load.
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
        // The stored vector contains counts, not externally supplied recipe IDs.
        // Validate each bucket against its live input before returning the table.
        var bytes = cache?.Read("crafting", checked(itemCount * sizeof(int)));
        var counts = bytes?.Length == itemCount * sizeof(int) ? MemoryMarshal.Cast<byte, int>(bytes).ToArray() : null;
        int[][] result;
        if (counts != null && TryFill(outputs, counts, out result)) {
            FastLoad.Mark($"Recipe plan: reused {outputs.Length} live recipe slots");
            return result;
        }
        counts = new int[itemCount];
        foreach (int type in outputs) if (type != -1) counts[type]++;
        cache?.Save("crafting", MemoryMarshal.AsBytes(counts.AsSpan()));
        if (!TryFill(outputs, counts, out result)) throw new InvalidDataException("Inconsistent crafting table");
        FastLoad.Mark($"Recipe plan: compiled {outputs.Length} live recipe slots");
        return result;
    }

    private static bool TryFill(int[] outputs, int[] counts, out int[][] result)
    {
        result = new int[counts.Length][];
        int slots = 0;
        for (int i = 0; i < counts.Length; i++) {
            int count = counts[i];
            if ((uint)count > outputs.Length - slots) return false;
            slots += count;
            result[i] = count == 0 ? Array.Empty<int>() : new int[count];
        }
        for (int i = outputs.Length - 1; i >= 0; i--) {
            int type = outputs[i];
            if (type == -1) continue;
            if (counts[type] == 0) return false;
            result[type][--counts[type]] = i;
            slots--;
        }
        return slots == 0;
    }
}
