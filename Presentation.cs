using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using ReLogic.Content;
using ReLogic.Content.Sources;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;
using Terraria.ModLoader.Assets;
using Terraria.ModLoader.Core;

// Only these releases have the verified texture-only flight bar and standalone
// geometry builders. Other versions and resource pack overrides run normally.
public static class Presentation
{
    internal static readonly Guid Wrath = new("90c999de-75fd-46fe-aa1b-fbfc3e5f4dbe");
    private static readonly Guid Cursor = new("90870a18-a39d-4b21-ae34-54a3e566d8be");
    private const string Flight = "CalamityMod.UI.FlightBar";
    private const string Constellations = "NoxusBoss.Core.Graphics.TentInterior.ConstellationsRegistry";
    private const string Eye = "XerocEye";
    private const string EyePath = "Assets/Textures/Constellations/" + Eye;
    private const string Planet = "NoxusBoss.Content.NPCs.Bosses.Avatar.Projectiles.StolenPlanetoid";
    private const string PlanetPath = "Assets/Textures/Content/NPCs/Bosses/Avatar/Projectiles/StolenPlanetoid_";
    private static readonly string[] Variants = { "Forest", "Desert", "Snow", "Crimson", "Marble", "Ogscule" };
    private static readonly Func<AssetRepository, string, IContentSource> Source = typeof(AssetRepository)
        .GetMethod("FindSourceForAsset", BindingFlags.Instance | BindingFlags.NonPublic)
        .CreateDelegate<Func<AssetRepository, string, IContentSource>>();
    private static readonly List<ILHook> hooks = new();
    private static ModSystem flight;
    private static Mod wrath;
    private static bool queued;
    private static bool flightReady;
    private static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");

    private static bool Original(Mod mod, string path) => mod.RootContentSource is TModContentSource && IsRootAsset(mod, path);
    internal static bool IsRootAsset(Mod mod, string path) =>
        ReferenceEquals(Source(mod.Assets, path.Replace('/', Path.DirectorySeparatorChar)), mod.RootContentSource);

    // The pinned mod samples the alpha channel every eight pixels from the
    // bottom and centers the result. Do the same on the packed raw images;
    // -auditload compares these bytes to the original GPU readback path.
    internal static void Compile(Guid version, TmodFile file, byte[] key)
    {
        if (version != Wrath) return;
        var cache = StartupCache.Current;
        if (cache.Read("constellations", 1 << 20, key) == null && ReadStars(file) is { } stars) {
            cache.Save("constellations", stars, key);
            Console.WriteLine("Forge: prepared XerocEye constellation");
        }
        if (cache.Read("planet-maps", 1 << 20, key) != null) return;
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (string variant in Variants) {
            using var input = file.GetStream(PlanetPath + variant + ".rawimg", true);
            byte[] pixels = Terraria.ModLoader.IO.ImageIO.ReadRaw(input, out int width, out int height);
            int[] heights = new int[width / 8];
            for (int x = 0; x < heights.Length; x++) {
                for (int y = height - 1; y >= 0; y -= 8) {
                    if (pixels[(width * y + x * 8) * 4 + 3] != 0) continue;
                    heights[x] = y;
                    break;
                }
            }
            int average = (int)heights.Average();
            writer.Write(heights.Length);
            foreach (int value in heights) writer.Write(value - average);
        }
        StartupCache.Current.Save("planet-maps", data.ToArray(), key);
        Console.WriteLine($"Forge: prepared {Variants.Length} Avatar topography maps");
    }

    // This version emits a chat notification and sound per color-effect key.
    // Run its synchronous UI setup once on the owning thread rather than waiting
    // for the next game tick for each sound. Keep the callback and its order.
    private static readonly Guid BossTitles = new("2b1f78db-965e-41ef-a271-9b13187dcab5");
    public static void PostSetup(ModSystem system)
    {
        if (FixedPack.Active() && !Main.dedServ && !AssetRepository.IsMainThread &&
            system.GetType().Module.ModuleVersionId == BossTitles && system.GetType().FullName == "BossNameDisplay.BossTitleSystem") {
            Main.RunOnMainThread(system.PostSetupContent).GetAwaiter().GetResult();
            return;
        }
        system.PostSetupContent();
    }

