using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

// Inputs are the current live recipe definitions, including order and group
// membership. Only derived data is shared; recipe instances remain independent.
public static class Ingredients
{
    private readonly record struct Ingredient(int Type, int Stack, int GroupOrType);
    private static Ingredient[][] rows;
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");

    private static int[] Inputs()
    {
        var values = new List<int>(Recipe.numRecipes * 12);
        values.Add(Recipe.numRecipes);
        for (int i = 0; i < Recipe.numRecipes; ++i) {
            var recipe = Main.recipe[i];
            values.Add(recipe.Disabled ? 1 : 0);
            values.Add(recipe.requiredItem.Count);
            foreach (var item in recipe.requiredItem) { values.Add(item.type); values.Add(item.stack); }
            values.Add(recipe.acceptedGroups.Count);
            values.AddRange(recipe.acceptedGroups);
        }
        foreach (var (key, group) in RecipeGroup.recipeGroups) {
            values.Add(key);
            values.Add(group.RegisteredId);
            values.Add(group.ValidItems.Count);
            values.AddRange(group.ValidItems);
        }
        return values.ToArray();
    }

    public static bool Prepare()
    {
        if (GlobalPlan.Control || !FixedPack.Active() || StartupCache.Current == null) return false;
        var inputs = Inputs();
        rows = new Ingredient[Recipe.numRecipes][];
        var shared = new Dictionary<Ingredient, Ingredient[]>();
        var key = System.Security.Cryptography.SHA256.HashData(MemoryMarshal.AsBytes(inputs.AsSpan()));
        var cache = StartupCache.Current;
        var bytes = cache.Read("ingredients", inputs.Length * sizeof(int), key);
        int n = 0;
        for (int i = 0; i < rows.Length; i++) n += Main.recipe[i].requiredItem.Count;
        bool reuse = bytes != null && bytes.Length == n * sizeof(int);
        var results = reuse ? MemoryMarshal.Cast<byte, int>(bytes).ToArray() : new int[n];
        int pos = 0;
        for (int i = 0; i < rows.Length; ++i) {
            var recipe = Main.recipe[i];
            var row = new Ingredient[recipe.requiredItem.Count];
            for (int j = 0; j < row.Length; ++j) {
                Item item = recipe.requiredItem[j];
                if (!reuse || Audit) {
                    int value = item.type;
                    foreach (int group in recipe.acceptedGroups) {
                        var g = RecipeGroup.recipeGroups[group];
                        if (g.ValidItems.Contains(item.type)) value = g.GetGroupFakeItemId();
                    }
                    if (reuse && value != results[pos]) throw new InvalidOperationException("Ingredient program differs");
                    results[pos] = value;
                }
                row[j] = new(item.type, item.stack, results[pos++]);
            }
            if (row.Length == 1) {
                if (shared.TryGetValue(row[0], out var existing)) row = existing;
                else shared.Add(row[0], row);
            }
            rows[i] = row;
        }
        if (!reuse) cache.Save("ingredients", MemoryMarshal.AsBytes(results.AsSpan()), key);
        FastLoad.Mark($"Recipe ingredients: {rows.Length} rows, {shared.Count} shared singletons, restored: {reuse}");
        return true;
    }

    public static bool ApplyMaterials()
    {
        if (GlobalPlan.Control || !FixedPack.Active() || StartupCache.Current == null) return false;
        var key = System.Security.Cryptography.SHA256.HashData(MemoryMarshal.AsBytes(Inputs().AsSpan()));
        var output = ItemID.Sets.IsAMaterial;
        var cache = StartupCache.Current;
        var mask = cache.Read("materials", output.Length, key);
        bool reuse = mask?.Length == output.Length;
        if (!reuse || Audit) {
            var live = new byte[output.Length];
            var groups = new HashSet<int>();
            for (int i = 0; i < Recipe.numRecipes; i++) {
                var r = Main.recipe[i];
                if (r.Disabled) continue;
                foreach (var item in r.requiredItem) live[item.type] = 1;
                groups.UnionWith(r.acceptedGroups);
            }
            foreach (var group in RecipeGroup.recipeGroups.Values)
                if (groups.Contains(group.RegisteredId)) foreach (int id in group.ValidItems) live[id] = 1;
            if (reuse && !mask.AsSpan().SequenceEqual(live)) throw new InvalidOperationException("Material program differs");
            if (!reuse) cache.Save("materials", live, key);
            mask = live;
        }
        for (int i = 0; i < output.Length; i++) if (mask[i] != 0) output[i] = true;
        FastLoad.Mark($"Recipe materials: {output.Length} flags, restored: {reuse}");
        return true;
    }

    // Reuse the original engine builder for the output arrays. The group's
    // last matching entry wins, just as in Terraria's nested group loop.
    public static bool Ready(int recipe) => rows != null && recipe < rows.Length;
    public static int Resolve(int recipe, int ingredient) => rows[recipe][ingredient].GroupOrType;
    public static void Clear() => rows = null;
}
