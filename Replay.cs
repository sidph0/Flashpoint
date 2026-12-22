using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

// Execute the bound registration program in content order. The optional shadow
// audit observes actual AddContent results; it never re-runs a constructor or Load.
public static class Replay
{
    [Flags] private enum Effect : byte { Unknown = 0, Dynamic = 1, Register = 2, Constant = 4 }
    private readonly record struct Command(string Owner, Guid Kind, int Token, int Id, int Entity, Effect Effects);
    private static readonly List<Command> commands = new();
    private static readonly Dictionary<ILoadable, int> instances = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<object, int> entities = new(ReferenceEqualityComparer.Instance);
    private static bool recording;
    private static BinaryReader previous;
    private static int reused;
    internal static bool Complete { get; private set; }
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");

    private static class Hooks
    {
        internal static readonly MethodDetourInfo Aggregate = DetourManager.GetDetourInfo(
            typeof(LoaderUtils).GetMethod(nameof(LoaderUtils.ForEachAndAggregateExceptions)).MakeGenericMethod(typeof(Type)));
        internal static readonly MethodDetourInfo Dispatch = DetourManager.GetDetourInfo(typeof(Mod).GetMethod(nameof(Mod.TryAutoload)));
        internal static readonly MethodDetourInfo Standard = DetourManager.GetDetourInfo(typeof(ILoadable.AutoloadImpl).GetMethod(nameof(ILoadable.AutoloadImpl.Autoload)));
    }

    internal static bool AggregateDetoured => Hooks.Aggregate.IsDetoured;
    internal static bool AutoloadDetoured => Hooks.Dispatch.IsDetoured || Hooks.Standard.IsDetoured;
    internal static int Applied { get; set; }
    internal static int Blocks { get; private set; }

    internal static void Execute(Mod mod, Type[] types, Registrar.Entry[] batch, HashSet<Type> disabled, Action<Type> fallback)
    {
        List<Exception> errors = null;
        Registrar.Batch cursor = null;
        for (int i = 0; i < types.Length; i++) {
            var type = types[i];
            var entry = batch[i];
            try {
                if (entry?.Run is { } run) {
                    cursor ??= new Registrar.Batch(mod, types, disabled, fallback);
                    cursor.Execute(i, run);
                    i = cursor.Position - 1;
                    Blocks++;
                    continue;
                }
                if (disabled?.Contains(type) == true) continue;
                // An earlier constructor or Load may have installed a hook. Decide
                // before each operation; never retry an operation that has started.
                if (entry == null || AutoloadDetoured) {
                    fallback(type);
                    continue;
                }
                Registrar.Invoke(mod, type, entry, true);
                Applied++;
            }
            catch (Exception ex) {
                if (entry?.Run != null) i = cursor.Position;
                ex.Data["contentType"] = types[i];
                (errors ??= new()).Add(ex);
            }
        }
        LoaderUtils.RethrowAggregatedExceptions((IReadOnlyCollection<Exception>)errors ?? Array.Empty<Exception>());
    }

    public static void Begin()
    {
        Clear();
        Complete = false;
        var cache = StartupCache.Current;
        Registrar.Reserve();
        if (FixedPack.Active()) ContentDatabase.BeginRoutes();
        ArrayPreparation.Start();
        if (FixedPack.Active()) GlobalPlan.Begin();
        if (FixedPack.Active() && Audit) Record(cache);
        cache?.Hooks?.BeginRegistration();
    }

    internal static void Record(StartupCache cache)
    {
        recording = true;
        if (cache.Read("registration", 32 << 20) is { } data)
            previous = new BinaryReader(new MemoryStream(data, false));
    }

    public static void Clear()
    {
        recording = false;
        previous?.Dispose();
        previous = null;
        Blocks = Applied = reused = 0;
        commands.Clear();
        instances.Clear();
        entities.Clear();
    }

