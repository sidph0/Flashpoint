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
    private const string HuntSlot = "hunt-immediate";
    private const string TextureRoot = "Assets/Textures/";

    internal static void Compile(ModuleDefinition assembly, TmodFile file, byte[] key)
    {
        var cache = StartupCache.Current;
        if (assembly.Mvid == Hunt && cache.Read(HuntSlot, 16 << 10, key) == null)
            cache.Save(HuntSlot, CompileHunt(assembly, file), key);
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
        if (mod.Code.ManifestModule.ModuleVersionId == Hunt && mod.RootContentSource?.GetType() is { } source &&
            source.Assembly == mod.Code && source.FullName == "CalamityHunt.Common.Utilities.SmartContentSource") {
            var plan = cache.Read(HuntSlot, 16 << 10, Forge.Key(file));
            if (plan is { Length: > 0 } && plan.Length % sizeof(int) == 0) {
                // The pinned set totals 65 MiB. The old 32 MiB cap admitted only
                // 31 of 159 immediate assets, leaving many one-frame waits.
                PrefetchHunt(mod, file, plan, Math.Min(cache.AssetBudget / 2, 72 << 20));
                return;
            }
            session = cache;
            var profile = cache.Read(Slot, sizeof(int));
            waitMs = profile?.Length == sizeof(int) ? BitConverter.ToInt32(profile) : 0;
            if (waitMs >= 100) Prefetch(mod, file);
        }
        if (mod.RootContentSource is not TModContentSource) return;
        if (mod.Name == "FargowiltasSouls" && cache.AssetBudget >= 64 << 20)
            WorldEntry.StageRecolors(mod, AssetIndex.For(file).Textures);
        var rows = cache.Registration?.TakeDemand(file) ?? ReadDemand(cache, Forge.Slot(file), Forge.Key(file));
        if (rows == null) return;
        var byToken = AssemblyManager.GetLoadableTypes(mod.Code).ToDictionary(t => t.MetadataToken);
        foreach (var (token, paths) in rows) {
            int valid = 0;
            foreach (string path in paths)
                if (file.HasFile(path + ".rawimg")) paths[valid++] = path;
            if (valid != 0 && byToken.TryGetValue(token, out var type))
                demand[type] = new Batch(mod, valid == paths.Length ? paths : paths[..valid]);
        }
        groups++;
    }

    internal static List<(int Token, string[] Paths)> ReadDemand(StartupCache cache, string slot, byte[] key)
    {
        using var data = cache.OpenSection(slot + ".demand", 4 << 20, key);
        if (data == null || data.Length == 0) return null;
        using var reader = new BinaryReader(data);
        var rows = new List<(int, string[])>();
        while (data.Position < data.Length) {
            int token = reader.ReadInt32();
            int count = reader.ReadInt32();
            if ((uint)count > data.Length - data.Position) throw new InvalidDataException("Invalid texture path count");
            var paths = new string[count];
            for (int i = 0; i < count; i++) paths[i] = reader.ReadString();
            rows.Add((token, paths));
        }
        return rows;
    }

    // SmartContentSource maps Content/ to Assets/Textures/ *after* ReLogic's
    // cache lookup. Complement redirected offsets so the prefetch and the real
    // synchronous call use exactly the same logical key, not two GPU assets.
    private static byte[] CompileHunt(ModuleDefinition assembly, TmodFile file)
    {
        var entries = AssetIndex.Entries(file);
        var offsets = new HashSet<int>();
        bool Texture(string path, bool redirect = false) {
            if (!entries.TryGetValue(path + ".rawimg", out var entry)) return false;
            offsets.Add(redirect ? ~entry.Offset : entry.Offset);
            return true;
        }
        foreach (var type in assembly.GetTypes()) {
            bool directory = type.FullName is "CalamityHunt.AssetDirectory/Textures" or "CalamityHunt.AssetDirectory/Textures/Goozma"
                or "CalamityHunt.AssetDirectory/Textures/AuricSouls" or "CalamityHunt.AssetDirectory/Effects";
            foreach (var method in type.Methods) {
                if (method.Name != (directory ? ".cctor" : "Load") || !method.HasBody) continue;
                foreach (var op in method.Body.Instructions) {
                    if (op.OpCode != OpCodes.Ldstr) continue;
                    string value = (string)op.Operand;
                    if (directory && op.Previous?.Operand is FieldReference field && field.Name is "AssetPath" or "GoozmaPrefix") {
                        string path = (field.Name == "AssetPath" ? "Assets/" : TextureRoot + "NPCs/Bosses/GoozmaBoss/") + value;
                        if (type.Name == "Effects") {
                            if (entries.TryGetValue(path + ".fxc", out var effect) || entries.TryGetValue(path + ".xnb", out effect))
                                offsets.Add(effect.Offset);
                        } else if (op.Next?.Next?.Operand is MethodReference call && call.Name == "RequestArrayTotalImmediate") {
                            for (int i = 0; Texture(path + i); i++) { }
                        } else if (value == "Projectiles/FusionRay_") {
                            for (int i = 0; i < 4; i++) Texture(path + i);
                        } else Texture(path);
                    } else if (type.Name == "FlyingSlimeLoader") {
                        Texture(TextureRoot + "Extra/FlyingSlimes/Flying" + value);
                    } else if (op.Previous?.Operand is MethodReference getter && getter.Name == "get_Texture" &&
                        type.FullName.StartsWith("CalamityHunt.Content.", StringComparison.Ordinal)) {
                        string path = TextureRoot + type.FullName["CalamityHunt.Content.".Length..].Replace('.', '/') + value;
                        if (op.Next?.Next?.Operand is MethodReference request && request.Name == "RequestImmediate") Texture(path, true);
                        else if (type.Name == "GoomoireSuck" && value == "Laser") Texture(path + (op.Next.OpCode == OpCodes.Ldc_I4_0 ? "0" : "1"), true);
                    }
                }
            }
        }
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (int offset in offsets.OrderBy(o => AssetIndex.AtOffset(file, o < 0 ? ~o : o).Length)) writer.Write(offset);
        return data.ToArray();
    }

    private static string HuntPath(string entry, bool redirect)
    {
        if (entry.StartsWith(TextureRoot, StringComparison.Ordinal) && entry.EndsWith(".rawimg", StringComparison.Ordinal))
            return redirect ? "Content/" + entry[TextureRoot.Length..^7] : entry[..^7];
        if (!redirect && entry.StartsWith("Assets/Effects/", StringComparison.Ordinal) &&
            (entry.EndsWith(".fxc", StringComparison.Ordinal) || entry.EndsWith(".xnb", StringComparison.Ordinal))) return entry[..^4];
        return null;
    }

    private static void PrefetchHunt(Mod mod, TmodFile file, byte[] plan, int budget)
    {
        var readers = AssetPrediction.Readers(mod.Assets);
        if (readers == null) return;
        int queued = 0;
        for (int i = 0; i < plan.Length; i += sizeof(int)) {
            int offset = BitConverter.ToInt32(plan, i);
            var entry = AssetIndex.AtOffset(file, offset < 0 ? ~offset : offset);
            if (entry == null || entry.Length > budget || HuntPath(entry.Name, offset < 0) is not { } path) continue;
            string name = AssetPathHelper.CleanPath(path);
            if (!Presentation.IsRootAsset(mod, name) || mod.RootContentSource.Rejections.IsRejected(name)) continue;
            string extension = mod.RootContentSource.GetExtension(name);
            bool texture = extension == ".rawimg";
            if (extension == null || !entry.Name.EndsWith(extension, StringComparison.Ordinal) ||
                !AssetPrediction.Supports(readers, extension, texture ? AssetPrediction.Kind.Texture : AssetPrediction.Kind.Shader)) continue;
            if (texture) mod.Assets.Request<Texture2D>(name, AssetRequestMode.AsyncLoad);
            else mod.Assets.Request<Effect>(name, AssetRequestMode.AsyncLoad);
            budget -= entry.Length;
            queued++;
        }
        FastLoad.Mark($"Queued {queued} immediate Calamity Hunt assets");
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
