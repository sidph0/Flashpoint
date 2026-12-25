using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using Terraria.ModLoader.Config;
using System.Collections;
using System.Collections.Concurrent;
using ReLogic.Content;
using ReLogic.Content.Readers;
using Terraria.ModLoader.Assets;
using MonoMod.RuntimeDetour;
using MonoMod.Cil;
using TextureAsset = ReLogic.Content.Asset<Microsoft.Xna.Framework.Graphics.Texture2D>;
using Terraria.Localization;
using System.Text;
using log4net;
using log4net.Appender;
using log4net.Config;
using CIL = Mono.Cecil.Cil.OpCodes;

public sealed class AutoBuff<T> : ModBuff
{
    public override string Name => "Rank" + typeof(T).GetArrayRank();
}

[Autoload(false)]
public sealed class SampleTile : ModTile { }

[Autoload(false)]
public sealed class SamplePlaceable : ModItem
{
    public override void SetDefaults() => Item.DefaultToPlaceableTile(ModContent.TileType<SampleTile>(), 7);
}

[Autoload(false)]
public sealed class SampleProjectile : ModProjectile
{
    public override void SetStaticDefaults()
    {
        Terraria.Main.projFrames[Type] = 2;
        Terraria.Main.projFrames[Type] = Terraria.Main.projFrames[Type] * 4 + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public override void SetDefaults()
    {
        Projectile.width = Projectile.height = 14;
        Projectile.extraUpdates = 2;
        Projectile.localNPCHitCooldown = Projectile.MaxUpdates * Projectile.width;
        Projectile.width += 3;
    }
}

[Autoload(false)]
public sealed class SampleNpc : ModNPC
{
    public static int Silver { get; set; } = 5;
    public override void SetDefaults()
    {
        NPC.HitSound = Terraria.ID.SoundID.NPCHit1;
        NPC.value = Terraria.Item.sellPrice(0, 0, Silver, 0);
        NPC.lifeMax = NPC.width + (int)(NPC.value / 4f);
        BannerItem = ModContent.ItemType<SamplePlaceable>() + NPC.width;
    }
}

[Autoload(false)]
public sealed class LiteralProjectile : ModProjectile
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public override void SetDefaults()
    {
        Projectile.width = 12;
        Projectile.height = 20;
        Projectile.friendly = true;
        Projectile.timeLeft = 90;
        Projectile.extraUpdates = 3;
        Projectile.penetrate = -1;
    }
}

[Autoload(false)]
public abstract class OrderedBase : ModProjectile { }

[Autoload(false)]
public sealed class OrderedProjectile : OrderedBase
{
    public static int Seed, Written;
    public static int Scale(int value) => value * 3 + Seed;
    public override void SetStaticDefaults()
    {
        Written = Scale(Seed);
        Written += 7;
    }
    public override void SetDefaults()
    {
        Projectile.width = 13;
        Projectile.height = 18;
        Projectile.width = 5;
        Projectile.timeLeft = Scale(Projectile.width);
        Projectile.extraUpdates = 2;
        Projectile.width = 25;
    }
}

[Autoload(false)]
public sealed class LiveDamage : DamageClass
{
    internal static LiveDamage Instance;
}

[Autoload(false)]
public sealed class LinkedProjectile : ModProjectile
{
    public static List<int>[] Tables;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public override void SetDefaults()
    {
        Projectile.DamageType = LiveDamage.Instance;
        Projectile.width = ModContent.ItemType<SamplePlaceable>();
        Projectile.height = Projectile.width + 2;
    }

    public override void SetStaticDefaults() => Tables[Type] = new List<int> { ModContent.ItemType<SamplePlaceable>(), Type };
}

[Autoload(false)]
public sealed class DynamicItem : ModItem
{
    public override void SetDefaults() => Item.width = Environment.TickCount;
    public override void SetStaticDefaults() { if (Item.width > 3) Item.height = 10; }
}

[Autoload(false)]
public sealed class SampleRecipe : ModItem
{
    internal static int Group = 6;
    public override void AddRecipes()
    {
        CreateRecipe(2).AddRecipeGroup(Group, 3).AddTile(3).AddTile<SampleTile>().Register();
        CreateRecipe(7).AddTile(5).Register();
    }
}

[Autoload(false)]
public sealed class DynamicRecipe : ModItem
{
    public int Calls;
    public override void AddRecipes()
    {
        CreateRecipe(1).AddTile(4).Register();
        Calls++;
    }
}

namespace SetupChecks.Content
{
    [Autoload(false)]
    public sealed class NamedItem : ModItem
    {
        public int Reads;
        public string Current = "Torch";
        public override string Name { get { Reads++; return Current; } }
    }

    [Autoload(false)]
    public sealed class RedirectedTile : ModTile
    {
        public override string Texture => "Pack:Tiles/Other";
    }
}
internal static class PackChecks
{
    private static Terraria.Recipe Empty() => (Terraria.Recipe)Activator.CreateInstance(typeof(Terraria.Recipe),
        BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { null }, null);

    private static void CompareTextureSetup()
    {
        var active = typeof(ContentDatabase).GetField("active", BindingFlags.NonPublic | BindingFlags.Static);
        var item = new SetupChecks.Content.NamedItem();
        var tile = new SetupChecks.Content.RedirectedTile();
        string[] names = { "Torch", "Glow", "Folder.Special", "A/B", "Parts/../Bolt" };
        (string, string, string, string) Resolve(string name, bool compiled) {
            item.Current = name;
            string primary = item.Texture;
            ModContent.SplitName(primary, out var mod, out var relative);
            string flame = compiled ? ContentDatabase.TextureVariant(item.Texture, "_Flame") : item.Texture + "_Flame";
            ModContent.SplitName(flame, out var owner, out var alt);
            return (mod, AssetPathHelper.CleanPath(relative), owner, AssetPathHelper.CleanPath(alt));
        }
        var stock = names.Select(name => Resolve(name, false)).ToArray();
        const int count = 5000;
        (double Ms, long Bytes) Time(bool compiled) {
            Resolve(names[0], compiled);
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++) Resolve(names[i & 1], compiled);
            return (Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - bytes);
        }
        (double Ms, long Bytes) Median(bool compiled) {
            var samples = new double[7];
            long bytes = 0;
            for (int i = 0; i < samples.Length; i++) (samples[i], bytes) = Time(compiled);
            Array.Sort(samples);
            return (samples[samples.Length / 2], bytes);
        }
        var before = Median(false);
        active.SetValue(null, true);
        typeof(ContentDatabase).GetMethod("BeginRoutes", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, null);
        try {
            item.Reads = 0;
            for (int i = 0; i < names.Length; i++)
                if (Resolve(names[i], true) != stock[i]) throw new Exception("Entity texture qualifier, flame or relative path changed");
            if (item.Reads != 2 * names.Length) throw new Exception("Virtual name read dropped");
            item.Current = "Lit";
            var candidate = ContentDatabase.TextureVariant(item.Texture, "_Flame");
            item.Current = "Changed";
            if (item.Texture != "SetupChecks/Content/Changed") throw new Exception("Stale item texture");
            string domain = null, subpath = null;
            if (ContentDatabase.SplitTexture(item.Texture, ref domain, ref subpath, new[] { ':' }))
                throw new Exception("Reused split for nonstandard qualifiers");
            ModContent.SplitName(candidate, out var owner, out var relative);
            if (owner != "SetupChecks" || relative != "Content/Lit_Flame") throw new Exception("Nested request changed candidate");
            ModContent.SplitName(tile.HighlightTexture, out owner, out relative);
            if (owner != "Pack" || relative != "Tiles/Other_Highlight") throw new Exception("Texture override bypassed");
            var after = Median(true);
            Console.WriteLine($"Entity texture + flame setup ({count} pairs, median of 7): live {before.Ms:F2} ms/{before.Bytes:N0} B, compiled {after.Ms:F2} ms/{after.Bytes:N0} B");
        }
        finally { ContentDatabase.Finish(); }
    }
    private static void CompareDefaults(LiteralProjectile mod)
    {
        var entity = mod.Projectile;
        mod.SetDefaults();
        var stores = new[] { "width", "height", "friendly", "timeLeft", "extraUpdates", "penetrate" }
            .Select(name => typeof(Terraria.Projectile).GetField(name)).Select(field => (field, value: field.GetValue(entity))).ToArray();
        entity.width = entity.height = entity.timeLeft = entity.extraUpdates = entity.penetrate = 0;
        entity.friendly = false;
        if (!ContentDatabase.Restore(mod, entity) || stores.Any(s => !s.value.Equals(s.field.GetValue(entity))))
            throw new Exception("Typed and literal defaults differ");
        const int iterations = 10000;
        double Time(Action apply) {
            apply();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++) apply();
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        double stock = Time(mod.SetDefaults);
        double snapshot = Time(() => { foreach (var store in stores) store.field.SetValue(entity, store.value); });
        double program = Time(() => ContentDatabase.Restore(mod, entity));
        Console.WriteLine($"Projectile defaults ({iterations} warm calls): stock {stock:F2} ms, six reflective stores {snapshot:F2} ms, typed dispatch {program:F2} ms");
    }

    internal static void CheckNativeLinks()
    {
        var target = typeof(Terraria.Utils).GetMethod("ToDirectionInt", new[] { typeof(bool) });
        var call = target.CreateDelegate<Func<bool, int>>();
        var info = DetourManager.GetDetourInfo(target);
        int binds = NativeLink.Bindings, jumps = NativeLink.Redirects;
        int added = 0, removed = 0, bias = 10;
        bool recurse = false, reject = false;
        Terraria.On_Utils.orig_ToDirectionInt saved = null;
        int First(Terraria.On_Utils.orig_ToDirectionInt orig, bool value) {
            if (reject) throw new InvalidDataException("callback");
            if (recurse && value) return call(false) + orig(true);
            saved = orig;
            return bias + orig(value);
        }
        static int Twice(Terraria.On_Utils.orig_ToDirectionInt orig, bool value) => orig(value) * 2;
        Terraria.On_Utils.hook_ToDirectionInt first = First, twice = Twice;
        void Applied(DetourInfo detour) {
            if (detour.Method != info) return;
            if (added == 0 && detour.Entry != first.Method) throw new Exception("On_ published its wrapper as the mod callback");
            added++;
        }
        void Undone(DetourInfo detour) => removed++;
        DetourManager.DetourApplied += Applied;
        info.DetourUndone += Undone;
        try {
            Terraria.On_Utils.ToDirectionInt += first;
            if (call(true) != 11 || NativeLink.Bindings != binds + 1 || NativeLink.Redirects <= jumps || added != 1)
                throw new Exception("HookGen did not publish a live static adapter");
            recurse = true;
            if (call(true) != 10) throw new Exception("Reentry bypassed the chain");
            recurse = false;
            var original = saved;
            bias = 20;
            Terraria.On_Utils.ToDirectionInt += twice;
            if (call(false) != 38 || NativeLink.Bindings != binds + 2 || added != 2)
                throw new Exception("On_ order or closure changed");
            using (var overflow = new Hook(target, twice)) {
                if (call(false) != 76 || NativeLink.Bindings != binds + 2) throw new Exception("Busy slot did not use stock Hook");
            }
            Terraria.On_Utils.ToDirectionInt -= twice;
            using (var late = new ILHook(target, context => {
                var cursor = new ILCursor(context);
                cursor.GotoNext(i => i.MatchLdcI4(-1));
                cursor.Next.OpCode = Mono.Cecil.Cil.OpCodes.Ldc_I4_3;
            })) {
                if (call(false) != 23 || !ReferenceEquals(saved, original) || original(false) != 3) throw new Exception("orig did not follow late ILHook");
            }
            if (call(false) != 19 || removed != 2) throw new Exception("Late undo lost original or notification");
            reject = true;
            try { call(false); throw new Exception("Suppressed On_ failure"); }
            catch (InvalidDataException) { }
            finally { reject = false; }
            Terraria.On_Utils.ToDirectionInt -= first;
            if (added != 3 || removed != 3 || info.IsDetoured || call(false) != -1) throw new Exception("On_ chain leaked");
        }
        finally {
            info.DetourUndone -= Undone;
            DetourManager.DetourApplied -= Applied;
            Terraria.On_Utils.ToDirectionInt -= twice;
            Terraria.On_Utils.ToDirectionInt -= first;
        }

        using (var configured = new Hook(target, twice, new DetourConfig("stock On_"))) {
            if (call(true) != 2 || NativeLink.Bindings != binds + 2) throw new Exception("Configured hook left stock path");
        }
        using (var held = new Hook(target, twice)) {
            held.Undo();
            using var later = new Hook(target, first);
            if (call(true) != 21 || NativeLink.Bindings != binds + 4) throw new Exception("Lost or reused held slot");
            held.Apply();
            if (call(true) != 42) throw new Exception("On_ reapply lost next");
            later.Undo();
            if (call(true) != 2) throw new Exception("Middle removal left stale orig");
        }

        int RemoveSelf(Terraria.On_Utils.orig_ToDirectionInt orig, bool value) {
            Terraria.On_Utils.ToDirectionInt -= RemoveSelf;
            try { return orig(value); }
            catch (InvalidOperationException ex) when (ex.Message == "Detour has been removed") { return 42; }
        }
        Terraria.On_Utils.ToDirectionInt += RemoveSelf;
        try {
            if (call(true) != 42 || call(true) != 1 || info.IsDetoured) throw new Exception("Stolen orig did not retire with its active call");
        }
        finally { Terraria.On_Utils.ToDirectionInt -= RemoveSelf; }

        // Same real target, callback math and complete Hook constructor / Apply.
        // Changing only the delegate signature forces the stock adapter emitter.
        static int Stock(Func<bool, int> orig, bool value) => orig(value) * 2;
        Func<Func<bool, int>, bool, int> baseline = Stock;
        const int count = 12;
        foreach (var handler in new Delegate[] { baseline, twice }) {
            bool linked = ReferenceEquals(handler, twice);
            using (var warm = new Hook(target, handler)) {
                if (call(true) != 2) throw new Exception("Install benchmark changed result");
            }
            int before = NativeLink.Bindings;
            long ticks = 0, bytes = 0;
            for (int i = 0; i < count; i++) {
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                using var hook = new Hook(target, handler);
                ticks += Stopwatch.GetTimestamp() - start;
                bytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
                if (call(false) != -2) throw new Exception("Reused slot lost callback");
            }
            if (NativeLink.Bindings != before + (linked ? count : 0)) throw new Exception("Wrong benchmark route");
            Console.WriteLine($"ToDirectionInt {(linked ? "static" : "stock")} install mean: {ticks * 1000.0 / Stopwatch.Frequency / count:F3} ms, {bytes / count:N0} bytes");
        }
    }
    internal static void CheckTrampolines()
    {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var engine = typeof(Terraria.Recipe).Module;
        using var image = Mono.Cecil.ModuleDefinition.ReadModule(engine.FullyQualifiedName);
        int bytes = 0, count = 0;
        foreach (var type in image.GetTypes().Where(t => t.Name == "<Flashpoint>")) {
            foreach (var method in type.Methods) {
                if (method.Name.StartsWith("Tempest_", StringComparison.Ordinal)) {
                    string originalName = method.Name[8..].TrimEnd('1', '2', '3');
                    var tempestTarget = type.DeclaringType.Methods.Single(m => m.Name == originalName);
                    if (tempestTarget.Parameters.Count + (tempestTarget.HasThis ? 1 : 0) != method.Parameters.Count)
                        throw new Exception("Invalid Tempest signature for " + originalName);
                    continue;
                }
                if (method.Name.StartsWith("Cell_", StringComparison.Ordinal)) {
                    var name = method.Name switch {
                        "Cell_Damage2" => "Damage",
                        "Cell_Update2" or "Cell_Update3" or "Cell_Update4" => "Update",
                        "Cell_Tempest_ApplyEquipFunctional" => "ApplyEquipFunctional",
                        "Cell_Tempest_DrawInventory1" or "Cell_Tempest_DrawInventory2" or "Cell_Tempest_DrawInventory3" => "DrawInventory",
                        _ => method.Name[5..]
                    };
                    var sourceMethod = type.DeclaringType.Methods.Single(m => m.Name == name);
                    int bridges = method.Body.Instructions.Count(i => i.Operand is Mono.Cecil.MethodReference call &&
                        call.DeclaringType.Name == "NativeCells" && call.Name is not ("Splash" or "Debuff"));
                    if (bridges == 0 || method.Parameters.Count != sourceMethod.Parameters.Count + (sourceMethod.HasThis ? 1 : 0) + bridges * 2)
                        throw new Exception("Incorrect closure arity: " + method.Name);
                    continue;
                }
                if (method.Name.StartsWith("Calamity_", StringComparison.Ordinal)) {
                    var variantSource = type.DeclaringType.Methods.Single(m => m.Name == method.Name[9..] &&
                        m.Parameters.Count + (m.HasThis ? 1 : 0) == method.Parameters.Count);
                    static IEnumerable<int> Arguments(Mono.Cecil.MethodDefinition body) => body.Body.Instructions
                        .Select(i => i.Operand).OfType<Mono.Cecil.ParameterDefinition>().Select(p => p.Index + (body.HasThis ? 1 : 0));
                    if (!Arguments(method).SequenceEqual(Arguments(variantSource))) throw new Exception("Changed hook argument: " + variantSource);
                    continue;
                }
                var body = (MethodInfo)engine.ResolveMethod(method.MetadataToken.ToInt32());
                var source = body.DeclaringType.DeclaringType.GetMethod(body.Name, any | BindingFlags.DeclaredOnly);
                var signature = source.GetParameters().Select(p => p.ParameterType);
                if (!source.IsStatic) signature = signature.Prepend(source.DeclaringType);
                var original = source.GetMethodBody().GetILAsByteArray();
                if (!body.IsStatic || body.ReturnType != source.ReturnType || !signature.SequenceEqual(body.GetParameters().Select(p => p.ParameterType)) ||
                    !original.AsSpan().SequenceEqual(body.GetMethodBody().GetILAsByteArray())) throw new Exception($"Trampoline mismatch: {body}");
                bytes += original.Length;
                count++;
            }
        }
        int preloadCount = 0;
        var generated = image.GetTypes().Where(t => t.Name == "<Flashpoint>").Select(t => engine.ResolveType(t.MetadataToken.ToInt32()));
        if (FastLoad.EngineMethods(generated, ref preloadCount).Any()) throw new Exception("Engine preload includes dormant trampolines");
        var world = image.GetType("Terraria.WorldGen");
        var variants = world.NestedTypes.Single(t => t.Name == "<Flashpoint>");
        var limits = variants.Methods.Single(m => m.Name == "Calamity_Chlorophyte").Body.Instructions;
        var originalLimits = world.Methods.Single(m => m.Name == "Chlorophyte").Body.Instructions;
        if (!originalLimits[0].MatchLdcI4(40) || !originalLimits[2].MatchLdcI4(130) || !limits[0].MatchLdcI4(60) || !limits[2].MatchLdcI4(200))
            throw new Exception("Chlorophyte edits changed the original or missed a limit");
        var wings = variants.Methods.Single(m => m.Name == "Calamity_AddBuriedChest").Body.Instructions;
        var first = wings.First(i => i.MatchLdloc(9));
        if (!first.Next.MatchLdcI4(0) || first.Next.Next.OpCode != Mono.Cecil.Cil.OpCodes.And ||
            wings.Count != world.Methods.Single(m => m.Name == "AddBuriedChest" && m.Parameters.Count == 7).Body.Instructions.Count + 2)
            throw new Exception("Fledgling wings edit did not affect exactly the first matching load");

        var target = typeof(Terraria.Recipe).GetMethod("PlayerMeetsTileRequirements", any);
        MonoMod.Utils.DynamicMethodDefinition savedIL = null, resultIL = null;
        if (HookPreparation.Materialize(target, target, ref savedIL, ref resultIL) || savedIL != null || resultIL != null)
            throw new Exception("A custom non-IL factory clone was overwritten");
        var call = target.CreateDelegate<Func<Terraria.Player, Terraria.Recipe, bool>>();
        var recipe = Empty();
        var plan = StartupCache.Current.Hooks;
        int before = plan.Originals;
        bool Invert(Func<Terraria.Player, Terraria.Recipe, bool> next, Terraria.Player player, Terraria.Recipe value) => !next(player, value);
        using var hook = new Hook(target, (Func<Func<Terraria.Player, Terraria.Recipe, bool>, Terraria.Player, Terraria.Recipe, bool>)Invert);
        if (plan.Originals != before + 1 || call(null, recipe)) throw new Exception("Precompiled original wasn't chained");
        using var late = new ILHook(target, context => {
            var last = context.Instrs[^2];
            if (!last.MatchLdcI4(1)) throw new Exception("Late ILHook lost the pristine original");
            last.OpCode = Mono.Cecil.Cil.OpCodes.Ldc_I4_0;
        });
        if (!call(null, recipe)) throw new Exception("Late ILHook didn't reach the ordinary hook");
        late.Undo();
        if (call(null, recipe)) throw new Exception("ILHook undo lost the ordinary hook");
        hook.Undo();
        if (!call(null, recipe)) throw new Exception("Precompiled trampoline leaked after undo");

        var sample = typeof(Terraria.WorldGen).GetMethod("PlaceTile", any);
        void Prepare(bool offline) {
            MonoMod.Utils.DynamicMethodDefinition il = null;
            MethodInfo saved = null, result = null;
            if (offline) {
                if (!HookPreparation.TryOriginal(ref il, sample, ref saved, ref result) || saved != result || il != null)
                    throw new Exception("Unexpected trampoline fallback");
            }
            else {
                using var copy = new MonoMod.Utils.DynamicMethodDefinition(sample);
                copy.Generate();
            }
        }
        Console.WriteLine($"Verified {count} typed originals ({bytes:N0} IL bytes), late IL edit and independent removal");
        foreach (bool offline in new[] { false, true }) {
            Prepare(offline);
            long allocated = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 5; i++) Prepare(offline);
            var elapsed = Stopwatch.GetElapsedTime(start);
            long cost = GC.GetAllocatedBytesForCurrentThread() - allocated;
            Console.WriteLine($"PlaceTile {(offline ? "bind" : "clone + emit")} mean: {elapsed.TotalMilliseconds / 5:F3} ms, {cost / 5:N0} bytes (excludes native compilation)");
        }
    }
    internal static void Run()
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var assembly = typeof(PackChecks).Assembly;
        var path = assembly.Location + ".programs";
        typeof(Registrar).Assembly.GetType("FactoryCompiler").GetMethod("Write", hidden).Invoke(null, new object[] { assembly.Location, path });
        var programs = AssemblyLoadContext.Default.LoadFromAssemblyPath(path).GetType("Flashpoint.Constructors", true);
        CheckRecipes(assembly, programs.Assembly);
        CompareTextureSetup();
        void Apply(ModType content, string name) {
            var method = content.GetType().GetMethod(name);
            programs.GetMethod("Apply" + method.MetadataToken).CreateDelegate<Action<ModType>>()(content);
        }
        var init = typeof(ModType).GetMethod("InitTemplateInstance", BindingFlags.Instance | BindingFlags.NonPublic);
        var item = new SamplePlaceable();
        init.Invoke(item, null);
        item.SetDefaults();
        var expected = (item.Item.createTile, item.Item.placeStyle, item.Item.useTime);
        item.Item.createTile = item.Item.placeStyle = item.Item.useTime = -1;
        Apply(item, nameof(item.SetDefaults));
        if ((item.Item.createTile, item.Item.placeStyle, item.Item.useTime) != expected) throw new Exception("Placeable defaults differ");
        var projectile = new SampleProjectile();
        init.Invoke(projectile, null);
        int old = Terraria.Main.projFrames[projectile.Type];
        try {
            projectile.SetStaticDefaults();
            int frames = Terraria.Main.projFrames[projectile.Type];
            Terraria.Main.projFrames[projectile.Type] = 0;
            Apply(projectile, nameof(projectile.SetStaticDefaults));
            if (Terraria.Main.projFrames[projectile.Type] != frames) throw new Exception("Projectile frames differ");
        }
        finally { Terraria.Main.projFrames[projectile.Type] = old; }
        foreach (string name in new[] { nameof(item.SetDefaults), nameof(item.SetStaticDefaults) })
            if (programs.GetMethod("Apply" + typeof(DynamicItem).GetMethod(name).MetadataToken) != null)
                throw new Exception("Dynamic initialization was compiled");
        var npc = new SampleNpc();
        var literal = new LiteralProjectile();
        init.Invoke(npc, null);
        init.Invoke(literal, null);
        var types = new HashSet<Type> { item.GetType(), npc.GetType(), projectile.GetType(), literal.GetType() };
        typeof(PackPrograms).GetMethod("BindPrograms", hidden).Invoke(null, new object[] { assembly, programs, types, true, ReadIndex(programs.Assembly) });
        typeof(ContentDatabase).GetField("active", hidden).SetValue(null, true);
        try {
            projectile.SetDefaults();
            var p = projectile.Projectile;
            var fields = (p.width, p.height, p.localNPCHitCooldown);
            p.width = p.height = p.extraUpdates = p.localNPCHitCooldown = 0;
            if (!ContentDatabase.Restore(projectile, p) || (p.width, p.height, p.localNPCHitCooldown) != fields)
                throw new Exception("Chained stores, helper read or projectile arithmetic changed");
            var n = npc.NPC;
            n.width = 25;
            npc.SetDefaults();
            var expectedNpc = (n.lifeMax, n.value, n.HitSound, npc.BannerItem);
            n.lifeMax = npc.BannerItem = 0;
            n.value = 0;
            n.HitSound = null;
            if (!ContentDatabase.Restore(npc, n) || !expectedNpc.Equals((n.lifeMax, n.value, n.HitSound, npc.BannerItem)))
                throw new Exception("NPC defaults changed");
            n.width++;
            SampleNpc.Silver++;
            if (!ContentDatabase.Restore(npc, n) || n.value != Terraria.Item.sellPrice(0, 0, SampleNpc.Silver, 0) || n.lifeMax != n.width + (int)(n.value / 4f))
                throw new Exception("NPC or rarity field was captured instead of read live");
            int calls = 0;
            using var hook = new ILHook(typeof(SampleProjectile).GetMethod(nameof(projectile.SetDefaults)), context => {
                new ILCursor(context).EmitDelegate<Action>(() => calls++);
            });
            if (ContentDatabase.Restore(projectile, p)) throw new Exception("Live defaults detour was bypassed");
            projectile.SetDefaults();
            if (calls != 1) throw new Exception("Hooked defaults did not run exactly once");
            CompareDefaults(literal);
        }
        finally { ContentDatabase.Finish(); }
        if (ContentDatabase.Restore(literal, literal.Projectile)) throw new Exception("Defaults outlived startup");
        var recipes = new[] { Empty(), Empty(), Empty(), Empty() };
        var inputs = new Dictionary<int, List<Terraria.Recipe>> {
            [7] = new() { recipes[3], recipes[0], recipes[1] },
            [42] = new() { recipes[2], recipes[1], recipes[2] },
            [9] = new()
        };
        var tiles = new Dictionary<int, List<Terraria.Recipe>> { [4] = new() { recipes[1] } };
        StartupCache.Start(Array.Empty<TmodFile>(), offline: true);
        if (StoragePlan.Restore(recipes, new(), new(), true)) throw new Exception("Unexpected graph on first launch");
        StoragePlan.Capture(recipes, inputs, tiles);
        var current = new[] { Empty(), Empty(), Empty(), Empty() };
        inputs.Clear(); tiles.Clear();
        if (!StoragePlan.Restore(current, inputs, tiles, true) || !inputs[7].SequenceEqual(new[] { current[3], current[0], current[1] }) ||
            !inputs.Keys.SequenceEqual(new[] { 7, 42, 9 }) || !inputs[42].SequenceEqual(new[] { current[2], current[1], current[2] }) ||
            inputs[9].Count != 0 || tiles[4].Single() != current[1]) throw new Exception("Graph lost order or retained old instances");
        current[1].requiredTile.Add(10);
        if (StoragePlan.Restore(current, new(), new(), true)) throw new Exception("Stale tile graph reused");
        StartupCache.Reset();
        Console.WriteLine("Verified Magic Storage edge rebinding, ordering and invalidation");
    }

    internal static object ReadIndex(Assembly helpers)
    {
        using var file = File.OpenRead(helpers.Location);
        return Activator.CreateInstance(typeof(Registrar).Assembly.GetType("FactoryIndex", true), BindingFlags.NonPublic | BindingFlags.Instance, null, new object[] { file }, null);
    }

    private static void CheckRecipes(Assembly assembly, Assembly helpers)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var index = ReadIndex(helpers);
        const BindingFlags member = BindingFlags.NonPublic | BindingFlags.Instance;
        var declarations = index.GetType().GetField("Recipes", member).GetValue(index);
        var bind = declarations.GetType().GetMethod("Bind", member).CreateDelegate<Action<Assembly, HashSet<Type>>>(declarations);
        var count = typeof(RecipePlan).GetField("applied", hidden);
        var valid = new HashSet<Type> { typeof(SampleRecipe), typeof(DynamicRecipe) };
        var events = new List<int>();
        var item = new SampleRecipe();
        using var group = new Hook(typeof(Terraria.Recipe).GetMethod(nameof(Terraria.Recipe.AddRecipeGroup), new[] { typeof(int), typeof(int) }),
            (Func<Terraria.Recipe, int, int, Terraria.Recipe>)((r, id, stack) => { events.Add(id * stack); return r; }));
        using var create = new Hook(typeof(ModItem).GetMethod(nameof(ModItem.CreateRecipe)),
            (Func<ModItem, int, Terraria.Recipe>)((_, stack) => { events.Add(-stack); return Empty(); }));
        using var register = new Hook(typeof(Terraria.Recipe).GetMethod(nameof(Terraria.Recipe.Register)),
            (Func<Terraria.Recipe, Terraria.Recipe>)(r => { events.AddRange(r.requiredTile); return r; }));
        bind(assembly, valid);
        RecipePlan.AddRecipes(item);
        if ((int)count.GetValue(null) != 0) throw new Exception("Missing recipe dependency accepted");
        var original = events.ToArray();
        events.Clear();
        valid.Add(typeof(SampleTile));
        bind(assembly, valid);
        SampleRecipe.Group = 13;
        try { RecipePlan.AddRecipes(item); }
        finally { SampleRecipe.Group = 6; }
        var expected = (int[])original.Clone();
        expected[1] = 39; // The group field changed after binding.
        var dynamicRecipe = new DynamicRecipe();
        RecipePlan.AddRecipes(dynamicRecipe);
        if ((int)count.GetValue(null) != 1 || dynamicRecipe.Calls != 1 || !events.SequenceEqual(expected.Concat(new[] { -1, 4 })))
            throw new Exception("Compiled recipe order, generic station or dynamic fallback differs");
        events.Clear();
        using (var detour = new Hook(typeof(SampleRecipe).GetMethod(nameof(ModItem.AddRecipes)),
            (Action<SampleRecipe>)(_ => events.Add(99)))) RecipePlan.AddRecipes(item);
        if (!events.SequenceEqual(new[] { 99 })) throw new Exception("Recipe detour bypassed");
        Ingredients.Clear();
        events.Clear();
        RecipePlan.AddRecipes(item);
        if ((int)count.GetValue(null) != 0 || !events.SequenceEqual(original)) throw new Exception("Stale recipe callback after cleanup");

        var previous = Terraria.RecipeGroup.recipeGroups;
        try {
            Terraria.RecipeGroup.recipeGroups = new() {
                [1] = new(() => "a", 3) { RegisteredId = 10 }, [2] = new(() => "b", 3, 5) { RegisteredId = 20 },
                [3] = new(() => "c", 7) { RegisteredId = 30 }
            };
            var recipe = Empty();
            recipe.requiredItem.Add(new Terraria.Item { type = 3, stack = 4 });
            recipe.acceptedGroups.AddRange(new[] { 3, 1, 2, 3 });
            Ingredients.Prune(recipe);
            if (!recipe.acceptedGroups.SequenceEqual(new[] { 1, 2 }) || Ingredients.BindGroup(recipe, 3) != Terraria.RecipeGroup.recipeGroups[2].GetGroupFakeItemId())
                throw new Exception("Group pruning or last-match precedence changed");
            Terraria.RecipeGroup.recipeGroups[2].ValidItems.Remove(3);
            if (Ingredients.BindGroup(recipe, 3) != Terraria.RecipeGroup.recipeGroups[1].GetGroupFakeItemId() || Ingredients.BindGroup(recipe, 8) != 8)
                throw new Exception("Group membership did not rebind");
        }
        finally { Terraria.RecipeGroup.recipeGroups = previous; }
        Console.WriteLine("Verified recipe programs, unloaded dependencies, detours, live groups and cleanup");
    }
}

