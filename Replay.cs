using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Terraria.ModLoader;

// Shadow registry: bind references to fresh instances in content order. Never
// invoke a constructor or a mod callback a second time to validate replay.
public static class Replay
{
    [Flags] private enum Effect : byte { Unknown = 0, Dynamic = 1, Register = 2, Constant = 4 }
    private readonly record struct Command(string Owner, Guid Kind, int Token, int Id, int Entity, Effect Effects);
    private static readonly List<Command> commands = new();
    private static readonly Dictionary<ILoadable, int> instances = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<object, int> entities = new(ReferenceEqualityComparer.Instance);
    private static bool recording;
    internal static bool Complete { get; private set; }
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");

    public static void Begin()
    {
        Clear();
        Complete = false;
        if (FixedPack.Active()) GlobalPlan.Begin();
        recording = FixedPack.Active() && Audit;
    }

    public static void Clear()
    {
        recording = false;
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
        // Effects are per operation. A literal defaults program never makes a
        // whole Load callback safe to skip. Only the binding is replayed.
        var effect = instance is ModSystem ? Effect.Dynamic : id >= 0 ? Effect.Register : Effect.Unknown;
        if (ContentDatabase.HasProgram(type)) effect |= Effect.Constant;
        if (type.GetMethod("Load", Type.EmptyTypes)?.DeclaringType?.Assembly != typeof(Mod).Assembly) effect |= Effect.Dynamic;
        if (!instances.TryAdd(instance, commands.Count)) return;
        commands.Add(new Command(mod.Name, type.Module.ModuleVersionId, type.MetadataToken, id, relation, effect));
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
        if (!recording) return;
        recording = false;
        try {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            foreach (var op in commands) Write(writer, op);
            var bytes = stream.GetBuffer().AsSpan(0, (int)stream.Length);
            var previous = cache.Read("registration", 32 << 20);
            bool matched = previous != null && bytes.SequenceEqual(previous);
            // Replay into an independent owner/type/ID registry only after the
            // complete command stream has matched. A changed profile recaptures.
            var slots = new Dictionary<(string, int), ILoadable>();
            var links = new Dictionary<int, object>();
            var live = new ILoadable[commands.Count];
            foreach (var pair in instances) live[pair.Value] = pair.Key;
            stream.Position = 0;
            using var input = new BinaryReader(matched ? new MemoryStream(previous, false) : stream);
            for (int i = 0; i < live.Length; i++) {
                var op = new Command(input.ReadString(), new Guid(input.ReadBytes(16)), input.ReadInt32(), input.ReadInt32(), input.ReadInt32(), (Effect)input.ReadByte());
                var obj = live[i];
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
            if (!matched) cache.Save("registration", bytes);
            FastLoad.Mark($"Replay shadow: {(matched ? "matched" : "captured")} {commands.Count} operations, {slots.Count} IDs, {links.Count} relationships");
        }
        finally { Clear(); }
    }
}
