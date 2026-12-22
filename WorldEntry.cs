using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework.Graphics;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using ReLogic.Content;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;

// Numeric slots only. Use Terraria's own loaders: LoadBackground, for example,
// also updates the dimensions and halves them for specific parallax layers.
public static class WorldEntry
{
    private const int Limit = 256;
    private const string Slot = "entry-textures";
    private static byte[] pack;
    private static int[] plan;
    private static int cursor, remaining;
    private static readonly HashSet<int> known = new();
    private static int learned;
    private static List<string> recolors;
    private static AssetRepository repository;
    private static Asset<Texture2D>[] pending;
    private static long started;
    private static int checkedAssets;
    private static volatile bool observeMenu;
    internal static void WatchMenu() => observeMenu = !Main.dedServ && FixedPack.Active();

    // Only optional prefetches. A mod asking for a recolor earlier still uses
    // ReLogic's live request path. Never defer the mod's own setup or transfers.
    internal static void StageRecolors(Mod mod, IReadOnlyList<TmodFile.FileEntry> entries)
    {
        const string folder = "Assets/Textures/EModeResprites/";
        int budget = 64 << 20;
        var names = new List<string>();
        foreach (var entry in entries) {
            if (entry.Length > budget || !entry.Name.StartsWith(folder, StringComparison.Ordinal)) continue;
            var path = entry.Name[..^7];
            if (path.AsSpan(folder.Length).StartsWith("Gore_") || !Presentation.IsRootAsset(mod, path)) continue;
            names.Add(path);
            budget -= entry.Length;
        }
        repository = mod.Assets;
        recolors = names;
    }

    public static void BeginGraphics()
    {
        if (recolors == null) return;
        started = Stopwatch.GetTimestamp();
        var work = new Asset<Texture2D>[recolors.Count];
        for (int i = 0; i < work.Length; i++)
            work[i] = repository.Request<Texture2D>(recolors[i], AssetRequestMode.AsyncLoad);
        recolors = null;
        repository = null;
        checkedAssets = 0;
        Volatile.Write(ref pending, work);
    }

    private static void Complete(Asset<Texture2D>[] work)
    {
        if (Interlocked.CompareExchange(ref pending, null, work) == work)
            FastLoad.Mark($"World graphics ready: {work.Length} recolors in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
    }

    public static void RequireGraphics()
    {
        var work = Volatile.Read(ref pending);
        if (work == null) return;
        long start = Stopwatch.GetTimestamp();
        foreach (var asset in work)
            if (!asset.IsLoaded) asset.Wait();
        Complete(work);
        FastLoad.Mark($"World graphics entry wait: {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F1} ms");
    }

    internal static void ResetGraphics()
    {
        observeMenu = false;
        Volatile.Write(ref pending, null);
        recolors = null;
        repository = null;
    }

    internal static void Prepare(StartupCache cache, byte[] key)
    {
        if (FixedPack.Collectible() || Main.dedServ) return;
        pack = key;
        known.Clear();
        cursor = remaining = learned = 0;
        // The world records new misses after the startup snapshot is closed.
        var saved = cache.ReadEntryPlan(Slot, Limit * sizeof(int));
        if (saved != null && saved.Length % sizeof(int) == 0) {
            foreach (int id in MemoryMarshal.Cast<byte, int>(saved))
                if (Valid(id)) known.Add(id);
        }
        plan = new int[known.Count];
        known.CopyTo(plan);
    }

    private static bool Valid(int code) => (code & 0xffff) < ((code >> 16) switch {
        0 => TileID.Count, 1 => WallID.Count, 2 => NPCID.Count, 3 => ItemID.Count,
        4 => TextureAssets.Background.Length, 5 => ProjectileID.Count, _ => 0
    });

    // Called only on an actual miss in a stock loader, never on a cache hit.
    public static void Miss(int kind, int id)
    {
        if (remaining == 0 || known.Count >= Limit || (uint)id > ushort.MaxValue || !AssetRepository.IsMainThread) return;
        int code = (kind << 16) | id;
        if (Valid(code) && known.Add(code)) learned++;
    }

    public static void Enter(int player)
    {
        if (pack == null || player != Main.myPlayer || !FixedPack.Active()) return;
        remaining = 120;
        plan = null;
    }

    // FNA normally drains up to 500 ms of elapsed time in one fixed step loop.
    // Yield to Draw without changing the clock, elapsed debt or update duration.
    public static bool Yield(int updates) => remaining > 0 && updates >= 4 && !Main.gameMenu;

    internal static void Draw()
    {
        if (observeMenu && Main.gameMenu && Main.menuMode == 0) {
            observeMenu = false;
            FastLoad.Mark("First main menu draw after mod loading");
        }
        var work = Volatile.Read(ref pending);
        if (work != null) {
            while (checkedAssets < work.Length && work[checkedAssets].IsLoaded) checkedAssets++;
            if (checkedAssets == work.Length) Complete(work);
        }
        if (remaining != 0 && !Main.gameMenu) {
            if (--remaining == 0 && learned != 0) {
                var slots = new int[known.Count];
                known.CopyTo(slots);
                StartupCache.SaveEntry(Slot, MemoryMarshal.AsBytes(slots.AsSpan()), pack);
                FastLoad.Mark($"World entry: learned {learned} texture slots, {slots.Length} total");
                learned = 0;
            }
            return;
        }
        if (plan == null || !Main.gameMenu || !FixedPack.Active()) return;
        var main = Main.instance;
        long start = Stopwatch.GetTimestamp();
        while (cursor < plan.Length) {
            int code = plan[cursor++], id = code & 0xffff;
            switch (code >> 16) {
                case 0: main.LoadTiles(id); break;
                case 1: main.LoadWall(id); break;
                case 2: main.LoadNPC(id); break;
                case 3: main.LoadItem(id); break;
                case 4: main.LoadBackground(id); break;
                case 5: main.LoadProjectile(id); break;
            }
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 3) return;
        }
        if (cursor > 0) FastLoad.Mark($"World entry: prepared {cursor} previous texture misses");
        plan = null;
    }
}
