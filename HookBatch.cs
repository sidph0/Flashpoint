using System;
using System.Reflection;
using System.Threading;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;

public static class HookBatch
{
    // Only verified adjacent subscriptions with no intervening calls to game code.
    // A new build, a different delegate or a different target takes the normal path.
    private static readonly Guid Calamity = new("7614607c-68d0-4303-b15c-f81f41595072");
    private static readonly Guid Tempest = new("4eab4274-e65d-47e8-bcca-b88d1232f847");
    [ThreadStatic] private static ILHook pending;
    [ThreadStatic] private static MethodBase target;
    [ThreadStatic] private static MethodInfo expected;
    [ThreadStatic] private static bool staging;
    [ThreadStatic] private static object staged;
    [ThreadStatic] private static object owner;
    private static int batches;
    public static int Count => Volatile.Read(ref batches);

    public static ILHook Create(MethodBase method, ILContext.Manipulator callback)
    {
        if (pending != null) {
            if (method == target && callback.Method == expected) {
                var second = new ILHook(method, callback, false);
                var first = TakePending();
                try { ApplyPair(first, second); }
                catch { second.Dispose(); throw; }
                return second;
            }
            Flush();
        }
        if (LoadProfile.InCallback && callback.Target == null) {
            var entry = callback.Method;
            string next = null;
            if (method.Name == "Damage" && entry.Name == "PreventVanillaWhipTagCrits" && entry.Module.ModuleVersionId == Calamity)
                next = "VanillaBossResistChanges";
            if (method.Name == "DoDraw" && entry.Name == "Main_DoDraw_WaterTargetReuse_IL" && entry.Module.ModuleVersionId == Tempest)
                next = "Main_DoDraw_BackgroundTargetReuse_IL";
            if (next != null) {
                expected = entry.DeclaringType.GetMethod(next, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                target = method;
                return pending = new ILHook(method, callback, false);
            }
        }
        return new ILHook(method, callback);
    }

    private static ILHook TakePending()
    {
        var first = pending;
        pending = null;
        expected = null;
        target = null;
        return first;
    }

    public static void Flush()
    {
        if (pending != null) TakePending().Apply();
    }

    public static void ApplyPair(ILHook first, ILHook second)
    {
        if (first == second || first.Method != second.Method || first.IsApplied || second.IsApplied || staging || staged != null)
            throw new ArgumentException("A batch requires two new hooks for one target");
        try {
            staging = true;
            first.Apply();
            staging = false;
            second.Apply();
            if (staged != null) throw new InvalidOperationException("Incomplete IL hook batch");
            Interlocked.Increment(ref batches);
        }
        catch {
            second.Undo();
            first.Undo();
            throw;
        }
        finally { staging = false; staged = owner = null; }
    }

    // Called by the pinned RuntimeDetour build under its original detour lock.
    // Only skip the first rebuild, not the graph insertion or either notification.
    public static bool Stage(object state, object hook)
    {
        if (!staging) return false;
        staging = false;
        owner = state;
        staged = hook;
        return true;
    }

    public static object TakeEvent(object state)
    {
        if (!ReferenceEquals(state, owner)) return null;
        var result = staged;
        staged = owner = null;
        return result;
    }
}