    public static void LoadSystem(ModSystem system)
    {
        if (FixedPack.Active() && !Main.dedServ) {
            var type = system.GetType();
            var id = type.Module.ModuleVersionId;
            if (id == CalamityPlan.Version && type.FullName == Flight) {
                // Keep the state reset in OnModLoad; construct the six textures at first draw.
                var draw = type.GetMethod("Draw", BindingFlags.Public | BindingFlags.Static);
                hooks.Add(new ILHook(draw, il => new ILCursor(il).EmitDelegate<Action>(EnsureFlight)));
                type.GetMethod("Reset", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
                flight = system;
                flightReady = false;
                FastLoad.Mark("Deferred flight UI until first draw");
                return;
            }
            if (id == Wrath && type.FullName == Constellations && Main.netMode != 2 && CanRestoreStars(system.Mod, type)) {
                var cache = StartupCache.Current;
                var file = Loading.FileOf(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(system.Mod.Code));
                var key = Forge.Key(file);
                var geometry = (IDictionary)type.GetField("Constellations").GetValue(null);
                var saved = cache.Read("constellations", 1 << 20, key);
                if (!Audit && saved != null && RestoreStars(geometry, saved)) {
                    FastLoad.Mark("Snapshot restored constellation geometry without GPU readback");
                } else if (!Audit && Convert.ToHexString(file.Hash) == "D831FD63042672CBCAA5541434F4DEB2451C9127" &&
                    ReadStars(file) is { } raw && RestoreStars(geometry, raw)) {
                    cache.Save("constellations", raw, key);
                    FastLoad.Mark("Prepared XerocEye constellation from packed pixels");
                } else {
                    system.OnModLoad();
                    var data = Stars(geometry);
                    if (Audit) {
                        var restored = (IDictionary)Activator.CreateInstance(geometry.GetType());
                        if (!RestoreStars(restored, saved ?? data) || !data.AsSpan().SequenceEqual(Stars(restored)))
                            throw new InvalidDataException("Constellation snapshot differs");
                    }
                    cache.Save("constellations", data, key);
                }
                return;
            }
        }
        system.OnModLoad();
    }

    private static void EnsureFlight()
    {
        if (flight == null) return;
        flight.OnModLoad();
        flight = null;
    }

    public static void EnterWorld(int player)
    {
        if (flight == null || flightReady || player != Main.myPlayer) return;
        flightReady = true;
        foreach (string suffix in new[] { "Border", "Anim", "", "BorderDisabled", "BorderInfinite", "BorderReduced" })
            flight.Mod.Assets.Request<Texture2D>("UI/FlightBar/FlightBar" + suffix, AssetRequestMode.AsyncLoad);
    }

    public static bool Defer(string mod, string path) => FixedPack.Active() &&
        (mod == "CalamityMod" && path.StartsWith("UI/FlightBar/FlightBar", StringComparison.Ordinal) &&
            ModLoader.GetMod(mod)?.Code.ManifestModule.ModuleVersionId == CalamityPlan.Version ||
         mod == "NoxusBoss" && wrath != null && (path.StartsWith(PlanetPath, StringComparison.Ordinal) || path.StartsWith("Assets/Textures/Constellations/", StringComparison.Ordinal)));

    // The pinned cursor reads an unused Color[] immediately before FromTexture2D
    // reads the same pixels again. Keep the latter, and all SDL cursor handling.
    private static void RemoveUnusedRead(ILContext il)
    {
        var code = il.Instrs;
        var read = code.FirstOrDefault(i => i.Offset == 0x3b && i.Operand is Mono.Cecil.MethodReference call && call.Name == "GetData");
        var start = code.FirstOrDefault(i => i.Offset == 0x17);
        if (read == null || start == null || start.OpCode != Mono.Cecil.Cil.OpCodes.Ldarg_0 ||
            !code.Any(i => i.Operand is Mono.Cecil.MethodReference from && from.Name == "FromTexture2D")) return;
        for (var i = start; i != read.Next; i = i.Next) {
            i.OpCode = Mono.Cecil.Cil.OpCodes.Nop;
            i.Operand = null;
        }
        FastLoad.Mark("Deferred cursor readback to the actual SDL upload");
    }

    private static readonly Guid Storage = new("06175f1a-32f6-4ff9-922a-8805e8cd9c60");

    // MagicCache appends one recipe at a time, including its group expansions.
    // For distinct input objects, a duplicate can only be the last append.
    private static void IndexIngredients(ILContext il)
    {
        var contains = il.Instrs.Single(i => i.Offset == 0x28f && i.Operand is Mono.Cecil.MethodReference method && method.Name == "Contains");
        var unique = new Mono.Cecil.Cil.VariableDefinition(il.Import(typeof(bool)));
        il.Body.Variables.Add(unique);
        var cursor = new ILCursor(il);
        cursor.Goto(il.Instrs.Single(i => i.Offset == 0x15e), MoveType.Before);
        cursor.Emit(Mono.Cecil.Cil.OpCodes.Dup);
        cursor.EmitDelegate<Func<Recipe[], bool>>(recipes => new HashSet<Recipe>(recipes).Count == recipes.Length);
        cursor.Emit(Mono.Cecil.Cil.OpCodes.Stloc, unique);
        StoragePlan.Install(il, unique);
        cursor.Goto(contains, MoveType.Before);
        cursor.Remove();
        cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldloc, unique);
        cursor.EmitDelegate<Func<List<Recipe>, Recipe, bool, bool>>(ContainsIngredient);
    }

