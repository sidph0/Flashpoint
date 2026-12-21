using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;

// Cache recipe positions, not Recipe instances. Rebind each edge to this
// launch's enabled array and keep recursive trees, conditions and filters live.
public static class StoragePlan
{
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");
    private static byte[] key;
    private static byte[] previous;

    internal static void Install(ILContext il, VariableDefinition unique)
    {
        var code = il.Instrs;
        var begin = code.Single(i => i.Offset == 0x015f);
        var end = code.Single(i => i.Offset == 0x02e0);
        var getIngredient = code.Single(i => i.Offset == 0x0278).Operand as Mono.Cecil.MethodReference;
        var getTile = code.First(i => i.Operand is Mono.Cecil.MethodReference method && method.Name == "get_hasTile").Operand as Mono.Cecil.MethodReference;
        if (getIngredient?.Name != "get_hasIngredient" || getTile == null || begin.OpCode != OpCodes.Ldc_I4_0)
            throw new InvalidOperationException("Unexpected Magic Storage layout");
        void Arguments(ILCursor cursor) {
            cursor.Emit(OpCodes.Ldloc_0);
            cursor.Emit(OpCodes.Call, getIngredient);
            cursor.Emit(OpCodes.Call, getTile);
        }
        var c = new ILCursor(il).Goto(begin);
        Arguments(c);
        c.Emit(OpCodes.Ldloc, unique);
        c.EmitDelegate<Func<Recipe[], Dictionary<int, List<Recipe>>, Dictionary<int, List<Recipe>>, bool, bool>>(Restore);
        c.Emit(OpCodes.Brtrue, end);
        c.Goto(end);
        Arguments(c);
        c.EmitDelegate<Action<Recipe[], Dictionary<int, List<Recipe>>, Dictionary<int, List<Recipe>>>>(Capture);
    }

    private static void List(BinaryWriter writer, List<int> values)
    {
        writer.Write(values.Count);
        foreach (int value in values) writer.Write(value);
    }

    public static bool Restore(Recipe[] recipes, Dictionary<int, List<Recipe>> ingredients, Dictionary<int, List<Recipe>> tiles, bool unique)
    {
        key = previous = null;
        var cache = StartupCache.Current;
        if (cache == null || !unique || ingredients.Count != 0 || tiles.Count != 0) return false;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(recipes.Length);
        foreach (var recipe in recipes) {
            writer.Write(recipe.requiredItem.Count);
            foreach (var item in recipe.requiredItem) writer.Write(item.type);
            List(writer, recipe.requiredTile);
            List(writer, recipe.acceptedGroups);
        }
        foreach (var (id, group) in RecipeGroup.recipeGroups) {
            writer.Write(id);
            writer.Write(group.ValidItems.Count);
            foreach (var item in group.ValidItems) writer.Write(item);
        }
        key = SHA256.HashData(data.GetBuffer().AsSpan(0, (int)data.Length));
        previous = cache.Read("storage-edges", 16 << 20, key);
        if (previous == null || Audit) return false;
        using var input = new BinaryReader(new MemoryStream(previous, false));
        void Read(Dictionary<int, List<Recipe>> map) {
            int count = input.ReadInt32();
            if (count < 0) throw new InvalidDataException("Negative graph size");
            for (int i = 0; i < count; i++) {
                int id = input.ReadInt32(), size = input.ReadInt32();
                if ((uint)size > (input.BaseStream.Length - input.BaseStream.Position) / 4) throw new InvalidDataException("Invalid graph size");
                var entries = new List<Recipe>(size);
                for (int j = 0; j < size; j++) {
                    int position = input.ReadInt32();
                    if ((uint)position >= recipes.Length) throw new InvalidDataException("Invalid recipe position");
                    entries.Add(recipes[position]);
                }
                if (!map.TryAdd(id, entries)) throw new InvalidDataException("Duplicate graph bucket");
            }
        }
        try {
            Read(ingredients);
            Read(tiles);
            if (input.BaseStream.Position != previous.Length) throw new InvalidDataException("Trailing graph data");
        }
        catch (Exception e) when (e is EndOfStreamException or InvalidDataException) {
            ingredients.Clear();
            tiles.Clear();
            previous = null;
            return false;
        }
        FastLoad.Mark($"Replayed Magic Storage: {ingredients.Count} ingredient and {tiles.Count} tile buckets");
        previous = key = null;
        return true;
    }

    public static void Capture(Recipe[] recipes, Dictionary<int, List<Recipe>> ingredients, Dictionary<int, List<Recipe>> tiles)
    {
        if (key == null) return;
        var index = new Dictionary<Recipe, int>(recipes.Length);
        for (int i = 0; i < recipes.Length; i++) index.Add(recipes[i], i);
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        void Write(Dictionary<int, List<Recipe>> map) {
            writer.Write(map.Count);
            foreach (var pair in map) {
                writer.Write(pair.Key);
                writer.Write(pair.Value.Count);
                foreach (var recipe in pair.Value) writer.Write(index[recipe]);
            }
        }
        Write(ingredients);
        Write(tiles);
        var bytes = data.GetBuffer().AsSpan(0, (int)data.Length);
        if (previous != null && !bytes.SequenceEqual(previous)) throw new InvalidDataException("Magic Storage graph differs");
        StartupCache.Current.Save("storage-edges", bytes, key);
        FastLoad.Mark($"Magic Storage: {(previous == null ? "captured" : "verified")} graph from {recipes.Length} live recipes");
        key = previous = null;
    }
}
