using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using ReLogic.Content;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;

// Resolve literal texture references offline. Never issue speculative requests
// for paths outside the owning archive, or interfere with custom content sources.
public static class ResourcePlan
{
    private sealed record Batch(Mod Mod, string[] Paths);
    private static readonly Dictionary<Type, Batch> demand = new();
    private static int groups;
    private static int waitMs;
    private static readonly HashSet<string> queued = new();
    private static readonly Queue<(Mod Mod, string Path)> pending = new();
    private static int lastItem = -1;
    private static StartupCache session;
    private const string Slot = "hunt-texture-wait";
    private static readonly Guid Hunt = new("ad57718c-6e23-45a7-8f32-04dd69a57e11");

    internal static void Compile(ModuleDefinition assembly, TmodFile file, byte[] key)
    {
        var cache = StartupCache.Current;
        string slot = Forge.Slot(file) + ".demand";
        if (cache.Read(slot, 4 << 20, key) != null) return;
        var available = AssetIndex.For(file).Textures.Select(e => e.Name[..^7]).ToHashSet(StringComparer.Ordinal);
        using var data = new MemoryStream();
        using var output = new BinaryWriter(data);
        string prefix = file.Name + "/";
        foreach (var t in assembly.GetTypes()) {
            if (t.IsAbstract || t.HasGenericParameters || t.BaseType == null) continue;
            bool trigger = t.BaseType.FullName is "Terraria.ModLoader.ModBiome" or "Terraria.ModLoader.ModItem" or
                "Terraria.ModLoader.ModNPC" or "Terraria.ModLoader.ModProjectile";
            if (!trigger) continue;
            var paths = new HashSet<string>();
            foreach (var method in t.Methods) {
                if (!method.HasBody) continue;
                foreach (var op in method.Body.Instructions) {
                    if (op.OpCode != OpCodes.Ldstr || op.Next?.Next?.Operand is not GenericInstanceMethod call ||
                        call.Name != "Request" || call.GenericArguments[0].FullName != typeof(Texture2D).FullName) continue;
                    string path = (string)op.Operand;
                    if (path.StartsWith(prefix, StringComparison.Ordinal)) path = path[prefix.Length..];
                    if (available.Contains(path)) paths.Add(path);
                }
            }
            if (t.BaseType.FullName is "Terraria.ModLoader.ModNPC" or "Terraria.ModLoader.ModProjectile" or "Terraria.ModLoader.ModItem") {
                string natural = t.FullName.Replace('.', '/');
                if (natural.StartsWith(prefix, StringComparison.Ordinal) && available.Contains(natural[prefix.Length..]))
                    paths.Add(natural[prefix.Length..]);
            }
            if (paths.Count == 0) continue;
            output.Write(t.MetadataToken.ToInt32());
            output.Write(paths.Count);
            foreach (string path in paths) output.Write(path);
        }
        cache.Save(slot, data.ToArray(), key);
    }

    internal static void Bind(Mod mod, TmodFile file, StartupCache cache)
    {
        if (!FixedPack.Active()) return;
        // This version redirects Content/ and Common/ only. Its physical Assets/
        // paths pass unchanged through the wrapper. Still respect pack overrides.
        if (mod.Code.ManifestModule.ModuleVersionId == Hunt &&
            mod.RootContentSource?.GetType().FullName == "CalamityHunt.Common.Utilities.SmartContentSource") {
            session = cache;
            var profile = cache.Read(Slot, sizeof(int));
            waitMs = profile?.Length == sizeof(int) ? BitConverter.ToInt32(profile) : 0;
            if (waitMs >= 100) Prefetch(mod, file);
        }
        if (mod.RootContentSource is not TModContentSource) return;
        // Recipe Browser enumerates NPC defaults during the first world tick.
        // Fargo asks synchronously for recolors then; queue the textures only,
        // leaving its mode/config tests and sprite-table changes at the live call.
        if (mod.Name == "FargowiltasSouls" && cache.AssetBudget >= 64 << 20) {
            const string folder = "Assets/Textures/EModeResprites/";
            int budget = 64 << 20;
            foreach (var entry in AssetIndex.For(file).Textures) {
                if (entry.Length > budget || !entry.Name.StartsWith(folder, StringComparison.Ordinal)) continue;
                string name = entry.Name[..^7];
                if (name.AsSpan(folder.Length).StartsWith("Gore_") || !Presentation.IsRootAsset(mod, name)) continue;
                mod.Assets.Request<Texture2D>(name, AssetRequestMode.AsyncLoad);
                budget -= entry.Length;
            }
            FastLoad.Mark($"Queued {(64 << 20) - budget} bytes of first-world recolors");
        }
        var data = cache.Read(Forge.Slot(file) + ".demand", 4 << 20, Forge.Key(file));
        if (data == null || data.Length == 0) return;
        var byToken = AssemblyManager.GetLoadableTypes(mod.Code).ToDictionary(t => t.MetadataToken);
        using var reader = new BinaryReader(new MemoryStream(data, false));
        while (reader.BaseStream.Position < data.Length) {
            int token = reader.ReadInt32();
            int count = reader.ReadInt32();
            var set = new List<string>();
            for (int i = 0; i < count; i++) {
                string path = reader.ReadString();
                if (!file.HasFile(path + ".rawimg")) continue;
                set.Add(path);
            }
            if (set.Count != 0 && byToken.TryGetValue(token, out var type)) demand[type] = new Batch(mod, set.ToArray());
        }
        groups++;
    }

