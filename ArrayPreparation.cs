using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using ReLogic.Reflection;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

public static class ArrayPreparation
{
    private static Task<bool[][]> pending;
    private static volatile bool active;

    internal static void Start()
    {
        active = true;
        int tiles = Registrar.TileForecast;
        if (tiles > 0 && StartupCache.Current is { } cache)
            Queue(TileID.Count + tiles, cache.AssetBudget);
    }

    private static void Queue(int size, int budget)
    {
        // Include row headers, alignment and outer references. Never speculate a
        // quadratic allocation beyond the available headroom or 16 MiB.
        if (size <= 0 || size * (size + 40L) + 24 > Math.Min(budget, 16 << 20)) return;
        pending = Task.Run(() => {
            var rows = new bool[size][];
            for (int i = 0; i < size; i++) rows[i] = new bool[size];
            return rows;
        });
    }

    internal static void Reset()
    {
        active = false;
        pending = null;
        Array.Clear(idCopies);
    }

    // tML caches the first binder by (global type, method), not delegate type.
    // Publish the same typed binder; let tML handle pre-existing or racing queries.
    private static class Queries<T>
    {
        private static readonly Type Query = typeof(LoaderUtils.MethodOverrideQuery<T>);
        internal static readonly ConstructorInfo Ctor = Query.GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single();
        internal static readonly ConcurrentDictionary<MethodInfo, LoaderUtils.MethodOverrideQuery<T>> Cache =
            (ConcurrentDictionary<MethodInfo, LoaderUtils.MethodOverrideQuery<T>>)Query.GetField("_cache", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        private static readonly MethodInfo Create = Query.GetMethods().Single(m => m.Name == "Create" && m.IsGenericMethod);
        private static readonly MethodInfo TypeCheck = Query.GetMethod("AddTypeCheckIfNecessary", BindingFlags.Static | BindingFlags.NonPublic);
        private static readonly MethodInfo HasOverride = Query.GetMethod("HasOverride");
        private static readonly MethodInfo Bind = HasOverride.GetType().GetMethod(nameof(MethodInfo.CreateDelegate), new[] { typeof(Type), typeof(object) });
        private static readonly MethodInfo Binder = Query.GetProperty("Binder").GetMethod;
        private static readonly MethodInfo Method = Query.GetProperty("Method").GetMethod;

        internal static bool Hooked<F>() => PackPrograms.Hooked(Ctor) || PackPrograms.Hooked(Bind) ||
            PackPrograms.Hooked(HasOverride) || PackPrograms.Hooked(Binder) || PackPrograms.Hooked(Method) ||
            PackPrograms.Hooked(typeof(LoaderUtils).GetMethod("ToOverrideQuery").MakeGenericMethod(typeof(T), typeof(F))) ||
            PackPrograms.Hooked(typeof(LoaderUtils).GetMethod("ToMethodInfo").MakeGenericMethod(typeof(T), typeof(F))) ||
            PackPrograms.Hooked(Create.MakeGenericMethod(typeof(F))) || PackPrograms.Hooked(TypeCheck.MakeGenericMethod(typeof(F)));
    }

    public static bool TryBuildGlobalHook<T, F>(ref F[] destination, IList<T> globals, RuntimeMethodHandle target,
        RuntimeMethodHandle owner, RuntimeMethodHandle build) where T : class where F : Delegate
    {
        if (!active || globals?.GetType() != typeof(List<T>) ||
            PackPrograms.Hooked((MethodInfo)MethodBase.GetMethodFromHandle(owner)) ||
            PackPrograms.Hooked((MethodInfo)MethodBase.GetMethodFromHandle(build))) return false;

        var method = (MethodInfo)MethodBase.GetMethodFromHandle(target);
        RuntimeHelpers.RunClassConstructor(typeof(LoaderUtils).TypeHandle);
        if (Queries<T>.Cache.ContainsKey(method) || Queries<T>.Hooked<F>()) return false;

        Func<T, F> bind = global => (F)method.CreateDelegate(typeof(F), global);
        var query = (LoaderUtils.MethodOverrideQuery<T>)Queries<T>.Ctor.Invoke(new object[] { method, bind });
        if (!Queries<T>.Cache.TryAdd(method, query)) return false;
        // HasOverride compares the bound delegate's Method, not a method name
        // or declaring type. Keep that same delegate instead of binding twice.
        List<F> matches = null;
        foreach (var global in (List<T>)globals) {
            var bound = bind(global);
            if (bound.Method != method) (matches ??= new()).Add(bound);
        }
        destination = matches?.ToArray() ?? Array.Empty<F>();
        return true;
    }

