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
    private static int[] offsets;
    private static byte[] bindings;
    private static readonly System.Reflection.MethodInfo GroupId = typeof(RecipeGroup).GetMethod(nameof(RecipeGroup.GetGroupFakeItemId));
    private static readonly System.Reflection.MethodInfo Disabled = typeof(Recipe).GetMethod("get_Disabled");
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");

    private static byte[] InputKey(out int length, out int ingredients, int[] starts = null)
    {
        var values = new List<int>(Recipe.numRecipes * 12);
        values.Add(Recipe.numRecipes);
        ingredients = 0;
        for (int i = 0; i < Recipe.numRecipes; ++i) {
            var recipe = Main.recipe[i];
            if (starts != null) starts[i] = ingredients;
            values.Add(recipe.Disabled ? 1 : 0);
            values.Add(recipe.requiredItem.Count);
            ingredients += recipe.requiredItem.Count;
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
        length = values.Count * sizeof(int);
        return System.Security.Cryptography.SHA256.HashData(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)));
    }

    // The stock Intersect/Select builds a set of ingredients for each group.
    // Probe the already-indexed group instead, without changing survivor order.
    private static bool StandardGroups()
    {
        if (RecipeGroup.recipeGroups.Comparer != EqualityComparer<int>.Default) return false;
        foreach (var group in RecipeGroup.recipeGroups.Values)
            if (group.ValidItems.Comparer != EqualityComparer<int>.Default) return false;
        return true;
    }

    public static bool FixGroups()
    {
        if (GlobalPlan.Control || !FixedPack.Active() || !StandardGroups()) return false;
        for (int i = 0; i < Recipe.numRecipes; i++) Prune(Main.recipe[i]);
        return true;
    }

    public static void Prune(Recipe recipe)
    {
        var groups = recipe.acceptedGroups;
        for (int i = groups.Count - 1; i >= 0; i--) {
            var valid = RecipeGroup.recipeGroups[groups[i]].ValidItems;
            bool found = false;
            foreach (var item in recipe.requiredItem) {
                if (valid.Contains(item.type)) { found = true; break; }
            }
            if (!found) groups.RemoveAt(i);
        }
    }

    public static int BindGroup(Recipe recipe, int type)
    {
        // The last match wins. This pass is used only with the pinned, pure
        // GetGroupFakeItemId and ordinary integer equality.
        for (int i = recipe.acceptedGroups.Count - 1; i >= 0; --i) {
            var group = RecipeGroup.recipeGroups[recipe.acceptedGroups[i]];
            if (group.ValidItems.Contains(type)) return group.GetGroupFakeItemId();
        }
        return type;
    }

    public static bool Prepare()
    {
        offsets = null;
        bindings = null;
        if (GlobalPlan.Control || !FixedPack.Active() || StartupCache.Current == null || PackPrograms.Hooked(GroupId) ||
            PackPrograms.Hooked(Disabled) || !StandardGroups()) return false;
        var starts = new int[Recipe.numRecipes];
        var key = InputKey(out int length, out int count, starts);
        var cache = StartupCache.Current;
        var bytes = cache.Read("ingredients", length, key);
        bool reuse = bytes?.Length == count * sizeof(int);
        if (!reuse || Audit) {
            if (!reuse) bytes = GC.AllocateUninitializedArray<byte>(count * sizeof(int));
            var results = MemoryMarshal.Cast<byte, int>(bytes);
            int pos = 0;
            for (int i = 0; i < starts.Length; ++i) {
                var recipe = Main.recipe[i];
                foreach (var item in recipe.requiredItem) {
                    int value = BindGroup(recipe, item.type);
                    if (reuse && value != results[pos]) throw new InvalidOperationException("Ingredient program differs");
                    results[pos++] = value;
                }
            }
        }
        if (!reuse) cache.Save("ingredients", bytes, key);
        bindings = bytes;
        offsets = starts;
        FastLoad.Mark($"Recipe ingredients: {starts.Length} rows, {count} bindings, restored: {reuse}");
        return true;
    }

    public static bool ApplyMaterials()
    {
        if (GlobalPlan.Control || !FixedPack.Active() || StartupCache.Current == null || PackPrograms.Hooked(Disabled)) return false;
        var key = InputKey(out _, out _);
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
    public static bool Ready(int recipe) => offsets != null && recipe < offsets.Length;
    public static int Resolve(int recipe, int ingredient) => MemoryMarshal.Cast<byte, int>(bindings)[offsets[recipe] + ingredient];
    public static void Clear()
    {
        offsets = null;
        bindings = null;
        RecipePlan.Clear();
    }
}