    // Calamity Hunt builds these synchronous paths from prefixes, not literals.
    private static void Prefetch(Mod mod, TmodFile file)
    {
        int budget = 32 << 20;
        foreach (var entry in AssetIndex.For(file).Textures) {
            if (entry.Length > budget) continue;
            string name = entry.Name[..^7];
            if (!name.StartsWith("Assets/Textures/Extra/", StringComparison.Ordinal) &&
                !name.StartsWith("Assets/Textures/NPCs/Bosses/GoozmaBoss/", StringComparison.Ordinal)) continue;
            if (!Presentation.IsRootAsset(mod, name) || Presentation.Defer(mod.Name, name)) continue;
            mod.Assets.Request<Texture2D>(name, AssetRequestMode.AsyncLoad);
            budget -= entry.Length;
        }
        FastLoad.Mark($"Prefetched {(32 << 20) - budget} texture bytes after {waitMs} ms of blocking loads");
    }

    internal static void Record(Mod mod, TimeSpan wait)
    {
        if (session != null && mod.Name == "CalamityHunt") waitMs = Math.Max(waitMs, (int)wait.TotalMilliseconds);
    }

    internal static void Finish()
    {
        session?.Save(Slot, BitConverter.GetBytes(waitMs));
        session = null;
        if (groups > 0) FastLoad.Mark($"Prepared {demand.Count} first-use texture groups across {groups} mods");
        if (PackPrograms.Audit && demand.Count > 0) Main.RunOnMainThread(VerifyFirstUse).GetAwaiter().GetResult();
    }

    private static void VerifyFirstUse()
    {
        foreach (var batch in demand.Values) {
            var item = batch.Mod.GetContent<ModItem>().FirstOrDefault(i => demand.ContainsKey(i.GetType()));
            if (item == null) continue;
            long start = Stopwatch.GetTimestamp();
            Queue(item);
            while (pending.Count > 0) {
                int count = pending.Count;
                Drain(verify: true);
                if (count - pending.Count is < 1 or > 2) throw new InvalidDataException("Unexpected first-use texture batch");
            }
            if (queued.Count == 0) throw new InvalidDataException("No first-use textures queued");
            FastLoad.Mark($"Verified first-use queue: {queued.Count} textures in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
            return;
        }
    }

    internal static void Clear()
    {
        session = null;
        demand.Clear();
        pending.Clear();
        queued.Clear();
        lastItem = -1;
        groups = waitMs = 0;
    }

    private static void Queue(ModType owner)
    {
        if (owner == null || !AssetRepository.IsMainThread || !demand.Remove(owner.GetType(), out var batch)) return;
        foreach (string path in batch.Paths)
            if (queued.Add(batch.Mod.Name + "/" + path)) pending.Enqueue((batch.Mod, path));
    }

    public static void Biome(ModBiome biome, Player player)
    {
        if (player.whoAmI == Main.myPlayer && FixedPack.Active()) Queue(biome);
        biome.OnEnter(player);
    }

    public static void Boss(NPC npc)
    {
        if (npc.boss && !Main.gameMenu && FixedPack.Active()) Queue(npc.ModNPC);
    }

    public static void PlayerUpdate(Player player)
    {
        if (!FixedPack.Active() || Main.gameMenu || player.whoAmI != Main.myPlayer || !AssetRepository.IsMainThread) return;
        var item = player.HeldItem;
        if (item.type != lastItem) {
            lastItem = item.type;
            Queue(item.ModItem);
            if (item.shoot >= Terraria.ID.ProjectileID.Count && item.shoot < ProjectileLoader.ProjectileCount)
                Queue(ProjectileLoader.GetProjectile(item.shoot));
        }
        if (pending.Count != 0) Drain();
    }

    private static void Drain(bool verify = false)
    {
        long started = Stopwatch.GetTimestamp();
        for (int i = 0; i < 2 && pending.TryDequeue(out var work); i++) {
            if (Presentation.IsRootAsset(work.Mod, work.Path)) {
                work.Mod.Assets.Request<Texture2D>(work.Path, AssetRequestMode.AsyncLoad);
                if (verify && work.Mod.Assets.Request<Texture2D>(work.Path, AssetRequestMode.ImmediateLoad).Value.Width <= 0)
                    throw new InvalidDataException("Invalid first-use texture");
            }
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 0.5) break;
        }
    }
}
