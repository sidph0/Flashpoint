using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

public static class GlobalPlan
{
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    internal static readonly bool Control = Audit && Array.IndexOf(Environment.GetCommandLineArgs(), "-referenceglobals") >= 0;
    private static readonly List<Action> Reports = new();
    private static int owner;
    public static void Begin() => owner = Environment.CurrentManagedThreadId;
    private static readonly IDictionary Detours = (IDictionary)typeof(DetourManager)
        .GetField("detourStates", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null);

    // Only a complete, side-effect-free IL shape qualifies: entity.type == literal,
    // optionally guarded by lateInstantiation. Never fold a static mod field or call.
    public static bool Literal(MethodInfo method, Type entity, out int id, out bool late)
    {
        id = -1;
        late = false;
        var body = method.GetMethodBody();
        if (body == null || body.ExceptionHandlingClauses.Count != 0 || method.GetMethodImplementationFlags().HasFlag(MethodImplAttributes.Synchronized)) return false;
        var il = body.GetILAsByteArray().AsSpan();
        if (il.Length >= 5 && il[0] == 4 && il[1] == 0x2c && il[2] == il.Length - 5 && il[^2] == 0x16 && il[^1] == 0x2a) {
            il = il[3..^2];
            late = true;
        }
        if (il.Length < 10 || il[0] != 3 || il[1] != 0x7b || il[^3] != 0xfe || il[^2] != 1 || il[^1] != 0x2a) return false;
        var literal = il[6..^3];
        if (literal.Length == 1 && literal[0] is >= 0x16 and <= 0x1e) id = literal[0] - 0x16;
        else if (literal.Length == 2 && literal[0] == 0x1f) id = (sbyte)literal[1];
        else if (literal.Length == 5 && literal[0] == 0x20) id = BitConverter.ToInt32(literal[1..]);
        else return false;
        return id >= 0 && method.Module.ResolveField(BitConverter.ToInt32(il[2..])) == entity.GetField("type");
    }

    private sealed class Plan<G,E> where G : GlobalType<E,G> where E : IEntityWithGlobals<G>
    {
        public readonly G[] Globals;
        private readonly int count;
        private readonly int[] slots;
        private readonly ulong[][] masks;
        private readonly bool[] late;
        private readonly MethodInfo[] predicates;
        private readonly long[] calls, ticks, matched;
        private readonly Layout[] layouts;
        private readonly bool[] exceptions;
        private Layout common;
        private int built;
        private int initialDetours;
        private sealed record Layout(int[] Early, int[] Late);
        public static Plan<G,E> Current;

        public Plan(G[] globals)
        {
            Globals = globals;
            count = GlobalList<G>.EntityTypeCount;
            layouts = new Layout[count];
            exceptions = new bool[count];
            initialDetours = Detours.Count;
            slots = new int[globals.Length];
            masks = new ulong[globals.Length][];
            late = new bool[globals.Length];
            predicates = new MethodInfo[globals.Length];
            calls = new long[globals.Length * 2];
            ticks = new long[calls.Length];
            matched = new long[calls.Length];
            for (int i = 0; i < globals.Length; i++) {
                var g = globals[i];
                slots[i] = g.PerEntityIndex;
                if (!g.ConditionallyAppliesToEntities) continue;
                var method = predicates[i] = g.GetType().GetMethod(nameof(g.AppliesToEntity), new[] { typeof(E), typeof(bool) });
                if (Literal(method, typeof(E), out int id, out late[i]) && id < count && !Detoured(method)) {
                    masks[i] = new ulong[(count + 63) / 64];
                    masks[i][id >> 6] |= 1UL << (id & 63);
                    exceptions[id] = true;
                }
            }
        }

        private static bool Detoured(MethodInfo method) => Detours.Contains(MonoMod.Core.Platforms.PlatformTriple.Current.GetIdentifiable(method));
        private bool Allows(int i, int id, bool second) => masks[i] == null || ((uint)id < count && late[i] == second && (masks[i][id >> 6] & (1UL << (id & 63))) != 0);

        private Layout For(int id)
        {
            if (layouts[id] != null) return layouts[id];
            if (!exceptions[id] && common != null) return layouts[id] = common;
            var early = new List<int>();
            var second = new List<int>();
            for (int i = 0; i < Globals.Length; i++) {
                if (Allows(i, id, false)) early.Add(i);
                if (predicates[i] != null && Allows(i, id, true)) second.Add(i);
            }
            built++;
            var layout = new Layout(early.ToArray(), second.ToArray());
            if (!exceptions[id]) common = layout;
            return layouts[id] = layout;
        }

        private bool Applies(int i, E entity, bool second)
        {
            if (predicates[i] == null) return true;
            if (!Audit && masks[i] != null && !Detoured(predicates[i])) return Allows(i, entity.Type, second);
            long start = Audit ? Stopwatch.GetTimestamp() : 0;
            bool result = Globals[i].AppliesToEntity(entity, second);
            if (Audit) {
                int k = i * 2 + (second ? 1 : 0);
                ticks[k] += Stopwatch.GetTimestamp() - start;
                calls[k]++;
                if (result) matched[k]++;
                if (masks[i] != null && result != Allows(i, entity.Type, second)) throw new InvalidOperationException("Global applicability differs: " + Globals[i].FullName);
            }
            return result;
        }

