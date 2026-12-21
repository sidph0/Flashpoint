using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Terraria.ModLoader;

public static class Registrar
{
    private sealed record Factory(Func<int, ILoadable> Create, int Index);
    private static readonly ConditionalWeakTable<Type, Factory> Factories = new();
    private static readonly ConditionalWeakTable<Type, Func<ILoadable>> Compiled = new();
    internal static void Bind(Type type, Func<ILoadable> factory) => Compiled.Add(type, factory);
    private static int registrations;
    public static int Count => registrations;
    public static void Reset() => registrations = 0;

    public static void Prepare(Assembly assembly, List<Type> types)
    {
        if (types.Count == 0) return;
        // Emit only calls to live public constructors. No executable bytes are read
        // from a writable pack cache. Short switches keep individual JIT units small.
        const int size = 64;
        for (int start = 0; start < types.Count; start += size) {
            int count = Math.Min(size, types.Count - start);
            var method = new DynamicMethod("FlashpointCreate", typeof(ILoadable), new[] { typeof(int) }, assembly.ManifestModule);
            var il = method.GetILGenerator();
            var branches = new Label[count];
            for (int i = 0; i < count; i++) branches[i] = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Switch, branches);
            il.Emit(OpCodes.Newobj, typeof(IndexOutOfRangeException).GetConstructor(Type.EmptyTypes));
            il.Emit(OpCodes.Throw);
            for (int i = 0; i < count; i++) {
                var type = types[start + i];
                if (type.Assembly != assembly || !type.IsVisible || type.IsValueType || type.ContainsGenericParameters ||
                    type.IsAbstract || !typeof(ILoadable).IsAssignableFrom(type) || type.GetConstructor(Type.EmptyTypes) is not ConstructorInfo ctor)
                    throw new InvalidOperationException("Invalid constructor in registration manifest");
                il.MarkLabel(branches[i]);
                il.Emit(OpCodes.Newobj, ctor);
                il.Emit(OpCodes.Ret);
            }
            var create = method.CreateDelegate<Func<int, ILoadable>>();
            for (int i = 0; i < count; i++) Factories.Add(types[start + i], new Factory(create, i));
        }
    }

    // Called from the stock ILoadable autoloader, after all config and side checks.
    public static bool TryRegister(Mod mod, Type type)
    {
        Factory factory = null;
        if (!Compiled.TryGetValue(type, out var compiled) && !Factories.TryGetValue(type, out factory)) return false;
        ILoadable instance;
        try { instance = compiled != null ? compiled() : factory.Create(factory.Index); }
        catch (Exception ex) { throw new TargetInvocationException(ex); }
        mod.AddContent(instance);
        Interlocked.Increment(ref registrations);
        return true;
    }
}