namespace ConstructorChecks
{
    public abstract class Probe : ILoadable
    {
        public static Action<Type> Created;
        protected Probe() => Created?.Invoke(GetType());
        public bool IsLoadingEnabled(Mod mod) => false;
        public void Load(Mod mod) => throw new Exception("Disabled registration ran Load");
        public void Unload() { }
    }
    public sealed class A : Probe { }
    public sealed class B : Probe { }
    [Autoload(false)] public sealed class C : Probe { }
    public sealed class D : Probe { }
    public sealed class E : Probe { }
    public sealed class F : Probe { }
    public sealed class G : Probe { }
    public sealed class H : Probe { }
}

public sealed class GeneratedContent : ILoadable
{
    public static int Created, Loaded;
    public static bool Enabled;
    public GeneratedContent() => Created++;
    public bool IsLoadingEnabled(Mod mod) => Enabled;
    public void Load(Mod mod) => Loaded++;
    public void Unload() => Loaded--;
}

static class Check
{
    sealed class Selection : PreJITFilter
    {
        public readonly List<int> Methods = new();
        public override bool ShouldJIT(MemberInfo member)
        {
            if (member is MethodBase method) Methods.Add(method.MetadataToken);
            return base.ShouldJIT(member);
        }
    }

    static Assembly ReadMod(string file)
    {
        var archive = (TmodFile)Activator.CreateInstance(typeof(TmodFile), BindingFlags.NonPublic | BindingFlags.Instance,
            null, new object[] { file, null, null }, null);
        using var opened = archive.Open();
        Console.WriteLine($"Testing {archive.Name} {archive.Version}");
        using var dll = new MemoryStream(archive.GetBytes(archive.Name + ".dll"), writable: false);
        return new AssemblyLoadContext(archive.Name, isCollectible: true).LoadFromStream(dll);
    }