    // Only pinned ID classes whose sole nonliteral ID field is Count qualify.
    // Capture before Search escapes. Never copy a mod-mutated live dictionary,
    // reuse its arrays, or bypass a static constructor or a named-set callback.
    private static readonly IdDictionary[] idCopies = new IdDictionary[6];

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern IdDictionary NewIds(int count);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_nameToId")]
    private static extern ref Dictionary<string, int> Names(IdDictionary ids);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_idToName")]
    private static extern ref Dictionary<int, string> Ids(IdDictionary ids);

    private static readonly MethodInfo CreateIds = typeof(IdDictionary).GetMethod("Create", new[] { typeof(Type), typeof(Type) });
    private static readonly ConstructorInfo IdCtor = typeof(IdDictionary).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic).Single();

    private static bool IdHooked(RuntimeMethodHandle create)
    {
        var factory = MethodBase.GetMethodFromHandle(create);
        return PackPrograms.Hooked(factory) || PackPrograms.Hooked(CreateIds) || PackPrograms.Hooked(IdCtor) ||
            PackPrograms.Hooked(factory.GetGenericArguments()[0].TypeInitializer);
    }

    public static void CaptureIds(IdDictionary source, int slot, RuntimeMethodHandle create)
    {
        if (active || idCopies[slot] != null || IdHooked(create)) return;
        var copy = NewIds(source.Count);
        var names = Names(copy);
        names.EnsureCapacity(Names(source).Count);
        foreach (var pair in Names(source)) names.Add(pair.Key, pair.Value);
        Ids(copy) = new(Ids(source));
        idCopies[slot] = copy;
    }

    public static IdDictionary TakeIds(int count, int slot, RuntimeMethodHandle create)
    {
        if (!active) return null;
        var copy = Interlocked.Exchange(ref idCopies[slot], null);
        return copy != null && copy.Count == count && !IdHooked(create) ? copy : null;
    }

    // The outer Array.Resize and every intervening write have already run.
    // Only fresh storage crosses threads; copy the live prefix at publication.
    public static bool TryResizeMerge(bool[][] merge, int size, bool unloading)
    {
        var job = Interlocked.Exchange(ref pending, null);
        if (unloading || job?.IsCompletedSuccessfully != true || job.Result.Length != size || merge?.Length != size ||
            PackPrograms.Hooked(typeof(TileLoader).GetMethod("ResizeArrays", BindingFlags.Static | BindingFlags.NonPublic)) ||
            PackPrograms.Hooked(typeof(Array).GetMethod(nameof(Array.Resize)).MakeGenericMethod(typeof(bool)))) return false;

        var rows = job.Result;
        for (int i = 0; i < size; i++) {
            var live = merge[i];
            if (live != null) {
                if (live.Length == size) continue;
                live.AsSpan(0, Math.Min(size, live.Length)).CopyTo(rows[i]);
            }
            merge[i] = rows[i];
        }
        return true;
    }

    // SetFactory may return recycled (even differently sized) buffers. Fill
    // exactly the returned buffer, then let the original sparse writes run.
    public static bool TryFill<T>(T[] buffer, T value, RuntimeMethodHandle owner) where T : struct
    {
        if (!active || buffer == null || PackPrograms.Hooked((MethodInfo)MethodBase.GetMethodFromHandle(owner))) return false;
        buffer.AsSpan().Fill(value);
        return true;
    }
}
