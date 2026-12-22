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
    private static volatile ConditionalWeakTable<object, Func<object>> requests, completions;

    internal static void Prepare(Assembly assembly, List<ILHook> hooks)
    {
        var version = assembly.ManifestModule.ModuleVersionId;
        if (version == Storage) {
            const string path = "MagicStorage.Common.Systems.RecurrentRecipes.";
            var tree = assembly.GetType(path + "RecursionTree", true);
            InstallSort(assembly, hooks);
            InstallMessages(assembly, hooks);
            typeof(StoragePlan).GetMethod(nameof(InstallTrees), BindingFlags.Static | BindingFlags.NonPublic)
                .MakeGenericMethod(tree).Invoke(null, new object[] { hooks });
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

    // Each worker sends a request and a completion per recipe. Both structs
    // contain only that worker and a new AutoResetEvent(false). SendMessage
    // always waits for the manager's Set before returning, so the next send
    // can reuse the consumed event. Keep both messages, all waits, progress
    // callbacks, worker assignments and the separate failure channel intact.
    private static Func<object, bool> ReuseMessage<T>(Type worker, string operation) where T : struct
    {
        const BindingFlags hidden = BindingFlags.NonPublic;
        var manager = worker.Assembly.GetType("MagicStorage.Common.Threading.WorkManager", true);
        var send = manager.GetMethod("SendMessage", hidden | BindingFlags.Static).MakeGenericMethod(typeof(T));
        var ctor = typeof(T).GetConstructors().Single();
        var guards = new MethodBase[] {
            worker.GetMethod(operation, hidden | BindingFlags.Instance), ctor, send,
            manager.GetMethod("ReadOneMessage", hidden | BindingFlags.Static),
            typeof(T).GetMethod("get_Wait"), typeof(T).GetMethod("OnMessageRead"), typeof(T).GetMethod("OnMessageSend")
        }.Select(m => DetourManager.GetDetourInfo(m)).ToArray();
        var dispatch = send.CreateDelegate<Func<T, object>>();
        ConditionalWeakTable<object, Func<object>>.CreateValueCallback bind = source => {
            var message = (T)ctor.Invoke(new[] { source });
            return () => dispatch(message);
        };
        bool request = operation == "SendRequest";
        return source => {
            var pool = request ? requests : completions;
            if (pool == null || source.GetType() != worker) return false;
            foreach (var guard in guards) if (guard.IsDetoured) return false;
            pool.GetValue(source, bind)();
            return true;
        };
    }

    private static void InstallMessages(Assembly assembly, List<ILHook> hooks)
    {
        Type Threading(string name) => assembly.GetType("MagicStorage.Common.Threading." + name, true);
        var loop = Threading("Work").GetNestedType("<TickLoop>d__9", BindingFlags.NonPublic)
            .GetMethod("MoveNext", BindingFlags.NonPublic | BindingFlags.Instance);
        if (DetourManager.GetDetourInfo(loop).IsDetoured) return;
        var worker = Threading("IndexedWork`1").MakeGenericType(typeof(Recipe));
        hooks.Add(new ILHook(loop, il => {
            void Reuse(string operation, Type message) {
                var call = il.Instrs.Single(i => i.OpCode == OpCodes.Callvirt && i.Operand is Mono.Cecil.MethodReference m && m.Name == operation);
                var reuse = typeof(StoragePlan).GetMethod(nameof(ReuseMessage), BindingFlags.NonPublic | BindingFlags.Static)
                    .MakeGenericMethod(message).Invoke(null, new object[] { worker, operation });
                var c = new ILCursor(il).Goto(call);
                c.Emit(OpCodes.Dup);
                c.EmitDelegate((Func<object, bool>)reuse);
                c.Emit(OpCodes.Brfalse, call);
                c.Emit(OpCodes.Pop);
                c.Emit(OpCodes.Ldnull);
                c.Emit(OpCodes.Br, call.Next);
            }
            Reuse("SendRequest", Threading("RequestForEachWorkMessage`1").MakeGenericType(typeof(Recipe)));
            Reuse("SendCompletion", Threading("ForEachWorkCompletedMessage"));
        }));
    }

    // The pinned constructor builds a HashSet and three LINQ iterators even for
    // a single item. Keep its group expansion intact for grouped recipes. Never
    // share a mutable RecursionTree, even between identical ingredients.
    private static List<T> Trees<T>(int type, HashSet<int> group, Dictionary<int, Recipe[]> outputs,
        List<Recipe> blocked, Func<Recipe, T> create)
    {
        var result = new List<T>();
        if (group == null) Append(type);
        else foreach (int id in group) Append(id);
        return result;

        void Append(int id) {
            if (!outputs.TryGetValue(id, out var rows)) return;
            foreach (var recipe in rows) {
                if (recipe.Disabled) continue;
                // MagicCache.IsRecipeBlocked uses ReferenceEqualityComparer, not
                // recipe history equality. Read the current list on every visit.
                int i = 0;
                while (i < blocked.Count && !ReferenceEquals(blocked[i], recipe)) i++;
                if (i == blocked.Count) result.Add(create(recipe));
            }
        }
    }

    private static void InstallTrees<T>(List<ILHook> hooks)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var assembly = typeof(T).Assembly;
        var cache = assembly.GetType("MagicStorage.Common.Systems.MagicCache", true);
        var owner = assembly.GetType("MagicStorage.Common.Systems.RecurrentRecipes.RecipeIngredientInfo", true);
        var ctor = owner.GetConstructors(hidden).Single();
        if (DetourManager.GetDetourInfo(ctor).IsDetoured) return;
        var selectors = owner.GetNestedType("<>c", BindingFlags.NonPublic);
        var make = selectors.GetMethod("<.ctor>b__5_2", hidden);
        var closure = cache.GetNestedType("<>c__DisplayClass92_0", BindingFlags.NonPublic);
        var blocked = cache.GetField("blockedRecipeRecursion", BindingFlags.NonPublic | BindingFlags.Static);
        var results = cache.GetMethod("get_ResultToRecipe");
        // Ingredients also checks this getter via PackPrograms.Hooked. Query
        // it without creating a MonoMod detour state for an unhooked method.
        var disabled = typeof(Recipe).GetMethod("get_Disabled");
        var guards = new MethodBase[] {
            selectors.GetMethod("<.ctor>b__5_0", hidden), selectors.GetMethod("<.ctor>b__5_1", hidden), make,
            cache.GetMethod("IsRecipeBlocked", BindingFlags.NonPublic | BindingFlags.Static), results,
            closure.GetConstructor(Type.EmptyTypes), closure.GetMethod("<IsRecipeBlocked>b__0", hidden),
            typeof(ReferenceEqualityComparer).GetMethod("get_Instance"),
            typeof(ReferenceEqualityComparer).GetMethod("Equals", BindingFlags.Instance | BindingFlags.Public,
                null, new[] { typeof(object), typeof(object) }, null),
            new Func<IEnumerable<Recipe>, Func<Recipe, bool>, bool>(Enumerable.Any).Method,
            new Func<IEnumerable<int>, Func<int, IEnumerable<Recipe>>, IEnumerable<Recipe>>(Enumerable.SelectMany).Method,
            new Func<IEnumerable<Recipe>, Func<Recipe, bool>, IEnumerable<Recipe>>(Enumerable.Where).Method,
            new Func<IEnumerable<Recipe>, Func<Recipe, T>, IEnumerable<T>>(Enumerable.Select).Method,
            new Func<IEnumerable<T>, List<T>>(Enumerable.ToList).Method
        }.Select(m => DetourManager.GetDetourInfo(m)).ToArray();
        var create = make.CreateDelegate<Func<Recipe, T>>(selectors.GetField("<>9").GetValue(null));
        hooks.Add(new ILHook(ctor, il => {
            var start = il.Instrs.Single(i => i.Offset == 0x2b && i.OpCode == OpCodes.Newobj);
            var expand = il.Instrs.Single(i => i.Offset == 0x91 && i.OpCode == OpCodes.Ldarg_0);
            var store = il.Instrs.Single(i => i.Offset == 0x104 && i.OpCode == OpCodes.Stfld);
            var source = (Mono.Cecil.FieldReference)il.Instrs.Single(i => i.Offset == 0x15).Operand;
            var c = new ILCursor(il).Goto(start);
            c.EmitDelegate<Func<bool>>(() => {
                if (ancestors == null || Audit || PackPrograms.Hooked(disabled)) return false;
                foreach (var guard in guards) if (guard.IsDetoured) return false;
                return true;
            });
            var fast = new VariableDefinition(il.Import(typeof(bool)));
            il.Body.Variables.Add(fast);
            c.Emit(OpCodes.Dup);
            c.Emit(OpCodes.Stloc, fast);
            c.Emit(OpCodes.Brfalse, start);
            c.Emit(OpCodes.Ldarg_1);
            c.Emit(OpCodes.Ldfld, source);
            c.EmitDelegate<Func<Recipe, bool>>(r => r.acceptedGroups.Count != 0);
            c.Emit(OpCodes.Brtrue, start);
            c.Emit(OpCodes.Ldnull);
            c.Emit(OpCodes.Stloc_1);
            // The original foreach leaves its protected region at expand.
            var skip = c.DefineLabel();
            c.Emit(OpCodes.Br, skip);
            c.Goto(expand, MoveType.AfterLabel);
            c.MarkLabel(skip);
            c.Emit(OpCodes.Ldloc, fast);
            c.Emit(OpCodes.Brfalse, expand);
            c.Emit(OpCodes.Ldarg_0);
            c.Emit(OpCodes.Ldloc_0);
            c.Emit(OpCodes.Ldloc_1);
            c.Emit(OpCodes.Call, results);
            c.Emit(OpCodes.Ldsfld, blocked);
            c.EmitDelegate<Func<int, HashSet<int>, Dictionary<int, Recipe[]>, List<Recipe>, object>>(
                (id, group, outputs, excluded) => Trees(id, group, outputs, excluded, create));
            c.Emit(OpCodes.Castclass, ((Mono.Cecil.FieldReference)store.Operand).FieldType);
            c.Emit(OpCodes.Br, store);
        }));
    }

    // SortClassList.Compare runs both class scans for every comparison, then
    // SafeOrdering repeats the comparison in reverse. Cache only the two loop
    // results for one stock default sort. Keep the comparer, tie breaks, reverse
    // consistency check and exception tracking in the mod.
    [ThreadStatic] private static (Item Item, int Rank)[] ranks;
    private delegate bool Lookup(Item left, Item right, out int a, out int b);

    private static bool TryRanks(Item left, Item right, out int a, out int b)
    {
        a = b = 0;
        var table = ranks;
        if (table == null || (uint)left.type >= table.Length || (uint)right.type >= table.Length) return false;
        ref var x = ref table[left.type];
        ref var y = ref table[right.type];
        if (!ReferenceEquals(x.Item, left) || !ReferenceEquals(y.Item, right)) return false;
        a = x.Rank;
        b = y.Rank;
        return true;
    }

    private static void Remember(Item item, int rank)
    {
        var table = ranks;
        if (table == null || (uint)item.type >= table.Length) return;
        ref var entry = ref table[item.type];
        if (Audit && ReferenceEquals(entry.Item, item) && entry.Rank != rank) throw new InvalidDataException("Magic Storage sort class changed");
        entry = (item, rank);
    }

    private static void InstallSort(Assembly assembly, List<ILHook> hooks)
    {
        Type Sort(string name) => assembly.GetType("MagicStorage.Sorting." + name, true);
        var classes = Sort("SortClassList");
        var compare = classes.GetMethod("Compare");
        var create = Sort("SortingCacheDictionary").GetMethod("Create", BindingFlags.NonPublic | BindingFlags.Instance);
        var option = assembly.GetType("MagicStorage.CrossMod.SortDefault", true);
        var comparerHooks = DetourManager.GetDetourInfo(compare);
        if (comparerHooks.IsDetoured || DetourManager.GetDetourInfo(create).IsDetoured) return;
        var checks = classes.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .Where(m => m != compare).Concat(new[] {
                option.GetMethod("get_Sorter"), Sort("CompareDefault").GetMethod("Compare"),
                assembly.GetType("MagicStorage.SafeOrdering`1", true).MakeGenericType(typeof(Item)).GetMethod("Compare"),
                Sort("DefaultSortClass").GetMethod("get_Pass"), Sort("DefaultSortClass").GetMethod("get_Compare"),
                Sort("CompareValue").GetMethod("Compare"), Sort("CompareDamage").GetMethod("Compare"), Sort("CompareName").GetMethod("Compare"),
                typeof(Item).GetMethod("CountsAsClass", new[] { typeof(DamageClass) }), typeof(Item).GetMethod("get_DamageType"),
                typeof(Item).GetMethod("get_Name"), typeof(Lang).GetMethod("GetItemNameValue"), typeof(Lang).GetMethod("GetItemName"),
                typeof(Terraria.Localization.LocalizedText).GetMethod("get_Value"),
                new Func<IEnumerable<(Item, int)>, (Item, int)[]>(Enumerable.ToArray).Method
            }).Concat(new[] { "Type", "Melee", "Ranged", "Magic", "Summon", "Throwing", "Default" }
                .Select(name => typeof(DamageClass).GetMethod("get_" + name))).ToArray();
        hooks.Add(new ILHook(compare, il => {
            var finish = il.Instrs.Single(i => i.Offset == 0x78 && i.OpCode == OpCodes.Ldloc_0);
            var c = new ILCursor(il).Goto(finish, MoveType.AfterLabel);
            c.Emit(OpCodes.Ldarg_0);
            c.Emit(OpCodes.Ldloc_0);
            c.EmitDelegate<Action<Item, int>>(Remember);
            c.Emit(OpCodes.Ldarg_1);
            c.Emit(OpCodes.Ldloc_1);
            c.EmitDelegate<Action<Item, int>>(Remember);
            if (Audit) return;
            c.Goto(0);
            c.Emit(OpCodes.Ldarg_0);
            c.Emit(OpCodes.Ldarg_1);
            c.Emit(OpCodes.Ldloca, il.Body.Variables[0]);
            c.Emit(OpCodes.Ldloca, il.Body.Variables[1]);
            c.EmitDelegate<Lookup>(TryRanks);
            c.Emit(OpCodes.Brtrue, finish);
        }));
        hooks.Add(new ILHook(create, il => {
            var array = il.Instrs.Single(i => i.Offset == 0xcd && i.Operand is Mono.Cecil.MethodReference m && m.Name == "ToArray");
            var c = new ILCursor(il).Goto(array);
            c.Emit(OpCodes.Ldarg_1);
            c.Remove();
            c.EmitDelegate<Func<IEnumerable<(Item, int)>, object, (Item, int)[]>>((source, sorting) => {
                if (sorting.GetType() != option || StartupCache.Current == null || ranks != null || comparerHooks.FirstDetour != null ||
                    comparerHooks.ILHooks.Count() != 1 || checks.Any(PackPrograms.Hooked))
                    return source.ToArray();
                ranks = new (Item, int)[Terraria.ID.ContentSamples.ItemsByType.Count];
                try {
                    var sorted = source.ToArray();
                    FastLoad.Mark($"Magic Storage: indexed default sort classes for {sorted.Length} samples");
                    return sorted;
                }
                finally { ranks = null; }
            });
        }));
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
        scope.EmitDelegate<Action>(() => {
            bool active = StartupCache.Current != null;
            ancestors = active ? new() : null;
            requests = active && !Audit ? new() : null;
            completions = active && !Audit ? new() : null;
            if (active) FastLoad.Mark("Magic Storage: initializing recursive recipe trees");
        });
        scope.Goto(work, MoveType.After);
        scope.EmitDelegate<Action>(() => {
            requests = completions = null;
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
        if (values.Count != 0) writer.Write(MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(values)));
    }

    private static bool ReadBuckets(ref ReadOnlySpan<int> input, Recipe[] recipes, Dictionary<int, List<Recipe>> map)
    {
        if (input.IsEmpty || (uint)input[0] > (input.Length - 1) / 2) return false;
        int count = input[0];
        input = input[1..];
        map.EnsureCapacity(count);
        for (int i = 0; i < count; i++) {
            if (input.Length < 2 || (uint)input[1] > input.Length - 2) return false;
            int id = input[0], size = input[1];
            var positions = input.Slice(2, size);
            input = input[(size + 2)..];
            var entries = new List<Recipe>(size);
            CollectionsMarshal.SetCount(entries, size);
            var dest = CollectionsMarshal.AsSpan(entries);
            for (int j = 0; j < dest.Length; j++) {
                int position = positions[j];
                if ((uint)position >= recipes.Length) return false;
                dest[j] = recipes[position];
            }
            if (!map.TryAdd(id, entries)) return false;
        }
        return true;
    }

    public static bool Restore(Recipe[] recipes, Dictionary<int, List<Recipe>> ingredients, Dictionary<int, List<Recipe>> tiles, bool unique)
    {
        key = previous = null;
        var cache = StartupCache.Current;
        if (cache == null || !unique || ingredients.Count != 0 || tiles.Count != 0 ||
            RecipeGroup.recipeGroups.Comparer != EqualityComparer<int>.Default) return false;
        using var data = new MemoryStream(checked(24 + recipes.Length * 8 * sizeof(int)));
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
        ReadOnlySpan<int> input = MemoryMarshal.Cast<byte, int>(previous);
        if (previous.Length % sizeof(int) != 0 || !ReadBuckets(ref input, recipes, ingredients) ||
            !ReadBuckets(ref input, recipes, tiles) || !input.IsEmpty) {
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