    static void CheckEnginePreload()
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var program = typeof(Terraria.Program);
        var fixture = typeof(Check).Assembly;
        var collect = program.GetMethod("CollectMethodsToJIT", flags)
            .CreateDelegate<Func<IEnumerable<Type>, IEnumerable<MethodInfo>>>();
        var expected = collect(fixture.GetTypes()).Select(m => m.MethodHandle).ToHashSet();
        var type = Assembly.Load("FastLoad").GetType("FastLoad");
        var actual = (IEnumerable<MethodInfo>)type.GetMethod("EngineMethods").Invoke(null, new object[] { fixture.GetTypes(), 0 });
        if (!expected.SetEquals(actual.Select(m => m.MethodHandle))) throw new Exception("Engine targets changed");
        program.GetMethod("ForceLoadAssembly", flags, new[] { typeof(Assembly), typeof(bool) })
            .Invoke(null, new object[] { fixture, false });
        foreach (var field in new[] { "ThingsLoaded", "ThingsToLoad" })
            if ((int)program.GetField(field, flags).GetValue(null) != expected.Count)
                throw new Exception("Engine prepared duplicate methods or reported the wrong total");
        Console.WriteLine($"Engine preload: {expected.Count} distinct fixture methods, complete");
    }

    sealed class BaseTileHooks : GlobalTile { }
    class OverrideTileHooks : GlobalTile { public override void AnimateTile() { } }
    sealed class InheritedTileHooks : OverrideTileHooks { }
    sealed class HiddenTileHooks : GlobalTile { public new void AnimateTile() { } }
    delegate void BuildTileHooks(ref Action[] hooks, IList<GlobalTile> globals,
        System.Linq.Expressions.Expression<Func<GlobalTile, Action>> selector);

    static void CheckArrayPreparation()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        RuntimeHelpers.PrepareMethod(typeof(TileLoader).GetMethod("ResizeArrays", hidden).MethodHandle);
        var type = typeof(ArrayPreparation);
        var start = type.GetMethod("Start", hidden).CreateDelegate<Action>();
        var reset = type.GetMethod("Reset", hidden).CreateDelegate<Action>();
        var queue = type.GetMethod("Queue", hidden).CreateDelegate<Action<int, int>>();
        var pending = type.GetField("pending", hidden);
        void Prepare(int size) {
            queue(size, int.MaxValue);
            ((Task)pending.GetValue(null)).GetAwaiter().GetResult();
        }
        var shared = new bool[2];
        var same = new bool[5];
        var rows = new[] { shared, shared, same, new bool[6], null };
        queue(100_000, int.MaxValue);
        queue(2048, 1024);
        if (pending.GetValue(null) != null) throw new Exception("Speculative matrix exceeded budget");
        Prepare(6);
        if (ArrayPreparation.TryResizeMerge(rows, 5, false) || rows[0] != shared || rows[4] != null)
            throw new Exception("Mismatched tile forecast changed live rows");
        Prepare(5);
        reset();
        if (ArrayPreparation.TryResizeMerge(rows, 5, false)) throw new Exception("Stale tile rows survived reset");
        start();
        Prepare(5);
        shared[1] = rows[3][4] = rows[3][5] = true;
        if (!ArrayPreparation.TryResizeMerge(rows, 5, false) || rows[0] == rows[1] || rows[0] == shared ||
            rows[2] != same || rows.Any(r => r.Length != 5) || !rows[0][1] || !rows[1][1] || !rows[3][4] ||
            rows[4].Any(b => b) || rows[0].Skip(2).Any(b => b) || ArrayPreparation.TryResizeMerge(rows, 5, false))
            throw new Exception("Live tile edits, resize identity, zero extension or single-use publication changed");

        // Use the unnamed engine factory so fixtures do not join the game's named-set registry.
        static Terraria.ID.SetFactory Factory(int length) =>
            (Terraria.ID.SetFactory)Activator.CreateInstance(typeof(Terraria.ID.SetFactory), length);
        var factory = Factory(2048);
        var recycled = new bool[4];
        factory.Recycle(recycled);
        if (factory.CreateBoolSet(true, 1, 2048) != recycled || !recycled.SequenceEqual(new[] { true, false, true, true }))
            throw new Exception("Recycled buffer length or out-of-range set filtering changed");
        var alias = new[] { 3, 5, 1, 2 };
        factory.Recycle(alias);
        if (factory.CreateIntSet(0, alias) != alias || alias.Any(i => i != 0)) throw new Exception("Aliased set inputs read before fill");
        var ints = factory.CreateIntSet(-7, 2, 4, 2, 5);
        var floats = factory.CreateFloatSet(-0f, 3, 9);
        var shorts = factory.CreateUshortSet(25, 9, 3);
        if (ints[2] != 5 || ints[^1] != -7 || floats[3] != 9 || !float.IsNegative(floats[2]) || shorts[9] != 3 || shorts[0] != 25)
            throw new Exception("Set defaults or sparse writes changed");
        try { factory.CreateIntSet(0, new[] { 1 }); throw new Exception("Odd pair accepted"); }
        catch (Exception ex) when (ex.Message == "You have a bad length for inputs on CreateArraySet") { }
        try { factory.CreateBoolSet(true, -1); throw new Exception("Negative set index accepted"); }
        catch (IndexOutOfRangeException) { }

        var items = Factory(10_240);
        void Sets() {
            for (int i = 0; i < 56; i++) items.Recycle(items.CreateBoolSet(true));
            for (int i = 0; i < 17; i++) items.Recycle(items.CreateIntSet(-1, Array.Empty<int>()));
            for (int i = 0; i < 126; i++) factory.Recycle(factory.CreateBoolSet(false));
            for (int i = 0; i < 20; i++) factory.Recycle(factory.CreateIntSet(0, Array.Empty<int>()));
        }
        static double Time(Action run) {
            long then = Stopwatch.GetTimestamp();
            run();
            return Stopwatch.GetElapsedTime(then).TotalMilliseconds;
        }
        var owner = typeof(TileLoader).GetMethod("ResizeArrays", hidden);
        foreach (var loader in new[] { typeof(BuffLoader), typeof(WallLoader) })
            RuntimeHelpers.PrepareMethod(loader.GetMethod("ResizeArrays", hidden).MethodHandle);
        var build = typeof(Terraria.ModLoader.ModLoader).GetMethod("BuildGlobalHook", hidden)
            .MakeGenericMethod(typeof(GlobalTile), typeof(Action));
        var stockHook = build.CreateDelegate<BuildTileHooks>();
        var animate = typeof(GlobalTile).GetMethod(nameof(GlobalTile.AnimateTile));
        var queries = (ConcurrentDictionary<MethodInfo, LoaderUtils.MethodOverrideQuery<GlobalTile>>)
            typeof(LoaderUtils.MethodOverrideQuery<GlobalTile>).GetField("_cache", hidden).GetValue(null);
        var first = new OverrideTileHooks();
        var inherited = new InheritedTileHooks();
        var globals = new List<GlobalTile> { first, new HiddenTileHooks(), inherited, first };
        while (globals.Count < 80) globals.Add(new BaseTileHooks());
        Action[] stock = null, fast = null;
        bool Bind() => ArrayPreparation.TryBuildGlobalHook(ref fast, globals, animate.MethodHandle, owner.MethodHandle, build.MethodHandle);
        queries.TryRemove(animate, out var prior);
        try {
            stockHook(ref stock, globals, g => g.AnimateTile);
            queries.TryRemove(animate, out _);
            if (!Bind() || !stock.SequenceEqual(fast) || !fast.Select(d => d.Target).SequenceEqual(new object[] { first, inherited, first }) ||
                !queries[animate].Binder(inherited).Equals(fast[1]) || Bind())
                throw new Exception("Global hook cache precedence, override binding, duplicates or registration order changed");
            double Selectors(bool compiled) => Time(() => {
                for (int n = 0; n < 71; n++) {
                    queries.TryRemove(animate, out _);
                    if (!compiled) stockHook(ref stock, globals, g => g.AnimateTile);
                    else if (!Bind()) throw new Exception("Missed a clean tile selector");
                }
            });
            Console.WriteLine($"71 uncached selectors over 80 globals: {Selectors(false):F3} vs {Selectors(true):F3} ms");
        }
        finally {
            queries.TryRemove(animate, out _);
            if (prior != null) queries[animate] = prior;
        }

        Func<ReLogic.Reflection.IdDictionary> itemIds = ReLogic.Reflection.IdDictionary.Create<Terraria.ID.ItemID, short>;
        var source = itemIds();
        var createId = itemIds.Method.MethodHandle;
        reset();
        double capture = Time(() => ArrayPreparation.CaptureIds(source, 0, createId));
        source.Add("FixtureOnly", int.MaxValue);
        start();
        ReLogic.Reflection.IdDictionary liveIds = null, reference = null;
        double publishIds = Time(() => liveIds = ArrayPreparation.TakeIds(source.Count, 0, createId));
        double buildIds = Time(() => reference = itemIds());
        if (liveIds == null || liveIds == source || !liveIds.Names.SequenceEqual(reference.Names) ||
            reference.Names.Any(n => liveIds.GetId(n) != reference.GetId(n) || liveIds.GetName(reference.GetId(n)) != reference.GetName(reference.GetId(n))) ||
            ArrayPreparation.TakeIds(source.Count, 0, createId) != null)
            throw new Exception("ID reset leaked edits or changed aliases, order or single-use publication");
        Console.WriteLine($"ItemID reflection: {buildIds:F3} ms vs {publishIds:F3} ms publish + {capture:F3} ms capture");

        const int size = 2048;
        var vanilla = new bool[size][];
        for (int i = 0; i < 693; i++) vanilla[i] = new bool[693];
        var resize = new double[3]; var prepare = new double[3]; var publish = new double[3];
        var scalar = new double[3]; var vector = new double[3];
        for (int i = 0; i < 3; i++) {
            var baseline = (bool[][])vanilla.Clone();
            var live = (bool[][])vanilla.Clone();
            reset();
            scalar[i] = Time(Sets);
            resize[i] = Time(() => { for (int j = 0; j < size; j++) Array.Resize(ref baseline[j], size); });
            start();
            vector[i] = Time(Sets);
            prepare[i] = Time(() => Prepare(size));
            publish[i] = Time(() => {
                if (!ArrayPreparation.TryResizeMerge(live, size, false)) throw new Exception("Prepared merge not used");
            });
        }
        static double Median(double[] values) => values.Order().ElementAt(1);
        Console.WriteLine($"Resize median: 2048 tile rows {Median(resize):F3} ms vs {Median(publish):F3} ms publish + {Median(prepare):F3} ms worker incl. scheduling; 219 ID sets {Median(scalar):F3} vs {Median(vector):F3} ms");

        var create = typeof(Terraria.ID.SetFactory).GetMethod("CreateBoolSet", new[] { typeof(bool), typeof(int[]) });
        using var edit = new ILHook(create, context => {
            context.Instrs.First(op => op.OpCode == Mono.Cecil.Cil.OpCodes.Stelem_I1).Previous.OpCode = Mono.Cecil.Cil.OpCodes.Ldc_I4_1;
        });
        if (!factory.CreateBoolSet(false)[0]) throw new Exception("Set fill bypassed an active IL edit");
        reset();
    }

    sealed class First : IAutoloader
    {
        public static void Autoload(Mod mod, Type type) => calls.Add((mod, type, typeof(First)));
    }
    sealed class Second : IAutoloader
    {
        public static void Autoload(Mod mod, Type type) => calls.Add((mod, type, typeof(Second)));
    }
    [ReinitializeDuringResizeArrays]
    sealed class Both : IAutoload<First>, IAutoload<Second> { }
    static readonly List<(Mod, Type, Type)> calls = new();
    sealed class Content : ModItem { }
    [Autoload(false), LegacyName("Previous")]
    sealed class Excluded : ModItem { }
    sealed class FixtureMod : Mod { public override string Name => "Fixture"; }
    abstract class AbstractContent : ModItem { }
    sealed class OpenContent<T> : ModItem { }
    sealed class Ordinary { }

    sealed class PairSite
    {
        public void Draw() { GC.KeepAlive(new short[3]); GC.KeepAlive(new Microsoft.Xna.Framework.Graphics.VertexPositionColorTexture[3]); }
    }
    sealed class OneSite
    {
        public void Draw() { GC.KeepAlive(new short[3]); GC.KeepAlive(new short[4]); }
    }

    static void CheckRegistration()
    {
        var mod = new TestMod();
        var expected = typeof(Both).GetInterfaces().Select(i => (mod: (Mod)mod, typeof(Both), i.GenericTypeArguments[0])).ToArray();
        mod.TryAutoload(typeof(Both));
        mod.TryAutoload(typeof(Check));
        mod.TryAutoload(typeof(Both));
        if (!calls.SequenceEqual(expected.Concat(expected))) throw new Exception("Autoload order or arguments changed");
        var engine = typeof(Mod).Assembly;
        var types = AssemblyManager.GetLoadableTypes(engine);
        var discovery = typeof(StartupCache).Assembly.GetType("DiscoveryIndex");
        var compile = discovery.GetMethod("Compile", BindingFlags.Static | BindingFlags.NonPublic).CreateDelegate<Func<Type[], byte[]>>();
        var narrow = discovery.GetMethod("Filter", BindingFlags.Static | BindingFlags.NonPublic).CreateDelegate<Func<Type[], byte[], Type[]>>();
        var rows = compile(types);
        var indexed = narrow(types, rows);
        if (indexed.Length >= types.Length || !indexed.Contains(typeof(Terraria.Main)) || !types.Where(indexed.ToHashSet().Contains).SequenceEqual(indexed))
            throw new Exception("Incorrect order or membership in allocation index");
        rows[0] ^= 1;
        if (narrow(types, rows) != types) throw new Exception("Mismatched discovery token accepted");
        var sites = new[] { typeof(OneSite), typeof(PairSite) };
        if (!narrow(sites, compile(sites)).SequenceEqual(new[] { typeof(PairSite) }))
            throw new Exception("Tempest requireBoth scan lost the vertex/short pair or accepted a duplicate token");
        var sample = new[] { typeof(Content), typeof(AbstractContent), typeof(OpenContent<>), typeof(Ordinary), typeof(Both) };
        if (!sample.Where(FastLoad.HasAutoloader).SequenceEqual(new[] { typeof(Content), typeof(Both) }))
            throw new Exception("Incorrect autoload candidates");
        var validate = typeof(AssemblyManager).GetMethod("IsLoadable", BindingFlags.NonPublic | BindingFlags.Static);
        if (!(bool)validate.Invoke(null, new object[] { null, typeof(Ordinary) }) ||
            !FastLoad.KnownEligibility(typeof(Ordinary), out bool allowed) || !allowed)
            throw new Exception("Failed to validate the type and its enclosing type");
        Type[] SortedConfigs(IEnumerable<Type> input) => input.OrderBy(t => t.FullName)
            .Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(ModConfig))).ToArray();
        long start = Stopwatch.GetTimestamp();
        var all = SortedConfigs(types);
        double stock = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        var configs = SortedConfigs(Loading.ConfigTypes(engine));
        double filtered = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (!all.SequenceEqual(configs) || !Loading.ConfigTypes(typeof(Check).Assembly).SequenceEqual(new[] { typeof(TestConfig) }))
            throw new Exception("Config registration order changed");
        foreach (int pass in new[] { 1, 2 })
            if (!FastLoad.ResizeTypes(typeof(Check).Assembly).SequenceEqual(new[] { typeof(Both) }))
                throw new Exception($"Resize targets changed on pass {pass}");
        Console.WriteLine($"Config discovery ({types.Length} engine types): sort all {stock:F2} ms, filter first {filtered:F2} ms");
        typeof(Mod).GetField("loading", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(mod, true);
        const int attempts = 2048;
        double Construct() {
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < attempts; i++) mod.TryAutoload(typeof(GeneratedContent));
            if (GeneratedContent.Created != attempts || GeneratedContent.Loaded != 0) throw new Exception("Disabled constructor count changed");
            GeneratedContent.Created = 0;
            return timer.Elapsed.TotalMilliseconds;
        }
        double normal = Construct();
        Registrar.Prepare(typeof(Check).Assembly, new() { typeof(GeneratedContent) });
        Console.WriteLine($"Disabled registrations ({attempts}, excluding preparation): stock constructor {normal:F2} ms, generated {Construct():F2} ms");
        int before = Registrar.Count;
        mod.TryAutoload(typeof(GeneratedContent));
        if (GeneratedContent.Created != 1 || GeneratedContent.Loaded != 0) throw new Exception("Disabled content loaded");
        GeneratedContent.Enabled = true;
        mod.TryAutoload(typeof(GeneratedContent));
        if (Registrar.Count - before != 2 || GeneratedContent.Created != 2 || GeneratedContent.Loaded != 1 ||
            mod.GetContent().OfType<GeneratedContent>().Count() != 1) throw new Exception("Incorrect generated registration");
    }

    static void CheckAutomatic(TmodFile file, Mod mod)
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var types = Enumerable.Range(1, 32).Select(rank => typeof(AutoBuff<>).MakeGenericType(typeof(int).MakeArrayType(rank))).ToArray();
        var all = types.Append(typeof(Content)).ToArray();
        var cache = StartupCache.Current;
        var flags = cache.Classify(file, all, null, () => null);
        var install = typeof(Registrar).GetMethod("Install", hidden).CreateDelegate<Action<Assembly, Type[], byte[]>>();
        install(typeof(Check).Assembly, all, flags);
        typeof(Mod).GetField("loading", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(mod, true);
        int before = Registrar.Count;
        int first = BuffLoader.BuffCount;
        foreach (var type in types) mod.TryAutoload(type);
        if (Registrar.Count - before != types.Length || BuffLoader.BuffCount - first != types.Length)
            throw new Exception("Automatic registration missed eligible constructors");
        for (int i = 0; i < types.Length; ++i) {
            var buff = BuffLoader.GetBuff(first + i);
            if (buff.GetType() != types[i] || buff.Mod != mod || !mod.TryFind<ModBuff>(buff.Name, out var found) || found != buff)
                throw new Exception("Automatic registration lost ordered IDs or name bindings");
        }
        try { mod.TryAutoload(types[0]); throw new Exception("Duplicate name accepted"); }
        catch (TargetInvocationException e) when (e.InnerException?.GetType() == typeof(Exception)) { }
        if (BuffLoader.BuffCount != first + types.Length || !mod.TryFind<ModBuff>("Rank1", out var original) || original != BuffLoader.GetBuff(first))
            throw new Exception("Duplicate registration changed the live registry");
        typeof(Registrar).GetMethod("Remember", hidden).Invoke(null, new object[] { cache });
        typeof(Registrar).GetMethod("Reserve", hidden).Invoke(null, null);
        if (Registrar.Capacity() < types.Length) throw new Exception("Live pack counts did not include manually added types");
        Console.WriteLine("Verified automatic factories, name collision handling, live IDs and learned registration capacity");
    }

    static void CheckRegistrationPlan(TmodFile file)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var asm = typeof(Check).Assembly;
        var types = AssemblyManager.GetLoadableTypes(asm);
        var candidates = types.Where(FastLoad.HasAutoloader).ToList();
        var context = new AssemblyLoadContext("Registration manifest", isCollectible: true);
        try {
            var copy = context.LoadFromAssemblyPath(asm.Location);
            typeof(PackIndex).GetMethod("Build", hidden).Invoke(null, new object[] { context, file, null });
            string path = asm.Location + ".factories";
            typeof(Registrar).Assembly.GetType("FactoryCompiler").GetMethod("Write", hidden).Invoke(null, new object[] { asm.Location, path });
            var factories = context.LoadFromAssemblyPath(path).GetType("Flashpoint.Constructors", true);
            var type = copy.GetType(nameof(GeneratedContent), true);
            var create = factories.GetMethod("Create" + type.MetadataToken);
            typeof(Registrar).GetMethod("BindFactory", hidden).Invoke(null, new object[] { type, create, null });
            var owner = new FixtureMod();
            typeof(Mod).GetField("loading", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(owner, true);
            owner.TryAutoload(type);
            type.GetField("Enabled").SetValue(null, true);
            owner.TryAutoload(type);
            if (owner.GetContent().Single().GetType() != type || (int)type.GetField("Created").GetValue(null) != 2 ||
                (int)type.GetField("Loaded").GetValue(null) != 1) throw new Exception("Compiled factory changed identity or live filtering");
        }
        finally { context.Unload(); }
        var expected = candidates.Where(t => AutoloadAttribute.GetValue(t).NeedsAutoloading)
            .OrderBy(t => t.FullName, StringComparer.InvariantCulture).ToArray();
        typeof(PackIndex).GetMethod("Prepare", hidden).Invoke(null, new object[] { asm, file, types, candidates });
        if (PackIndex.Restored != 1 || !PackIndex.Ordered(asm).SequenceEqual(expected) || expected.Contains(typeof(Excluded)) ||
            !LegacyNameAttribute.GetLegacyNamesOfType(typeof(Excluded)).SequenceEqual(new[] { "Previous" }) ||
            LegacyNameAttribute.GetLegacyNamesOfType(typeof(Content)).Any()) throw new Exception("Registration order, filters or aliases changed");
        var mod = new FixtureMod();
        typeof(Mod).GetProperty("Code").SetValue(mod, asm);
        var mods = typeof(ModLoader).GetProperty("Mods");
        var original = ModLoader.Mods;
        var record = typeof(Replay).GetMethod("Record", hidden).CreateDelegate<Action<StartupCache>>();
        var complete = typeof(Replay).GetProperty("Complete", hidden);
        var item = new Content();
        typeof(ModType).GetProperty("Mod").SetValue(item, mod);
        typeof(ModType).GetMethod("InitTemplateInstance", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(item, null);
        item.Item.type = 71;
        try {
            mods.SetValue(null, new Mod[] { mod });
            FastLoad.Compiling(mod);
            FastLoad.Registering(mod);
            var approved = expected.Where(t => typeof(ILoadable).IsAssignableFrom(t)).Select(t => t.GetConstructor(Type.EmptyTypes))
                .Where(c => c != null).Take(3).Cast<MethodBase>().ToArray();
            var compiled = new List<MethodBase>();
            var ordinary = typeof(Properties).GetConstructor(Type.EmptyTypes);
            var work = approved.Reverse().Prepend(ordinary);
            typeof(PackIndex).GetField("RegisteredOrder", hidden).SetValue(null, Array.IndexOf(expected, approved[0].DeclaringType));
            FastLoad.Prepare(work, compiled.Add, CancellationToken.None).GetAwaiter().GetResult();
            if (approved.Length != 3 || !compiled.SequenceEqual(approved.Skip(1).Append(approved[0]).Append(ordinary)))
                throw new Exception("JIT did not prefer upcoming constructors over previously visited types");
            FastLoad.Registering(mod);
            compiled.Clear();
            FastLoad.Prepare(work, compiled.Add, CancellationToken.None).GetAwaiter().GetResult();
            if (!compiled.SequenceEqual(approved.Append(ordinary)))
                throw new Exception("Approved constructors did not precede ordinary work in registration order");
            Replay.Begin();
            CheckAutomatic(file, mod);
            calls.Clear();
            mod.TryAutoload(typeof(Both));
            if (!calls.Select(x => x.Item3).SequenceEqual(typeof(Both).GetInterfaces().Select(t => t.GenericTypeArguments[0])))
                throw new Exception("Planned dispatch dropped a custom autoloader");
            void Pass(int reused) {
                record(StartupCache.Current);
                Replay.Added(mod, item);
                if ((int)typeof(Replay).GetField("reused", hidden).GetValue(null) != reused) throw new Exception("Stale registration reused");
                Replay.Finish(StartupCache.Current);
                if (!(bool)complete.GetValue(null) || item.Item.ModItem != item) throw new Exception("Entity relationship lost");
            }
            Pass(0);
            Pass(1);
            item.Item.type++;
            Pass(0);
            Pass(1);
        }
        finally { mods.SetValue(null, original); Replay.Clear(); }
        var width = typeof(FastLoad).GetMethod("Width", hidden).CreateDelegate<Func<int, int, int, long, bool, bool, int>>();
        int normal = width(8, 2, 2, 0, false, false);
        if (width(1, 2, 6, 1, true, true) != 1 || width(8, 2, 6, 0, false, false) >= normal ||
            width(8, 2, 2, 8, false, false) >= normal || width(8, int.MaxValue, 3, 0, false, false) != 8 ||
            width(8, 2, 2, 0, true, false) >= normal || width(8, 2, 2, 0, false, true) >= normal)
            throw new Exception("JIT did not yield to registration, hooks or assets or resume after them");
        using var module = Mono.Cecil.ModuleDefinition.ReadModule(asm.Location);
        typeof(HookBatch).GetMethod("Compile", hidden).Invoke(null, new object[] { module, file, null });
        typeof(HookBatch).GetMethod("Bind", hidden).Invoke(null, new object[] { asm, file, null });
        var target = typeof(Terraria.Utils).GetMethod("ToDirectionInt", new[] { typeof(bool) });
        var direction = target.CreateDelegate<Func<bool, int>>();
        void RemoveEdits() {
            Terraria.IL_Utils.ToDirectionInt -= ChangeDirection;
            Terraria.IL_Utils.ToDirectionInt -= AddTwoNops;
            Terraria.IL_Utils.ToDirectionInt -= AddNop;
        }
        failEdit = true;
        try {
            LoadProfile.Callback(Subscribe, mod);
            throw new Exception("Failed HookGen batch did not propagate");
        }
        catch (InvalidDataException) { }
        finally { failEdit = false; }
        if (direction(false) != -1 || DetourManager.GetDetourInfo(target).ILHooks.GetEnumerator().MoveNext())
            throw new Exception("Failed HookGen batch left a registration");
        var hooks = StartupCache.Current.Hooks;
        int before = HookBatch.Count, installs = hooks.Installed, rebuilds = hooks.Rebuilds, updates = hooks.ChainUpdates;
        var events = new List<string>();
        void Applied(ILHookInfo info) => events.Add(info.ManipulatorMethod.Name);
        DetourManager.ILHookApplied += Applied;
        try {
            LoadProfile.Callback(Subscribe, mod);
            if (HookBatch.Count != before + 1 || direction(false) != -2 || direction(true) != 1 ||
                hooks.Installed != installs + 3 || hooks.Rebuilds != rebuilds + 1 || hooks.ChainUpdates != updates + 1 ||
                !events.SequenceEqual(new[] { nameof(AddNop), nameof(AddTwoNops), nameof(ChangeDirection) }))
                throw new Exception("Verified Forge subscriptions did not produce one ordered triple");
        }
        finally { DetourManager.ILHookApplied -= Applied; RemoveEdits(); }
        int visits = 0;
        using (var prior = new ILHook(target, _ => visits++)) {
            try {
                LoadProfile.Callback(Subscribe, mod);
                if (visits != 4 || HookBatch.Count != before + 2) throw new Exception("Skipped an existing IL manipulator");
            }
            finally { RemoveEdits(); }
        }
        if (direction(false) != -1) throw new Exception("Batched event remained after removal");
        CheckHookTransactions(mod);
        Console.WriteLine("Verified registration order, live filters, custom dispatch, alias lookup, replay IDs, entity links and adaptive JIT");
    }

    static void Subscribe(Mod mod)
    {
        Terraria.IL_Utils.ToDirectionInt += AddNop;
        Terraria.IL_Utils.ToDirectionInt += AddTwoNops;
        Terraria.IL_Utils.ToDirectionInt += ChangeDirection;
    }

    static void AddNop(ILContext context) => new ILCursor(context).Emit(Mono.Cecil.Cil.OpCodes.Nop);
    static void AddTwoNops(ILContext context) => new ILCursor(context).Emit(Mono.Cecil.Cil.OpCodes.Nop).Emit(Mono.Cecil.Cil.OpCodes.Nop);
    static bool failEdit;
    static void ChangeDirection(ILContext context)
    {
        if (failEdit) throw new InvalidDataException("failed terminal edit");
        for (int i = 0; i < 3; i++)
            if (context.Instrs[i].OpCode != Mono.Cecil.Cil.OpCodes.Nop) throw new Exception("Missing earlier edit");
        var cursor = new ILCursor(context);
        cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
        cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_1).Emit(Mono.Cecil.Cil.OpCodes.Sub);
    }
    [AttributeUsage(AttributeTargets.Method, Inherited = false)]
    class HookAttribute : Attribute { }
    sealed class ChildHookAttribute : HookAttribute { }
    class BaseHooks
    {
        [Hook] public virtual void Hidden() { }
        [Hook] public void Visible() { }
        [Hook] private void Private() { }
        [Hook] public static void Static() { }
    }
    class DerivedHooks : BaseHooks
    {
        public override void Hidden() { }
        [ChildHook] private void Own() { }
        [ChildHook] private static void OwnStatic() { }
    }

    static void CheckDaybreak()
    {
        var type = typeof(HookLoading).GetNestedType("HookIndex", BindingFlags.NonPublic);
        var index = Activator.CreateInstance(type, BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { typeof(HookAttribute) }, null);
        var scan = type.GetMethod("Get", BindingFlags.Instance | BindingFlags.NonPublic)
            .CreateDelegate<Func<Type, BindingFlags, MethodInfo[]>>(index);
        foreach (var target in new[] { typeof(Ordinary), typeof(BaseHooks), typeof(DerivedHooks) }) {
            foreach (var kind in new[] { BindingFlags.Instance, BindingFlags.Static }) {
                var flags = kind | BindingFlags.Public | BindingFlags.NonPublic;
                var stock = target.GetMethods(flags).Where(m => m.GetCustomAttributes<HookAttribute>(false).Any()).ToArray();
                if (!scan(target, flags).SequenceEqual(stock) || !scan(target, flags).SequenceEqual(stock))
                    throw new Exception("Hook order, visibility or inheritance changed");
            }
        }
    }

    static void CheckFargoOrder()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        const BindingFlags fields = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        var types = typeof(Mono.Cecil.ModuleDefinition).Assembly.GetTypes().Take(512).ToArray();
        var planType = typeof(FargoRegistration).GetNestedType("Plan", BindingFlags.NonPublic);
        var plan = Activator.CreateInstance(planType, hidden, null, new object[] { types }, null);
        var order = planType.GetMethod("Order", hidden)
            .CreateDelegate<Func<Type[], Func<Type, string>, IComparer<string>, Type[]>>(plan);
        var lookup = planType.GetMethod("Fields", hidden).CreateDelegate<Func<Type, FieldInfo[]>>(plan);
        var comparer = StringComparer.InvariantCulture;
        var active = types.Where((_, i) => i % 3 != 0).ToArray();
        foreach (var type in active)
            if (!lookup(type).SequenceEqual(type.GetFields(fields))) throw new Exception("Daybreak field discovery changed");
        void Compare(Type[] selected, Func<Type, string> key)
        {
            var expected = selected.OrderBy(key, comparer).ToArray();
            int calls = 0;
            var actual = order((Type[])selected.Clone(), t => {
                if (selected[calls++] != t) throw new Exception("Daybreak key read out of order");
                return key(t);
            }, comparer);
            if (calls != selected.Length || !actual.SequenceEqual(expected)) throw new Exception("Daybreak type order changed");
        }
        static string Name(Type type) => type.FullName;
        Compare(active, Name);
        Compare(active, t => t.Name.Length.ToString());
        Compare(new[] { active[1], active[0], active[1], typeof(Check) }, Name);
        Compare(new[] { active[0], typeof(Check) }, Name);
        var timer = Stopwatch.StartNew();
        int baseline = 0, planned = 0;
        for (int i = 0; i < 8; i++)
            foreach (var type in active.OrderBy(Name, comparer).ToArray()) baseline += type.GetFields(fields).Length;
        double stock = timer.Elapsed.TotalMilliseconds;
        timer.Restart();
        for (int i = 0; i < 8; i++)
            foreach (var type in order((Type[])active.Clone(), Name, comparer)) planned += lookup(type).Length;
        if (baseline != planned) throw new Exception("Daybreak field count changed");
        Console.WriteLine($"Daybreak order + fields x8: {stock:F2} ms stock, {timer.Elapsed.TotalMilliseconds:F2} ms prepared");
    }

    static int OperandSample(int value) => Math.Abs(value) + Math.Abs(value - 1);

    class InheritedProperties { public int Inherited { get; set; } }
    sealed class Properties : InheritedProperties
    {
        public int Included { get; private set; }
        [NoJIT] public int Excluded { get; set; }
        public void OpenGeneric<T>() { }
    }

    static void CheckSchedule()
    {
        int[][] parents = { Array.Empty<int>(), new[] { 0 }, new[] { 0 }, new[] { 1, 2 } };
        var visits = new int[parents.Length];
        Loading.Schedule(parents, 0, i => {
            if (parents[i].Any(p => Volatile.Read(ref visits[p]) != 1)) throw new Exception("Dependency loaded late");
            Interlocked.Increment(ref visits[i]);
        }, CancellationToken.None);
        if (visits.Any(n => n != 1)) throw new Exception("Duplicate or missing assembly");
        if (Environment.ProcessorCount > 2) {
            using var dependent = new ManualResetEventSlim();
            // A slow unrelated root must not hold back the next critical dependency.
            Loading.Schedule(new[] { Array.Empty<int>(), Array.Empty<int>(), new[] { 0 } }, 0, i => {
                if (i == 1 && !dependent.Wait(3000)) throw new Exception("Independent branch blocked the critical path");
                if (i == 2) dependent.Set();
            }, CancellationToken.None);
        }
        try {
            Loading.Schedule(parents, 0, i => { if (i == 0) throw new InvalidDataException(); }, CancellationToken.None);
            throw new Exception("Lost preparation error");
        }
        catch (InvalidDataException) { }
        var order = new List<int>();
        Loading.Schedule(new[] { new[] { 1 }, Array.Empty<int>() }, 0, order.Add, CancellationToken.None);
        if (!order.SequenceEqual(new[] { 1, 0 })) throw new Exception("Forward dependency not prepared first");
        order.Clear();
        parents[0] = new[] { 3 };
        Loading.Schedule(parents, 0, order.Add, CancellationToken.None);
        if (!order.SequenceEqual(Enumerable.Range(0, 4))) throw new Exception("Forward reference reordered");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        try { Loading.Schedule(parents, 0, order.Add, cancel.Token); throw new Exception("Ignored scheduler cancellation"); }
        catch (OperationCanceledException) { }
    }

    class Early : GlobalItem
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.type == 17;
    }
    class Instanced : Early
    {
        public override bool InstancePerEntity => true;
        public override void SetDefaults(Terraria.Item item) => item.stack += 10;
    }
    class Late : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => lateInstantiation && item.type == 18;
    }
    class Either : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.type == 11 || item.type == 463 || item.type == 10;
    }
    class Interval : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.type >= 14 && item.type <= 19;
    }
    class Dense : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.type is 12 or 13 or 14;
    }
    class Mutable : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.stack == 17;
    }
    class LateLive : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => lateInstantiation && item.stack == 7;
    }
    [Autoload(false)] sealed class BoundItem : ModItem { }
    class Bound : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.type == 5 || item.type == ModContent.ItemType<BoundItem>();
    }
    class Changing : GlobalItem
    {
        public int Visits;
        private int Change(Terraria.Item item) { Visits++; return item.type = 17; }
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.type == 3 || item.type == Change(item);
    }

    static void CheckGlobalPlan()
    {
        const int count = 1024;
        var planType = typeof(GlobalPlan).GetNestedType("Plan`2", BindingFlags.NonPublic).MakeGenericType(typeof(GlobalItem), typeof(Terraria.Item));
        var slot = typeof(GlobalType<GlobalItem>).GetProperty("PerEntityIndex");
        Action<Terraria.Item, GlobalItem[], Action<Terraria.Item>, int[]> Build(GlobalItem[] globals) {
            short next = 0;
            foreach (var g in globals) slot.SetValue(g, g.InstancePerEntity ? next++ : (short)-1);
            var plan = Activator.CreateInstance(planType, globals, count);
            return planType.GetMethod("Initialize", BindingFlags.NonPublic | BindingFlags.Instance)
                .CreateDelegate<Action<Terraria.Item, GlobalItem[], Action<Terraria.Item>, int[]>>(plan);
        }
        var template = new BoundItem();
        typeof(ModType).GetMethod("InitTemplateInstance", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(template, null);
        template.Item.type = 37;
        ContentInstance.Register(template);
        GlobalItem[] globals = { new Early(), new Late(), new Either(), new Interval(), new Dense(), new Bound(), new LateLive(), new Mutable() };
        var compile = typeof(GlobalPlan).GetMethod("Compile", BindingFlags.NonPublic | BindingFlags.Static);
        foreach (var g in globals.Append(new Changing())) {
            var rule = compile.Invoke(null, new object[] { g.GetType().GetMethod("AppliesToEntity"), typeof(Terraria.Item) });
            if ((rule == null) != (g is Mutable or Changing)) throw new Exception("Unexpected applicability classification: " + g.GetType());
        }
        var run = Build(globals);
        var item = new Terraria.Item();
        var empty = Array.Empty<GlobalItem>();
        var phases = new int[globals.Length];
        static void Defaults(Terraria.Item target) { target.stack = target.type % 2 == 0 ? 17 : 7; }
        for (int id = 0; id < count; id++) {
            item.type = id;
            item.stack = 1;
            Array.Clear(phases);
            run(item, empty, Defaults, phases);
            for (int i = 0; i < globals.Length; i++) {
                item.stack = 1;
                bool early = globals[i].AppliesToEntity(item, false);
                Defaults(item);
                int expected = early ? 1 : globals[i].AppliesToEntity(item, true) ? 2 : 0;
                if (expected != phases[i]) throw new Exception($"Wrong applicability phase for {globals[i].GetType()} at {id}");
            }
        }
        item.type = 6;
        Array.Clear(phases);
        run(item, empty, target => { target.type = 17; template.Item.type = 17; }, phases);
        if (phases[0] != 2 || phases[5] != 2) throw new Exception("Late type or template change was missed");
        var factory = new Instanced();
        var instances = new GlobalItem[1];
        Array.Clear(phases);
        Build(new GlobalItem[] { factory, new Mutable() })(item, instances, target => target.stack = 7, phases);
        if (instances[0] is not Instanced || instances[0] == factory || item.stack != 17 || phases[1] != 2)
            throw new Exception("Lost per-entity instance or defaults ordering");
        var change = new Changing();
        var tail = Build(new GlobalItem[] { change, new Early() });
        item.type = 4;
        Array.Clear(phases);
        tail(item, empty, Defaults, phases);
        if (change.Visits != 2 || phases[1] != 1) throw new Exception("Lost live side effect or excluded tail after type mutation");
        using (var hook = new Hook(typeof(Early).GetMethod("AppliesToEntity"), (Func<Early, Terraria.Item, bool, bool>)((_, _, _) => true))) {
            item.type = 6;
            Array.Clear(phases);
            run(item, empty, Defaults, phases);
            if (phases[0] != 1) throw new Exception("Cached layout ignored a new predicate hook");
        }

        item.type = 6;
        Array.Clear(phases);
        run(item, empty, Defaults, phases);
        if (phases[0] != 0) throw new Exception("Removed predicate hook stayed active");

        // Scaled NPC-like mix: many inherited late guards plus overlapping sparse
        // and contiguous predicates. Include both dispatch and SetDefaults scans.
        var mix = Enumerable.Range(0, 256).Select(i => i < 216 ? new LateLive() : globals[1 + i % 4]).ToArray();
        var indexed = Build(mix);
        var state = new int[mix.Length];
        void Reference(Terraria.Item entity, GlobalItem[] instances, Action<Terraria.Item> defaults, int[] times) {
            for (int pass = 1; pass <= 2; pass++) {
                for (int i = 0; i < mix.Length; i++) {
                    var g = mix[i];
                    if (pass == 2 && times[i] != 0 || g.ConditionallyAppliesToEntities && !g.AppliesToEntity(entity, pass == 2)) continue;
                    if (g.PerEntityIndex >= 0) instances[g.PerEntityIndex] = g.InstancePerEntity ? g.NewInstance(entity) : g;
                    times[i] = pass;
                }
                if (pass == 1) defaults(entity);
                for (int i = 0; i < mix.Length; i++) if (times[i] == pass) mix[i].SetDefaults(entity);
            }
        }
        double Measure(Action<Terraria.Item, GlobalItem[], Action<Terraria.Item>, int[]> apply) {
            long start = Stopwatch.GetTimestamp();
            for (int id = 0; id < count; id++) {
                item.type = id;
                item.stack = 1;
                Array.Clear(state);
                apply(item, empty, Defaults, state);
            }
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        Measure(Reference);
        Measure(indexed);
        var live = new double[5];
        var fast = new double[5];
        for (int i = 0; i < fast.Length; i++) {
            live[i] = Measure(Reference);
            fast[i] = Measure(indexed);
        }
        Array.Sort(live);
        Array.Sort(fast);
        Console.WriteLine($"Global two-pass dispatch ({count} types x {mix.Length}, median of 5): live {live[2]:F2} ms, indexed {fast[2]:F2} ms");
    }

    static void CheckCompiler()
    {
        foreach (var field in typeof(Mono.Cecil.Cil.OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)) {
            if (field.GetValue(null) is not Mono.Cecil.Cil.OpCode op || op.OperandType != Mono.Cecil.Cil.OperandType.InlineBrTarget) continue;
            var compact = OperandCache.ShortBranch(op);
            if (compact.OperandType != Mono.Cecil.Cil.OperandType.ShortInlineBrTarget || OperandCache.LongForm(compact) != op)
                throw new Exception("Branch round trip changed " + op.Name);
        }
        using var module = Mono.Cecil.ModuleDefinition.CreateModule("test", Mono.Cecil.ModuleKind.Dll);
        foreach (int distance in new[] { -129, -128, 127, 128 }) {
            var sample = new Mono.Cecil.MethodDefinition("Jump", Mono.Cecil.MethodAttributes.Static, module.TypeSystem.Void);
            var il = sample.Body.GetILProcessor();
            var target = il.Create(Mono.Cecil.Cil.OpCodes.Nop);
            var jump = il.Create(Mono.Cecil.Cil.OpCodes.Br_S, target);
            il.Append(distance < 0 ? target : jump);
            int padding = distance < 0 ? -distance - 6 : distance;
            for (int i = 0; i < padding; i++) il.Emit(Mono.Cecil.Cil.OpCodes.Nop);
            il.Append(distance < 0 ? jump : target);
            OperandCache.NormalizeBranches(sample);
            if (target.Offset - jump.Offset - 5 != distance || (jump.OpCode == Mono.Cecil.Cil.OpCodes.Br_S) != (distance >= -128 && distance <= 127))
                throw new Exception("Branch encoding changed at distance " + distance);
        }
        CheckGlobalPlan();
        var code = new List<Mono.Cecil.Cil.Instruction>();
        foreach (int n in new[] { 0, 2, 3, 4 }) code.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ldc_I4, n));
        code.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(typeof(Terraria.Item).GetMethod("sellPrice"))));
        code.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Ldc_I4_2));
        code.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Mul));
        code.Add(Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Stfld, module.ImportReference(typeof(Terraria.Item).GetField("value"))));
        int pos = 0;
        if (!ContentDatabase.Evaluate(code, ref pos, out int value, out bool price) || !price || value != 2 * Terraria.Item.sellPrice(0, 2, 3, 4))
            throw new Exception("Incorrect price folding");
        code[4] = Mono.Cecil.Cil.Instruction.Create(Mono.Cecil.Cil.OpCodes.Call, module.ImportReference(typeof(Environment).GetMethod("get_TickCount")));
        pos = 0;
        if (ContentDatabase.Evaluate(code, ref pos, out _, out _)) throw new Exception("Dynamic call was folded");
    }

    static void CheckVanillaDeclarations(Mono.Cecil.ModuleDefinition engine)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var recipe = typeof(Terraria.Recipe);
        var methods = engine.GetType(recipe.FullName).Methods;
        var original = methods.Single(m => m.Name == "SetupRecipes").Body;
        var setup = methods.Single(m => m.Name == "SetupRecipeDeclarations").Body;
        var run = recipe.GetMethod("RunRecipeDeclarations", hidden).CreateDelegate<Action<string>>();
        var current = recipe.GetField("currentRecipe", hidden);
        var wood = recipe.GetField("anyWood", BindingFlags.NonPublic | BindingFlags.Instance);
        var reset = recipe.GetMethod("ResetCurrentRecipe", hidden).CreateDelegate<Action>();
        var previous = current.GetValue(null);
        try {
            reset();
            var first = (Terraria.Recipe)current.GetValue(null);
            reset();
            var next = (Terraria.Recipe)current.GetValue(null);
            var old = next.requiredItem[0];
            var replacement = new Terraria.Item();
            int events = 0;
            using var defaults = new Hook(typeof(Terraria.Item).GetMethod("SetDefaults", new[] { typeof(int) }),
                (Action<Terraria.Item, int>)((item, id) => {
                    switch (events++) {
                        case 0 when id == 8 && item == first.createItem: current.SetValue(null, next); break;
                        case 1 when id == 23 && item == old && next.createItem.stack == 3: next.requiredItem[0] = replacement; break;
                        case 2 when id == 9 && item == next.requiredItem[1] && replacement.stack == 1: break;
                        default: throw new Exception("Vanilla declaration used a stale receiver or changed default order");
                    }
                }));
            using var register = new Hook(recipe.GetMethod("AddRecipe", hidden), (Action)(() => {
                if (events++ != 3 || !(bool)wood.GetValue(next)) throw new Exception("Vanilla registration preceded its inputs");
            }));
            // First pinned recipe: three defaults, two stack stores, anyWood, register.
            var torch = ((string)setup.Instructions.First(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Ldstr).Operand)[..14];
            void Replay() {
                current.SetValue(null, first);
                next.createItem.stack = replacement.stack = 0;
                next.requiredItem[0] = old;
                wood.SetValue(next, false);
                events = 0;
                run(torch);
                if (events != 4 || old.stack != 0 || first.createItem.stack != 0) throw new Exception("Vanilla declaration lost a callback or wrote a stale slot");
            }
            Replay();
            var timer = Stopwatch.StartNew();
            for (int i = 0; i < 256; i++) Replay();
            Console.WriteLine($"Vanilla setup IL {original.CodeSize:N0} -> {setup.CodeSize:N0} bytes; 256 hooked declarations with receiver swaps {timer.Elapsed.TotalMilliseconds:F2} ms");
        }
        finally { current.SetValue(null, previous); }
    }

    static void CheckTemplates()
    {
        StartupCache.Start(Array.Empty<TmodFile>(), offline: true);
        using var engine = Mono.Cecil.ModuleDefinition.ReadModule(typeof(Terraria.Item).Assembly.Location);
        CheckVanillaDeclarations(engine);
        typeof(ItemTemplates).GetMethod("Compile", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { engine });
        ItemTemplates.Load();
        int tested = 0;
        var fields = typeof(Terraria.Item).GetFields(BindingFlags.Instance | BindingFlags.Public)
            .Where(f => f.FieldType == typeof(int) || f.FieldType == typeof(bool)).ToArray();
        var expected = new Terraria.Item();
        var actual = new Terraria.Item();
        for (int part = 1; part <= 5; part++) {
            var vanilla = typeof(Terraria.Item).GetMethod("SetDefaults" + part).CreateDelegate<Action<Terraria.Item, int>>();
            for (int id = 1; id < Terraria.ID.ItemID.Count; id++) {
                if (!ItemTemplates.Apply(actual, id, part)) continue;
                vanilla(expected, id);
                if (fields.Any(f => !Equals(f.GetValue(expected), f.GetValue(actual))))
                    throw new Exception($"Default fields differ for item {id}");
                tested++;
            }
        }
        int limit = Terraria.Item.CommonMaxStack;
        try {
            Terraria.Item.CommonMaxStack = 731;
            if (!ItemTemplates.Apply(actual, 2, 1) || actual.maxStack != 731 || actual.createTile != 0 || !actual.consumable)
                throw new Exception("Placeable item captured a stale stack limit");
            using var detour = new Hook(typeof(Terraria.Item).GetMethod("SetDefaults1"),
                (Action<Terraria.Item, int>)((target, type) => target.createTile = type + 100));
            if (ItemTemplates.Apply(actual, 2, 1)) throw new Exception("Late vanilla item detour bypassed");
        }
        finally { Terraria.Item.CommonMaxStack = limit; }
        ItemTemplates.Finish();
        if (tested == 0 || ItemTemplates.Apply(actual, 1, 1)) throw new Exception("Invalid template lifetime");
        Console.WriteLine($"Verified {tested} vanilla field templates against original defaults, live stack limits and late hooks");
        var cache = StartupCache.Current;
        void Verify(int[] outputs) {
            var result = RecipePlan.Compile(outputs, 4, cache);
            for (int type = 0; type < result.Length; type++) {
                var indices = Enumerable.Range(0, outputs.Length).Where(i => outputs[i] == type);
                if (!result[type].SequenceEqual(indices)) throw new Exception("Stale crafting indices");
            }
        }
        Verify(new[] { 1, 3, -1, 1 });
        Verify(new[] { 1, 3, -1, 1 });
        Verify(new[] { 1, -1, 1, 3 });
        Verify(new[] { 3, 3, 2, 3 });
        Verify(new[] { 3, 3, 2, 3 });
        Verify(new[] { -1, -1, -1, -1 });
        Verify(Array.Empty<int>());
        StartupCache.Reset();
    }

    static void CheckSnapshot()
    {
        var type = typeof(StartupCache).Assembly.GetType("Snapshot");
        var snapshot = Activator.CreateInstance(type);
        var key = Enumerable.Repeat((byte)7, 32).ToArray();
        var packed = new byte[] { 2, 3, 7, 13 };
        type.GetMethod("Keep").Invoke(snapshot, new object[] { "item", key, packed });
        var dir = Path.GetDirectoryName(typeof(Check).Assembly.Location);
        type.GetMethod("Finish").Invoke(snapshot, new object[] { dir });
        string path = Path.Combine(dir, "warm.bin");
        byte[] Read(byte[] identity) {
            using var restored = (IDisposable)type.GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { path });
            return (byte[])type.GetMethod("Find").Invoke(restored, new object[] { "item", 4, identity });
        }
        if (!Read(key).SequenceEqual(packed) || Read(new byte[32]) != null) throw new Exception("Snapshot validation failed");
        var nextKey = Enumerable.Repeat((byte)9, 32).ToArray();
        using (var prior = (IDisposable)type.GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { path })) {
            type.GetMethod("Keep").Invoke(prior, new object[] { "other", nextKey, new byte[] { 11, 17 } });
            type.GetMethod("Finish").Invoke(prior, new object[] { dir });
        }
        using (var next = (IDisposable)type.GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { path })) {
            var other = (byte[])type.GetMethod("Find").Invoke(next, new object[] { "other", 2, nextKey });
            if (!Read(key).SequenceEqual(packed) || !other.SequenceEqual(new byte[] { 11, 17 }))
                throw new Exception("Replacing a mapped snapshot lost an unchanged or newly added section");
        }
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        if (Read(key) != null) throw new Exception("Corrupt snapshot accepted");
        File.WriteAllBytes(path, bytes[..6]);
        if (Read(key) != null) throw new Exception("Short snapshot accepted");
        Console.WriteLine("Verified snapshot identity, corruption, truncation and ordered recipe restoration");
    }

    sealed class Payload : ModItem
    {
        public int Sends, Receives, Value;
        public override void NetSend(BinaryWriter writer) { Sends++; if (Value != 0) writer.Write(Value); }
        public override void NetReceive(BinaryReader reader) { Receives++; Value = reader.BaseStream.Length == 0 ? -1 : reader.ReadInt32(); }
    }

    sealed class FieldGlobal : GlobalItem
    {
        public bool Flag;
        public int Value;
        public override void NetSend(Terraria.Item item, BinaryWriter writer) { writer.Write(Flag); writer.Write(Value); }
        public override void NetReceive(Terraria.Item item, BinaryReader reader) { Flag = reader.ReadBoolean(); Value = reader.ReadInt32(); }
    }

    sealed class RecipeGlobal : GlobalItem
    {
        public int Sends, Receives;
        public override void NetSend(Terraria.Item item, BinaryWriter writer) { Sends++; writer.Write(item.stack); }
        public override void NetReceive(Terraria.Item item, BinaryReader reader)
        {
            if (reader.BaseStream.Position != 0 || reader.BaseStream.Length != 4 || reader.ReadInt32() != item.stack)
                throw new Exception("Recipe global frame shifted or lost isolation");
            Receives++;
        }
    }

    static void CheckRecipeItems()
    {
        var item = new Terraria.Item { netID = 530, type = 1, prefix = 3, stack = 200, favorited = true, shopCustomPrice = 23, shopSpecialCurrency = 17 };
        var modItem = typeof(Terraria.Item).GetProperty(nameof(Terraria.Item.ModItem));
        Payload next = null;
        Action duringDefaults = null;
        int defaults = 0;
        using var reset = new Hook(typeof(Terraria.Item).GetMethod(nameof(Terraria.Item.netDefaults)),
            (Action<Terraria.Item, int>)((target, id) => {
                if (id != 530) throw new Exception("Wrong recipe net ID");
                target.stack = target.prefix = 0;
                target.favorited = false;
                target.shopCustomPrice = null;
                target.shopSpecialCurrency = -1;
                if (next != null) modItem.SetValue(target, next);
                duringDefaults?.Invoke();
                defaults++;
            }));
        using var prefix = new Hook(typeof(Terraria.Item).GetMethod(nameof(Terraria.Item.Prefix), new[] { typeof(int) }),
            (Func<Terraria.Item, int, bool>)((target, value) => { target.prefix = value; return true; }));
        RecipeItems.Begin();
        try {
            foreach (int n in new[] { 200, 1, 65537 }) {
                item.stack = n;
                RecipeItems.Refresh(item, false);
                if (item.stack != n || item.prefix != 3 || !item.favorited || item.shopCustomPrice != 23 || item.shopSpecialCurrency != 17)
                    throw new Exception("Direct recipe reconstruction lost item state");
            }
            if (defaults != 3) throw new Exception("Recipe initialization skipped or duplicated");
            const int iterations = 2048;
            (double Ms, long Bytes) Measure(bool direct) {
                var times = new double[5];
                var timer = new Stopwatch();
                long start = GC.GetAllocatedBytesForCurrentThread();
                for (int n = 0; n < times.Length; n++) {
                    timer.Restart();
                    for (int i = 0; i < iterations; i++) {
                        if (direct) RecipeItems.Refresh(item, false);
                        else item.Refresh(false);
                    }
                    times[n] = timer.Elapsed.TotalMilliseconds;
                }
                long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                Array.Sort(times);
                return (times[2], bytes / times.Length);
            }
            item.Refresh(false);
            var stock = Measure(false);
            var fast = Measure(true);
            Console.WriteLine($"Recipe IO, {iterations} payload-free refreshes (defaults isolated): stock {stock.Ms:F2} ms/{stock.Bytes:N0} B, direct {fast.Ms:F2} ms/{fast.Bytes:N0} B");
            int seen = 0;
            using (var hook = new Hook(typeof(Terraria.Item).GetMethod(nameof(Terraria.Item.Refresh), new[] { typeof(bool) }),
                (Action<Terraria.Item, bool>)((_, _) => seen++))) RecipeItems.Refresh(item, false);
            if (seen != 1) throw new Exception("Late refresh detour bypassed");

            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var send = typeof(ItemLoader).GetField("HookNetSend", hidden);
            var receive = typeof(ItemLoader).GetField("HookNetReceive", hidden);
            var oldSend = send.GetValue(null);
            var oldReceive = receive.GetValue(null);
            var global = new RecipeGlobal();
            var instances = typeof(Terraria.Item).GetField("_globals", BindingFlags.Instance | BindingFlags.NonPublic);
            instances.SetValue(item, Array.Empty<GlobalItem>());
            typeof(GlobalType<GlobalItem>).GetProperty("PerEntityIndex").SetValue(global, (short)-1);
            var list = GlobalHookList<GlobalItem>.Create<Action<Terraria.Item, BinaryWriter>>(g => g.NetSend);
            var globals = new GlobalItem[] { global };
            typeof(GlobalHookList<GlobalItem>).GetField("hookGlobals", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(list, globals);
            typeof(GlobalHookList<GlobalItem>).GetField("hookGlobalsByType", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(list, new[] { globals, globals });
            try {
                send.SetValue(null, list);
                receive.SetValue(null, list);
                RecipeItems.Refresh(item, false);
                next = new Payload();
                RecipeItems.Refresh(item, false);
                if (next.Receives != 1 || next.Value != -1) throw new Exception("New receiver lost omitted empty frame");
                next.Value = 0;
                RecipeItems.Refresh(item, false);
                next.Value = 42;
                RecipeItems.Refresh(item, false);
                if (next.Sends != 2 || next.Receives != 3 || next.Value != 42 || global.Sends != 4 || global.Receives != 4)
                    throw new Exception("Empty or live recipe payload callback skipped");

                next = null;
                modItem.SetValue(item, null);
                // Five common fixed frames (the Fargo mix normally carries five
                // globals, even on vanilla items). Replace every receiver on reset.
                var senders = Enumerable.Range(0, 5).Select(i => new FieldGlobal { Flag = i % 2 == 0, Value = i * 110003 - 7 }).ToArray();
                var receivers = senders.Select(_ => new FieldGlobal()).ToArray();
                for (short i = 0; i < senders.Length; i++)
                    typeof(GlobalType<GlobalItem>).GetProperty("PerEntityIndex").SetValue(senders[i], i);
                typeof(GlobalHookList<GlobalItem>).GetField("hookGlobalsByType", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(list, new GlobalItem[][] { globals, senders });
                instances.SetValue(item, senders);
                duringDefaults = () => instances.SetValue(item, receivers);
                RecipeItems.Refresh(item, false);
                duringDefaults = null;
                for (int i = 0; i < receivers.Length; i++)
                    if (receivers[i].Flag != senders[i].Flag || receivers[i].Value != senders[i].Value)
                        throw new Exception("Fixed global fields crossed instances or changed order");
                receivers[2].Value = 938;
                RecipeItems.Refresh(item, false);
                if (receivers[2].Value != 938 || senders[2].Value == 938) throw new Exception("Recipe global payload or instance was cached");
                item.Refresh(false);
                stock = Measure(false);
                fast = Measure(true);
                Console.WriteLine($"Recipe IO, {iterations} five-global refreshes (defaults isolated): stock {stock.Ms:F2} ms/{stock.Bytes:N0} B, direct {fast.Ms:F2} ms/{fast.Bytes:N0} B");

                int reads = 0;
                using (var detour = new Hook(typeof(FieldGlobal).GetMethod(nameof(GlobalItem.NetReceive)),
                    (Action<FieldGlobal, Terraria.Item, BinaryReader>)((target, _, reader) => {
                        if (reader.BaseStream.Position != 0 || reader.BaseStream.Length != 5 || reader.ReadBoolean() != target.Flag ||
                            reader.ReadInt32() != target.Value) throw new Exception("Late global hook saw a shared reader or invalid bytes");
                        reads++;
                    }))) RecipeItems.Refresh(item, false);
                if (reads != 5) throw new Exception("Late global receive hook missed a frame");

                Hook late = null;
                int headers = 0;
                duringDefaults = () => late = new Hook(typeof(Terraria.ModLoader.IO.ItemIO).GetMethod("ReceiveModData"),
                    (Action<Action<Terraria.Item, BinaryReader>, Terraria.Item, BinaryReader>)((original, target, reader) => {
                        long offset = reader.BaseStream.Position;
                        reader.BaseStream.Position = 0;
                        if (reader.Read7BitEncodedInt() != 530 || reader.Read7BitEncodedInt() != 3 || reader.Read7BitEncodedInt() != target.stack ||
                            !reader.ReadBoolean() || offset != reader.BaseStream.Position || reader.ReadByte() != 0)
                            throw new Exception("Late recipe hook lost the stock header or empty mod frame");
                        reader.BaseStream.Position = offset;
                        headers++;
                        original(target, reader);
                    }));
                try { RecipeItems.Refresh(item, false); }
                finally { late?.Dispose(); }
                if (headers != 1 || receivers[2].Value != 938) throw new Exception("Late recipe hook replayed or lost data");
            }
            finally { send.SetValue(null, oldSend); receive.SetValue(null, oldReceive); }
        }
        finally { RecipeItems.Finish(); }
    }

    static void CheckSelection()
    {
        var type = typeof(Properties);
        var methods = FastLoad.SelectMethods(type, new PreJITFilter()).ToArray();
        if (!methods.SequenceEqual(new MethodBase[] { type.GetConstructor(Type.EmptyTypes), type.GetProperty("Included").GetMethod }))
            throw new Exception("JIT included a private accessor, inherited method, open generic or excluded property");
    }

    static T[] Duplicate<T>(T item) => new[] { item, item };
    static T[] EmitDuplicate<T>(T value)
    {
        using var method = new MonoMod.Utils.DynamicMethodDefinition(typeof(Check)
            .GetMethod(nameof(Duplicate), BindingFlags.NonPublic | BindingFlags.Static).MakeGenericMethod(typeof(T)));
        return method.Generate().CreateDelegate<Func<T, T[]>>()(value);
    }

    static void CheckOpcodes()
    {
        var stockLong = typeof(MonoMod.Utils.DynamicMethodDefinition).Assembly.GetType("MonoMod.Utils.Extensions")
            .GetMethod("ToLongOp", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .CreateDelegate<Func<Mono.Cecil.Cil.OpCode, Mono.Cecil.Cil.OpCode>>();
        foreach (var field in typeof(Mono.Cecil.Cil.OpCodes).GetFields(BindingFlags.Static | BindingFlags.Public)) {
            if (field.GetValue(null) is Mono.Cecil.Cil.OpCode op && stockLong(op) != OperandCache.LongForm(op))
                throw new Exception("Different long opcode for " + op);
        }
    }

    static void CheckEmitter()
    {
        using var dmd = new MonoMod.Utils.DynamicMethodDefinition(typeof(Check).GetMethod(nameof(OperandSample), BindingFlags.Static | BindingFlags.NonPublic));
        var calls = dmd.Definition.Body.Instructions.Where(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Call).ToArray();
        calls[1].Operand = calls[0].Operand;
        var original = dmd.Generate().CreateDelegate<Func<int, int>>();
        if (original(-3) != 7) throw new Exception("Repeated call operands resolved incorrectly");
        calls[1].Operand = dmd.Definition.Module.ImportReference(typeof(Math).GetMethod(nameof(Math.Sign), new[] { typeof(int) }));
        var changed = dmd.Generate().CreateDelegate<Func<int, int>>();
        if (changed(-3) != 2 || original(-3) != 7) throw new Exception("Stale method after re-emitting a changed hook");
        if (!EmitDuplicate(17).SequenceEqual(new[] { 17, 17 }) || !EmitDuplicate("text").SequenceEqual(new[] { "text", "text" }))
            throw new Exception("Generic context leaked across clones");
    }

    static void CheckMusicBooks(string path)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var file = Startup.Archive(path);
        using var lease = file.Open();
        var entries = file.Where(e => e.Name.EndsWith(".ogg", StringComparison.Ordinal)).Take(6).ToArray();
        if (entries.Length == 0) return;
        static float[] Decode(NVorbis.VorbisReader reader) {
            var samples = new float[4096 * reader.Channels];
            int count = reader.ReadSamples(samples, 0, samples.Length);
            Array.Resize(ref samples, count);
            return samples;
        }
        var reference = new List<float[]>();
        foreach (var entry in entries) {
            using var stock = new NVorbis.VorbisReader(file.GetStream(entry, true), true);
            reference.Add(Decode(stock));
        }
        var hits = typeof(MusicBooks).GetField("reused", hidden);
        typeof(MusicBooks).GetMethod("Start", hidden).Invoke(null, null);
        try {
            for (int i = 0; i < entries.Length; i++) {
                using var a = new NVorbis.VorbisReader(file.GetStream(entries[i], true), true);
                using var b = new NVorbis.VorbisReader(file.GetStream(entries[i], true), true);
                if (!Decode(a).SequenceEqual(reference[i]) || b.SamplePosition != 0 || !Decode(b).SequenceEqual(reference[i]))
                    throw new Exception("Vorbis table reuse changed decoded samples or shared position");
                long position = b.SamplePosition;
                a.SamplePosition = 0;
                if (position != b.SamplePosition || !Decode(a).SequenceEqual(reference[i])) throw new Exception("Independent seek changed playback");
            }
            if (file.Name == "CalamityHunt" && (int)hits.GetValue(null) == 0) throw new Exception("No setup packets shared");
            Console.WriteLine($"Verified {entries.Length} independent Vorbis tracks, {hits.GetValue(null)} table hits");
        }
        finally { MusicBooks.Finish(); }
        if ((int)hits.GetValue(null) != 0) throw new Exception("Music setup survived cleanup");
    }

    static void CheckNoxusRegistration(Assembly code, string path)
    {
        if (code.ManifestModule.ModuleVersionId != new Guid("90c999de-75fd-46fe-aa1b-fbfc3e5f4dbe")) return;
        var file = Startup.Archive(path);
        using var lease = file.Open();
        var type = code.GetType("NoxusBoss.NoxusBoss", true);
        var mod = (Mod)RuntimeHelpers.GetUninitializedObject(type);
        typeof(Mod).GetProperty("File", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(mod, file);
        var singleton = typeof(Mod).Assembly.GetType("Terraria.ModLoader.ContentInstance`1", true).MakeGenericType(type).GetProperty("Instance");
        var previous = singleton.GetValue(null);
        var tree = code.GetType("NoxusBoss.Core.DialogueSystem.DialogueTree", true);
        var root = tree.GetField("Root");
        var lines = tree.GetField("PossibleDialogue");
        var text = root.FieldType.GetProperty("TextKey");
        var requests = new[] {
            ("SolynErrorFallback", "ErrorMessage1"), ("SolynDawnDialogue", "Start"), ("SolynIntroduction", "Start"),
            ("StargazeQuest", "Solyn1"), ("StargazeQuestCompletion", "Response1"), ("PostNamelessDiscussion", "Apology1"),
            ("PermafrostKeepDiscussion_BeforeOpening", "Start"), ("SolynDawnDialogue", "Start")
        };
        (List<(string, string)> Keys, double Ms, long Bytes) Run() {
            var result = new List<(string, string)>();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            LoadProfile.Callback(_ => {
                foreach (var (prefix, key) in requests) {
                    var instance = Activator.CreateInstance(tree, "Mods.NoxusBoss.Solyn." + prefix + ".", key);
                    var rows = (IDictionary)lines.GetValue(instance);
                    if (rows[key] == null || rows[key] != root.GetValue(instance)) throw new Exception("Changed Solyn root");
                    foreach (DictionaryEntry row in rows) result.Add(((string)row.Key, (string)text.GetValue(row.Value)));
                }
            }, mod);
            return (result, Stopwatch.GetElapsedTime(start).TotalMilliseconds, GC.GetAllocatedBytesForCurrentThread() - bytes);
        }
        var hooks = new List<ILHook>();
        try {
            singleton.SetValue(null, mod);
            Run();
            var baseline = Run();
            long start = Stopwatch.GetTimestamp();
            typeof(NoxusRegistration).GetMethod("Prepare", BindingFlags.Static | BindingFlags.NonPublic).Invoke(null, new object[] { code, hooks });
            var setup = Stopwatch.GetElapsedTime(start);
            var replay = Run();
            if (hooks.Count != 1 || !baseline.Keys.SequenceEqual(replay.Keys) || replay.Bytes >= baseline.Bytes)
                throw new Exception("Solyn registration changed order or reparsed every conversation");
            Console.WriteLine($"Solyn x{requests.Length}: stock {baseline.Ms:F2} ms/{baseline.Bytes} B, shared {replay.Ms:F2} ms/{replay.Bytes} B, hook {setup.TotalMilliseconds:F2} ms");
            var read = code.GetType("NoxusBoss.Core.Utilities.Utilities", true).GetMethod("GetFileBytesThreadSafe");
            using (new ILHook(read, il => {
                var c = new ILCursor(il).GotoNext(MoveType.AfterLabel, i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
                c.EmitDelegate<Func<byte[], byte[]>>(bytes => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes).Replace("SolynDawnDialogue", "SolynNoonDialogue")));
            })) {
                LoadProfile.Callback(_ => {
                    var changed = Activator.CreateInstance(tree, "Mods.NoxusBoss.Solyn.SolynNoonDialogue.", "Start");
                    if ((string)text.GetValue(root.GetValue(changed)) != "Mods.NoxusBoss.Solyn.SolynNoonDialogue.Start")
                        throw new Exception("Solyn ignored changed file contents");
                }, mod);
            }
            int calls = 0;
            var parse = Assembly.Load("Hjson").GetType("Hjson.HjsonValue", true).GetMethod("Parse", new[] { typeof(string) });
            using (new ILHook(parse, il => new ILCursor(il).EmitDelegate<Action>(() => calls++))) {
                if (!Run().Keys.SequenceEqual(baseline.Keys) || calls != requests.Length) throw new Exception("Solyn ignored a parser hook");
            }
            calls = 0;
            using var late = new ILHook(tree.GetConstructors().Single(), il => {
                var c = new ILCursor(il);
                c.GotoNext(MoveType.AfterLabel, i => i.Operand is Mono.Cecil.MethodReference { Name: "Parse", DeclaringType.FullName: "Hjson.HjsonValue" });
                c.EmitDelegate<Action>(() => calls++);
            });
            if (!Run().Keys.SequenceEqual(baseline.Keys) || calls != requests.Length) throw new Exception("Late Solyn edit bypassed");
        }
        finally {
            foreach (var hook in hooks) hook.Dispose();
            singleton.SetValue(null, previous);
        }
    }

    sealed class StarFixture
    {
        public readonly Microsoft.Xna.Framework.Vector2 Area;
        public readonly List<Microsoft.Xna.Framework.Vector2> StarPoints;
        public readonly List<Terraria.DataStructures.LineSegment> Lines;
        public StarFixture(Microsoft.Xna.Framework.Vector2 area, List<Microsoft.Xna.Framework.Vector2> points,
            List<Terraria.DataStructures.LineSegment> lines) => (Area, StarPoints, Lines) = (area, points, lines);
    }

    static void CheckPresentationRecords()
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var compile = typeof(Presentation).GetMethod("CompileStars", hidden).CreateDelegate<Func<byte[], int, int, byte[]>>();
        var restore = typeof(Presentation).GetMethod("RestoreStars", hidden).CreateDelegate<Func<IDictionary, byte[], bool>>();
        const int width = 128, height = 96;
        var rgba = new byte[4 * width * height];
        void Mark(int x, int y, int channel) => rgba[4 * (x + width * y) + channel] = 1;
        Mark(10, 2, 0); Mark(4, 3, 0); Mark(4, 26, 0); Mark(7, 1, 2);
        for (int i = 0; i < 6; i++) Mark(2 + i, 3, 1);
        for (int i = 0; i < 5; i++) Mark(10 + i, 2 + i, 1);
        for (int i = 0; i < 4; i++) Mark(i, 0, 1); // Endpoint at the origin: omitted.
        for (int i = 0; i < 3; i++) Mark(i, 15, 1);
        var record = compile(rgba.ToArray(), width, height);
        var table = new Dictionary<string, StarFixture> { ["Other"] = null };
        if (!restore(table, record) || !table.ContainsKey("Other")) throw new Exception("Lost existing constellation");
        var eye = table["XerocEye"];
        static Microsoft.Xna.Framework.Vector2 V(int x, int y) => new(x, y);
        if (eye.Area != V(width, height) || !eye.StarPoints.SequenceEqual(new[] { V(4, 3), V(4, 26), V(10, 2) }) ||
            eye.Lines.Count != 2 || eye.Lines[0].Start != V(2, 3) || eye.Lines[0].End != V(7, 3) ||
            eye.Lines[1].Start != V(10, 2) || eye.Lines[1].End != V(14, 6)) throw new Exception("XerocEye traversal changed");
        if (restore(table, record[..^1]) || restore(table, record[1..]) || table["XerocEye"] != eye ||
            compile(rgba, width - 1, height) != null || compile(Enumerable.Repeat((byte)1, 16).ToArray(), 2, 2) != null)
            throw new Exception("Unsafe constellation record or input admitted");
        const int count = 64;
        var inputs = Enumerable.Range(0, count).Select(_ => rgba.ToArray()).ToArray();
        long start = Stopwatch.GetTimestamp();
        foreach (var pixels in inputs) compile(pixels, width, height);
        var build = Stopwatch.GetElapsedTime(start);
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++) restore(table, record);
        var replay = Stopwatch.GetElapsedTime(start);
        Console.WriteLine($"XerocEye CPU x{count}: raw extraction {build.TotalMilliseconds:F3} ms vs replay {replay.TotalMilliseconds:F3} ms");

        var resolve = typeof(ResourcePlan).GetMethod("HuntPath", hidden).CreateDelegate<Func<string, bool, string>>();
        const string file = "Assets/Textures/Items/Misc/TrailblazerBackpack_Back.rawimg";
        if (resolve(file, true) != "Content/Items/Misc/TrailblazerBackpack_Back" || resolve(file, false) != file[..^7] ||
            resolve("Assets/Effects/SpaceHole.xnb", false) != "Assets/Effects/SpaceHole" ||
            resolve("Assets/Effects/SpaceHole.fxc", true) != null || resolve("Assets/Textures/Other.png", true) != null ||
            resolve("Other/Trailblazer.rawimg", false) != null) throw new Exception("Hunt prefetch changed a logical asset key");
    }

    static void CheckMedia()
    {
        using var wave = new MemoryStream();
        using var w = new BinaryWriter(wave);
        w.Write("RIFF"u8); w.Write(444); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)2);
        w.Write(48000); w.Write(192000); w.Write((short)4); w.Write((short)16); w.Write("data"u8); w.Write(408);
        w.Write(new byte[408]);
        wave.Position = 0;
        if (AudioReplay.Duration(wave, 452) != 102d / 48000) throw new Exception("Wrong stereo sample duration");
        wave.Position = 0;
        if (AudioReplay.Duration(wave, 451) != null) throw new Exception("Truncated voice accepted");
        wave.Position = wave.Length;
        w.Write("LIST"u8); w.Write(4); w.Write("INFO"u8);
        wave.Position = 4;
        w.Write(456);
        wave.Position = 0;
        if (AudioReplay.Duration(wave, 464) != 102d / 48000) throw new Exception("Counted metadata as audio");
        wave.Position = wave.Length;
        w.Write("JUNK"u8); w.Write(8); w.Write(123L);
        wave.Position = 4;
        w.Write(472);
        wave.Position = 0;
        if (AudioReplay.Duration(wave, 480) != 102d / 48000) throw new Exception("Trailing chunks changed duration");
        wave.Position = 4;
        w.Write(456);
        wave.SetLength(464);
        wave.Position = 456;
        w.Write(6);
        wave.Position = 0;
        if (AudioReplay.Duration(wave, 464) != null) throw new Exception("Invalid LIST length accepted");
        wave.Position = 36;
        w.Write("LIST"u8);
        wave.Position = 0;
        if (AudioReplay.Duration(wave, 464) != null) throw new Exception("Complex WAV failed to use original reader");

        using var body = new MonoMod.Utils.DynamicMethodDefinition("Branches", typeof(int), new[] { typeof(bool) });
        var il = body.GetILProcessor();
        var jump = il.Create(Mono.Cecil.Cil.OpCodes.Ldc_I4_1);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
        il.Emit(Mono.Cecil.Cil.OpCodes.Brtrue, jump);
        for (int i = 0; i < 150; ++i) il.Emit(Mono.Cecil.Cil.OpCodes.Nop);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_0);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
        il.Append(jump);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
        using var copy = new MonoMod.Utils.DynamicMethodDefinition(body);
        var branch = copy.Generate().CreateDelegate<Func<bool, int>>();
        if (branch(false) != 0 || branch(true) != 1) throw new Exception("Clone failed to preserve branch targets");
        Console.WriteLine("Verified opcode expansion, indexed branches and PCM duration fallback");
    }

    static void CheckFixedRefresh(string path, TmodFile file)
    {
        string mods = Path.GetDirectoryName(path);
        string dir = Directory.CreateDirectory(Path.Combine(mods, "FixedPacks", "server-refresh")).FullName;
        string manifest = Path.Combine(dir, "pack.json");
        string image = Path.Combine(dir, "Indexed.dll");
        string[] enabled = { "Indexed" };
        string engine = $"{typeof(Mod).Module.ModuleVersionId}:{typeof(FixedPack).Module.ModuleVersionId}:{Environment.Version}";
        var snapshot = new { Engine = engine, Images = new { Indexed = new { Archive = Convert.ToHexString(file.Hash) } } };
        File.WriteAllText(manifest, System.Text.Json.JsonSerializer.Serialize(snapshot));
        File.Copy(typeof(Check).Assembly.Location, image);
        if (FixedPack.IsCurrent("refresh", mods, enabled)) throw new Exception("Missing constructor image accepted");
        File.Copy(image, image + ".factories");
        if (!FixedPack.IsCurrent("refresh", mods, enabled) || FixedPack.IsCurrent("refresh", mods, new[] { "Other" }))
            throw new Exception("Fixed selection mismatch");
        var stamp = File.GetLastWriteTimeUtc(path);
        var bytes = File.ReadAllBytes(path);
        using (var reader = new BinaryReader(File.OpenRead(path))) {
            reader.ReadUInt32();
            reader.ReadString();
            bytes[reader.BaseStream.Position] ^= 1;
        }
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, stamp);
        if (FixedPack.IsCurrent("refresh", mods, enabled)) throw new Exception("Updated archive did not invalidate fixed pack");
        File.WriteAllText(manifest, "{");
        if (FixedPack.IsCurrent("refresh", mods, enabled)) throw new Exception("Broken manifest accepted");
        Console.WriteLine("Verified automatic refresh on archive, selection, helper and manifest changes");
    }

    static void CheckArchive()
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        string path = Path.Combine(Path.GetDirectoryName(typeof(Check).Assembly.Location), "Indexed.tmod");
        TmodFile Archive(string name) => (TmodFile)Activator.CreateInstance(typeof(TmodFile), hidden, null,
            new object[] { path, name, name == null ? null : new Version(1, 0) }, null);
        var source = Archive("Indexed");
        var add = typeof(TmodFile).GetMethod("AddFile", hidden).CreateDelegate<Action<string, byte[]>>(source);
        var bytes = Encoding.UTF8.GetBytes(new string('a', 16384) + "end");
        add("Info", new byte[] { 0 });
        add("raw.png", bytes);
        add("packed.raw", bytes);
        var pixels = new byte[(1 << 20) + 12];
        pixels[0] = 1;
        pixels[^1] = 127;
        add("prepared.rawimg", pixels);
        add("AutoloadedEffects/Filters/Moon.xnb", bytes);
        add("Compiler/AutoloadedEffects/Filters/Skip.xnb", bytes);
        add("Localization/en-US.hjson", Encoding.UTF8.GetBytes("{\"Greeting\":\"Hello\"}"));
        typeof(TmodFile).GetMethod("Save", hidden).Invoke(source, null);
        Startup.ReadHeader(path);
        var file = Startup.Archive(path);
        Startup.Precheck(file);
        if (!Startup.CheckArchive(file)) throw new Exception("Valid archive rejected");
        var original = File.ReadAllBytes(path);
        CheckFixedRefresh(path, file);
        var damaged = original.ToArray();
        damaged[^1] ^= 1;
        File.WriteAllBytes(path, damaged);
        Startup.Precheck(file);
        if (Startup.CheckArchive(file) || Startup.CheckArchive(file)) throw new Exception("Damaged archive accepted");
        File.WriteAllBytes(path, original);
        if (file.Name != "Indexed") throw new Exception("Early archive header was not available at discovery");
        using (file.Open()) {
            using var initial = file.GetStream("raw.png", true);
            if (initial.ReadByte() != 'a') throw new Exception("Initial asset open failed");
        }
        using var opened = file.Open();
        StartupCache.Start(new[] { file });
        void VerifyAssets(TmodFile archive) {
            var assets = AssetIndex.For(archive);
            if (assets.Textures.Single().Name != "prepared.rawimg" || assets.Effects.Single().Name != "AutoloadedEffects/Filters/Moon.xnb" ||
                assets.Languages.Single() != "Localization/en-US.hjson") throw new Exception("Wrong indexed asset categories");
        }
        VerifyAssets(file);
        CheckRegistrationPlan(file);
        CheckRegistrationBatch(file);
        CheckDirectBlocks(file);
        var reopened = Archive(null);
        using (reopened.Open()) VerifyAssets(reopened);
        StartupCache.Reset();
        if (!file.Single(f => f.Name == "packed.raw").IsCompressed) throw new Exception("Expected compressed test data");
        using var raw = file.GetStream("raw.png", true);
        raw.Seek(bytes.Length - 3, SeekOrigin.Begin);
        Parallel.For(0, 6, i => {
            var data = new byte[bytes.Length];
            using var asset = file.GetStream(i % 2 == 0 ? "packed.raw" : "raw.png", i != 0);
            asset.ReadExactly(data);
            if (!data.SequenceEqual(bytes) || asset.ReadByte() != -1) throw new Exception("Overlapping asset reads");
        });
        if (raw.ReadByte() != 'e' || raw.ReadByte() != 'n' || raw.ReadByte() != 'd' || raw.ReadByte() != -1 ||
            !file.GetBytes("packed.raw").SequenceEqual(bytes)) throw new Exception("Entry cursor changed");
        try { Loading.ReadEntry(new MemoryStream(new byte[1]), 2); throw new Exception("Accepted short entry"); }
        catch (EndOfStreamException) { }

        var changes = new HashSet<(string, string)>();
        var first = Loading.Translate(file, GameCulture.DefaultCulture, changes);
        if (!first.SequenceEqual(new[] { ("Greeting", "Hello") })) throw new Exception("Translation content changed");
        changes.Add(("Indexed", "Localization/en-US.hjson"));
        if (ReferenceEquals(first, Loading.Translate(file, GameCulture.DefaultCulture, changes))) throw new Exception("Live edit ignored");
        changes.Clear();
        if (!ReferenceEquals(first, Loading.Translate(file, GameCulture.DefaultCulture, changes))) throw new Exception("Translation parsed twice");
        Loading.Clear();
        if (ReferenceEquals(first, Loading.Translate(file, GameCulture.DefaultCulture, changes))) throw new Exception("Translations survived unload");
        Console.WriteLine("Verified concurrent compressed and raw assets, entry bounds, translation reuse and live-edit bypass");

        var types = new[] { typeof(Ordinary), typeof(Both), typeof(TestConfig) };
        var folder = Path.Combine(Path.GetDirectoryName(path), "StartupCache");
        var key = System.Security.Cryptography.SHA256.HashData(file.Hash);
        void Verify(bool warm) {
            StartupCache.Start(new[] { file });
            var meta = StartupCache.Current.Classify(file, types, key, () => null);
            if (meta[4] != 0 || meta[9] != 2 || meta[14] != 1) throw new Exception("Wrong registration metadata");
            using var image = file.GetStream("prepared.rawimg", true);
            var data = new byte[pixels.Length];
            image.ReadExactly(data);
            if (!data.SequenceEqual(pixels) || image.ReadByte() != -1) throw new Exception("Changed large prepared image");
            if (StartupCache.Current.TextureHits != (warm ? 1 : 0) || StartupCache.Current.IndexHits != (warm ? 1 : 0))
                throw new Exception("Incorrect cache reuse");
            StartupCache.Finish();
        }
        Verify(false);
        Verify(true);
        var write = typeof(StartupCache).GetMethod("WriteImages", BindingFlags.Static | BindingFlags.NonPublic)
            .CreateDelegate<Action<string, byte[], KeyValuePair<long, ArraySegment<byte>>[], CancellationToken>>();
        var savedImages = Path.Combine(folder, "textures");
        var priorImages = File.ReadAllBytes(savedImages);
        var entries = new[] { KeyValuePair.Create(7L, new ArraySegment<byte>(pixels, 16, 64)) };
        write(folder, key, entries, new CancellationToken(true));
        if (!File.ReadAllBytes(savedImages).SequenceEqual(priorImages) || Directory.EnumerateFiles(folder, "textures*").Any(p => p != savedImages))
            throw new Exception("Cancellation published a partial texture file");
        using (File.OpenRead(savedImages)) write(folder, key, entries, default);
        if (!File.ReadAllBytes(savedImages).SequenceEqual(priorImages) || Directory.EnumerateFiles(folder, "textures*").Any(p => p != savedImages))
            throw new Exception("A failed texture replacement damaged the old cache");
        foreach (string slot in new[] { "textures", Forge.Slot(file) + ".types" }) {
            string saved = Path.Combine(folder, slot);
            var corrupt = File.ReadAllBytes(saved);
            corrupt[^1] ^= 1;
            File.WriteAllBytes(saved, corrupt);
        }
        Verify(false);
        Verify(true);
        var warmFolder = Path.Combine(folder, "readAhead");
        var seed = new StartupCache(warmFolder, new[] { file });
        var save = typeof(StartupCache).GetMethod("Save", BindingFlags.Instance | BindingFlags.NonPublic).CreateDelegate<SaveHint>(seed);
        var texture = AssetIndex.For(file).Textures.Single();
        save("requests", BitConverter.GetBytes((long)texture.Offset), null);
        var ahead = new StartupCache(warmFolder, new[] { file });
        const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
        var prediction = typeof(StartupCache).GetField("Prediction", members).GetValue(ahead);
        typeof(AssetPrediction).GetMethod("Start", members).Invoke(prediction, new object[] { ahead });
        ((Task)typeof(AssetPrediction).GetField("readAhead", members).GetValue(prediction)).GetAwaiter().GetResult();
        using (var image = (Stream)typeof(StartupCache).GetMethod("Image", members).Invoke(ahead, new object[] { file, texture, (long)texture.Offset })) {
            var received = new byte[texture.Length];
            image.ReadExactly(received);
            if (ahead.TextureHits != 1 || !received.SequenceEqual(pixels)) throw new Exception("Read-ahead missed or changed the compressed texture");
        }
        var dependency = Archive(null);
        using (dependency.Open()) { }
        var other = new StartupCache(folder, new[] { file, dependency });
        var pack = new[] { file, dependency };
        long late = (1L << 32) | (uint)texture.Offset;
        var plan = new StartupCache(warmFolder, pack);
        save = typeof(StartupCache).GetMethod("Save", members).CreateDelegate<SaveHint>(plan);
        long[] priorities = { long.MaxValue, late, texture.Offset };
        save("requests", System.Runtime.InteropServices.MemoryMarshal.AsBytes(priorities.AsSpan()), null);
        var ranked = typeof(StartupCache).GetField("Prediction", members).GetValue(new StartupCache(warmFolder, pack));
        var selected = (List<(long Id, TmodFile.FileEntry Entry)>)typeof(AssetPrediction).GetMethod("Select", members)
            .Invoke(ranked, new object[] { pack, texture.Length + 12 });
        if (selected.Single().Id != late || !ReferenceEquals(selected[0].Entry, AssetIndex.For(dependency).Textures.Single()))
            throw new Exception("An earlier archive displaced the higher-wait texture");
        CheckAssetReaders();
        other.Classify(file, types, key, () => null);
        if (other.IndexHits != 1) throw new Exception("Unrelated pack change discarded current metadata");
        key[0] ^= 1;
        other.Classify(file, types, key, () => null);
        if (other.IndexHits != 1) throw new Exception("Changed dependency reused old metadata");
        Console.WriteLine("Verified persistent startup data, damage recovery and pack invalidation");
        CheckRegistrationPreparation(Path.Combine(folder, "init-schedule"), Archive);
    }

    static void CheckRegistrationPreparation(string folder, Func<string, TmodFile> archive)
    {
        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var files = Enumerable.Range(0, 8).Select(_ => archive(null)).ToArray();
        foreach (var file in files) using (file.Open()) { }
        using var first = files[0].Open();
        using var second = files[1].Open();
        var cache = new StartupCache(folder, files, offline: true);
        var current = typeof(StartupCache).GetProperty("Current");
        var field = typeof(StartupCache).GetField("Registration", hidden);
        var type = field.FieldType;
        var keys = (ConditionalWeakTable<TmodFile, byte[]>)typeof(Forge).GetField("Keys", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        var key = System.Security.Cryptography.SHA256.HashData(files[0].Hash);
        foreach (var file in files) keys.Add(file, key);
        var save = typeof(StartupCache).GetMethod("Save", hidden).CreateDelegate<SaveHint>(cache);
        var read = typeof(ResourcePlan).GetMethod("ReadDemand", BindingFlags.Static | BindingFlags.NonPublic)
            .CreateDelegate<Func<StartupCache, string, byte[], List<(int Token, string[] Paths)>>>();
        string slot = Forge.Slot(files[0]);
        string locale = slot + "." + GameCulture.DefaultCulture.Name + ".lang";
        using var table = new MemoryStream();
        using var writer = new BinaryWriter(table);
        for (int i = 0; i < 1024; i++) { writer.Write("Mods.Indexed.Type." + i); writer.Write("Title " + i); }
        var text = table.ToArray();
        table.SetLength(0);
        for (int i = 0; i < 256; i++) { writer.Write(i); writer.Write(2); writer.Write("prepared"); writer.Write("missing" + i); }
        save(slot + ".demand", table.ToArray(), key);
        save(locale, text, key);
        var hints = new int[2 * files.Length];
        for (int i = 0; i < files.Length; i++) hints[2 * i] = (files.Length - i) * 100;
        save("registration-prep.linked", System.Runtime.InteropServices.MemoryMarshal.AsBytes(hints.AsSpan()), null);
        var changes = new HashSet<(string, string)>();
        object Schedule()
        {
            var plan = Activator.CreateInstance(type, hidden, null, new object[] { cache, files.Length }, null);
            field.SetValue(cache, plan);
            return plan;
        }
        try {
            Loading.Clear();
            current.SetValue(null, cache);
            var plan = Schedule();
            var deadline = type.GetMethod("Deadline", hidden).CreateDelegate<Func<int, int>>(plan);
            if (deadline(0) <= deadline(1)) throw new Exception("Forgot learned asset deadlines");
            type.GetMethod("Begin", hidden).Invoke(plan, null);
            ((Task)type.GetField("workers", hidden).GetValue(plan)).GetAwaiter().GetResult();
            // A miss after preparation must not accidentally pass via the live cache.
            save(locale, Array.Empty<byte>(), key);
            changes.Add(("Indexed", "Localization/en-US.hjson"));
            if (!Loading.Translate(files[0], GameCulture.DefaultCulture, changes).SequenceEqual(new[] { ("Greeting", "Hello") }))
                throw new Exception("Scheduled language table masked developer edits");
            changes.Clear();
            var ready = Loading.Translate(files[0], GameCulture.DefaultCulture, changes);
            if (ready.Count != 1024 || ready[1023] != ("Mods.Indexed.Type.1023", "Title 1023"))
                throw new Exception("Lost prepared language order");
            keys.AddOrUpdate(files[1], System.Security.Cryptography.SHA256.HashData(key));
            if (!Loading.Translate(files[1], GameCulture.DefaultCulture, changes).SequenceEqual(new[] { ("Greeting", "Hello") }))
                throw new Exception("Changed dependency closure consumed a scheduled language table");
            var take = type.GetMethod("TakeDemand", hidden).CreateDelegate<Func<TmodFile, List<(int Token, string[] Paths)>>>(plan);
            var rows = take(files[0]);
            if (rows == null || rows.Count != 256 || rows[17].Token != 17 || !rows[17].Paths.SequenceEqual(new[] { "prepared", "missing17" }) ||
                take(files[0]) != null || take(files[1]) != null) throw new Exception("Incorrect resource handoff or stale owner");
            keys.AddOrUpdate(files[1], key);
            save(locale, text, key);
            double Run(bool parallel)
            {
                Loading.Clear();
                current.SetValue(null, cache);
                field.SetValue(cache, null);
                var run = parallel ? Schedule() : null;
                var begin = parallel ? type.GetMethod("Begin", hidden).CreateDelegate<Action>(run) : null;
                var visit = parallel ? type.GetMethod("Visit", hidden).CreateDelegate<Action<int>>(run) : null;
                var consume = parallel ? type.GetMethod("TakeDemand", hidden).CreateDelegate<Func<TmodFile, List<(int Token, string[] Paths)>>>(run) : null;
                var stop = parallel ? type.GetMethod("Stop", hidden).CreateDelegate<Action>(run) : null;
                long start = Stopwatch.GetTimestamp();
                begin?.Invoke();
                for (int i = 0; i < files.Length; i++) {
                    if (i == files.Length - 1) stop?.Invoke();
                    visit?.Invoke(i);
                    var paths = consume?.Invoke(files[i]) ?? read(cache, slot, key);
                    var translations = Loading.Translate(files[i], GameCulture.DefaultCulture, changes);
                    if (paths[255].Paths[1] != "missing255" || translations[511].Value != "Title 511")
                        throw new Exception("Scheduled metadata differs from serial decode");
                }
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            Run(false); Run(true);
            var serial = new double[7];
            var scheduled = new double[7];
            for (int i = 0; i < serial.Length; i++) {
                if (i % 2 == 0) serial[i] = Run(false);
                scheduled[i] = Run(true);
                if (i % 2 != 0) serial[i] = Run(false);
            }
            Array.Sort(serial); Array.Sort(scheduled);
            Console.WriteLine($"Registration preparation (median of 7): 8 x 1024 translations + 256 texture groups, serial {serial[3]:F2} ms, scheduled including drain {scheduled[3]:F2} ms");
            var cancel = Schedule();
            type.GetMethod("Begin", hidden).Invoke(cancel, null);
            StartupCache.Reset();
            if (!((Task)type.GetField("workers", hidden).GetValue(cancel)).IsCompletedSuccessfully)
                throw new Exception("Registration preparation survived reset");
        }
        finally { Loading.Clear(); }
    }

    static void CheckAssetReaders()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var priority = typeof(AssetPrediction).GetMethod("Priority", hidden).CreateDelegate<Func<long, int, int, bool, double>>();
        long ms = Stopwatch.Frequency / 1000;
        double small = priority(ms, 4096, -1, false);
        if (small <= priority(ms, 8 << 20, -1, false) || small >= priority(20 * ms, 32 << 20, -1, false) ||
            small >= priority(ms, 4096, 100, false) || priority(0, 4096, 0, true) <= priority(0, 4096, 500, true))
            throw new Exception("Prediction lost byte, long-wait, repeat or hidden-wait priority");
        long start = Stopwatch.GetTimestamp();
        double total = 0;
        for (int i = 0; i < 1024; i++) total += priority(i * ms, i << 14, i, i % 2 == 0);
        if (!double.IsFinite(total)) throw new Exception("Invalid prediction score");
        Console.WriteLine($"Ranked 1024 asset costs in {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F3} ms");
        var supports = typeof(AssetPrediction).GetMethod("Supports", hidden);
        var kind = supports.GetParameters()[2].ParameterType;
        var readers = new AssetReaderCollection();
        bool Accepts(string extension, string name) => (bool)supports.Invoke(null, new[] { (object)readers, extension, Enum.Parse(kind, name) });
        readers.RegisterReader(new WavReader(), ".wav");
        readers.RegisterReader(new FxcReader(null), ".fxc");
        if (!Accepts(".wav", "Sound") || !Accepts(".fxc", "Shader") || Accepts(".fxc", "Sound"))
            throw new Exception("Requested an incompatible media type");
        readers.RegisterReader(new FxcReader(null), ".wav");
        if (Accepts(".wav", "Sound")) throw new Exception("Ignored a reader override");
        using var xnb = new XnbReader(new Microsoft.Xna.Framework.GameServiceContainer());
        readers.RegisterReader(xnb, ".xnb");
        bool original = XnbReader.LoadOnMainThread<ReLogic.Graphics.DynamicSpriteFont>.Value;
        bool effects = XnbReader.LoadOnMainThread<Microsoft.Xna.Framework.Graphics.Effect>.Value;
        try {
            XnbReader.LoadOnMainThread<Microsoft.Xna.Framework.Graphics.Effect>.Value = false;
            if (Accepts(".xnb", "Shader")) throw new Exception("Allowed worker effect creation");
            XnbReader.LoadOnMainThread<Microsoft.Xna.Framework.Graphics.Effect>.Value = true;
            if (!Accepts(".xnb", "Shader")) throw new Exception("Skipped a main-thread effect");
            XnbReader.LoadOnMainThread<ReLogic.Graphics.DynamicSpriteFont>.Value = false;
            if (Accepts(".xnb", "DynamicFont")) throw new Exception("Allowed worker font creation");
            XnbReader.LoadOnMainThread<ReLogic.Graphics.DynamicSpriteFont>.Value = true;
            if (!Accepts(".xnb", "DynamicFont")) throw new Exception("Skipped a supported main-thread font");
        }
        finally {
            XnbReader.LoadOnMainThread<ReLogic.Graphics.DynamicSpriteFont>.Value = original;
            XnbReader.LoadOnMainThread<Microsoft.Xna.Framework.Graphics.Effect>.Value = effects;
        }
    }

    static void CheckStartupWork()
    {
        var visited = new List<int>();
        IEnumerator Steps() {
            for (int i = 0; i < 41; i++) {
                visited.Add(i);
                yield return null;
            }
        }
        var music = Steps();
        int last = 0;
        while (Startup.AdvanceMusic(music)) {
            if (visited.Count - last is < 1 or > 16) throw new Exception("Unbounded music preparation");
            last = visited.Count;
        }
        if (!visited.SequenceEqual(Enumerable.Range(0, 41))) throw new Exception("Skipped music tracks");
        string[] paths = { "AutoloadedEffects/Shaders/Fog.fxc", "Assets/AutoloadedEffects/Filters/Moon.xnb",
            "Compiler/AutoloadedEffects/Shaders/Fog.fxc", "AutoloadedEffects/Shaders/Fog.fx", "UI/World.xnb" };
        if (!paths.Where(Loading.IsEffect).SequenceEqual(paths.Take(2))) throw new Exception("Incorrect effect requests");
        string[] args = { "loader", "-profile", "first", "-standby" };
        string host = Standby.HostKey(args);
        if (host == null || host == Standby.HostKey(args.Append("-fixed").ToArray()) ||
            Standby.HostKey(args.Append("-join").ToArray()) != null || Standby.HostKey(args[..3]) != null)
            throw new Exception("Incorrect standby reuse");
        args[2] = "other";
        if (host == Standby.HostKey(args)) throw new Exception("Profiles shared a standby host");
        var stamp = typeof(Standby).GetMethod("Stamp", BindingFlags.Static | BindingFlags.NonPublic).CreateDelegate<Func<string[], byte[]>>();
        var dir = Directory.CreateTempSubdirectory("StandbyCheck");
        try {
            string file = Path.Combine(dir.FullName, "enabled.json");
            File.WriteAllText(file, "[1]");
            var inputs = new[] { dir.FullName };
            var baseline = stamp(inputs);
            var timestamp = File.GetLastWriteTimeUtc(file);
            if (!baseline.SequenceEqual(stamp(inputs))) throw new Exception("Unchanged settings invalidated standby");
            File.WriteAllText(file, "[2]");
            File.SetLastWriteTimeUtc(file, timestamp);
            if (baseline.SequenceEqual(stamp(inputs))) throw new Exception("Changed profile resumed from standby");
            baseline = stamp(inputs);
            File.WriteAllBytes(Path.Combine(dir.FullName, "new.tmod"), new byte[10]);
            if (baseline.SequenceEqual(stamp(inputs))) throw new Exception("New archive did not invalidate standby");
        }
        finally { dir.Delete(true); }
        var mod = new TestMod();
        if (mod.ModIcon != null || mod.SmallModIcon != null) throw new Exception("Unloaded mod requested graphics before autoload");
        var recipes = Loading.RecipeIndex(new List<int>[] { null, new() { 7, 2 }, new(), new() { 19 } });
        if (recipes[0].Length != 0 || recipes[2].Length != 0 || recipes[3].Single() != 19 || !recipes[1].SequenceEqual(new[] { 7, 2 }))
            throw new Exception("Crafting recipe order or empty groups changed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int ProbeTarget() => 17;

    sealed class Probe
    {
        public int Calls, Match = 19;
        public bool Changed;
        public void Apply(ILContext il)
        {
            Calls++;
            if (!il.Instrs[0].MatchLdcI4(Match)) return;
            il.Instrs[0].OpCode = Mono.Cecil.Cil.OpCodes.Ldc_I4;
            il.Instrs[0].Operand = 23;
            Changed = true;
        }
    }

    sealed class PositiveProbe
    {
        public static Delegate[] Target(Delegate value) => value.GetInvocationList();
        public static Delegate[] Cached(Delegate value) => new[] { value };
        public static Delegate[] Alternate(Delegate value) => value.GetInvocationList();
        public static TextureAsset Draw() => ModContent.Request<Microsoft.Xna.Framework.Graphics.Texture2D>("first") ??
            ModContent.Request<Microsoft.Xna.Framework.Graphics.Texture2D>("second");
        public static string Requests;
        public static TextureAsset Texture(string path, AssetRequestMode mode) { Requests += path; return null; }
        public static bool Request(Mono.Cecil.Cil.Instruction op) => op.Operand is Mono.Cecil.GenericInstanceMethod { Name: "Request" };

        public int Calls, Replaced;
        public bool Changed;
        public MethodInfo Helper;
        public void Patch(ILContext il)
        {
            Calls++;
            foreach (var op in il.Instrs) {
                if (!op.MatchCallvirt(typeof(Delegate), nameof(Delegate.GetInvocationList))) continue;
                op.OpCode = Mono.Cecil.Cil.OpCodes.Call;
                op.Operand = il.Import(Helper);
                Changed = true;
            }
        }
        public void Textures(ILContext il)
        {
            Calls++;
            var cursor = new ILCursor(il);
            while (cursor.TryGotoNext(MoveType.Before, Request)) {
                cursor.Remove().EmitDelegate<Func<string, AssetRequestMode, TextureAsset>>(Texture);
                Replaced++;
            }
        }
    }

    private static bool testHidden;
    private static bool TryRunFastGoreUpdate(Terraria.Gore value) => value == null;
    private static bool OtherGoreUpdate(Terraria.Gore value) => value != null;

    static void CheckTempestRegistration()
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var binding = typeof(TempestRegistration);
        var compiler = binding.Assembly.GetType("MixedCompiler", true);
        var lower = MixedLower();
        var native = typeof(Terraria.Gore).GetNestedType("<Flashpoint>", BindingFlags.NonPublic).GetMethod("Tempest_Update", hidden);
        var prepare = compiler.GetMethod("Prepare", hidden).CreateDelegate<Action<MethodInfo>>();
        var target = typeof(Terraria.Gore).GetMethod("Update", hidden | BindingFlags.Instance | BindingFlags.Public);
        using var body = new MonoMod.Utils.DynamicMethodDefinition(target);
        using var edits = new ILContext(body.Definition);
        edits.Invoke(il => {
            var cursor = new ILCursor(il);
            var start = cursor.DefineLabel();
            cursor.EmitLdarg0();
            cursor.EmitDelegate<Func<Terraria.Gore, bool>>(TryRunFastGoreUpdate);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Brfalse, start).EmitRet();
            cursor.MarkLabel(start);
        });
        var calls = (IDictionary)binding.GetField("Calls", hidden).GetValue(null);
        try {
            var bridge = binding.GetMethod(nameof(TryRunFastGoreUpdate));
            calls.Add(bridge, typeof(Check).GetMethod(nameof(TryRunFastGoreUpdate), hidden));
            binding.GetMethod("BindHidden", hidden).Invoke(null, new object[] { typeof(Check).GetField(nameof(testHidden), hidden) });
            testHidden = true;
            if (TempestRegistration.HideUnderworld() != testHidden) throw new Exception("Missing live underworld state");
            testHidden = false;
            if (TempestRegistration.HideUnderworld()) throw new Exception("Underworld state was frozen");
            prepare(native);
            long start = Stopwatch.GetTimestamp();
            if (lower(body, null) == null) throw new Exception("Gore live emission unavailable");
            double normal = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            start = Stopwatch.GetTimestamp();
            if (lower(body, native) != native) throw new Exception("Tempest prefix did not select the image body");
            double linked = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            edits.Instrs[1].Operand = edits.Import(typeof(Check).GetMethod(nameof(OtherGoreUpdate), hidden));
            if (lower(body, native) == native) throw new Exception("Different culling predicate reached the native variant");
            Console.WriteLine($"Tempest Gore.Update emission {normal:F2} ms vs verified native binding {linked:F2} ms");
        }
        finally {
            calls.Clear();
            compiler.GetMethod("Clear", hidden).Invoke(null, null);
        }
    }

    static void CheckTempest()
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var plan = typeof(HookPlan).Assembly.GetType("TempestPlan", true);
        var current = plan.GetField("current", hidden);
        var stop = plan.GetMethod("Stop", hidden).CreateDelegate<Action>();
        var prepare = plan.GetMethod("Prepare", BindingFlags.Instance | BindingFlags.NonPublic);
        var target = typeof(Check).GetMethod(nameof(ProbeTarget), hidden);
        void Prime() {
            var session = Activator.CreateInstance(plan, true);
            prepare.Invoke(session, new object[] { target, typeof(Probe).GetMethod(nameof(Probe.Apply)), typeof(Probe).GetField(nameof(Probe.Changed)), null, null });
            current.SetValue(null, session);
        }
        void Foreign(ILContext il) {
            il.Instrs[0].OpCode = Mono.Cecil.Cil.OpCodes.Ldc_I4;
            il.Instrs[0].Operand = 19;
        }
        long Trial(bool primed, int mode = 0) {
            var probe = new Probe { Match = mode == 3 ? 17 : 19 };
            if (primed) Prime();
            try {
                long start = Stopwatch.GetTimestamp();
                using var original = HookPreparation.Clone(target);
                var generated = HookPreparation.Generate(original);
                using var copy = HookPlan.Editable(original, null);
                using var il = new ILContext(copy.Definition);
                if (mode == 1) HookPlan.Invoke(il, Foreign);
                HookPlan.Invoke(il, probe.Apply);
                if (mode == 2) HookPlan.Invoke(il, Foreign);
                var applied = HookPlan.GenerateApplied(copy, mode is 1 or 2 ? 2 : 1, target);
                MonoMod.Core.Platforms.PlatformTriple.Current.Compile(applied);
                long ticks = Stopwatch.GetTimestamp() - start;
                if ((applied == generated) != (primed && mode == 0) || probe.Calls != 1 ||
                    applied.CreateDelegate<Func<int>>()() != (mode == 0 ? 17 : mode == 2 ? 19 : 23))
                    throw new Exception($"Incorrect Tempest probe result or reuse, mode {mode}");
                return ticks;
            }
            finally { if (primed) stop(); }
        }
        Trial(false);
        for (int mode = 0; mode < 4; mode++) Trial(true, mode);
        long normal = 0, prepared = 0;
        for (int i = 0; i < 8; i++) { normal += Trial(false); prepared += Trial(true); }
        double ms = 1000.0 / Stopwatch.Frequency;
        Console.WriteLine($"Tempest negative probes (8 clone/edit/compile, excludes worker): normal {normal * ms:F2} ms, prepared {prepared * ms:F2} ms");
        var linked = plan.GetField("linked", BindingFlags.Instance | BindingFlags.NonPublic);
        long Positive(bool primed, bool particles, bool alternate = false) {
            var type = typeof(PositiveProbe);
            var method = type.GetMethod(particles ? nameof(PositiveProbe.Draw) : nameof(PositiveProbe.Target));
            var session = Activator.CreateInstance(plan, true);
            var probe = new PositiveProbe { Helper = type.GetMethod(alternate ? nameof(PositiveProbe.Alternate) : nameof(PositiveProbe.Cached)) };
            ILContext.Manipulator edit = particles ? probe.Textures : probe.Patch;
            if (primed) {
                prepare.Invoke(session, new object[] { method, edit.Method,
                    type.GetField(particles ? nameof(PositiveProbe.Replaced) : nameof(PositiveProbe.Changed)),
                    particles ? type.GetMethod(nameof(PositiveProbe.Request)) : null,
                    type.GetMethod(particles ? nameof(PositiveProbe.Texture) : nameof(PositiveProbe.Cached)) });
                current.SetValue(null, session);
            }
            try {
                long start = Stopwatch.GetTimestamp();
                using var original = HookPreparation.Clone(method);
                HookPreparation.Generate(original);
                using var copy = HookPlan.Editable(original, null);
                using var il = new ILContext(copy.Definition);
                HookPlan.Invoke(il, edit);
                var applied = HookPlan.GenerateApplied(copy, 1, method);
                MonoMod.Core.Platforms.PlatformTriple.Current.Compile(applied);
                long ticks = Stopwatch.GetTimestamp() - start;
                if (probe.Calls != 1 || (int)linked.GetValue(session) != (primed && !alternate ? 1 : 0))
                    throw new Exception("Incorrect Tempest positive callback count or link selection");
                if (particles) {
                    PositiveProbe.Requests = "";
                    applied.CreateDelegate<Func<TextureAsset>>()();
                    if (probe.Replaced != 2 || PositiveProbe.Requests != "firstsecond") throw new Exception("Changed texture request order");
                } else {
                    Action value = () => { };
                    var calls = applied.CreateDelegate<Func<Delegate, Delegate[]>>()(value + value);
                    if (!probe.Changed || calls.Length != (alternate ? 2 : 1)) throw new Exception("Wrong invocation-list helper");
                }
                return ticks;
            }
            finally { if (primed) stop(); }
        }
        Positive(true, false, true);
        Positive(true, true);
        normal = prepared = 0;
        for (int i = 0; i < 8; i++) { normal += Positive(false, i % 2 == 0); prepared += Positive(true, i % 2 == 0); }
        Console.WriteLine($"Tempest positive probes (8 clone/edit/compile, excludes worker): normal {normal * ms:F2} ms, prepared {prepared * ms:F2} ms");
        Prime();
        try {
            var probe = new Probe();
            using var hook = new ILHook(target, probe.Apply);
            if (probe.Calls != 1 || !hook.IsApplied || ProbeTarget() != 17) throw new Exception("Lost negative probe registration");
            using var next = new ILHook(target, Foreign);
            if (ProbeTarget() != 19 || probe.Calls != 2) throw new Exception("Later edit lost the live probe");
            next.Undo();
            hook.Undo();
            if (ProbeTarget() != 17 || hook.IsApplied) throw new Exception("Probe undo failed");
        }
        finally { stop(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int BatchTarget() => 7;

    static int mixedFinally;
    static int MixedSample(int value)
    {
        var pair = new KeyValuePair<string, int>("sample", value);
        try {
            switch (pair.Value) {
                case 0: return 33;
                case 1: return pair.Key.Length;
                case 2: throw new InvalidOperationException("caught");
                case 3: return -4;
                case 4: return 105;
                default: return value < 0 ? -100 : value + 7;
            }
        }
        catch (InvalidOperationException ex) { return -ex.Message.Length; }
        finally { mixedFinally++; }
    }

    static void CheckCalamityRegistration(Func<MonoMod.Utils.DynamicMethodDefinition, MethodInfo, MethodInfo> lower)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var matches = typeof(NativeCells).Assembly.GetType("MixedCompiler").GetMethod("Matches", hidden)
            .CreateDelegate<Func<Mono.Cecil.MethodDefinition, MethodInfo, int[], bool>>();
        double linked = 0, emitted = 0;
        bool visible = true;
        short[] added = { 4, 7, 9 };
        void Compare(Type owner, string name, Action<ILCursor> edit, Action<int, int> check)
        {
            var target = owner.GetMethod(name, hidden | BindingFlags.Public | BindingFlags.Instance);
            var variant = owner.GetNestedType("<Flashpoint>", BindingFlags.NonPublic).GetMethod("Cell_" + name, hidden);
            using var copy = new MonoMod.Utils.DynamicMethodDefinition(target);
            using var context = new ILContext(copy.Definition);
            context.Invoke(il => edit(new ILCursor(il)));
            var pair = new int[2];
            if (!matches(copy.Definition, variant, pair)) throw new Exception("Calamity cell mismatch: " + name);
            check(pair[0], pair[1]);
            if (name is "ApplyEquipFunctional" or "HitWireSingle") {
                long start = Stopwatch.GetTimestamp();
                if (lower(copy, variant)?.Name != variant.Name) throw new Exception("Missed verified cell: " + name);
                linked += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                start = Stopwatch.GetTimestamp();
                if (lower(copy, null) == null) throw new Exception("Failed live comparison: " + name);
                emitted += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            // A later hook can change the same call site without changing the body length.
            var call = context.Instrs.First(i => i.Operand is Mono.Cecil.MethodReference m && m.Name == "GetValueTUnsafe");
            call.OpCode = CIL.Callvirt;
            if (matches(copy.Definition, variant, pair)) throw new Exception("Replaced changed Calamity hook: " + name);
        }
        Compare(typeof(Terraria.Player), "ApplyEquipFunctional", c => {
            c.GotoNext(i => i.MatchStfld<Terraria.Player>("scope"));
            c.Emit(CIL.Pop).Emit(CIL.Ldarg_2);
            c.EmitDelegate<Func<bool, bool>>(hidden => visible && !hidden);
        }, (id, hash) => {
            if (!NativeCells.Scope(false, id, hash) || NativeCells.Scope(true, id, hash)) throw new Exception("Lost scope input");
            visible = false;
            if (NativeCells.Scope(false, id, hash)) throw new Exception("Captured stale scope visibility");
        });
        Compare(typeof(Terraria.Wiring), "HitWireSingle", c => {
            for (int n = 0; n < 2; n++) c.GotoNext(i => i.MatchCall(typeof(Terraria.Utils), "SelectRandom"));
            c.EmitDelegate<Func<short[], short[]>>(arr => visible ? arr : added);
        }, (id, hash) => {
            var source = new short[] { 4, 7 };
            if (NativeCells.Statue(source, id, hash) != added) throw new Exception("Lost statue override");
            visible = true;
            if (NativeCells.Statue(source, id, hash) != source) throw new Exception("Lost statue choices");
        });
        foreach (bool projectile in new[] { false, true }) {
            Compare(projectile ? typeof(Terraria.Projectile) : typeof(Terraria.Player),
                projectile ? "EmitEnchantmentVisualsAt" : "ItemCheck_EmitUseVisuals", c => {
                    c.GotoNext(MoveType.After, i => i.MatchLdfld<Terraria.Player>("magmaStone"));
                    c.Emit(projectile ? CIL.Ldloc_0 : CIL.Ldarg_0);
                    c.EmitDelegate<Func<Terraria.Player, bool>>(player => visible && player == null);
                    c.Emit(CIL.And);
                }, (id, hash) => { if (!NativeCells.Magma(null, id, hash)) throw new Exception("Lost magma visibility"); });
        }
        foreach (bool tree in new[] { false, true }) {
            Compare(typeof(Terraria.WorldGen), tree ? "GrowLivingTree" : "DungeonHalls", c => {
                if (tree) c.Emit(CIL.Ldarg_0);
                else c.GotoNext(MoveType.After, i => i.MatchLdarg0());
                c.EmitDelegate<Func<int, int>>(x => tree ? x + 2 : x - 3);
                if (tree) c.Emit(CIL.Starg, 0);
            }, (id, hash) => {
                if (NativeCells.WorldX(20, id, hash) != (tree ? 22 : 17)) throw new Exception("Wrong world coordinate cell");
            });
        }
        Compare(typeof(Terraria.Player), "DashMovement", c => {
            c.GotoNext(MoveType.After, i => i.MatchLdfld<Terraria.Player>("dash"));
            c.Emit(CIL.Ldarg_0);
            c.EmitDelegate<Func<Terraria.Player, int>>(player => visible ? 3 : 0);
            c.Emit(CIL.Or);
            c.GotoNext(i => i.MatchLdcR4(150f));
            c.Next.Operand = 400f;
            c.GotoNext(i => i.MatchLdcI4(4));
            c.Remove().Emit(CIL.Ldc_I4, 12);
            for (int n = 0; n < 4; n++) {
                c.GotoNext(i => i.MatchStloc(22));
                c.Prev.Operand = 30; // Calamity boxes Int32 even for ldc.i4.s.
            }
        }, (id, hash) => { if (NativeCells.Dash(null, id, hash) != 3) throw new Exception("Wrong dash cell"); });
        Console.WriteLine($"Calamity equipment + statue native binding {linked:F2} ms vs live emission {emitted:F2} ms");
    }

    static void CheckLinkedCells(Func<MonoMod.Utils.DynamicMethodDefinition, MethodInfo, MethodInfo> lower)
    {
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
        var target = typeof(Terraria.Projectile).GetMethod("AI_001", flags | BindingFlags.Instance | BindingFlags.Public);
        var native = target.DeclaringType.GetNestedType("<Flashpoint>", BindingFlags.NonPublic).GetMethod("Cell_AI_001", flags);
        typeof(NativeCells).GetMethod("Prepare", flags).Invoke(null, null);
        CheckCalamityRegistration(lower);
        using var copy = new MonoMod.Utils.DynamicMethodDefinition(target);
        using var edits = new ILContext(copy.Definition);
        bool enabled = true;
        edits.Invoke(il => {
            var c = new ILCursor(il);
            c.Goto(il.Instrs.Single(op => op.Offset == 42489), MoveType.After);
            c.EmitDelegate<Func<bool>>(() => enabled);
            c.Emit(Mono.Cecil.Cil.OpCodes.And);
        });
        var pair = new int[2];
        var match = typeof(NativeCells).Assembly.GetType("MixedCompiler").GetMethod("Matches", flags)
            .CreateDelegate<Func<Mono.Cecil.MethodDefinition, MethodInfo, int[], bool>>();
        if (!match(copy.Definition, native, pair) || !NativeCells.Homing(pair[0], pair[1])) throw new Exception("Missing live closure");
        enabled = false;
        if (NativeCells.Homing(pair[0], pair[1])) throw new Exception("Captured a stale closure value");
        using var closure = new MonoMod.Utils.DynamicMethodDefinition("tag", typeof(int), new[] { typeof(int), typeof(bool) });
        using var tag = new ILContext(closure.Definition);
        tag.Invoke(il => {
            var c = new ILCursor(il);
            c.EmitLdarg0().EmitLdarg1();
            c.EmitDelegate<Func<int, bool, int>>((x, flag) => enabled == flag ? x - 1 : x + 1);
            c.EmitRet();
        });
        if (!tag.Instrs[2].MatchLdcI4(out int id) || !tag.Instrs[3].MatchLdcI4(out int hash) ||
            NativeCells.Tag(10, true, id, hash) != 11) throw new Exception("Live typed handler was not invoked");
        enabled = true;
        if (NativeCells.Tag(10, true, id, hash) != 9) throw new Exception("Linked typed handler did not observe closure change");
        var start = Stopwatch.GetTimestamp();
        var linked = lower(copy, native);
        double linkedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (linked?.Name != native.Name) throw new Exception("Eligible projectile state fell back");
        var end = copy.Definition.Body.Instructions.Single(i => i.OpCode == Mono.Cecil.Cil.OpCodes.And && i.Previous?.Operand is Mono.Cecil.MethodReference method && method.Name == "Invoke" && i.Previous.Previous.Operand is Mono.Cecil.MethodReference getter && getter.Name == "GetValueTUnsafe");
        end.OpCode = Mono.Cecil.Cil.OpCodes.Or;
        if (match(copy.Definition, native, pair)) throw new Exception("Changed boolean operation reached linked code");
        end.OpCode = Mono.Cecil.Cil.OpCodes.And;
        start = Stopwatch.GetTimestamp();
        if (lower(copy, null) == null) throw new Exception("Generic comparison emission failed");
        Console.WriteLine($"Projectile AI native binding {linkedMs:F2} ms vs live emission {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
        typeof(NativeCells).Assembly.GetType("MixedCompiler").GetMethod("Clear", flags).Invoke(null, null);
    }
    static void CheckNativeStates(Func<MonoMod.Utils.DynamicMethodDefinition, MethodInfo, MethodInfo> lower)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var target = typeof(Terraria.Player).GetMethod("UpdateBuffs", hidden | BindingFlags.Instance | BindingFlags.Public);
        var native = typeof(Terraria.Player).GetNestedType("<Flashpoint>", BindingFlags.NonPublic).GetMethod("Calamity_UpdateBuffs", hidden);
        using var source = new MonoMod.Utils.DynamicMethodDefinition(target);
        using var copy = new MonoMod.Utils.DynamicMethodDefinition(source);
        using var context = new ILContext(copy.Definition);
        Mono.Cecil.Cil.Instruction speed = null;
        context.Invoke(il => {
            var c = new ILCursor(il);
            c.GotoNext(MoveType.After, i => i.MatchLdcI4(98));
            c.GotoNext(i => i.MatchLdcR4(0.1f));
            c.GotoNext(i => i.MatchLdcR4(0.1f));
            c.Remove().Emit(Mono.Cecil.Cil.OpCodes.Ldc_R4, 0.05f);
            speed = c.Prev;
            c.GotoNext(MoveType.After, i => i.MatchLdcI4(173));
            c.GotoNext(i => i.MatchLdfld<Terraria.Player>("lifeRegen"));
            c.GotoNext(i => i.MatchLdcI4(6));
            c.Remove().Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4, 4);
            c.GotoNext(MoveType.After, i => i.MatchLdcI4(179));
            c.GotoNext(MoveType.AfterLabel, i => i.MatchLdcR4(0.15f));
            c.Next.Operand = 0.075f;
            c.GotoNext(i => i.MatchLdcR4(0.01f));
            c.Remove().Emit(Mono.Cecil.Cil.OpCodes.Ldc_R4, 0f);
        });
        long start = Stopwatch.GetTimestamp();
        var compiler = typeof(Registrar).Assembly.GetType("MixedCompiler");
        typeof(Registrar).Assembly.GetType("CalamityPlan").GetMethod("PrepareEngineStates", hidden).Invoke(null, null);
        double preparation = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        if (lower(copy, native) != native) throw new Exception("Missed native buff chain state");
        double verified = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var regen = typeof(Terraria.Player).GetMethod("UpdateLifeRegen", hidden | BindingFlags.Instance | BindingFlags.Public);
        var regenBody = regen.DeclaringType.GetNestedType("<Flashpoint>", BindingFlags.NonPublic).GetMethod("Calamity_UpdateLifeRegen", hidden);
        using (var live = new MonoMod.Utils.DynamicMethodDefinition(regen)) {
            using var changes = new ILContext(live.Definition);
            changes.Invoke(il => {
                var c = new ILCursor(il);
                c.GotoNext(MoveType.After, i => i.MatchLdfld<Terraria.Player>("nebulaLevelLife"));
                c.Emit(CIL.Pop).Emit(CIL.Ldc_I4_0);
                c.GotoNext(MoveType.After, i => i.MatchLdfld<Terraria.Player>("wellFed"));
                c.Emit(CIL.Ldc_I4_1).Emit(CIL.Or);
            });
            if (lower(live, regenBody) != regenBody) throw new Exception("Missed Calamity regen changes");
        }
        speed.Operand = 0.06f;
        start = Stopwatch.GetTimestamp();
        var fallback = lower(copy, native);
        if (fallback == null || fallback == native) throw new Exception("Live buff balance was replaced by a stale native state");
        double emitted = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        speed.Operand = 0.05f;
        var matches = typeof(Registrar).Assembly.GetType("MixedCompiler").GetMethod("Matches", hidden)
            .CreateDelegate<Func<Mono.Cecil.MethodDefinition, MethodInfo, int[], bool>>();
        var table = context.Instrs.Select(i => i.Operand).OfType<Mono.Cecil.Cil.Instruction[]>().First();
        var saved = table[0];
        table[0] = table.First(i => i != saved);
        if (matches(copy.Definition, native, null)) throw new Exception("Redirected switch selected native state");
        table[0] = saved;
        if (!matches(copy.Definition, native, null)) throw new Exception("Undo lost native state");
        compiler.GetMethod("Clear", hidden).Invoke(null, null);
        Console.WriteLine($"Native states preparation {preparation:F3} ms, UpdateBuffs verification {verified:F3} ms, changed chain emission {emitted:F3} ms");
    }

    static Func<MonoMod.Utils.DynamicMethodDefinition, MethodInfo, MethodInfo> MixedLower()
    {
        var compile = typeof(Registrar).Assembly.GetType("MixedCompiler").GetMethod("Compile", BindingFlags.NonPublic | BindingFlags.Static)
            .CreateDelegate<Func<MonoMod.Utils.DynamicMethodDefinition, MethodInfo, MethodBase, int, MethodInfo>>();
        return (body, variant) => compile(body, variant, body.OriginalMethod, 1);
    }

    static void CheckMixedCompiler()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var lower = MixedLower();
        MethodInfo compile(MonoMod.Utils.DynamicMethodDefinition definition) => lower(definition, null);
        CheckNativeStates(lower);
        CheckLinkedCells(lower);
        using var source = new MonoMod.Utils.DynamicMethodDefinition(typeof(Check).GetMethod(nameof(MixedSample), hidden));
        using var body = new MonoMod.Utils.DynamicMethodDefinition(source);
        using var first = new ILContext(body.Definition);
        using var second = new ILContext(body.Definition);
        int bias = 0, calls = 0;
        first.Invoke(context => {
            var cursor = new ILCursor(context);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
            cursor.EmitDelegate<Func<int, int>>(n => { calls++; return n + bias; });
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Starg, context.Method.Parameters[0]);
        });
        bias = 2;
        int finallyBefore = mixedFinally;
        long singleStart = Stopwatch.GetTimestamp();
        var single = (compile(body) ?? throw new Exception("Single edit fell back")).CreateDelegate<Func<int, int>>();
        int singleValue = single(0);
        double singleTime = Stopwatch.GetElapsedTime(singleStart).TotalMilliseconds;
        singleStart = Stopwatch.GetTimestamp();
        var stockOne = body.Generate().CreateDelegate<Func<int, int>>();
        int stockValue = stockOne(0);
        double stockTime = Stopwatch.GetElapsedTime(singleStart).TotalMilliseconds;
        if (singleValue != -6 || stockValue != -6 || calls != 2 || mixedFinally != finallyBefore + 2)
            throw new Exception("Single edit lost a live capture, catch or finally");
        Console.WriteLine($"Single IL emission + first call {singleTime:F3} ms vs stock {stockTime:F3} ms");
        using var tail = new MonoMod.Utils.DynamicMethodDefinition("Scale", typeof(int), new[] { typeof(int) });
        var il = tail.GetILProcessor();
        il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_3);
        il.Emit(Mono.Cecil.Cil.OpCodes.Mul);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
        var scale = tail.Generate();
        second.Invoke(context => {
            var cursor = new ILCursor(context);
            cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Call, scale);
        });
        var fast = (compile(body) ?? throw new Exception("Mixed IL sample fell back")).CreateDelegate<Func<int, int>>();
        var stock = body.Generate().CreateDelegate<Func<int, int>>();
        for (int i = -1; i <= 5; i++) {
            bias = i;
            int expected = MixedSample(i) * 3;
            int before = mixedFinally;
            calls = 0;
            if (fast(0) != expected || stock(0) != expected || calls != 2 || mixedFinally != before + 2)
                throw new Exception("Mixed IL changed a switch, catch, finally or live delegate");
        }

        using var branches = new MonoMod.Utils.DynamicMethodDefinition("Wide", typeof(int), new[] { typeof(bool) });
        il = branches.GetILProcessor();
        var one = il.Create(Mono.Cecil.Cil.OpCodes.Ldc_I4_1);
        var jump = il.Create(Mono.Cecil.Cil.OpCodes.Brtrue_S, one);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ldarg_0);
        il.Append(jump);
        for (int i = 0; i < 150; ++i) il.Emit(Mono.Cecil.Cil.OpCodes.Nop);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_0);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
        il.Append(one);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
        var branch = (compile(branches) ?? throw new Exception("Short branch widening fell back")).CreateDelegate<Func<bool, int>>();
        if (branch(false) != 0 || branch(true) != 1) throw new Exception("Mixed IL truncated a branch");
        jump.Operand = il.Create(Mono.Cecil.Cil.OpCodes.Nop);
        if (compile(branches) != null) throw new Exception("Detached branch target accepted");
        jump.Operand = one;
        one.OpCode = Mono.Cecil.Cil.OpCodes.Ldstr;
        one.Operand = 1;
        if (compile(branches) != null) throw new Exception("Malformed operand accepted");

        // A mod can replace an existing instruction's opcode without clearing
        // its operand. Only the backward edge reaches the nonempty block.
        using var loop = new MonoMod.Utils.DynamicMethodDefinition("BackEdge", typeof(int), Type.EmptyTypes);
        il = loop.GetILProcessor();
        var load = il.Create(Mono.Cecil.Cil.OpCodes.Ldc_I4, 12);
        load.OpCode = Mono.Cecil.Cil.OpCodes.Ldc_I4_6;
        var add = il.Create(Mono.Cecil.Cil.OpCodes.Add);
        var stale = il.Create(Mono.Cecil.Cil.OpCodes.Br, add);
        stale.OpCode = Mono.Cecil.Cil.OpCodes.Nop;
        il.Append(load);
        il.Emit(Mono.Cecil.Cil.OpCodes.Br, stale);
        il.Append(add);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ret);
        il.Append(stale);
        il.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_1);
        il.Emit(Mono.Cecil.Cil.OpCodes.Br, add);
        var result = compile(loop)?.CreateDelegate<Func<int>>();
        if (result == null || result() != 7 || loop.Generate().CreateDelegate<Func<int>>()() != 7)
            throw new Exception("Mixed compiler changed a live backward branch or stale operand");

        foreach (var target in new[] { typeof(Terraria.Player).GetMethod("Update", new[] { typeof(int) }),
            typeof(Terraria.Main).GetMethod("DoDraw", BindingFlags.NonPublic | BindingFlags.Instance) }) {
            using var original = new MonoMod.Utils.DynamicMethodDefinition(target);
            using var copy = new MonoMod.Utils.DynamicMethodDefinition(original);
            using var edit = new ILContext(copy.Definition);
            edit.Invoke(context => new ILCursor(context).EmitDelegate<Action>(() => calls++));
            if (compile(copy) == null) throw new Exception("Mixed IL fell back for " + target);
        }
    }

    static void CheckWorldEntry()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var remaining = typeof(WorldEntry).GetField("remaining", hidden);
        var valid = typeof(WorldEntry).GetMethod("Valid", hidden).CreateDelegate<Func<int, bool>>();
        var pending = typeof(WorldEntry).GetField("pending", hidden);
        var textureType = typeof(Asset<Microsoft.Xna.Framework.Graphics.Texture2D>);
        var held = (Asset<Microsoft.Xna.Framework.Graphics.Texture2D>)Activator.CreateInstance(textureType,
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { "recolor" }, null);
        int waits = 0;
        textureType.GetProperty("Wait").SetValue(held, (Action)(() => waits++));
        try {
            pending.SetValue(null, new[] { held });
            WorldEntry.RequireGraphics();
            WorldEntry.RequireGraphics();
            if (waits != 1 || pending.GetValue(null) != null) throw new Exception("Entry did not drain pending recolors exactly once");
            pending.SetValue(null, new[] { held });
            typeof(WorldEntry).GetMethod("ResetGraphics", hidden).Invoke(null, null);
            WorldEntry.RequireGraphics();
            if (waits != 1) throw new Exception("A new load retained old entry work");
        }
        finally { pending.SetValue(null, null); }
        if (!valid(0) || !valid((2 << 16) | (Terraria.ID.NPCID.Count - 1)) || valid(-1) ||
            valid((2 << 16) + Terraria.ID.NPCID.Count) || valid(6 << 16)) throw new Exception("Invalid entry texture selection");
        var menu = Terraria.Main.gameMenu;
        try {
            Terraria.Main.gameMenu = false;
            if (WorldEntry.Yield(30)) throw new Exception("Changed normal simulation loop");
            remaining.SetValue(null, 120);
            int debt = 30, draws = 0, ticks = 0;
            while (debt > 0) {
                int updates = 0;
                do { updates++; ticks++; debt--; } while (debt > 0 && !WorldEntry.Yield(updates));
                if (updates > 4) throw new Exception("Catch-up burst blocked rendering");
                draws++;
            }
            if (ticks != 30 || draws != 8) throw new Exception("Lost catch-up work");
            Terraria.Main.gameMenu = true;
            if (WorldEntry.Yield(30)) throw new Exception("Changed loading loop");
        }
        finally { remaining.SetValue(null, 0); Terraria.Main.gameMenu = menu; }
    }



    static string transactionVisits;
    static bool failMiddle;
    static int retiredPrefixes;
    static Action insideTransaction;

    static void LivePrefix(ILContext context)
    {
        transactionVisits += "A";
        context.OnDispose += () => retiredPrefixes++;
        insideTransaction?.Invoke();
        var cursor = new ILCursor(context);
        cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
        cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_1).Emit(Mono.Cecil.Cil.OpCodes.Add);
    }

    static void LiveMiddle(ILContext context)
    {
        transactionVisits += "B";
        if (failMiddle) throw new InvalidDataException("intermediate edit");
        var cursor = new ILCursor(context);
        cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
        cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_2).Emit(Mono.Cecil.Cil.OpCodes.Mul);
    }

    static void LiveLast(ILContext context)
    {
        transactionVisits += "C";
        var cursor = new ILCursor(context);
        cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
        cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_3).Emit(Mono.Cecil.Cil.OpCodes.Add);
    }

    static void SubscribeLive(Mod mod)
    {
        Terraria.IL_Utils.ToDirectionInt += LivePrefix;
        Terraria.IL_Utils.ToDirectionInt += LiveMiddle;
        Terraria.IL_Utils.ToDirectionInt += LiveLast;
    }

    static void SeparatedFirst(ILContext context) => transactionVisits += "X";
    static void SeparatedLast(ILContext context) => transactionVisits += "Y";
    static void SubscribeSeparated(Mod mod)
    {
        Terraria.IL_Utils.ToDirectionInt += SeparatedFirst;
        if (transactionVisits != "X") throw new Exception("Deferred a nonadjacent subscription");
        Terraria.IL_Utils.ToDirectionInt += SeparatedLast;
    }

    sealed class TransactionFactory : MonoMod.Core.IDetourFactory
    {
        public bool SupportsNativeDetourOrigEntrypoint => MonoMod.Core.DetourFactory.Default.SupportsNativeDetourOrigEntrypoint;
        public MonoMod.Core.ICoreDetour CreateDetour(MonoMod.Core.CreateDetourRequest request) =>
            MonoMod.Core.DetourFactory.Default.CreateDetour(request);
        public MonoMod.Core.ICoreNativeDetour CreateNativeDetour(MonoMod.Core.CreateNativeDetourRequest request) =>
            MonoMod.Core.DetourFactory.Default.CreateNativeDetour(request);
    }

    static void CheckHookTransactions(Mod mod)
    {
        var target = typeof(Terraria.Utils).GetMethod("ToDirectionInt", new[] { typeof(bool) });
        var direction = target.CreateDelegate<Func<bool, int>>();
        var info = DetourManager.GetDetourInfo(target);
        var hooks = StartupCache.Current.Hooks;
        int before = HookBatch.Count, bias = 10;
        transactionVisits = "";
        try {
            LoadProfile.Callback(SubscribeSeparated, mod);
            if (transactionVisits != "XXY" || before != HookBatch.Count) throw new Exception("Batched across an observation");
        }
        finally {
            Terraria.IL_Utils.ToDirectionInt -= SeparatedLast;
            Terraria.IL_Utils.ToDirectionInt -= SeparatedFirst;
        }
        using var prior = new ILHook(target, context => {
            transactionVisits += "P";
            var cursor = new ILCursor(context);
            cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
            cursor.EmitDelegate<Func<int, int>>(value => value + bias);
        }, new DetourConfig("configured prior"));
        string events = "";
        bool rejectEvent = false;
        void Applied(ILHookInfo hook) {
            if (hook.Method != info) return;
            events += hook.ManipulatorMethod.Name;
            if (rejectEvent) throw new InvalidDataException("event rejected");
        }
        void Local(ILHookInfo hook) => events += ".";
        void Remove() {
            Terraria.IL_Utils.ToDirectionInt -= LiveLast;
            Terraria.IL_Utils.ToDirectionInt -= LiveMiddle;
            Terraria.IL_Utils.ToDirectionInt -= LivePrefix;
        }
        ILHook nested = null;
        DetourManager.ILHookApplied += Applied;
        info.ILHookApplied += Local;
        try {
            int updates = hooks.ChainUpdates;
            transactionVisits = "";
            retiredPrefixes = 0;
            failMiddle = true;
            try { LoadProfile.Callback(SubscribeLive, mod); throw new Exception("Intermediate failure hidden"); }
            catch (InvalidDataException) { }
            finally { failMiddle = false; }
            if (transactionVisits != "PAPAB" || retiredPrefixes != 2 || events != "" || direction(false) != 9 ||
                hooks.ChainUpdates != updates || HookBatch.Count != before)
                throw new Exception("Intermediate failure replayed or published an edit or lost prior references");

            rejectEvent = true;
            try { LoadProfile.Callback(SubscribeLive, mod); throw new Exception("Notification failure hidden"); }
            catch (InvalidDataException) { }
            finally { rejectEvent = false; }
            if (events != nameof(LivePrefix) || direction(false) != 9 || HookBatch.Count != before)
                throw new Exception("Notification rollback lost prior chain");

            events = transactionVisits = "";
            retiredPrefixes = 0;
            updates = hooks.ChainUpdates;
            int rebuilds = hooks.Rebuilds;
            insideTransaction = () => {
                if (direction(false) != 9) throw new Exception("Transaction published a partial chain");
                nested ??= new ILHook(typeof(Check).GetMethod(nameof(BatchTarget), BindingFlags.NonPublic | BindingFlags.Static), context => {
                    var cursor = new ILCursor(context);
                    cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
                    cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_1).Emit(Mono.Cecil.Cil.OpCodes.Add);
                });
                if (BatchTarget() != 8) throw new Exception("Nested IL hook was staged into the outer transaction");
            };
            LoadProfile.Callback(SubscribeLive, mod);
            insideTransaction = null;
            if (transactionVisits != "PAPABPABC" || retiredPrefixes != 2 || direction(false) != 23 ||
                events != "LivePrefix.LiveMiddle.LiveLast." || HookBatch.Count != before + 1 ||
                hooks.Rebuilds != rebuilds + 2 || hooks.ChainUpdates != updates + 2)
                throw new Exception("Mixed transaction changed callback order, context ownership, publication count or events");
            Terraria.IL_Utils.ToDirectionInt -= LiveMiddle;
            if (direction(false) != 13) throw new Exception("Could not undo the middle edit");
            Terraria.IL_Utils.ToDirectionInt -= LivePrefix;
            try { LoadProfile.Callback(SubscribeLive, mod); throw new Exception("Duplicate terminal subscription accepted"); }
            catch (ArgumentException) { }
            if (direction(false) != 12) throw new Exception("Duplicate subscription stole the existing endpoint");
            Remove();
            updates = hooks.ChainUpdates;
            using (new DetourFactoryContext(new TransactionFactory()).Use()) LoadProfile.Callback(SubscribeLive, mod);
            if (HookBatch.Count != before + 1 || hooks.ChainUpdates != updates + 3 || direction(false) != 23)
                throw new Exception("Custom factory bypassed or claimed a stale endpoint");
        }
        finally {
            insideTransaction = null;
            info.ILHookApplied -= Local;
            DetourManager.ILHookApplied -= Applied;
            nested?.Dispose();
            Remove();
        }
        if (direction(false) != 9 || BatchTarget() != 7) throw new Exception("Transaction undo leaked a live hook");
    }

    static void CheckHookBatch()
    {
        var target = typeof(Check).GetMethod(nameof(BatchTarget), BindingFlags.NonPublic | BindingFlags.Static);
        int edits = 0;
        void Add(ILContext context) {
            edits++;
            var cursor = new ILCursor(context);
            cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_2);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Add);
        }
        void Multiply(ILContext context) {
            var cursor = new ILCursor(context);
            cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Ldc_I4_3);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Mul);
        }
        using var first = new ILHook(target, Add, false);
        using var second = new ILHook(target, Multiply, false);
        var events = new List<MethodInfo>();
        void Applied(ILHookInfo info) => events.Add(info.ManipulatorMethod);
        DetourManager.ILHookApplied += Applied;
        try { HookBatch.ApplyPair(first, second); }
        finally { DetourManager.ILHookApplied -= Applied; }
        if (BatchTarget() != 27 || edits != 1 || !events.SequenceEqual(new[] { first.Manipulator.Method, second.Manipulator.Method }))
            throw new Exception("Batched hook order, compilation count or notifications changed");
        first.Undo();
        if (BatchTarget() != 21) throw new Exception("Independent hook undo failed");
        second.Undo();
        using var bad = new ILHook(target, _ => throw new InvalidDataException("failed edit"), false);
        try {
            HookBatch.ApplyPair(first, bad);
            throw new Exception("Failed batch did not propagate the error");
        }
        catch (InvalidDataException) { }
        if (first.IsApplied || bad.IsApplied || BatchTarget() != 7) throw new Exception("Failed batch left a detour");
        if (!FixedPack.Collectible() || FixedPack.RequireRestart(false)) throw new Exception("Normal reload blocked");
        Console.WriteLine("Verified combined IL generation, notifications, independent undo and rollback");
    }

    private delegate void LearnTargets(ReadOnlySpan<byte> hints);
    private static void CheckApprovedHooks(HookPreparation plan)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Instance;
        var method = typeof(Check).GetMethod(nameof(BatchTarget), BindingFlags.Static | BindingFlags.NonPublic);
        var learn = typeof(HookPreparation).GetMethod("ReadTargets", hidden).CreateDelegate<LearnTargets>(plan);
        Span<byte> row = stackalloc byte[20];
        method.Module.ModuleVersionId.TryWriteBytes(row);
        BitConverter.TryWriteBytes(row[16..], method.MetadataToken);
        learn(row[..19]);
        if ((bool)typeof(HookPreparation).GetProperty("HasRequests", hidden).GetValue(plan))
            throw new Exception("Accepted partial mod method token");
        learn(row);
        int calls = 0;
        FastLoad.Prepare(new[] { method }, selected => { if (selected == method) calls++; }, default).GetAwaiter().GetResult();
        using var prepared = HookPreparation.Clone(method);
        if (calls != 1 || HookPreparation.Generate(prepared).CreateDelegate<Func<int>>()() != BatchTarget() ||
            (int)typeof(HookPreparation).GetField("modHits", hidden).GetValue(plan) != 1)
            throw new Exception("Approved original method was not handed off correctly");
        prepared.Definition.Body.Instructions.Clear();
        using var second = HookPreparation.Clone(method);
        if (second.Definition.Body.Instructions.Count == 0) throw new Exception("Mutable mod hook body shared");
    }

    static int Twin(int value) => value + 1;
    static int Twin(int first, int second) => first + second;

    static void CheckHookCompiler()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var active = typeof(FixedPack).GetField("active", hidden);
        var previous = active.GetValue(null);
        var target = typeof(Check).GetMethod(nameof(BatchTarget), hidden);
        // Both overloads give the same saved identity. The second one lacks an argument.
        bool broken = true;
        void Edit(ILContext context) {
            var cursor = new ILCursor(context);
            cursor.GotoNext(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Ret);
            cursor.Emit(Mono.Cecil.Cil.OpCodes.Call, typeof(Check).GetMethod(nameof(Twin), hidden,
                broken ? new[] { typeof(int), typeof(int) } : new[] { typeof(int) }));
        }
        active.SetValue(null, RuntimeHelpers.GetUninitializedObject(active.FieldType));
        try {
            StartupCache.Start(Array.Empty<TmodFile>());
            bool rejected = false;
            try { new ILHook(target, Edit).Dispose(); }
            catch (InvalidProgramException) { rejected = true; }
            if (!rejected) throw new Exception("A new invalid edit did not fail in its install");
            broken = false;
            using (new ILHook(target, Edit))
            using (new Hook(target, (Func<Func<int>, int>)(original => original() * 2))) {
                if (BatchTarget() != 16) throw new Exception("A waiting hook did not run");
                StartupCache.Finish();
                if (BatchTarget() != 16) throw new Exception("Hook changed when its compiler finished");
            }

            StartupCache.Start(Array.Empty<TmodFile>());
            broken = true;
            using (new ILHook(target, Edit)) { // Known, so its failure is found later.
                broken = false;
                StartupCache.Finish();
                if (BatchTarget() != 8) throw new Exception("A failed waiting edit was not repaired");
            }
            if (BatchTarget() != 7) throw new Exception("Repaired edit was not undone");
        }
        finally {
            StartupCache.Reset();
            active.SetValue(null, previous);
        }
    }

    static void CheckHookPreparation()
    {
        // Seed a private plan to deterministically exercise a cold-to-warm handoff.
        var target = typeof(Terraria.Utils).GetMethod("ToDirectionInt", new[] { typeof(bool) });
        var empty = Array.Empty<TmodFile>();
        StartupCache.Start(empty);
        var cache = StartupCache.Current;
        var save = typeof(StartupCache).GetMethod("Save", BindingFlags.Instance | BindingFlags.NonPublic)
            .CreateDelegate<SaveHint>(cache);
        save("hooks", BitConverter.GetBytes(target.MetadataToken), null);
        save("il-edits", BitConverter.GetBytes(target.MetadataToken), null);
        StartupCache.Reset();
        StartupCache.Start(empty);
        cache = StartupCache.Current;
        cache.Hooks.Completion.GetAwaiter().GetResult();
        using (var clone = HookPreparation.Clone(target)) {
            var call = HookPreparation.Generate(clone).CreateDelegate<Func<bool, int>>();
            if (cache.Hooks.Used != 1 || call(false) != -1 || call(true) != 1) throw new Exception("Incorrect warmed hook body");
            using var first = HookPreparation.Editable(clone);
            first.Definition.Body.Instructions.Clear();
            using var second = HookPreparation.Editable(clone);
            if (cache.Hooks.EditHits != 1 || second.Definition.Body.Instructions.Count == 0 || clone.Definition.Body.Instructions.Count == 0)
                throw new Exception("IL edits leaked between chain rebuilds");
        }
        using (var clone = HookPreparation.Clone(target)) {
            if (cache.Hooks.Used != 1) throw new Exception("Mutable clone was shared between detours");
        }
        StartupCache.Finish();
        StartupCache.Start(empty);
        cache = StartupCache.Current;
        cache.Hooks.Completion.GetAwaiter().GetResult();
        using var next = HookPreparation.Clone(target);
        if (cache.Hooks.Used != 1) throw new Exception("Used hook disappeared from the warm plan");
        using var edit = HookPreparation.Editable(next);
        edit.Definition.Body.Instructions.Clear();
        using var another = HookPreparation.Editable(next);
        if (cache.Hooks.EditHits != 2 || another.Definition.Body.Instructions.Count == 0)
            throw new Exception("Repeated rebuilds did not get independent prepared bodies");
        CheckApprovedHooks(cache.Hooks);
        using (var ordinary = new Hook(typeof(Check).GetMethod(nameof(BatchTarget), BindingFlags.NonPublic | BindingFlags.Static), (Func<int>)(() => 17))) {
            if (BatchTarget() != 17 || cache.Hooks.Installed != 1 || cache.Hooks.ChainUpdates != 1 || cache.Hooks.Rebuilds != 0 || cache.Hooks.Originals != 0)
                throw new Exception("Ordinary detour timing lost or counted an IL rebuild");
        }
        PackChecks.CheckTrampolines();
        // The first detours run before fixed-pack validation, in the same process.
        int beforeValidation = NativeLink.Bindings;
        var active = typeof(FixedPack).GetField("active", BindingFlags.NonPublic | BindingFlags.Static);
        var previous = active.GetValue(null);
        active.SetValue(null, RuntimeHelpers.GetUninitializedObject(active.FieldType));
        try {
            PackChecks.CheckNativeLinks();
            if (NativeLink.Bindings == beforeValidation) throw new Exception("Early detour disabled all later links");
        }
        finally { active.SetValue(null, previous); }
        StartupCache.Reset();
    }

    private delegate void SaveHint(string name, ReadOnlySpan<byte> data, byte[] key);

    static void CheckTransfers()
    {
        AssetRepository.SetMainThread();
        using var assets = new AssetRepository(null);
        var mod = new TestMod();
        typeof(Mod).GetProperty("Assets").SetValue(mod, assets);
        var mods = typeof(ModLoader).GetProperty("Mods");
        var original = ModLoader.Mods;
        try {
            mods.SetValue(null, new Mod[] { mod, new TestMod() });
            var transfer = typeof(ModContent).GetMethod("DoTransferCompletedAssets", BindingFlags.Static | BindingFlags.NonPublic)
                .CreateDelegate<Func<bool>>();
            var queue = (ConcurrentQueue<Action>)typeof(AssetRepository)
                .GetField("_assetTransferQueue", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(assets);
            int completed = 0;
            StartupCache.Start(Array.Empty<TmodFile>());
            int uploads = 0;
            var texture = assets.Request<Microsoft.Xna.Framework.Graphics.Texture2D>("check", AssetRequestMode.DoNotLoad);
            var upload = AssetPrediction.UploadOnce(() => Interlocked.Increment(ref uploads), texture);
            Parallel.Invoke(upload, upload);
            if (uploads != 1) throw new Exception("Graphics continuation ran more than once");
            if (!AssetPrediction.IsIdle(queue)) throw new Exception("Idle transfer reported work");
            queue.Enqueue(() => completed++);
            if (AssetPrediction.IsIdle(queue)) throw new Exception("Queued continuation discarded");
            StartupCache.Reset();
            if (!transfer() || completed != 1 || transfer()) throw new Exception("Asset upload progress not reported correctly");
        }
        finally { mods.SetValue(null, original); }
    }

    static async Task CheckPlans(MemoryAppender log)
    {
        var run = Assembly.Load("FastLoad").GetType("FastLoad").GetMethod("Prepare")
            .CreateDelegate<Func<IEnumerable<MethodBase>, Action<MethodBase>, CancellationToken, Task>>();
        var candidates = typeof(Mono.Cecil.ModuleDefinition).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Instance))
            .Take(513).ToArray();
        async Task Exercise(MethodInfo[] methods, string expected = null, IEnumerable<MethodBase> stream = null) {
            log.Clear();
            var visits = new int[methods.Length];
            await run(stream ?? methods, m => Interlocked.Increment(ref visits[Array.IndexOf(methods, m)]), CancellationToken.None);
            if (visits.Any(n => n != 1)) throw new Exception("Skipped or repeated method");
            if (expected != null && !log.GetEvents().Any(e => e.RenderedMessage.Contains(expected)))
                throw new Exception($"Expected JIT plan {expected}");
        }
        foreach (int count in new[] { 0, 1, 7, 8, 9, 255, 256, 257 }) await Exercise(candidates[..count]);
        await Exercise(candidates);
        IEnumerable<MethodBase> FinishRegistration() {
            for (int i = 0; i < candidates.Length; i++) {
                if (i == 256) FastLoad.RegistrationDone();
                yield return candidates[i];
            }
        }
        await Exercise(candidates, "3/3 windows reused", FinishRegistration());
        if (!log.GetEvents().Any(e => e.RenderedMessage.Contains("3 window samples:")))
            throw new Exception("JIT pressure was not sampled across the whole mod");
        Array.Reverse(candidates);
        await Exercise(candidates, "0/3 windows reused");
        var file = Path.Combine(Path.GetDirectoryName(typeof(Check).Assembly.Location), "JitPlans", "v1", candidates[0].Module.ModuleVersionId + ".bin");
        File.WriteAllBytes(file, new byte[] { 1 });
        await Exercise(candidates, "0/3 windows reused");
        await Exercise(candidates, "3/3 windows reused");
        var ctor = typeof(Content).GetConstructor(Type.EmptyTypes);
        int constructors = 0, other = 0;
        var mixed = Enumerable.Repeat<MethodBase>(ctor, 1)
            .Concat(Enumerable.Repeat<MethodBase>(candidates[0], 257)).Append(ctor);
        await run(mixed, m => {
            if (m == ctor) Interlocked.Increment(ref constructors);
            else if (m == candidates[0]) Interlocked.Increment(ref other);
        }, CancellationToken.None);
        if (constructors != 2 || other != 257) throw new Exception("Content priority lost or repeated approved work");
        using var stop = new CancellationTokenSource();
        IEnumerable<MethodBase> Stream() {
            for (int i = 0; i < 2048; i++) yield return candidates[0];
            throw new Exception("Read all candidates before honoring JIT cancellation");
        }
        try {
            await run(Stream(), _ => stop.Cancel(), stop.Token);
            throw new Exception("Ignored cancellation during JIT");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Console.WriteLine("Verified adaptive JIT windows, cancellation, exactly-once batches, selection invalidation and truncated plan recovery");
    }

    sealed class TestMod : Mod { }
    sealed class TestConfig : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ServerSide;
        [ReloadRequired] public bool Feature { get; set; }
    }

    static void CheckProfile(bool initial)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        string root = Path.GetDirectoryName(typeof(Check).Assembly.Location);
        Terraria.Program.SavePath = root;
        string original = Path.Combine(root, "ModConfigs", "Sample_Settings.json");
        string enabled = Path.Combine(root, "Mods", "enabled.json");
        if (initial) {
            Directory.CreateDirectory(Path.GetDirectoryName(original));
            Directory.CreateDirectory(Path.GetDirectoryName(enabled));
            File.WriteAllText(original, "{}");
            File.WriteAllText(enabled, "[]");
        }
        TmodFile Archive(string name, byte revision) {
            var file = (TmodFile)Activator.CreateInstance(typeof(TmodFile), BindingFlags.NonPublic | BindingFlags.Instance,
                null, new object[] { name + ".tmod", name, new Version(1, 0) }, null);
            typeof(TmodFile).GetProperty("Hash").SetValue(file, Enumerable.Repeat(revision, 20).ToArray());
            return file;
        }
        var byName = (IDictionary<string, Mod>)typeof(ModLoader).GetField("modsByName", hidden).GetValue(null);
        var pins = new Dictionary<string, ServerProfiles.Pin>();
        foreach (string name in new[] { "Sample", "Dependency" }) {
            var file = Archive(name, 1);
            var instance = new TestMod();
            typeof(Mod).GetProperty("File", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(instance, file);
            byName.Add(name, instance);
            pins.Add(name, new ServerProfiles.Pin("1.0", Convert.ToHexString(file.Hash), name == "Sample" ? new[] { "Dependency" } : Array.Empty<string>(), true));
        }
        var state = new ServerProfiles.Snapshot("first", pins, new() { ["Sample/Settings"] = "{\"Feature\":true}" });
        if (state.Compatible("Sample", name => Archive(name, (byte)(name == "Dependency" ? 2 : 1))))
            throw new Exception("Dependency change did not invalidate dependent settings");
        if (initial) ServerProfiles.Remember(state);
        else ServerProfiles.Remember(new ServerProfiles.Snapshot("second", new(), new()));
        var organizer = typeof(AssemblyManager).Assembly.GetType("Terraria.ModLoader.Core.ModOrganizer");
        var selected = (HashSet<string>)organizer.GetMethod("LoadEnabledMods", hidden).Invoke(null, null);
        if (!selected.SetEquals(pins.Keys) || !ServerProfiles.PreferOtherVersion(Archive("Sample", 2)) || ServerProfiles.PreferOtherVersion(Archive("Sample", 1)))
            throw new Exception("Incorrect enabled mods or version preference");
        var local = typeof(ModLoader).Assembly.GetType("Terraria.ModLoader.Core.LocalMod");
        var candidate = RuntimeHelpers.GetUninitializedObject(local);
        local.GetField("modFile").SetValue(candidate, Archive("Sample", 2));
        var prefer = typeof(ModNet).GetMethod("ServerRequiresDifferentVersion", hidden);
        bool Reject() => (bool)prefer.Invoke(null, new[] { candidate });
        if (!Reject()) throw new Exception("Profile version was not selected at startup");
        var headers = (IList)typeof(ModNet).GetField("SyncModHeaders", hidden).GetValue(null);
        headers.Add(Activator.CreateInstance(headers.GetType().GenericTypeArguments[0], "Sample", new Version(1, 0), Archive("Sample", 2).Hash));
        var live = typeof(ModNet).GetField("NetReloadActive", hidden);
        live.SetValue(null, true);
        if (Reject()) throw new Exception("Profile overrode a live server version");
        live.SetValue(null, false);
        var config = new TestConfig();
        typeof(ModConfig).GetProperty("Mod").SetValue(config, byName["Sample"]);
        typeof(ModConfig).GetProperty("Name").SetValue(config, "Settings");
        typeof(ConfigManager).GetMethod("Add", hidden).Invoke(null, new object[] { config });
        if (!config.Feature || ServerProfiles.LoadConfig(config, true) != null) throw new Exception("Profile precedence failed");
        var pending = (IList)typeof(ModNet).GetField("pendingConfigs", hidden).GetValue(null);
        var check = typeof(ModNet).GetMethod("AnyModNeedsReloadFromNetConfigsCheckOnly", hidden);
        bool Changed(string json) {
            pending.Clear();
            pending.Add(Activator.CreateInstance(pending.GetType().GenericTypeArguments[0], "Sample", "Settings", json));
            return (bool)check.Invoke(null, new object[] { null });
        }
        if (Changed(state.Configs[config.FullName]) || Changed(state.Configs[config.FullName]) || !Changed("{}"))
            throw new Exception("Unchanged join, reconnect or changed-server validation failed");
        typeof(ConfigManager).GetMethod("Save", hidden).Invoke(null, new object[] { config });
        if (File.ReadAllText(original) != "{}" || File.ReadAllText(enabled) != "[]") throw new Exception("Original configuration changed");
        Console.WriteLine("Server profile: matching join and reconnect required no config reload; changed server required reload");
        int before = GC.CollectionCount(GC.MaxGeneration);
        typeof(AssemblyManager).GetMethod("Unload", hidden).Invoke(null, null);
        if (GC.CollectionCount(GC.MaxGeneration) != before) throw new Exception("Empty unload forced GC");
        var contexts = (List<WeakReference<AssemblyLoadContext>>)typeof(AssemblyManager).GetField("oldLoadContexts", hidden).GetValue(null);
        AddUnloadingContext(contexts);
        typeof(AssemblyManager).GetMethod("Unload", hidden).Invoke(null, null);
        if (FastLoad.CollectionLimit(contexts) != 0) throw new Exception("Collectible context survived unload");
        Console.WriteLine("Empty unload skipped forced collections; test context released");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddUnloadingContext(List<WeakReference<AssemblyLoadContext>> contexts)
    {
        var context = new AssemblyLoadContext("Unload check", isCollectible: true);
        contexts.Add(new(context));
        if (FastLoad.CollectionLimit(contexts) != 10) throw new Exception("Live context lost collection allowance");
        context.Unload();
    }

    static void CheckLinkedDefaults(Type programs)
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var init = typeof(ModType).GetMethod("InitTemplateInstance", BindingFlags.Instance | BindingFlags.NonPublic);
        var item = new SamplePlaceable();
        var content = new LinkedProjectile();
        init.Invoke(item, null);
        init.Invoke(content, null);
        ContentInstance.Register(item);
        var entity = content.Projectile;
        var statics = programs.GetMethod("Apply" + typeof(LinkedProjectile).GetMethod(nameof(content.SetStaticDefaults)).MetadataToken)
            .CreateDelegate<Action<ModType>>();
        typeof(PackPrograms).GetMethod("BindPrograms", hidden).Invoke(null, new object[] {
            typeof(LinkedProjectile).Assembly, programs, new HashSet<Type> { typeof(LinkedProjectile) }, true, PackChecks.ReadIndex(programs.Assembly) });
        typeof(ContentDatabase).GetField("active", hidden).SetValue(null, true);
        try {
            foreach (int id in new[] { 37, 72 }) {
                item.Item.type = id;
                entity.type = id % 2;
                LiveDamage.Instance = new LiveDamage();
                content.SetDefaults();
                var expected = (entity.DamageType, entity.width, entity.height);
                entity.DamageType = new LiveDamage();
                entity.width = entity.height = -1;
                if (!ContentDatabase.Restore(content, entity) || expected != (entity.DamageType, entity.width, entity.height) || entity.width != id)
                    throw new Exception("Live damage instance or content ID changed");
                LinkedProjectile.Tables = new List<int>[2];
                content.SetStaticDefaults();
                var row = LinkedProjectile.Tables[entity.type];
                LinkedProjectile.Tables = new List<int>[2];
                statics(content);
                if (!row.SequenceEqual(LinkedProjectile.Tables[entity.type]) || LinkedProjectile.Tables[1 - entity.type] != null)
                    throw new Exception("Static list or current Type was captured");
            }
            const int iterations = 10000;
            double Time(Action apply) {
                apply();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < iterations; i++) apply();
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
            double stock = Time(content.SetDefaults);
            double dispatch = Time(() => ContentDatabase.Restore(content, entity));
            Console.WriteLine($"Linked projectile defaults ({iterations} warm calls): stock {stock:F2} ms, guarded {dispatch:F2} ms");
            int calls = 0;
            using var hook = new ILHook(typeof(LinkedProjectile).GetMethod(nameof(content.SetDefaults)),
                context => new ILCursor(context).EmitDelegate<Action>(() => calls++));
            if (ContentDatabase.Restore(content, entity)) throw new Exception("Linked defaults bypassed hook");
            typeof(LinkedProjectile).GetMethod(nameof(content.SetDefaults)).CreateDelegate<Action>(content)();
            if (calls != 1) throw new Exception("Linked defaults hook did not run exactly once");
        }
        finally {
            LiveDamage.Instance = null;
            LinkedProjectile.Tables = null;
            ContentDatabase.Finish();
        }
    }

    static void CheckOrderedPrograms()
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var assembly = typeof(OrderedProjectile).Assembly;
        var programs = AssemblyLoadContext.Default.LoadFromAssemblyPath(assembly.Location + ".programs").GetType("Flashpoint.Constructors", true);
        CheckLinkedDefaults(programs);
        var content = new OrderedProjectile();
        typeof(ModType).GetMethod("InitTemplateInstance", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(content, null);
        var apply = programs.GetMethod("Apply" + typeof(OrderedProjectile).GetMethod(nameof(content.SetStaticDefaults)).MetadataToken)
            .CreateDelegate<Action<ModType>>();
        var entity = content.Projectile;
        try {
            typeof(PackPrograms).GetMethod("BindPrograms", hidden).Invoke(null, new object[] { assembly, programs, new HashSet<Type> { typeof(OrderedProjectile) }, true, PackChecks.ReadIndex(programs.Assembly) });
            typeof(ContentDatabase).GetField("active", hidden).SetValue(null, true);
            foreach (int seed in new[] { 4, 17 }) {
                OrderedProjectile.Seed = seed;
                apply(content);
                if (OrderedProjectile.Written != 4 * seed + 7) throw new Exception("Live static helper/store order changed");
                if (!ContentDatabase.Restore(content, entity) || (entity.width, entity.height, entity.timeLeft, entity.extraUpdates) != (25, 18, 15 + seed, 2))
                    throw new Exception("Bulk writes crossed a read/helper boundary");
            }
            int calls = 0;
            var getter = typeof(ModProjectile).GetProperty(nameof(ModProjectile.Projectile)).GetMethod;
            using var hook = new ILHook(getter, context => new ILCursor(context).EmitDelegate<Action>(() => calls++));
            if (ContentDatabase.Restore(content, entity) || calls != 0) throw new Exception("Hooked entity getter was coalesced");
            if (getter.CreateDelegate<Func<ModProjectile, Terraria.Projectile>>()(content) != entity || calls != 1)
                throw new Exception("Getter hook did not remain live");
        }
        finally { ContentDatabase.Finish(); }
    }

    static void CheckInitializationProfile()
    {
        var type = typeof(LoadProfile).GetNestedType("Methods", BindingFlags.NonPublic);
        var profile = Activator.CreateInstance(type, nonPublic: true);
        T Bind<T>(string name) where T : Delegate => type.GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic).CreateDelegate<T>(profile);
        var begin = Bind<Action<long>>("Begin");
        var end = Bind<Action<long, long, string, Type>>("End");
        var block = Bind<Action<long, long, bool>>("Blocked");
        var write = Bind<Action<TextWriter>>("Write");
        long ms = Stopwatch.Frequency / 1000;
        begin(ms);
        begin(3 * ms);
        block(4 * ms, 6 * ms, false);
        block(7 * ms, 9 * ms, true);
        block(5 * ms, 10 * ms, true);
        end(3 * ms, 13 * ms, "ModType.Load", typeof(SampleTile));
        block(2 * ms, 15 * ms, true);
        begin(16 * ms); // a nested call threw before its injected return probe
        end(ms, 20 * ms, "ModType.Load", typeof(SampleNpc));
        begin(21 * ms);
        end(21 * ms, 26 * ms, "ModType.Load", typeof(SampleTile));
        // Separate workers must not subtract their intervals from this stack.
        begin(30 * ms);
        var worker = new Thread(() => {
            begin(31 * ms);
            end(31 * ms, 41 * ms, "ModSystem.AddRecipes", typeof(SampleRecipe));
        });
        worker.Start();
        worker.Join();
        end(30 * ms, 42 * ms, "ModType.Register", typeof(SampleTile));
        for (int i = 0; i < 100; i++) {
            begin(50 * ms);
            end(50 * ms, 51 * ms, "Short" + i, null);
        }
        using var text = new StringWriter();
        write(text);
        var rows = text.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        if (rows.Length != 101 || !rows[1].EndsWith("\tSampleTile\tModType.Register", StringComparison.Ordinal) ||
            !rows[2].EndsWith("\tSampleRecipe\tModSystem.AddRecipes", StringComparison.Ordinal) ||
            !rows[3].EndsWith("\tSampleTile\tModType.Load", StringComparison.Ordinal) ||
            !rows[4].EndsWith("\tSampleNpc\tModType.Load", StringComparison.Ordinal))
            throw new Exception("Lost initialization type, thread isolation or exclusive ranking");
        void CheckRow(int rank, int calls, params int[] durations)
        {
            var values = rows[rank].Split('\t');
            if (values[1] != calls.ToString()) throw new Exception("Lost initialization calls");
            for (int i = 0; i < durations.Length; i++) {
                var actual = double.Parse(values[i + 2], System.Globalization.CultureInfo.InvariantCulture);
                if (Math.Abs(actual - durations[i] * ms * 1000.0 / Stopwatch.Frequency) > 0.000001)
                    throw new Exception("Overlapping initialization time: " + rows[rank]);
            }
        }
        CheckRow(1, 1, 12, 12);
        CheckRow(3, 2, 15, 9, 0, 2, 4, 0, 2, 4);
        CheckRow(4, 1, 19, 6, 10, 0, 3, 0, 2, 7);
    }

    static void CheckDirectBlocks(TmodFile file)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var blocks = typeof(Replay).GetProperty("Blocks", hidden).GetMethod.CreateDelegate<Func<int>>();
        var bind = typeof(Registrar).Assembly.GetType("FactoryCompiler").GetMethod("BindFactories", hidden);
        var direct = new AssemblyLoadContext("Direct constructors", isCollectible: true);
        var singles = new AssemblyLoadContext("Indexed constructors", isCollectible: true);
        var partial = new AssemblyLoadContext("Filtered constructors", isCollectible: true);
        Action Build(AssemblyLoadContext context)
        {
            string path = typeof(Check).Assembly.Location;
            var source = context.LoadFromAssemblyPath(path);
            var helper = context.LoadFromAssemblyPath(path + ".factories").GetType("Flashpoint.Constructors", true);
            var types = "HGFEDCBA".Where(c => context != partial || c != 'D').Select(c => source.GetType("ConstructorChecks." + c, true)).ToArray();
            if (context == singles) {
                var one = typeof(Registrar).GetMethod("BindFactory", hidden);
                foreach (var t in types) one.Invoke(null, new object[] { t, helper.GetMethod("Create" + t.MetadataToken), null });
            }
            else bind.Invoke(null, new object[] { helper, types.ToList(), PackChecks.ReadIndex(helper.Assembly) });
            typeof(PackIndex).GetMethod("Prepare", hidden).Invoke(null, new object[] { source, file, types, types.ToList() });
            var mod = new FixtureMod();
            typeof(Mod).GetProperty("Code").SetValue(mod, source);
            typeof(Mod).GetField("loading", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(mod, true);
            Action<Type> dispatch = mod.TryAutoload;
            void Run() => PackIndex.ForEachAndAggregateExceptions(source, dispatch);
            var created = source.GetType("ConstructorChecks.Probe", true).GetField("Created");
            var seen = new List<Type>();
            created.SetValue(null, (Action<Type>)seen.Add);
            int before = blocks();
            Run();
            var expected = types.Reverse().Where(t => t.Name != "C").ToArray();
            if (!seen.SequenceEqual(expected) || blocks() - before != (context == direct ? 1 : 0))
                throw new Exception("Constructor block ignored discovery order, missing types or live attributes");
            if (context == direct) {
                seen.Clear();
                created.SetValue(null, (Action<Type>)(t => { seen.Add(t); if (t.Name == "D") throw new FormatException(); }));
                try { Run(); throw new Exception("Constructor error suppressed"); }
                catch (TargetInvocationException e) when (e.InnerException is TargetInvocationException { InnerException: FormatException } &&
                    e.Data["contentType"] as Type == expected[2]) { }
                if (!seen.SequenceEqual(expected)) throw new Exception("Failed block retried or lost a constructor");
                seen.Clear();
                created.SetValue(null, (Action<Type>)seen.Add);
                bool Reject(Func<Mod, ILoadable, bool> next, Mod owner, ILoadable content) =>
                    content.GetType() == expected[2] ? throw new FormatException() : next(owner, content);
                using (var hook = new Hook(typeof(Mod).GetMethod(nameof(Mod.AddContent), new[] { typeof(ILoadable) }),
                    (Func<Func<Mod, ILoadable, bool>, Mod, ILoadable, bool>)Reject)) {
                    try { Run(); throw new Exception("AddContent error suppressed"); }
                    catch (TargetInvocationException e) when (e.InnerException is FormatException && e.Data["contentType"] as Type == expected[2]) { }
                }
                if (!seen.SequenceEqual(expected)) throw new Exception("AddContent failure changed constructor sequence");
                seen.Clear();
                created.SetValue(null, (Action<Type>)(t => { seen.Add(t); if (seen.Count == 1) Run(); }));
                Run();
                if (!seen.SequenceEqual(expected.Take(1).Concat(expected).Concat(expected.Skip(1))))
                    throw new Exception("Nested registration changed the outer block cursor");
                seen.Clear();
                Hook late = null;
                void Observe(Action<Mod, Type> next, Mod owner, Type t) { seen.Add(t); next(owner, t); }
                created.SetValue(null, (Action<Type>)(t => {
                    if (t.Name == "B") late = new Hook(typeof(Mod).GetMethod(nameof(Mod.TryAutoload)), (Action<Action<Mod, Type>, Mod, Type>)Observe);
                }));
                try { Run(); }
                finally { late?.Dispose(); }
                if (!seen.SequenceEqual(expected.Skip(2))) throw new Exception("Block bypassed a newly installed hook");
            }
            created.SetValue(null, null);
            return Run;
        }
        try {
            Build(partial);
            var baseline = Build(singles);
            var compiled = Build(direct);
            double Time(Action run) {
                int before = Registrar.Count;
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < 512; i++) run();
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (Registrar.Count - before != 512 * 7) throw new Exception("Incorrect registration count");
                return ms;
            }
            Time(baseline); Time(compiled);
            var a = new double[7];
            var b = new double[7];
            for (int i = 0; i < a.Length; i++) {
                a[i] = Time(baseline); b[i] = Time(compiled);
                b[i] += Time(compiled); a[i] += Time(baseline);
            }
            Array.Sort(a); Array.Sort(b);
            Console.WriteLine($"Registration (7168 live operations, median of 7): indexed delegates {a[3]:F3} ms, direct blocks {b[3]:F3} ms");
        }
        finally { Replay.Clear(); direct.Unload(); singles.Unload(); partial.Unload(); }
    }

    static void CheckRegistrationBatch(TmodFile file)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var context = new AssemblyLoadContext("Registration batch", isCollectible: true);
        try {
            string path = typeof(Check).Assembly.Location;
            var copy = context.LoadFromAssemblyPath(path);
            var helpers = context.LoadFromAssemblyPath(path + ".factories").GetType("Flashpoint.Constructors", true);
            var generated = copy.GetType(nameof(GeneratedContent), true);
            var excluded = copy.GetType(nameof(SampleTile), true);
            var custom = copy.GetType(typeof(Both).FullName, true);
            var bind = typeof(Registrar).Assembly.GetType("FactoryCompiler").GetMethod("BindFactories", hidden);
            var index = PackChecks.ReadIndex(helpers.Assembly);
            try {
                bind.Invoke(null, new object[] { helpers, new List<Type> { typeof(GeneratedContent) }, index });
                throw new Exception("Factory token from another load context was accepted");
            }
            catch (TargetInvocationException ex) when (ex.InnerException is InvalidDataException) { }
            bind.Invoke(null, new object[] { helpers, new List<Type> { generated, excluded }, index });
            var types = new[] { generated, excluded, custom };
            typeof(PackIndex).GetMethod("Prepare", hidden).Invoke(null, new object[] { copy, file, types, types.ToList() });
            var mod = new FixtureMod();
            typeof(Mod).GetProperty("Code").SetValue(mod, copy);
            typeof(Mod).GetField("loading", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(mod, true);
            int Applied() => (int)typeof(Replay).GetProperty("Applied", hidden).GetValue(null);
            int Count(string name) => (int)generated.GetField(name).GetValue(null);
            void Run() => PackIndex.ForEachAndAggregateExceptions(copy, mod.TryAutoload);
            var callbacks = (IList)copy.GetType(nameof(Check), true).GetField("calls", hidden).GetValue(null);
            int start = Applied();
            Run();
            if (Applied() != start + 1 || callbacks.Count != 2 || Count("Created") != 1 || Count("Loaded") != 0 || mod.GetContent().Any())
                throw new Exception("Batch lost custom dispatch, live disabling or Autoload(false)");

            var seen = new List<Type>();
            void Observe(Action<Mod, Type> next, Mod owner, Type type) { seen.Add(type); next(owner, type); }
            using (var hook = new Hook(typeof(Mod).GetMethod(nameof(Mod.TryAutoload)), (Action<Action<Mod, Type>, Mod, Type>)Observe)) Run();
            if (!seen.SequenceEqual(new[] { custom, generated }) || Applied() != start + 1 || Count("Created") != 2)
                throw new Exception("Batch bypassed TryAutoload or changed its order");
            seen.Clear();
            using (var hook = new Hook(typeof(ILoadable.AutoloadImpl).GetMethod("Autoload"), (Action<Action<Mod, Type>, Mod, Type>)Observe)) Run();
            if (!seen.SequenceEqual(new[] { generated }) || Applied() != start + 1 || Count("Created") != 3)
                throw new Exception("Batch bypassed the standard autoloader hook");

            generated.GetField("Enabled").SetValue(null, true);
            var nested = new SampleProjectile();
            int id = ProjectileLoader.ProjectileCount;
            bool Insert(Func<Mod, ILoadable, bool> next, Mod owner, ILoadable instance) {
                if (instance.GetType() == generated) owner.AddContent(nested);
                return next(owner, instance);
            }
            typeof(Replay).GetMethod("Record", hidden).Invoke(null, new object[] { StartupCache.Current });
            using (var hook = new Hook(typeof(Mod).GetMethod(nameof(Mod.AddContent), new[] { typeof(ILoadable) }),
                (Func<Func<Mod, ILoadable, bool>, Mod, ILoadable, bool>)Insert)) Run();
            if (Applied() != start + 2 || Count("Created") != 4 || Count("Loaded") != 1 || callbacks.Count != 8 ||
                !mod.GetContent().Select(x => x.GetType()).SequenceEqual(new[] { typeof(SampleProjectile), generated }) ||
                nested.Mod != mod || nested.Type != id || nested.Projectile.ModProjectile != nested || ProjectileLoader.GetProjectile(id) != nested ||
                !mod.TryFind<ModProjectile>(nested.Name, out var found) || found != nested)
                throw new Exception("Compiled registration changed nested content order, identity or name binding");
            Replay.Finish(StartupCache.Current);
            if (!(bool)typeof(Replay).GetProperty("Complete", hidden).GetValue(null)) throw new Exception("Batch verification failed");
            typeof(Mod).GetField("loading", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(mod, false);
            try { Run(); throw new Exception("Batch swallowed AddContent failure"); }
            catch (TargetInvocationException ex) when (ex.Data["contentType"] as Type == generated) { }
            if (Count("Created") != 5 || Count("Loaded") != 1) throw new Exception("Failed operation was retried");
            Console.WriteLine("Verified ordered compiled registrations, live filters, custom and detoured autoloaders, nested IDs, entity links and single-shot failures");
        }
        finally { Replay.Clear(); context.Unload(); }
    }

    private delegate bool RankPair(Terraria.Item left, Terraria.Item right, out int a, out int b);

    private static void CheckStorageIndexes(Terraria.Recipe[] rows, Dictionary<int, Terraria.Recipe[]> outputs)
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var trees = typeof(StoragePlan).GetMethod("Trees", hidden).MakeGenericMethod(typeof(Terraria.Recipe))
            .CreateDelegate<Func<int, HashSet<int>, Dictionary<int, Terraria.Recipe[]>, List<Terraria.Recipe>,
                Func<Terraria.Recipe, Terraria.Recipe>, List<Terraria.Recipe>>>();
        var blocked = new List<Terraria.Recipe> { rows[1] };
        var group = new HashSet<int> { 5, 19, 3, 6 };
        int made = 0;
        Terraria.Recipe Make(Terraria.Recipe recipe) { made++; return recipe; }
        var disabled = typeof(Terraria.Recipe).GetProperty("Disabled");
        disabled.SetValue(rows[2], true);
        var grouped = trees(5, group, outputs, blocked, Make);
        if (made != 3 || !grouped.SequenceEqual(new[] { rows[0], rows[0], rows[3] }))
            throw new Exception("Tree expansion changed order, filtering or per-edge creation");
        disabled.SetValue(rows[2], false);
        blocked.Clear();
        if (!trees(3, null, outputs, blocked, Make).SequenceEqual(outputs[3]) ||
            !trees(5, group, outputs, blocked, Make).SequenceEqual(new[] { rows[2], rows[0], rows[1], rows[0], rows[3] }))
            throw new Exception("Tree expansion retained a blocked or disabled recipe");

        List<Terraria.Recipe> Stock() => group.SelectMany(id => outputs.GetValueOrDefault(id, Array.Empty<Terraria.Recipe>()))
            .Where(row => !row.Disabled && !blocked.Any(b => ReferenceEquals(row, b))).Select(Make).ToList();
        if (!Stock().SequenceEqual(trees(5, group, outputs, blocked, Make))) throw new Exception("Storage tree order differs from LINQ");
        Func<Terraria.Recipe, Terraria.Recipe> factory = Make;
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 2048; i++) Stock();
        double stock = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 2048; i++) trees(5, group, outputs, blocked, factory);
        double flat = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Console.WriteLine($"Magic Storage tree expansion, 2048 groups: LINQ {stock:F2} ms, flat {flat:F2} ms");

        var ranks = typeof(StoragePlan).GetField("ranks", hidden);
        var remember = typeof(StoragePlan).GetMethod("Remember", hidden).CreateDelegate<Action<Terraria.Item, int>>();
        var lookup = typeof(StoragePlan).GetMethod("TryRanks", hidden).CreateDelegate<RankPair>();
        var left = rows[0].createItem;
        var right = rows[2].createItem;
        ranks.SetValue(null, new (Terraria.Item, int)[6]);
        try {
            remember(left, 23);
            remember(right, 0);
            if (!lookup(right, left, out int a, out int b) || a != 0 || b != 23 ||
                lookup(rows[1].createItem, left, out _, out _) || lookup(left, rows[3].createItem, out _, out _))
                throw new Exception("Sort ranks crossed item identities, argument order or bounds");
        }
        finally { ranks.SetValue(null, null); }
        if (lookup(left, right, out _, out _)) throw new Exception("Sort ranks survived their sort");
    }

    static void CheckRecipeRelationships()
    {
        const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
        var probe = typeof(StoragePlan).GetMethod("Probe", hidden)
            .CreateDelegate<Func<ConditionalWeakTable<object, HashSet<int>>, ICollection, int, int>>();
        var index = new ConditionalWeakTable<object, HashSet<int>>();
        var left = new List<int>();
        var right = new List<int>();
        foreach (int root in new[] { 13, 4, 13, 2, 4, 7, 2 }) {
            int result = probe(index, left, root);
            if (result != (left.Contains(root) ? 1 : 0)) throw new Exception("Recursive recipe ancestry changed");
            if (result == 0) left.Add(root);
        }
        if (probe(index, right, 13) != 0 || !left.SequenceEqual(new[] { 13, 4, 2, 7 }))
            throw new Exception("Parent indexes crossed buckets or changed order");
        left.Add(99);
        if (probe(index, left, 99) != -1) throw new Exception("Foreign parent append must take the live scan");

        var lookup = typeof(Terraria.Recipe).GetField("requiredItemQuickLookup", BindingFlags.NonPublic | BindingFlags.Instance);
        Terraria.Recipe Row(int output, ModItem mod, int ingredient) {
            var row = (Terraria.Recipe)Activator.CreateInstance(typeof(Terraria.Recipe), BindingFlags.Instance | BindingFlags.NonPublic,
                null, new object[] { null }, null);
            row.createItem.type = output;
            typeof(Terraria.Item).GetProperty("ModItem").SetValue(row.createItem, mod);
            var entry = lookup.FieldType.GetElementType();
            var value = Activator.CreateInstance(entry);
            entry.GetField("itemIdOrRecipeGroup").SetValue(value, ingredient);
            var slots = Array.CreateInstance(entry, 1);
            slots.SetValue(value, 0);
            lookup.SetValue(row, slots);
            return row;
        }
        var rows = new[] { Row(3, null, 8), Row(3, new DynamicRecipe(), 8), Row(5, new SampleRecipe(), 42), Row(6, new SampleRecipe(), 8) };
        var results = typeof(StoragePlan).GetMethod("Results", hidden).CreateDelegate<Func<Terraria.Recipe[], Dictionary<int, Terraria.Recipe[]>>>();
        var byOutput = results(new[] { rows[3], rows[0], rows[2], rows[1], rows[0] });
        if (!byOutput.Keys.SequenceEqual(new[] { 6, 3, 5 }) || !byOutput[3].SequenceEqual(new[] { rows[0], rows[1], rows[0] }))
            throw new Exception("Magic Storage output key order, duplicates, or row order changed");
        CheckStorageIndexes(rows, byOutput);
        var plan = typeof(StoragePlan).GetNestedType("FargoIndex", BindingFlags.NonPublic);
        var first = plan.GetMethod("First");
        object outputs = Activator.CreateInstance(plan), enchants = Activator.CreateInstance(plan);
        Terraria.Recipe Find(object state, Type filter, int key) {
            Func<Terraria.Recipe, bool> match = filter == null ? r => r.createItem.type == key :
                r => r.ContainsIngredient(key) && filter.IsInstanceOfType(r.createItem.ModItem);
            return (Terraria.Recipe)first.Invoke(state, new object[] { rows, key, filter, match });
        }
        if (Find(outputs, null, 3) != rows[0] || Find(outputs, null, 19) != null ||
            Find(enchants, typeof(SampleRecipe), 8) != rows[3] || Find(enchants, typeof(SampleRecipe), 42) != rows[2])
            throw new Exception("Fargo first-output or enchantment relationships changed");
        rows = new[] { Row(3, new SampleRecipe(), 8) };
        if (Find(outputs, null, 3) != rows[0] || Find(enchants, typeof(SampleRecipe), 8) != rows[0])
            throw new Exception("Fargo index retained an obsolete recipe array");
        Console.WriteLine("Verified recursive parent order and fallback, Fargo output precedence, candidate filtering and rebinding");
    }

    static async Task Main(string[] args)
    {
        var loader = typeof(AssemblyManager).Assembly;
        if (!String.Equals(loader.Location, Path.Combine(args[0], "tModLoader.dll"), StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Wrong assembly: {loader.Location}");
        Console.WriteLine(loader.Location);
        foreach (var type in new[] { typeof(ModContent), typeof(Terraria.Program) })
            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
                if (method.Name is "Load" or "LoadModContent" or "ForceLoadThread")
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);

        bool flashpoint = loader.GetReferencedAssemblies().Any(a => a.Name == "FastLoad");
        var log = new MemoryAppender { Fix = log4net.Core.FixFlags.Message };
        var repository = LogManager.GetRepository(loader);
        BasicConfigurator.Configure(repository, log);
        ((log4net.Repository.Hierarchy.Hierarchy)repository).Root.Level = log4net.Core.Level.Info;
        if (Assembly.GetEntryAssembly() != typeof(Check).Assembly || !Path.GetDirectoryName(typeof(Check).Assembly.Location).StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase))
            throw new Exception("Expected a disposable cache directory");
        var assemblies = new[] { args.Length == 5 ? ReadMod(args[2]) : typeof(Mono.Cecil.ModuleDefinition).Assembly };
        var selection = new Selection();
        var timer = Stopwatch.StartNew();
        await AssemblyManager.JITAssembliesAsync(assemblies, selection, CancellationToken.None);
        Console.WriteLine($"First pass: {timer.Elapsed.TotalMilliseconds:F1} ms; {selection.Methods.Count} candidates");
        if (selection.Methods.Count < (args.Length == 5 ? 1 : 1000)) throw new Exception("Missing assembly methods");
        Console.WriteLine("Selection=" + string.Join(',', selection.Methods));
        if (flashpoint && selection.Methods.Count >= 256) {
            var timing = log.GetEvents().SingleOrDefault(e => e.LoggerName == "Flashpoint" && e.RenderedMessage.Contains("JIT plan"))?.RenderedMessage;
            if (timing == null) throw new Exception($"Missing timing: {string.Join("; ", log.GetEvents().Select(e => e.RenderedMessage))}");
            Console.WriteLine(timing);
            if (timing.Contains("plan 0/") != (args[1] == "cold")) throw new Exception("Unexpected cache state");
        }

        var filter = new PreJITFilter();
        var times = new double[5];
        long before = GC.GetTotalAllocatedBytes(true);
        for (int i = 0; i < times.Length; ++i) {
            timer.Restart();
            await AssemblyManager.JITAssembliesAsync(assemblies, filter, CancellationToken.None);
            times[i] = timer.Elapsed.TotalMilliseconds;
        }
        long bytes = (GC.GetTotalAllocatedBytes(true) - before) / times.Length;
        Array.Sort(times);
        Console.WriteLine($"Warm median: {times[2]:F1} ms; process allocations/pass: {bytes:N0} bytes");

        try {
            await AssemblyManager.JITAssembliesAsync(assemblies, filter, new CancellationToken(true));
            throw new Exception("Pre-cancelled load was not cancelled");
        }
        catch (OperationCanceledException) { }

        CheckEmitter();
        if (flashpoint) CheckProfile(args[1] == "cold");
        if (flashpoint && args[1] == "cached") {
            CheckEnginePreload();
            CheckArrayPreparation();
            CheckSelection();
            CheckSchedule();
            CheckRecipeItems();
            CheckRecipeRelationships();
            CheckCompiler();
            CheckTemplates();
            CheckSnapshot();
            CheckRegistration();
            CheckArchive();
            CheckOpcodes();
            CheckMedia();
            CheckPresentationRecords();
            if (args.Length == 5) {
                CheckMusicBooks(args[2]);
                CheckNoxusRegistration(assemblies[0], args[2]);
            }
            CheckDaybreak();
            CheckFargoOrder();
            CheckTempest();
            CheckTempestRegistration();
            CheckHookBatch();
            CheckMixedCompiler();
            CheckWorldEntry();
            CheckHookPreparation();
            CheckHookCompiler();
            PackChecks.Run();
            CheckOrderedPrograms();
            CheckInitializationProfile();
            CheckTransfers();
            CheckStartupWork();
            await CheckPlans(log);
        }
    }
}
