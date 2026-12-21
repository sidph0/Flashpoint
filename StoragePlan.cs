using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;

// Cache recipe positions, not Recipe instances. Rebind each edge to this
// launch's enabled array and keep recursive trees, conditions and filters live.
public static class StoragePlan
{
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");
    private static byte[] key;
    private static byte[] previous;
    private static readonly Guid Storage = new("06175f1a-32f6-4ff9-922a-8805e8cd9c60");
    private static readonly Guid Souls = new("060d5ccf-8791-4a07-92d3-4294d3a036d3");
    private static volatile ConditionalWeakTable<object, HashSet<int>> ancestors;

    internal static void Prepare(Assembly assembly, List<ILHook> hooks)
    {
        var version = assembly.ManifestModule.ModuleVersionId;
        if (version == Storage) {
            const string path = "MagicStorage.Common.Systems.RecurrentRecipes.";
            var tree = assembly.GetType(path + "RecursionTree", true);
            var calculate = tree.GetMethod("CalculateTree", BindingFlags.Instance | BindingFlags.NonPublic);
            if (DetourManager.GetDetourInfo(calculate).IsDetoured) return;
            var closure = tree.GetNestedType("<>c__DisplayClass7_0", BindingFlags.NonPublic);
            var predicate = DetourManager.GetDetourInfo(closure.GetMethod("<CalculateTree>b__1", BindingFlags.Instance | BindingFlags.NonPublic));
            var constructor = DetourManager.GetDetourInfo(closure.GetConstructor(Type.EmptyTypes));
            var lookup = DetourManager.GetDetourInfo(assembly.GetType(path + "NodePool", true).GetMethod("Get", BindingFlags.Static | BindingFlags.NonPublic));
            var node = assembly.GetType(path + "Node", true);
            var any = DetourManager.GetDetourInfo(typeof(Enumerable).GetMethods().Single(m => m.Name == "Any" && m.GetParameters().Length == 2).MakeGenericMethod(node));
            hooks.Add(new ILHook(calculate, il => {
                var code = il.Instrs;
                var start = code.Single(i => i.Offset == 0x011d && i.OpCode == OpCodes.Newobj);
                var branch = code.Single(i => i.Offset == 0x0140 && i.OpCode.FlowControl == FlowControl.Cond_Branch);
                var c = new ILCursor(il).Goto(start);
                c.Emit(OpCodes.Ldloc_3);
                c.Emit(OpCodes.Ldloc, il.Body.Variables[7]);
                c.EmitDelegate<Func<ICollection, int, int>>((list, root) => {
                    var index = ancestors;
                    if (index == null) return -1;
                    if (predicate.IsDetoured || constructor.IsDetoured || lookup.IsDetoured || any.IsDetoured) {
                        ancestors = null;
                        return -1;
                    }
                    // Already under Magic Storage's lock on this private, append-only
                    // bucket. Keep its actual NodePool.Get and List.Add in place.
                    return Probe(index, list, root);
                });
                if (Audit) {
                    var expected = new VariableDefinition(il.Import(typeof(int)));
                    il.Body.Variables.Add(expected);
                    c.Emit(OpCodes.Stloc, expected);
                    c.Goto(branch);
                    c.Emit(OpCodes.Ldloc, expected);
                    c.EmitDelegate<Func<bool, int, bool>>((actual, predicted) => {
                        if (predicted >= 0 && actual != (predicted != 0)) throw new InvalidDataException("Recursive recipe parent differs");
                        return actual;
                    });
                }
                else {
                    c.Emit(OpCodes.Dup);
                    c.Emit(OpCodes.Ldc_I4_0);
                    c.Emit(OpCodes.Bge, branch);
                    c.Emit(OpCodes.Pop);
                }
            }));
        }
        if (version == Souls) {
            const string enchants = "FargowiltasSouls.Content.Items.Accessories.Enchantments.";
            InstallFargo(assembly.GetType(enchants + "EnchantSystem", true), assembly.GetType(enchants + "BaseEnchant", true), hooks);
            InstallFargo(assembly.GetType("FargowiltasSouls.Content.UI.CraftingTreeSystem", true), null, hooks);
        }
    }

    private static int Probe(ConditionalWeakTable<object, HashSet<int>> index, ICollection list, int root)
    {
        var seen = index.GetOrCreateValue(list);
        if (seen.Count != list.Count) return -1;
        return seen.Add(root) ? 0 : 1;
    }

