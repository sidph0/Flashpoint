using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Terraria.ModLoader;

public static class Registrar
{
    internal sealed class Entry
    {
        public Func<int, ILoadable> Create;
        public int Index;
        public Func<ILoadable> Compiled;
        public MethodInfo Factory, Block;
        public Action<Batch> Run;
        public ConstructorInfo Constructor;
        public bool NoAliases;
        public int Order = int.MaxValue;
    }
    private static readonly ConditionalWeakTable<Type, Entry> Entries = new();
    [ThreadStatic] private static Type activeType;
    [ThreadStatic] private static Entry active;
    private static Entry Find(Type type) => type == activeType ? active : Entries.TryGetValue(type, out var entry) ? entry : null;
    internal static void BindFactory(Type type, MethodInfo factory, MethodInfo block) =>
        Entries.Add(type, new Entry { Factory = factory, Block = block });
    private static readonly Type[] Categories = { typeof(ModItem), typeof(ModNPC), typeof(ModProjectile), typeof(ModTile), typeof(ModWall), typeof(ModBuff) };
    private static readonly int[] Counts = new int[Categories.Length];
    private static int total;
    private static byte[] capacities;
    internal static int TileForecast { get; private set; }
    public static int Capacity() => Math.Max(31, total);
    public static int Concurrency() => Environment.ProcessorCount;
    private static int registrations;
    public static int Count => registrations;
    public static void Reset()
    {
        registrations = total = 0;
        TileForecast = 0;
        capacities = null;
        Array.Clear(Counts);
    }

    internal static int Order(Type type) => Entries.TryGetValue(type, out var entry) ? entry.Order : int.MaxValue;

    internal static byte Describe(Type type)
    {
        if (!typeof(ILoadable).IsAssignableFrom(type)) return 0;
        byte flags = 4;
        if (!type.IsDefined(typeof(LegacyNameAttribute), false)) flags |= 8;
        for (int i = 0; i < Categories.Length; i++)
            if (Categories[i].IsAssignableFrom(type)) return (byte)(flags | ((i + 1) << 4));
        return flags;
    }

