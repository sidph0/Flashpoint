using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;

public static class GlobalPlan
{
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;
    internal static readonly bool Control = Audit && Array.IndexOf(Environment.GetCommandLineArgs(), "-referenceglobals") >= 0;
    private static readonly List<Action> Reports = new();
    private static int owner;
    public static void Begin() => owner = Environment.CurrentManagedThreadId;
    // Count on MonoMod's ConcurrentDictionary takes all of its locks. Watch new
    // hooks instead, including ones installed by an earlier global in this pass.
    private static int revision;
    static GlobalPlan()
    {
        DetourManager.DetourApplied += _ => Interlocked.Increment(ref revision);
        DetourManager.ILHookApplied += _ => Interlocked.Increment(ref revision);
    }

    private readonly record struct Test(int First, int Last, Func<int> Content = null);
    private sealed record Rule(bool Late, Test[] Tests)
    {
        // A proven late guard is useful even when its body must stay live.
        internal readonly bool Indexed = Tests != null && !Tests.Any(t => t.Content != null);
        internal bool Contains(int id)
        {
            foreach (var t in Tests) if (id >= t.First && id <= t.Last) return true;
            return false;
        }
    }

    // Consume only complete release IL shapes. Branch offsets must point to the
    // specified suffix, not just to some other return in the method.
    private static bool Branch(ref ReadOnlySpan<byte> il, byte op, int suffix)
    {
        int size = il.Length >= 2 && il[0] == op ? 2 : il.Length >= 5 && il[0] == op + 13 ? 5 : 0;
        if (size == 0 || il.Length < size + suffix || il.Length - size - suffix !=
            (size == 2 ? (sbyte)il[1] : BitConverter.ToInt32(il[1..]))) return false;
        il = il[size..];
        return true;
    }

    private static bool Number(ref ReadOnlySpan<byte> il, out int n)
    {
        n = -1;
        if (il is [>= 0x16 and <= 0x1e, ..]) { n = il[0] - 0x16; il = il[1..]; }
        else if (il is [0x1f, _, ..]) { n = (sbyte)il[1]; il = il[2..]; }
        else if (il is [0x20, _, _, _, _, ..]) { n = BitConverter.ToInt32(il[1..]); il = il[5..]; }
        return n >= 0;
    }

    private static bool LoadType(ref ReadOnlySpan<byte> il, Module module, FieldInfo field)
    {
        if (il.Length < 6 || il[0] != 3 || il[1] != 0x7b || module.ResolveField(BitConverter.ToInt32(il[2..])) != field) return false;
        il = il[6..];
        return true;
    }

    private static Test[] Parse(ReadOnlySpan<byte> il, MethodBody body, Module module, Type entity)
    {
        var field = entity.GetField("type");
        if (field == null || !LoadType(ref il, module, field)) return null;
        // Release switch expressions may spill the type and boolean to locals.
        int local = -1;
        if (il is [>= 0x0a and <= 0x0d, _, ..] && il[1] == il[0] - 4) {
            local = il[1];
            if (body.LocalVariables[local - 6].LocalType != typeof(int)) return null;
            il = il[2..];
        }
        // Some Roslyn releases lower `is A or B or C` to two inversions:
        // a matching branch loads false, then the common return negates it.
        bool inverted = local >= 0 && il is [.., 0xfe, 1, 0x16, 0xfe, 1, 0x2b, 1, 0x16, 0x16, 0xfe, 1, 0x2a];
        List<Test> terms = null;
        while (true) {
            Test test;
            if (Number(ref il, out int first)) {
                test = new(first, first);
                if (il is [0x59, ..]) { // (uint)(type - first) <= span
                    il = il[1..];
                    if (!Number(ref il, out int span) || span > int.MaxValue - first) return null;
                    if (terms == null && il is [0xfe, 5, 0x2a]) return new[] { new Test(first, first + span - 1) };
                    bool direct = il is [0x35, 2, 0x17, 0x2a, 0x16, 0x2a] or [0xfe, 3, 0x16, 0xfe, 1, 0x2a];
                    bool spilled = il is [0x35, 4, 0x17, >= 0x0a and <= 0x0d, 0x2b, 2, 0x16, _, _, 0x2a] &&
                        il[3] == il[7] && il[8] == il[3] - 4 && body.LocalVariables[il[3] - 0x0a].LocalType == typeof(bool);
                    return terms == null && (direct || spilled) ? new[] { new Test(first, first + span) } : null;
                }
                // Paired signed bounds, both branching to the same false return.
                bool strict = Branch(ref il, 0x31, 2); // ble -> false
                if (strict || Branch(ref il, 0x32, 2)) { // blt -> false
                    if (terms != null || strict && first == int.MaxValue || !LoadType(ref il, module, field) || !Number(ref il, out int last)) return null;
                    if (il is [0x2f, 2, 0x17, 0x2a, 0x16, 0x2a] or [0xfe, 4, 0x2a, 0x16, 0x2a]) last--;
                    else if (il is not ([0x30, 2, 0x17, 0x2a, 0x16, 0x2a] or [0xfe, 2, 0x16, 0xfe, 1, 0x2a, 0x16, 0x2a])) return null;
                    return new[] { new Test(strict ? first + 1 : first, last) };
                }
            }
            else if (il.Length >= 5 && il[0] == 0x28 && module.ResolveMethod(BitConverter.ToInt32(il[1..])) is MethodInfo id &&
                id.IsConstructedGenericMethod && id.GetGenericMethodDefinition() == typeof(ModContent).GetMethod(entity.Name + "Type") &&
                !PackPrograms.Hooked(id)) {
                // Bind the exact closed engine getter, never a mod helper. Its ID
                // lives in a writable template.type: resolve it at the original
                // comparison, not before registration or across a mod callback.
                test = new(0, 0, id.CreateDelegate<Func<int>>());
                il = il[5..];
            }
            else return null;
            if (terms == null && il is [0xfe, 1, 0x2a]) return new[] { test };
            (terms ??= new()).Add(test);
            if (inverted ? il.Length == 12 : il is [0xfe, 1, 0x2a, 0x17, 0x2a]) return terms.ToArray();
            if (!Branch(ref il, 0x2e, inverted ? 5 : 2)) return null; // beq -> true
            if (local >= 0 && !il.IsEmpty && il[0] == local) il = il[1..];
            else if (!LoadType(ref il, module, field)) return null;
        }
    }