    // Both pinned Fargo callbacks repeatedly scan *all* slots, not numRecipes
    // or the enabled subset. Scope each index to just one callback invocation.
    private static void InstallFargo(Type owner, Type enchant, List<ILHook> hooks)
    {
        var setup = owner.GetMethod("PostSetupRecipes");
        if (DetourManager.GetDetourInfo(setup).IsDetoured) return;
        var closure = owner.GetNestedType(enchant == null ? "<>c__DisplayClass8_0" : "<>c__DisplayClass0_0", BindingFlags.NonPublic);
        var predicate = closure.GetMethod("<PostSetupRecipes>b__0", BindingFlags.Instance | BindingFlags.NonPublic);
        var itemType = closure.GetField("modItem").FieldType;
        var guarded = new List<MethodInfo> {
            predicate, typeof(ModItem).GetMethod("get_Type"), typeof(ModItem).GetMethod("get_Item"),
            typeof(ModItem).GetMethod("get_Entity"), typeof(ModContent).GetMethod("GetContent").MakeGenericMethod(itemType),
            typeof(ModContent).Assembly.GetType("Terraria.ModLoader.ContentCache", true).GetMethod("GetContentForAllMods").MakeGenericMethod(itemType),
            new Func<IEnumerable<Recipe>, Func<Recipe, bool>, Recipe, Recipe>(Enumerable.FirstOrDefault).Method
        };
        FieldInfo blacklist = null;
        if (enchant != null) {
            guarded.Add(typeof(Recipe).GetMethod("ContainsIngredient", new[] { typeof(int) }));
            guarded.Add(typeof(Item).GetMethod("get_ModItem"));
        }
        else {
            blacklist = owner.GetField("Blacklist");
            var flight = owner.Assembly.GetType("FargowiltasSouls.Content.Items.Accessories.Souls.FlightMasterySoul", true);
            guarded.Add(typeof(ModContent).GetMethod("ItemType").MakeGenericMethod(flight));
            guarded.Add(typeof(ModContent).GetMethod("GetInstance").MakeGenericMethod(flight));
            guarded.Add(typeof(HashSet<int>).GetMethod("Contains"));
            guarded.AddRange(owner.GetNestedType("<>c", BindingFlags.NonPublic).GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                .Where(m => m.Name.StartsWith("<PostSetupRecipes>")));
        }
        var guards = guarded.Select(m => DetourManager.GetDetourInfo(m)).ToArray();
        hooks.Add(new ILHook(setup, il => {
            var first = il.Instrs.Single(i => i.Operand is Mono.Cecil.MethodReference method && method.Name == "FirstOrDefault");
            var field = il.Instrs.First(i => i.Operand is Mono.Cecil.FieldReference f && f.Name == "modItem");
            var local = new VariableDefinition(il.Import(typeof(FargoIndex)));
            il.Body.Variables.Add(local);
            var c = new ILCursor(il);
            c.EmitDelegate<Func<FargoIndex>>(() => new FargoIndex());
            c.Emit(OpCodes.Stloc, local);
            c.Goto(first);
            c.Emit(OpCodes.Ldloc, il.Body.Variables[enchant == null ? 1 : 2]);
            c.Emit(OpCodes.Ldfld, (Mono.Cecil.FieldReference)field.Operand);
            c.Emit(OpCodes.Ldloc, local);
            c.Remove();
            c.EmitDelegate<Func<Recipe[], Func<Recipe, bool>, Recipe, ModItem, FargoIndex, Recipe>>((all, match, fallback, item, plan) => {
                if (StartupCache.Current == null || match.Method != predicate || guards.Any(g => g.IsDetoured) ||
                    blacklist != null && ((HashSet<int>)blacklist.GetValue(null))?.Comparer != EqualityComparer<int>.Default)
                    plan.Disabled = true;
                if (plan.Disabled) return all.FirstOrDefault(match, fallback);
                var found = plan.First(all, item.Type, enchant, match);
                if (Audit && found != all.FirstOrDefault(match, fallback)) throw new InvalidDataException("Fargo recipe relationship differs");
                return found;
            });
        }));
    }

    private sealed class FargoIndex
    {
        private Recipe[] source, candidates;
        private Dictionary<int, Recipe> outputs;
        public bool Disabled;

        public Recipe First(Recipe[] all, int type, Type enchant, Func<Recipe, bool> match)
        {
            if (source != all) {
                source = all;
                if (enchant == null) {
                    outputs = new Dictionary<int, Recipe>(all.Length);
                    foreach (var recipe in all) {
                        if (recipe?.createItem == null) { Disabled = true; return all.FirstOrDefault(match, null); }
                        outputs.TryAdd(recipe.createItem.type, recipe);
                    }
                    FastLoad.Mark($"Fargo crafting tree: indexed {outputs.Count} first outputs");
                }
                else {
                    // Keep ContainsIngredient live (including its quick-lookup group
                    // semantics). Only exclude recipes whose result cannot match.
                    var lookup = typeof(Recipe).GetField("requiredItemQuickLookup", BindingFlags.Instance | BindingFlags.NonPublic);
                    candidates = Array.FindAll(all, r => r?.createItem == null || enchant.IsInstanceOfType(r.createItem.ModItem) || lookup.GetValue(r) == null);
                    FastLoad.Mark($"Fargo enchantments: indexed {candidates.Length}/{all.Length} candidate recipes");
                }
            }
            return enchant == null ? outputs.GetValueOrDefault(type) : candidates.FirstOrDefault(match, null);
        }
    }