    public static bool ContainsIngredient(List<Recipe> recipes, Recipe recipe, bool unique)
    {
        bool result = unique ? recipes.Count != 0 && recipes[^1] == recipe : recipes.Contains(recipe);
        if (Audit && result != recipes.Contains(recipe)) throw new InvalidDataException("Magic Storage ingredient order changed");
        return result;
    }

    internal static void Prepare(Mod mod)
    {
        if (!FixedPack.Active()) return;
        StoragePlan.Prepare(mod.Code, hooks);
        NoxusRegistration.Prepare(mod.Code, hooks);
        if (mod.Code.ManifestModule.ModuleVersionId == Storage) {
            var build = mod.Code.GetType("MagicStorage.Common.Systems.MagicCache", true).GetMethod("PostSetupRecipes");
            if (!DetourManager.GetDetourInfo(build).IsDetoured) {
                hooks.Add(new ILHook(build, IndexIngredients));
                FastLoad.Mark("Magic Storage: indexed ingredient group expansion");
            }
        }
        if (mod.Code.ManifestModule.ModuleVersionId == Cursor) {
            var draw = mod.Code.GetType("OptimizedCursor.Common.Systems.CursorRenderSystem", true)
                .GetMethod("Draw", BindingFlags.Instance | BindingFlags.NonPublic);
            if (!DetourManager.GetDetourInfo(draw).IsDetoured) hooks.Add(new ILHook(draw, RemoveUnusedRead));
        }
        if (mod.Code.ManifestModule.ModuleVersionId != Wrath || !Variants.All(v => Original(mod, PlanetPath + v))) return;
        var type = mod.Code.GetType(Planet, true);
        var method = type.GetMethod("SetStaticDefaults");
        if (DetourManager.GetDetourInfo(method).IsDetoured) return;
        var table = (IDictionary)type.GetField("PlanetoidTopographyTable").GetValue(null);
        byte[] key = Forge.Bind(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(mod.Code));
        var saved = StartupCache.Current.Read("planet-maps", 1 << 20, key);
        wrath = mod;
        hooks.Add(new ILHook(method, il => {
            var cursor = new ILCursor(il);
            cursor.GotoNext(i => i.MatchCall(type, "GenerateTopographyMaps"));
            var end = cursor.Next.Next;
            cursor.Index++;
            if (saved != null && !Audit) {
                // Preserve LazyAsset construction and DrawScreenCheckFluff. Only
                // skip the synchronous texture readback and topography calculation.
                cursor.GotoPrev(MoveType.Before, i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ldsfld &&
                    i.Operand is Mono.Cecil.FieldReference field && field.Name == "<>9__39_0");
                cursor.EmitDelegate<Action>(() => RestoreMaps(table, saved));
                cursor.Emit(Mono.Cecil.Cil.OpCodes.Br, end);
            } else {
                cursor.EmitDelegate<Action>(() => {
                    byte[] data = Maps(table);
                    var restored = (IDictionary)Activator.CreateInstance(table.GetType());
                    RestoreMaps(restored, saved ?? data);
                    if (!data.AsSpan().SequenceEqual(Maps(restored))) throw new InvalidDataException("Planetoid snapshot differs");
                    StartupCache.Current?.Save("planet-maps", data, key);
                });
            }
        }));
        if (saved != null && !Audit) FastLoad.Mark("Deferred Avatar textures; restoring validated topography");
    }