        internal void Initialize(E entity, G[] instances, Action<E> defaults, int[] phases)
        {
            for (int pass = 1; pass <= 2; pass++) {
                bool second = pass == 2;
                int initial = entity.Type;
                if (Detours.Count != initialDetours) {
                    initialDetours = Detours.Count;
                    for (int i = 0; i < masks.Length; i++) {
                        if (masks[i] == null || !Detoured(predicates[i])) continue;
                        masks[i] = null;
                        Array.Clear(layouts);
                        common = null;
                    }
                }
                bool unavailable = (uint)initial >= count;
                var plan = unavailable ? null : For(initial);
                var sequence = second ? plan?.Late : plan?.Early;
                // Audit evaluates all live predicates and checks both included and excluded slots.
                bool full = Audit || unavailable;
                int previous = -1;
                for (int j = 0; j < (full ? Globals.Length : sequence.Length); j++) {
                    if (!full && entity.Type != initial) { full = true; j = previous + 1; }
                    int i = previous = full ? j : sequence[j];
                    if (second && phases[i] != 0) continue;
                    if (!Applies(i, entity, second)) continue;
                    var g = Globals[i];
                    int slot = slots[i];
                    if (slot >= 0) instances[slot] = g.InstancePerEntity ? g.NewInstance(entity) : g;
                    phases[i] = pass;
                }
                if (!second) defaults(entity);
                for (int j = 0; j < (full ? Globals.Length : sequence.Length); j++) {
                    int i = full ? j : sequence[j];
                    if (phases[i] != pass) continue;
                    (slots[i] < 0 ? Globals[i] : instances[slots[i]])?.SetDefaults(entity);
                }
            }
        }

        internal void Report()
        {
            FastLoad.Mark($"Global {typeof(E).Name}: {masks.Count(m => m != null)} static predicates, {built} shared layouts, {calls.Sum()} audited calls");
            if (Audit) for (int i = 0; i < Globals.Length; i++) {
                if (predicates[i] == null) continue;
                int k = i * 2;
                FastLoad.Mark($"Predicate {Globals[i].FullName}: early {matched[k]}/{calls[k]}, late {matched[k+1]}/{calls[k+1]}, {1000.0 * (ticks[k] + ticks[k+1]) / Stopwatch.Frequency:F3} ms");
            }
            Current = null;
        }
    }

    public static bool Initialize<G,E>(E entity, G[] instances, Action<E> defaults, Array times)
        where G : GlobalType<E,G> where E : IEntityWithGlobals<G>
    {
        if (Control || !FixedPack.Active() || owner != Environment.CurrentManagedThreadId || StartupCache.Current == null ||
            (uint)entity.Type >= GlobalList<G>.EntityTypeCount) return false;
        var plan = Plan<G,E>.Current;
        if (plan == null || plan.Globals != GlobalList<G>.Globals) {
            plan = Plan<G,E>.Current = new(GlobalList<G>.Globals);
            Reports.Add(plan.Report);
        }
        plan.Initialize(entity, instances, defaults, (int[])times);
        return true;
    }

    private static void Validate<E,G>(System.IO.BinaryWriter output, Dictionary<int, E> samples)
        where E : Terraria.Entity, IEntityWithGlobals<G> where G : GlobalType<E,G>
    {
        var lookup = typeof(Terraria.ModLoader.Core.GlobalLoaderUtils<G,E>);
        foreach (string name in new[] { "SlotPerEntityGlobals", "HookSetDefaultsEarly", "HookSetDefaultsLate" }) {
            var lists = (G[][])lookup.GetField(name, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            foreach (var group in lists) {
                output.Write(group.Length);
                foreach (var g in group) output.Write(g.StaticIndex);
            }
        }
        foreach (var (id, entity) in samples.OrderBy(p => p.Key)) {
            output.Write(id);
            output.Write(entity.Type);
            output.Write(entity.width);
            output.Write(entity.height);
        }
    }

    internal static void Finish()
    {
        if (Audit && owner != 0 && StartupCache.Current == null && Replay.Complete) {
            using var output = new System.IO.BinaryWriter(System.IO.File.Create(System.IO.Path.Combine(
                System.IO.Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "entities.local.bin")));
            Validate<Terraria.Item, GlobalItem>(output, Terraria.ID.ContentSamples.ItemsByType);
            Validate<Terraria.NPC, GlobalNPC>(output, Terraria.ID.ContentSamples.NpcsByNetId);
            Validate<Terraria.Projectile, GlobalProjectile>(output, Terraria.ID.ContentSamples.ProjectilesByType);
            output.Write(Terraria.ID.ItemID.Sets.IsAMaterial.Length);
            foreach (bool material in Terraria.ID.ItemID.Sets.IsAMaterial) output.Write(material);
            var lookup = typeof(Terraria.Recipe).GetField("requiredItemQuickLookup", BindingFlags.Instance | BindingFlags.NonPublic);
            for (int i = 0; i < Terraria.Recipe.numRecipes; i++) {
                var entries = (Array)lookup.GetValue(Terraria.Main.recipe[i]);
                output.Write(entries.Length);
                foreach (var entry in entries) {
                    output.Write((int)entry.GetType().GetField("itemIdOrRecipeGroup").GetValue(entry));
                    output.Write((int)entry.GetType().GetField("stack").GetValue(entry));
                }
            }
        }
        owner = 0;
        foreach (var report in Reports) report();
        Reports.Clear();
    }
}