    // MagicCache groups by output before any filters run. Count then fill exact
    // arrays backwards, preserving first key appearance and source order.
    private static Dictionary<int, Recipe[]> Results(Recipe[] recipes)
    {
        var counts = new Dictionary<int, int>(recipes.Length);
        foreach (var row in recipes) CollectionsMarshal.GetValueRefOrAddDefault(counts, row.createItem.type, out _)++;
        var result = new Dictionary<int, Recipe[]>(counts.Count);
        foreach (var (id, count) in counts) result.Add(id, new Recipe[count]);
        for (int i = recipes.Length - 1; i >= 0; i--) {
            int id = recipes[i].createItem.type;
            result[id][--CollectionsMarshal.GetValueRefOrNullRef(counts, id)] = recipes[i];
        }
        FastLoad.Mark($"Magic Storage: indexed {result.Count} output buckets");
        return result;
    }

    private static bool Hooked(RuntimeMethodHandle handle) => PackPrograms.Hooked((MethodInfo)MethodBase.GetMethodFromHandle(handle));

    private static void InstallResults(ILContext il)
    {
        var start = il.Instrs.Single(i => i.Offset == 0x00d9);
        var setter = il.Instrs.Single(i => i.Offset == 0x0140 && i.Operand is Mono.Cecil.MethodReference method && method.Name == "set_ResultToRecipe");
        var c = new ILCursor(il).Goto(start);
        // The live enabled array is already on the evaluation stack. A hooked
        // selector or LINQ operator must see the full, original pipeline.
        c.EmitDelegate<Func<bool>>(() => StartupCache.Current != null && !PackPrograms.Hooked(new Func<IEnumerable<Recipe>, Recipe[]>(Enumerable.ToArray).Method));
        c.Emit(OpCodes.Brfalse, start);
        foreach (int offset in new[] { 0x00e7, 0x00f8, 0x010b, 0x012a, 0x013b }) {
            var method = (Mono.Cecil.MethodReference)il.Instrs.Single(i => i.Offset == offset).Operand;
            c.Emit(OpCodes.Ldtoken, method);
            c.EmitDelegate<Func<RuntimeMethodHandle, bool>>(Hooked);
            c.Emit(OpCodes.Brtrue, start);
        }
        if (Audit) {
            var expected = new VariableDefinition(il.Import(typeof(Dictionary<int, Recipe[]>)));
            il.Body.Variables.Add(expected);
            c.Emit(OpCodes.Dup);
            c.EmitDelegate<Func<Recipe[], Dictionary<int, Recipe[]>>>(Results);
            c.Emit(OpCodes.Stloc, expected);
            c.Goto(setter);
            c.Emit(OpCodes.Ldloc, expected);
            c.EmitDelegate<Func<Dictionary<int, Recipe[]>, Dictionary<int, Recipe[]>, Dictionary<int, Recipe[]>>>((actual, plan) => {
                if (plan != null && (!actual.Keys.SequenceEqual(plan.Keys) || actual.Any(pair => !pair.Value.SequenceEqual(plan[pair.Key]))))
                    throw new InvalidDataException("Magic Storage output order differs");
                return actual;
            });
        }
        else {
            c.EmitDelegate<Func<Recipe[], Dictionary<int, Recipe[]>>>(Results);
            c.Emit(OpCodes.Br, setter);
        }
    }

    internal static void Install(ILContext il, VariableDefinition unique)
    {
        InstallResults(il);
        var code = il.Instrs;
        var work = code.Single(i => i.Offset == 0x072b && i.Operand is Mono.Cecil.MethodReference method && method.Name == "ForEach");
        var scope = new ILCursor(il).Goto(work);
        scope.EmitDelegate<Action>(() => ancestors = StartupCache.Current == null ? null : new());
        scope.Goto(work, MoveType.After);
        scope.EmitDelegate<Action>(() => {
            if (ancestors != null) FastLoad.Mark("Magic Storage: indexed recursive recipe parents");
            ancestors = null;
        });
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
        foreach (var getter in new[] { getIngredient, getTile }) {
            c.Emit(OpCodes.Ldtoken, getter);
            c.EmitDelegate<Func<RuntimeMethodHandle, bool>>(Hooked);
            c.Emit(OpCodes.Brtrue, begin);
        }
        Arguments(c);
        c.Emit(OpCodes.Ldloc, unique);
        c.EmitDelegate<Func<Recipe[], Dictionary<int, List<Recipe>>, Dictionary<int, List<Recipe>>, bool, bool>>(Restore);
        c.Emit(OpCodes.Brtrue, end);
        c.Goto(end);
        c.EmitDelegate<Func<bool>>(() => key != null);
        c.Emit(OpCodes.Brfalse, end);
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
        if (cache == null || !unique || ingredients.Count != 0 || tiles.Count != 0 ||
            RecipeGroup.recipeGroups.Comparer != EqualityComparer<int>.Default) return false;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        writer.Write(Storage.ToByteArray());
        writer.Write(recipes.Length);
        foreach (var recipe in recipes) {
            writer.Write(recipe.requiredItem.Count);
            foreach (var item in recipe.requiredItem) writer.Write(item.type);
            List(writer, recipe.requiredTile);
            List(writer, recipe.acceptedGroups);
        }
        writer.Write(RecipeGroup.recipeGroups.Count);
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