    public static void PredictBoss(NPC npc)
    {
        ResourcePlan.Boss(npc);
        if (queued || wrath == null || npc.ModNPC?.Mod != wrath || Main.gameMenu) return;
        if (npc.ModNPC.Name is not ("AvatarRift" or "AvatarOfEmptiness")) return;
        queued = true;
        foreach (string variant in Variants) {
            wrath.Assets.Request<Texture2D>(PlanetPath + variant, AssetRequestMode.AsyncLoad);
            if (variant != "Marble") wrath.Assets.Request<Texture2D>(PlanetPath + variant + "Trees", AssetRequestMode.AsyncLoad);
        }
    }

    private static object Variant(IDictionary table, int id) => Enum.ToObject(table.GetType().GenericTypeArguments[0], id);
    private static byte[] Maps(IDictionary table)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        for (int i = 0; i < Variants.Length; i++) {
            var heights = (int[])table[Variant(table, i)];
            writer.Write(heights.Length);
            foreach (var height in heights) writer.Write(height);
        }
        return stream.ToArray();
    }
    private static void RestoreMaps(IDictionary table, byte[] data)
    {
        using var reader = new BinaryReader(new MemoryStream(data, false));
        for (int i = 0; i < Variants.Length; i++) {
            int size = reader.ReadInt32();
            if (size is < 1 or > 8192) throw new InvalidDataException("Invalid planetoid dimensions");
            var heights = new int[size];
            for (int j = 0; j < size; j++) heights[j] = reader.ReadInt32();
            table[Variant(table, i)] = heights;
        }
    }

    private static bool CanRestoreStars(Mod mod, Type type)
    {
        const BindingFlags methods = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        string path = AssetPathHelper.CleanPath(EyePath);
        return mod.RootContentSource?.GetType() == typeof(TModContentSource) && IsRootAsset(mod, path) &&
            mod.RootContentSource.GetExtension(path) == ".rawimg" && !mod.RootContentSource.Rejections.IsRejected(path) &&
            AssetPrediction.Readers(mod.Assets) is { } readers && AssetPrediction.Supports(readers, ".rawimg", AssetPrediction.Kind.Texture) &&
            !type.GetMethods(methods).Any(PackPrograms.Hooked) &&
            !type.GetNestedTypes(BindingFlags.NonPublic).Any(t => t.GetMethods(methods).Any(PackPrograms.Hooked));
    }

    private static byte[] ReadStars(TmodFile file)
    {
        if (!file.HasFile(EyePath + ".rawimg")) return null;
        using var input = file.GetStream(EyePath + ".rawimg", true);
        var pixels = Terraria.ModLoader.IO.ImageIO.ReadRaw(input, out int width, out int height);
        return CompileStars(pixels, width, height) is { Length: <= 1 << 20 } stars ? stars : null;
    }

    // This build's registry contains only XerocEye. RawImgReader uploads RGBA
    // unchanged. Red marks stars; consume green in the private input buffer to
    // replace List<Point>.Contains without changing DFS discovery or tie order.
    private static byte[] CompileStars(byte[] rgba, int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height * 4 != rgba.Length) return null;
        var points = new List<Vector2>();
        var lines = new List<LineSegment>();
        var pending = new Stack<Point>();
        var component = new List<Vector2>();
        void Visit(int x, int y) {
            if ((uint)x >= width || (uint)y >= height) return;
            ref byte green = ref rgba[4 * (x + width * y) + 1];
            if (green == 0) return;
            green = 0;
            pending.Push(new Point(x, y));
            component.Add(new Vector2(x, y));
        }
        for (int x = 0; x < width; x++) {
            for (int y = 0; y < height; y++) {
                int i = 4 * (x + width * y);
                if (rgba[i] != 0) points.Add(new Vector2(x, y));
                if (rgba[i + 1] == 0) continue;
                component.Clear();
                Visit(x, y);
                while (pending.TryPop(out var p))
                    for (int a = p.X - 1; a <= p.X + 1; a++)
                        for (int b = p.Y - 1; b <= p.Y + 1; b++) Visit(a, b);
                if (component.Count <= 3) continue;
                var center = Vector2.Zero;
                foreach (var v in component) center += v;
                center /= component.Count;
                var ordered = component.OrderBy(v => Vector2.Distance(v, center)).ToArray();
                int first = Array.FindIndex(ordered, v => Vector2.DistanceSquared(v, center) > 1f);
                if (first < 0) return null; // Stock First() would throw; leave its diagnostics intact.
                var start = ordered[first];
                var end = start;
                var axis = start - center;
                foreach (var v in ordered) {
                    float distance = Vector2.Distance(v, center);
                    if (Vector2.Dot(v - center, axis) < 0 && distance > Vector2.Distance(end, center)) end = v;
                    else if (distance > Vector2.Distance(start, center)) start = v;
                }
                if (start != Vector2.Zero && end != Vector2.Zero) lines.Add(new LineSegment(start, end));
            }
        }
        return WriteStars(new Vector2(width, height), points, lines);
    }

    private static byte[] Stars(IDictionary table)
    {
        var row = table[Eye];
        var type = row.GetType();
        return WriteStars((Vector2)type.GetField("Area").GetValue(row),
            (List<Vector2>)type.GetField("StarPoints").GetValue(row), (List<LineSegment>)type.GetField("Lines").GetValue(row));
    }

    private static byte[] WriteStars(Vector2 area, List<Vector2> points, List<LineSegment> lines)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        void Write(Vector2 v) { writer.Write(v.X); writer.Write(v.Y); }
        writer.Write(Eye);
        Write(area);
        writer.Write(points.Count);
        foreach (var point in points) Write(point);
        writer.Write(lines.Count);
        foreach (var line in lines) { Write(line.Start); Write(line.End); }
        return stream.ToArray();
    }

    private static bool RestoreStars(IDictionary table, byte[] data)
    {
        if (data.Length < 25 || !data.AsSpan().StartsWith("\u0008XerocEye"u8)) return false;
        using var input = new BinaryReader(new MemoryStream(data, false));
        input.BaseStream.Position = 9;
        Vector2 Read() => new(input.ReadSingle(), input.ReadSingle());
        var area = Read();
        int count = input.ReadInt32();
        if ((uint)count > (data.Length - 25) / 8) return false;
        var points = new List<Vector2>(count);
        for (int i = 0; i < count; i++) points.Add(Read());
        int segments = input.ReadInt32();
        if (16L * segments != data.Length - input.BaseStream.Position) return false;
        var lines = new List<LineSegment>(segments);
        for (int i = 0; i < segments; i++) lines.Add(new LineSegment(Read(), Read()));
        table[Eye] = Activator.CreateInstance(table.GetType().GenericTypeArguments[1], area, points, lines);
        return true;
    }

    internal static void Clear()
    {
        foreach (var hook in hooks) hook.Dispose();
        hooks.Clear();
        ResourcePlan.Clear();
        flight = null;
        wrath = null;
        queued = false;
    }
}