    public static void Added(Mod mod, ILoadable instance)
    {
        if (!recording) return;
        var type = instance.GetType();
        (int id, object entity) = instance switch {
            ModItem i => (i.Type, (object)i.Item),
            ModNPC n => (n.Type, n.NPC),
            ModProjectile p => (p.Type, p.Projectile),
            ModTile t => (t.Type, null),
            ModBuff b => (b.Type, null),
            ModWall w => (w.Type, null),
            _ => (-1, null)
        };
        int relation = -1;
        if (entity != null && !entities.TryGetValue(entity, out relation)) {
            relation = entities.Count;
            entities.Add(entity, relation);
        }
        if (!instances.TryAdd(instance, commands.Count)) return;
        var effect = instance is ModSystem ? Effect.Dynamic : id >= 0 ? Effect.Register : Effect.Unknown;
        if (ContentDatabase.HasProgram(type)) effect |= Effect.Constant;
        var current = new Command(mod.Name, type.Module.ModuleVersionId, type.MetadataToken, id, relation, effect);
        // A matching module and token identify the same Load declaration. Reuse
        // its classification, never the result of running Load or assigning IDs.
        if (previous != null) {
            if (Match(current, out var saved)) {
                if (saved.Effects != Classify(type, effect)) throw new InvalidDataException("Registration effects differ");
                commands.Add(saved);
                reused++;
                return;
            }
            previous.Dispose();
            previous = null;
        }
        commands.Add(current with { Effects = Classify(type, effect) });
    }

    private static Effect Classify(Type type, Effect effect) =>
        type.GetMethod("Load", Type.EmptyTypes)?.DeclaringType?.Assembly != typeof(Mod).Assembly ? effect | Effect.Dynamic : effect;

    private static bool Match(Command current, out Command saved)
    {
        saved = default;
        if (previous.BaseStream.Position == previous.BaseStream.Length) return false;
        try {
            string owner = previous.ReadString();
            Span<byte> guid = stackalloc byte[16];
            previous.BaseStream.ReadExactly(guid);
            saved = new Command(owner, new Guid(guid), previous.ReadInt32(), previous.ReadInt32(), previous.ReadInt32(), (Effect)previous.ReadByte());
            return saved == current || saved == (current with { Effects = current.Effects | Effect.Dynamic });
        }
        catch (Exception ex) when (ex is IOException or FormatException) { return false; }
    }

    private static void Write(BinaryWriter output, Command op)
    {
        output.Write(op.Owner);
        Span<byte> guid = stackalloc byte[16];
        op.Kind.TryWriteBytes(guid);
        output.Write(guid);
        output.Write(op.Token);
        output.Write(op.Id);
        output.Write(op.Entity);
        output.Write((byte)op.Effects);
    }

    public static void Finish(StartupCache cache)
    {
        if (!recording) {
            if (Applied != 0) FastLoad.Mark($"Compiled registration dispatches: {Applied}, {Blocks} direct blocks");
            return;
        }
        recording = false;
        try {
            bool matched = previous != null && previous.BaseStream.Position == previous.BaseStream.Length;
            var slots = new Dictionary<(string, int), ILoadable>(commands.Count);
            var links = new Dictionary<int, object>(entities.Count);
            foreach (var (obj, index) in instances) {
                var op = commands[index];
                if (obj.GetType().MetadataToken != op.Token || obj.GetType().Module.ModuleVersionId != op.Kind)
                    throw new InvalidDataException("Shadow command does not match live type");
                if (obj is not ModType content || op.Id < 0) continue;
                (string kind, int id, object entity, bool linked) = content switch {
                    ModItem m => ("item", m.Type, (object)m.Item, m.Item.ModItem == m),
                    ModNPC n => ("npc", n.Type, n.NPC, n.NPC.ModNPC == n),
                    ModProjectile p => ("projectile", p.Type, p.Projectile, p.Projectile.ModProjectile == p),
                    ModTile t => ("tile", t.Type, null, true),
                    ModWall w => ("wall", w.Type, null, true),
                    ModBuff b => ("buff", b.Type, null, true),
                    _ => throw new InvalidDataException("Unknown replay operation")
                };
                if (!slots.TryAdd((kind, id), obj) || op.Owner != content.Mod.Name || id != op.Id ||
                    (entity != null && (!linked || !links.TryAdd(op.Entity, entity) && !ReferenceEquals(links[op.Entity], entity)))) {
                    if (Audit) throw new InvalidDataException($"Shadow registration differs at {op.Owner} {kind} {id}");
                    FastLoad.Mark("Replay rejected: live registration retained");
                    return;
                }
            }
            Complete = true;
            if (!matched) {
                using var stream = new MemoryStream();
                using var writer = new BinaryWriter(stream);
                foreach (var op in commands) Write(writer, op);
                cache.Save("registration", stream.GetBuffer().AsSpan(0, (int)stream.Length));
            }
            FastLoad.Mark($"Replay shadow: {(matched ? "matched" : "captured")} {commands.Count} operations, {reused} reused, {slots.Count} IDs, {links.Count} relationships, {Applied} compiled dispatches");
        }
        finally { Clear(); }
    }
}
