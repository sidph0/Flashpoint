using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;

// Daybreak examines every loadable type, including >12,000 generated asset and
// localization types in Souls. Prepare metadata, not Daybreak's eligibility,
// hook discovery, PreJITFilter, field attributes or static constructors.
public static class FargoRegistration
{
    private const BindingFlags StaticFields = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Guid Souls = new("060d5ccf-8791-4a07-92d3-4294d3a036d3");
    private static readonly Guid Crossmod = new("c5a125de-7be7-4269-b099-6bece24f1e3a");
    private static readonly ConditionalWeakTable<Assembly, Task<Plan>> Plans = new();
    private static readonly Type RuntimeType = typeof(object).GetType();
    private static readonly MethodInfo GetFields = RuntimeType.GetMethod(nameof(Type.GetFields), new[] { typeof(BindingFlags) });

    internal static void Prepare(Assembly assembly, Type[] types)
    {
        var version = assembly.ManifestModule.ModuleVersionId;
        if (version != Souls && version != Crossmod && version != Presentation.Wrath) return;
        if (!FixedPack.Active() || PackPrograms.Hooked(GetFields) || PackPrograms.Hooked(RuntimeType.GetProperty(nameof(Type.FullName)).GetMethod)) return;
        var snapshot = (Type[])types.Clone();
        Plans.AddOrUpdate(assembly, Task.Run(() => {
            try { return new Plan(snapshot); }
            catch (Exception ex) when (DiscoveryIndex.Unavailable(ex)) {
                // Let the live scan decide whether to inspect an optional type.
                return null;
            }
        }));
    }

    internal static void Clear() => Plans.Clear();

    private static Plan Ready(Type type) => type?.GetType() == RuntimeType &&
        Plans.TryGetValue(type.Assembly, out var task) && task.IsCompletedSuccessfully ? task.Result : null;

    internal sealed class Plan
    {
        private readonly record struct Row(int Index, int Rank, string Name, FieldInfo[] Fields);
        private readonly Dictionary<Type, Row> rows;

        internal Plan(Type[] types)
        {
            rows = new(types.Length, ReferenceEqualityComparer.Instance);
            int rank = 0;
            foreach (int index in Enumerable.Range(0, types.Length).OrderBy(i => types[i].FullName, StringComparer.InvariantCulture)) {
                var type = types[index];
                rows.Add(type, new Row(index, rank++, type.FullName, type.GetFields(StaticFields)));
            }
        }

        internal FieldInfo[] Fields(Type type) => rows.TryGetValue(type, out var row) ? row.Fields : null;

        // The original Where has run in the original order. Still invoke each
        // live key selector once, after filtering. Only project a subsequence
        // of the prepared order: duplicates, moved rows (including collation
        // ties), different keys or a new type all require a fresh stable sort.
        internal Type[] Order(Type[] selected, Func<Type, string> key, IComparer<string> comparer)
        {
            var ordered = new Type[rows.Count];
            int previous = -1;
            for (int i = 0; i < selected.Length; i++) {
                var type = selected[i];
                var name = key(type);
                if (type == null || !rows.TryGetValue(type, out var row) || row.Index <= previous || row.Name != name) {
                    var keys = new string[selected.Length];
                    for (int j = 0; j < i; j++) keys[j] = rows[selected[j]].Name;
                    keys[i] = name;
                    for (int j = i + 1; j < keys.Length; j++) keys[j] = key(selected[j]);
                    return Enumerable.Range(0, selected.Length).OrderBy(j => keys[j], comparer).Select(j => selected[j]).ToArray();
                }
                previous = row.Index;
                ordered[row.Rank] = type;
            }
            int count = 0;
            foreach (var type in ordered) if (type != null) selected[count++] = type;
            return selected;
        }
    }

    public static Type[] Order(IEnumerable<Type> source, Func<Type, string> key, IComparer<string> comparer)
    {
        var selected = source.ToArray();
        if (selected.Length > 1 && ReferenceEquals(comparer, StringComparer.InvariantCulture) && Ready(selected[0]) is { } plan)
            return plan.Order(selected, key, comparer);
        return selected.OrderBy(key, comparer).ToArray();
    }

    public static FieldInfo[] Fields(Type type, BindingFlags flags) =>
        flags == StaticFields && Ready(type)?.Fields(type) is { } fields && !PackPrograms.Hooked(GetFields)
            ? fields : type.GetFields(flags);

    internal static void Install(Type loader, List<ILHook> hooks)
    {
        if (loader.Module.ModuleVersionId != HookLoading.DaybreakBuild || !Plans.Any()) return;
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var scan = loader.GetMethod("Autoload_ResolveStaticHooks_CallOnLoads", hidden);
        var constructors = loader.GetMethod("RunStaticConstructors", hidden);
        if (scan?.MetadataToken == 100664738 && !PackPrograms.Hooked(scan)) hooks.Add(new ILHook(scan, il => {
            foreach (var op in il.Instrs) {
                if (!op.MatchCall(typeof(Enumerable), nameof(Enumerable.OrderBy)) ||
                    !op.Next.MatchCall(typeof(Enumerable), nameof(Enumerable.ToArray))) continue;
                op.Operand = il.Import(typeof(FargoRegistration).GetMethod(nameof(Order)));
                op.Next.OpCode = OpCodes.Nop;
                op.Next.Operand = null;
                break;
            }
        }));
        if (constructors?.MetadataToken == 100664749 && !PackPrograms.Hooked(constructors)) hooks.Add(new ILHook(constructors, il => {
            foreach (var op in il.Instrs) {
                if (!op.MatchCallvirt(typeof(Type), nameof(Type.GetFields)) || !op.Previous.MatchLdcI4((int)StaticFields)) continue;
                op.OpCode = OpCodes.Call;
                op.Operand = il.Import(typeof(FargoRegistration).GetMethod(nameof(Fields)));
                break;
            }
        }));
    }
}
