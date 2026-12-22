using System;
using System.Collections.Concurrent;
using System.Reflection;
using System.Threading;
using MonoMod.Core;
using MonoMod.RuntimeDetour;

// A private engine slot replaces Hook's generated invocation adapter and its
// orig trampoline. MonoMod still orders, synchronizes, publishes and retires
// every edge; only the default factory's trampoline-to-next jump is managed.
public sealed class NativeLink : ICoreDetour
{
    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly ConcurrentDictionary<MethodBase, NativeLink> Slots = new();
    private static int bindings, redirects;
    public static int Bindings => bindings;
    public static int Redirects => redirects;

    public MethodInfo Entry { get; }
    public MethodInfo Trampoline { get; }
    public Delegate Original { get; }
    public Delegate Callback { get; private set; }
    private volatile Delegate next;
    public Delegate Next => next ?? throw new Exception($"{Trampoline} should've been detoured!");

    private NativeLink(MethodInfo entry, MethodInfo trampoline, Type orig)
    {
        Entry = entry;
        Trampoline = trampoline;
        Original = trampoline.CreateDelegate(orig);
    }

    // Called after Hook's normal source/target/orig validation. Don't broaden
    // its IL 'call' semantics to virtual dispatch or boxed value-type receivers.
    public static NativeLink Bind(Hook hook, object receiver, Type orig, IDetourFactory factory)
    {
        if (orig == null || !FixedPack.Active() || orig.Module != typeof(Terraria.On_Utils).Module || !orig.Name.StartsWith("orig_", StringComparison.Ordinal) ||
            !ReferenceEquals(factory, DetourFactory.Default) || hook.Config != null || DetourContext.Current != null ||
            hook.Source is not MethodInfo source || source.Module != typeof(Terraria.Utils).Module ||
            source.DeclaringType.GetNestedType("<OnLinks>", BindingFlags.NonPublic) is not { } owner ||
            hook.Target is not { IsVirtual: false, IsGenericMethod: false, DeclaringType.IsValueType: false } callback ||
            orig.DeclaringType?.GetNestedType("hook_" + orig.Name[5..]) is not { } handler) return null;

        var action = Delegate.CreateDelegate(handler, receiver, callback, throwOnBindFailure: false);
        if (action == null) return null;
        // The generated methods are private, pinned engine code, never mod
        // methods. A busy slot is not reusable after Undo: Apply can follow it.
        lock (Slots) {
            for (int i = 0; ; i++) {
                string key = $"{source.Name}${orig.MetadataToken}${i}";
                if (owner.GetMethod("Next$" + key, Hidden) is not { } trampoline) return null;
                if (!Slots.TryGetValue(trampoline, out var link)) {
                    link = new NativeLink(owner.GetMethod("Invoke$" + key, Hidden), trampoline, orig);
                    owner.GetField("Slot$" + key, Hidden).SetValue(null, link);
                    Slots[trampoline] = link;
                }
                if (link.Callback != null) continue;
                // Hook permits relaxed compatibility. A different overload
                // must not borrow this slot just because its name matches.
                var args = source.GetParameters();
                var signature = trampoline.GetParameters();
                int offset = source.IsStatic ? 0 : 1;
                if (source.ReturnType != trampoline.ReturnType || args.Length + offset != signature.Length ||
                    offset == 1 && signature[0].ParameterType != source.DeclaringType) return null;
                for (int j = 0; j < args.Length; j++)
                    if (args[j].ParameterType != signature[j + offset].ParameterType) return null;
                link.Callback = action;
                Interlocked.Increment(ref bindings);
                return link;
            }
        }
    }

    // Both ordinary disposal and the deferred return of a stolen trampoline
    // reach TrampolinePool.Return. Never put a static slot in its dynamic pool.
    public static bool Release(MethodInfo method)
    {
        if (!Slots.TryGetValue(method, out var link)) return false;
        lock (Slots) link.Callback = null;
        return true;
    }

    public static bool Owns(MethodBase method) => Slots.ContainsKey(method);

    public static ICoreDetour Connect(IDetourFactory factory, MethodBase source, MethodBase target, bool apply)
    {
        if (apply && ReferenceEquals(factory, DetourFactory.Default) && Slots.TryGetValue(source, out var link) &&
            target is MethodInfo { IsStatic: true } method) {
            // ILHook bodies and stock invocation adapters can be DynamicMethods.
            // Relaxed MonoMod signatures not bindable by the CLR keep their jump.
            Delegate tail;
            try { tail = method.CreateDelegate(link.Original.GetType()); }
            catch (ArgumentException) { return factory.CreateDetour(source, target, apply); }
            link.Target = target;
            link.next = tail;
            Interlocked.Increment(ref redirects);
            return link;
        }
        return factory.CreateDetour(source, target, apply);
    }

    public MethodBase Source => Trampoline;
    public MethodBase Target { get; private set; }
    public bool IsApplied => next != null;
    public void Apply() => next = ((MethodInfo)Target).CreateDelegate(Original.GetType());
    public void Undo() => next = null;
    public void Dispose()
    {
        Undo();
        Target = null;
    }
}