    private static Rule Compile(MethodInfo method, Type entity)
    {
        if (method.DeclaringType.IsGenericType || method.IsGenericMethod || !method.IsVirtual ||
            method.GetMethodImplementationFlags().HasFlag(MethodImplAttributes.Synchronized) || PackPrograms.Hooked(method)) return null;
        var body = method.GetMethodBody();
        if (body == null || body.ExceptionHandlingClauses.Count != 0) return null;
        ReadOnlySpan<byte> il = body.GetILAsByteArray();
        bool late = il is [4, .., 0x16, 0x2a];
        if (late) {
            var guard = il[1..];
            late = Branch(ref guard, 0x2c, 2); // ldarg.2; brfalse -> false
            if (late) il = guard;
        }
        Test[] tests;
        try {
            // A range may share the guard's false return; equality has its own ret.
            tests = late ? Parse(il[..^2], body, method.Module, entity) : null;
            tests ??= Parse(il, body, method.Module, entity);
        }
        catch (Exception ex) when (ex is TypeLoadException or System.IO.FileNotFoundException or System.IO.FileLoadException or MissingMemberException or ArgumentException or BadImageFormatException) {
            // Weak references are legal in a branch that never runs.
            tests = null;
        }
        return tests != null || late ? new(late, tests) : null;
    }

    private sealed class Plan<G,E> where G : GlobalType<E,G> where E : IEntityWithGlobals<G>
    {
        public readonly G[] Globals;
        private readonly int count;
        private readonly int[] slots;
        private readonly Rule[] rules;
        private readonly MethodInfo[] predicates;
        private readonly long[] calls, ticks, matched;
        private readonly Layout[] layouts;
        private int built;
        private int version;
        private sealed class Layout
        {
            internal int Last = -1;
            internal Layout Next;
            internal int[] Early, Late;
        }
        public static Plan<G,E> Current;

        public Plan(G[] globals, int typeCount)
        {
            version = Volatile.Read(ref revision);
            Globals = globals;
            count = typeCount;
            layouts = new Layout[count];
            slots = new int[globals.Length];
            rules = new Rule[globals.Length];
            predicates = new MethodInfo[globals.Length];
            if (Audit) {
                calls = new long[globals.Length * 2];
                ticks = new long[calls.Length];
                matched = new long[calls.Length];
            }
            var compiled = new Dictionary<MethodInfo, Rule>();
            var signature = new[] { typeof(E), typeof(bool) };
            for (int i = 0; i < globals.Length; i++) {
                var g = globals[i];
                slots[i] = g.PerEntityIndex;
                if (!g.ConditionallyAppliesToEntities) continue;
                var method = g.GetType().GetMethod(nameof(g.AppliesToEntity), signature);
                // Hundreds of globals can inherit the same late-only matcher.
                if (method.ReflectedType != method.DeclaringType)
                    method = method.DeclaringType.GetMethod(method.Name, signature);
                predicates[i] = method;
                if (method.GetBaseDefinition().DeclaringType != typeof(GlobalType<E,G>)) continue;
                if (!compiled.TryGetValue(method, out var rule)) compiled.Add(method, rule = Compile(method, typeof(E)));
                rules[i] = rule;
            }
            Index();
        }