    internal static Entry[] Index(Type[] types, byte[] metadata)
    {
        Entry[] batch = null;
        Span<int> counts = stackalloc int[Categories.Length];
        counts.Clear();
        for (int i = 0; i < types.Length; i++) {
            var type = types[i];
            byte flags = metadata[i];
            if ((flags & 4) == 0) continue;
            if (!Entries.TryGetValue(type, out var entry)) {
                entry = new Entry { Constructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, Type.EmptyTypes) };
                Entries.Add(type, entry);
            }
            entry.NoAliases = (flags & 8) != 0;
            if ((flags & 1) != 0) {
                entry.Order = i;
                // Only pinned, typed public factories enter the ordered program.
                // A null instruction is a barrier: dispatch that type through tML.
                if (entry.Factory != null) (batch ??= new Entry[types.Length])[i] = entry;
            }
            int category = (flags >> 4) - 1;
            if ((uint)category < counts.Length) counts[category]++;
        }
        if (batch != null) {
            for (int i = 0; i < batch.Length; i++) {
                if (batch[i] is not { } first) continue;
                if (first.Block is { } block) {
                    // Every Create return type was checked against the live Type.
                    // Never JIT a group across missing types or custom dispatch.
                    int token = first.Factory.MetadataToken;
                    int count = block.MetadataToken - token;
                    if (count >= 2 && count <= batch.Length - i) {
                        int j = 1;
                        while (j < count && batch[i + j]?.Factory?.MetadataToken == token + j) j++;
                        if (j == count) {
                            first.Run = block.CreateDelegate<Action<Batch>>();
                            i += count - 1;
                            continue;
                        }
                    }
                }
                first.Compiled = first.Factory.CreateDelegate<Func<ILoadable>>();
            }
        }
        Interlocked.Add(ref total, types.Length);
        for (int i = 0; i < counts.Length; i++)
            if (counts[i] != 0) Interlocked.Add(ref Counts[i], counts[i]);
        return batch;
    }

    public static bool NoAliases(Type type) => type != null && Find(type)?.NoAliases == true;

    internal static bool Dispatch(Mod mod, Type type)
    {
        var entry = Find(type);
        if (entry == null || entry.Order == int.MaxValue) return false;
        Invoke(mod, type, entry, false);
        return true;
    }

    internal static void Invoke(Mod mod, Type type, Entry entry, bool compiled)
    {
        PackIndex.RegisteredOrder = entry.Order;
        // A Load callback can register other content. Keep the outer binding
        // available for its subsequent name lookup, even when the inner call fails.
        var previousType = activeType;
        var previous = active;
        activeType = type;
        active = entry;
        try {
            if (compiled) Register(mod, entry);
            else ILoadable.AutoloadImpl.Autoload(mod, type);
        }
        catch (Exception e) { throw new TargetInvocationException(e); }
        finally { activeType = previousType; active = previous; }
    }
    // One cursor per enumeration, including nested ones. A failing operation
    // leaves Position on the failing type; Replay resumes at the next one.
    public sealed class Batch
    {
        private readonly Mod mod;
        private readonly Type[] types;
        private readonly HashSet<Type> disabled;
        private readonly Action<Type> fallback;
        private long start;
        private bool constructing, adding;
        internal int Position;

        internal Batch(Mod mod, Type[] types, HashSet<Type> disabled, Action<Type> fallback)
        {
            this.mod = mod;
            this.types = types;
            this.disabled = disabled;
            this.fallback = fallback;
        }

        internal void Execute(int position, Action<Batch> run)
        {
            Position = position;
            try { run(this); }
            catch (Exception ex) when (constructing || adding) {
                var cause = constructing ? new TargetInvocationException(ex) : ex;
                constructing = adding = false;
                throw new TargetInvocationException(cause);
            }
        }

        public bool Begin()
        {
            var type = types[Position];
            if (disabled?.Contains(type) == true) { Position++; return false; }
            if (Replay.AutoloadDetoured) {
                fallback(type);
                Position++;
                return false;
            }
            PackIndex.RegisteredOrder = Position;
            adding = true;
            if (LoadProfile.Audit) start = LoadProfile.Begin();
            constructing = true;
            return true;
        }

        public void Add(object value)
        {
            constructing = false;
            var instance = (ILoadable)value;
            if (LoadProfile.Audit) LoadProfile.EndInstance(start, "Constructor.Generated", instance);
            mod.AddContent(instance);
            Interlocked.Increment(ref registrations);
            adding = false;
            Replay.Applied++;
            Position++;
        }
    }

    public static string[] EmptyAliases() => Array.Empty<string>();

    internal static void Reserve() => SizeRegistries(StartupCache.Current, false);
    internal static void Remember(StartupCache cache) => SizeRegistries(cache, true);

    private static void SizeRegistries(StartupCache cache, bool save)
    {
        if (total == 0 || cache == null) return;
        var mods = ModLoader.Mods;
        int length = Counts.Length * 2 + mods.Length;
        if (!save) capacities = cache.Read("registry-counts", length * sizeof(int));
        var observed = save ? new int[length] : null;
        int limit = Math.Max(4096, total * 4);
        int Hint(int index, int estimate)
        {
            if (capacities?.Length != length * sizeof(int)) return estimate;
            int count = BitConverter.ToInt32(capacities, index * sizeof(int));
            return (uint)count <= limit ? count : estimate;
        }
        void Size<T>(Type loader, string name, int index) where T : IModType
        {
            const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Static;
            int slot = index * 2;
            if (Counts[index] == 0 && Hint(slot, 0) == 0 && !save) return;
            var items = (List<T>)loader.GetField(name, fields).GetValue(null);
            var names = (Dictionary<string, T>)typeof(ModTypeLookup<T>).GetField("dict", fields).GetValue(null);
            if (save) {
                observed[slot] = items.Count;
                observed[slot + 1] = names.Count;
            }
            else {
                items.EnsureCapacity(Hint(slot, items.Count + Counts[index]));
                names.EnsureCapacity(Hint(slot + 1, names.Count + Counts[index]));
            }
        }
        Size<ModItem>(typeof(ItemLoader), "items", 0);
        Size<ModNPC>(typeof(NPCLoader), "npcs", 1);
        Size<ModProjectile>(typeof(ProjectileLoader), "projectiles", 2);
        if (!save) TileForecast = Hint(6, 0);
        Size<ModTile>(typeof(TileLoader), "tiles", 3);
        Size<ModWall>(typeof(WallLoader), "walls", 4);
        Size<ModBuff>(typeof(BuffLoader), "buffs", 5);
        var content = typeof(Mod).GetProperty("Content", BindingFlags.Instance | BindingFlags.NonPublic);
        var list = content.PropertyType.GetField("_content", BindingFlags.Instance | BindingFlags.NonPublic);
        int actual = 0;
        for (int i = 0; i < mods.Length; i++) {
            var mod = mods[i];
            var entries = (List<ILoadable>)list.GetValue(content.GetValue(mod));
            int slot = Counts.Length * 2 + i;
            if (save) observed[slot] = entries.Count;
            else {
                int count = Hint(slot, -1);
                if (count < 0 && mod.Code != null && mod.Code != typeof(Mod).Assembly) count = Loading.ContentTypes(mod.Code).Count();
                if (count <= 0 || count > limit - actual) continue;
                entries.EnsureCapacity(count);
                actual += count;
            }
        }
        if (save) {
            var data = MemoryMarshal.AsBytes(observed.AsSpan());
            if (!data.SequenceEqual(capacities)) cache.Save("registry-counts", data);
            capacities = null;
        }
        else total = Math.Max(total, actual);
    }

    // Eight eligible types broke even locally; leave a margin for disabled types
    // and first-use compilation. The switch still forces generation on small mods.
    private static readonly bool Force = Array.IndexOf(Environment.GetCommandLineArgs(), "-generatedregistration") >= 0;
    internal static void Install(Assembly assembly, Type[] types, byte[] flags)
    {
        // Fixed packs have already paid the code-generation cost in Forge.
        bool pinned = FixedPack.Active();
        if (!pinned && !Force && types.Length < 32) return;
        int count = 0;
        for (int i = 4; i < flags.Length; i += 5)
            if ((flags[i] & 4) != 0) count++;
        if (count == 0 || (!pinned && !Force && count < 32)) return;
        var eligible = new List<Type>(count);
        for (int i = 0; i < types.Length; i++)
            if ((flags[i * 5 + 4] & 4) != 0) eligible.Add(types[i]);
        if (pinned) FactoryCompiler.Bind(assembly, eligible);
        else if (RuntimeFeature.IsDynamicCodeSupported) Prepare(assembly, eligible);
    }

    public static void Prepare(Assembly assembly, List<Type> types)
    {
        if (types.Count == 0) return;
        // Emit only calls to live public constructors. No executable bytes are read
        // from a writable pack cache. Short switches keep individual JIT units small.
        const int size = 64;
        var invalid = typeof(IndexOutOfRangeException).GetConstructor(Type.EmptyTypes);
        for (int start = 0; start < types.Count; start += size) {
            int count = Math.Min(size, types.Count - start);
            var method = new DynamicMethod("FlashpointCreate", typeof(ILoadable), new[] { typeof(int) }, assembly.ManifestModule);
            var il = method.GetILGenerator();
            var branches = new Label[count];
            for (int i = 0; i < count; i++) branches[i] = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Switch, branches);
            il.Emit(OpCodes.Newobj, invalid);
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
            for (int i = 0; i < count; i++) Entries.Add(types[start + i], new Entry { Create = create, Index = i });
        }
    }

    // Called from the stock ILoadable autoloader, after all config and side checks.
    public static bool TryRegister(Mod mod, Type type)
    {
        var entry = Find(type);
        if (entry == null) return false;
        Register(mod, entry);
        return true;
    }

    private static void Register(Mod mod, Entry entry)
    {
        ILoadable instance;
        bool generated = entry.Factory != null || entry.Create != null;
        if (!generated && entry.Constructor == null) return;
        long start = LoadProfile.Audit ? LoadProfile.Begin() : 0;
        if (generated) {
            try {
                instance = entry.Factory != null
                    ? (entry.Compiled ??= entry.Factory.CreateDelegate<Func<ILoadable>>())()
                    : entry.Create(entry.Index);
            }
            catch (Exception ex) { throw new TargetInvocationException(ex); }
        }
        else {
            instance = (ILoadable)entry.Constructor.Invoke(null);
        }
        if (LoadProfile.Audit) LoadProfile.EndInstance(start, generated ? "Constructor.Generated" : "Constructor.Reflection", instance);
        mod.AddContent(instance);
        if (generated) Interlocked.Increment(ref registrations);
    }
}