        private void Index()
        {
            // Each distinct ordered set of matches owns one layout. Extend each
            // prefix at most once per global, including disjoint IDs and ranges.
            Array.Fill(layouts, new Layout());
            for (int i = 0; i < rules.Length; i++) {
                if (rules[i] is not { Indexed: true } rule) continue;
                foreach (var t in rule.Tests) {
                    int end = Math.Min(t.Last, count - 1);
                    for (int id = t.First; id <= end; id++) {
                        var prefix = layouts[id];
                        if (prefix.Last == i) continue;
                        if (prefix.Next?.Last != i) prefix.Next = new Layout { Last = i };
                        layouts[id] = prefix.Next;
                    }
                }
            }
        }

        private Layout For(int id)
        {
            var layout = layouts[id];
            if (layout.Early != null) return layout;
            var early = new List<int>();
            var second = new List<int>();
            for (int i = 0; i < Globals.Length; i++) {
                var rule = rules[i];
                if (rule is { Indexed: true } && !rule.Contains(id)) continue;
                if (rule?.Late != true) early.Add(i);
                // An unguarded match may first become true after defaults
                // change entity.type. The phase array excludes earlier hits.
                if (predicates[i] != null) second.Add(i);
            }
            built++;
            layout.Early = early.ToArray();
            layout.Late = second.ToArray();
            return layout;
        }

        private void RefreshHooks()
        {
            int current = Volatile.Read(ref revision);
            if (version == current) return;
            version = current;
            bool changed = false;
            for (int i = 0; i < rules.Length; i++) {
                if (rules[i] is not { } rule) continue;
                if (!PackPrograms.Hooked(predicates[i]) && (rule.Tests == null || rule.Indexed ||
                    !rule.Tests.Any(t => t.Content != null && PackPrograms.Hooked(t.Content.Method)))) continue;
                rules[i] = null;
                changed = true;
            }
            if (changed) Index();
        }

        private bool Applies(int i, E entity, bool second, bool full)
        {
            if (predicates[i] == null) return true;
            var rule = rules[i];
            if (!Audit) {
                if (full || rule?.Tests == null) return Globals[i].AppliesToEntity(entity, second);
                if (rule.Indexed) return true;
                foreach (var t in rule.Tests) if (entity.Type == (t.Content == null ? t.First : t.Content())) return true;
                return false;
            }
            int id = entity.Type;
            long start = Stopwatch.GetTimestamp();
            bool result = Globals[i].AppliesToEntity(entity, second);
            int k = i * 2 + (second ? 1 : 0);
            ticks[k] += Stopwatch.GetTimestamp() - start;
            calls[k]++;
            if (result) matched[k]++;
            // Do not double-invoke a live ID getter or dynamic matcher for audit.
            if (version == Volatile.Read(ref revision) && rule != null &&
                (!second && rule.Late ? result : rule.Indexed && result != rule.Contains(id)))
                throw new InvalidOperationException("Global applicability differs: " + Globals[i].FullName);
            return result;
        }

        internal void Initialize(E entity, G[] instances, Action<E> defaults, int[] phases)
        {
            for (int pass = 1; pass <= 2; pass++) {
                RefreshHooks();
                int passVersion = version;
                bool second = pass == 2;
                int initial = entity.Type;
                var layout = (uint)initial >= count ? null : For(initial);
                bool full = Audit || layout == null;
                var sequence = second ? layout?.Late : layout?.Early;
                int previous = -1, cursor = 0, auditCursor = 0;
                while (true) {
                    // Re-enter live dispatch after callbacks, even when only
                    // excluded globals remain or a nested call rebuilt the plan.
                    if (!full && (entity.Type != initial || passVersion != Volatile.Read(ref revision))) {
                        full = true;
                        cursor = previous + 1;
                    }
                    if (cursor >= (full ? Globals.Length : sequence.Length)) break;
                    int i = previous = full ? cursor++ : sequence[cursor++];
                    bool included = false;
                    if (Audit && sequence != null && auditCursor < sequence.Length && sequence[auditCursor] == i) {
                        included = true;
                        auditCursor++;
                    }
                    if (second && phases[i] != 0) continue;
                    bool compare = Audit && sequence != null && initial == entity.Type;
                    bool applies = Applies(i, entity, second, full);
                    if (compare && passVersion == Volatile.Read(ref revision) && applies != included && (applies || rules[i]?.Indexed == true))
                        throw new InvalidOperationException("Global layout differs: " + Globals[i].FullName);
                    if (!applies) continue;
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
            FastLoad.Mark($"Global {typeof(E).Name}: {rules.Count(r => r?.Indexed == true)} static predicates, {rules.Count(r => r is { Indexed: false, Tests: not null })} live ID predicates, {rules.Count(r => r?.Late == true)} late guards, {built} shared layouts, {calls?.Sum() ?? 0} audited calls");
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
            plan = Plan<G,E>.Current = new(GlobalList<G>.Globals, GlobalList<G>.EntityTypeCount);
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
