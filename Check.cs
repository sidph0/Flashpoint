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
using MonoMod.RuntimeDetour;
using MonoMod.Cil;
using Terraria.Localization;
using System.Text;
using log4net;
using log4net.Appender;
using log4net.Config;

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
    public override void SetStaticDefaults() => Terraria.Main.projFrames[Type] = 9;
}

internal static class PackChecks
{
    private static Terraria.Recipe Empty() => (Terraria.Recipe)Activator.CreateInstance(typeof(Terraria.Recipe),
        BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { null }, null);
    internal static void Run()
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        var assembly = typeof(PackChecks).Assembly;
        var path = assembly.Location + ".programs";
        typeof(Registrar).Assembly.GetType("FactoryCompiler").GetMethod("Write", hidden).Invoke(null, new object[] { assembly.Location, path });
        var programs = AssemblyLoadContext.Default.LoadFromAssemblyPath(path).GetType("Flashpoint.Constructors", true);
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
        var recipes = new[] { Empty(), Empty(), Empty(), Empty() };
        var inputs = new Dictionary<int, List<Terraria.Recipe>> {
            [7] = new() { recipes[3], recipes[0], recipes[1] },
            [42] = new() { recipes[2], recipes[1] }
        };
        var tiles = new Dictionary<int, List<Terraria.Recipe>> { [4] = new() { recipes[1] } };
        StartupCache.Start(Array.Empty<TmodFile>(), offline: true);
        if (StoragePlan.Restore(recipes, new(), new(), true)) throw new Exception("Unexpected graph on first launch");
        StoragePlan.Capture(recipes, inputs, tiles);
        var current = new[] { Empty(), Empty(), Empty(), Empty() };
        inputs.Clear(); tiles.Clear();
        if (!StoragePlan.Restore(current, inputs, tiles, true) || !inputs[7].SequenceEqual(new[] { current[3], current[0], current[1] }) ||
            tiles[4].Single() != current[1]) throw new Exception("Graph lost order or retained old instances");
        current[1].requiredTile.Add(10);
        if (StoragePlan.Restore(current, new(), new(), true)) throw new Exception("Stale tile graph reused");
        StartupCache.Reset();
        Console.WriteLine("Verified Magic Storage edge rebinding, ordering and invalidation");
    }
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
    abstract class AbstractContent : ModItem { }
    sealed class OpenContent<T> : ModItem { }
    sealed class Ordinary { }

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
        Registrar.Prepare(typeof(Check).Assembly, new() { typeof(GeneratedContent) });
        int before = Registrar.Count;
        mod.TryAutoload(typeof(GeneratedContent));
        if (GeneratedContent.Created != 1 || GeneratedContent.Loaded != 0) throw new Exception("Disabled content loaded");
        GeneratedContent.Enabled = true;
        mod.TryAutoload(typeof(GeneratedContent));
        if (Registrar.Count - before != 2 || GeneratedContent.Created != 2 || GeneratedContent.Loaded != 1 ||
            mod.GetContent().OfType<GeneratedContent>().Count() != 1) throw new Exception("Incorrect generated registration");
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
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.type == 17;
    }
    class Late : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => lateInstantiation && item.type == 18;
    }
    class Mutable : GlobalItem
    {
        public override bool AppliesToEntity(Terraria.Item item, bool lateInstantiation) => item.stack == 17;
    }

    static void CheckCompiler()
    {
        foreach (var (type, id, second) in new[] { (typeof(Early), 17, false), (typeof(Late), 18, true) }) {
            if (!GlobalPlan.Literal(type.GetMethod("AppliesToEntity"), typeof(Terraria.Item), out int selected, out bool late) || selected != id || second != late)
                throw new Exception("Incorrect static modifier predicate");
        }
        if (GlobalPlan.Literal(typeof(Mutable).GetMethod("AppliesToEntity"), typeof(Terraria.Item), out _, out _))
            throw new Exception("Mutable predicate was compiled");
        using var module = Mono.Cecil.ModuleDefinition.CreateModule("test", Mono.Cecil.ModuleKind.Dll);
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

    static void CheckTemplates()
    {
        StartupCache.Start(Array.Empty<TmodFile>(), offline: true);
        using var engine = Mono.Cecil.ModuleDefinition.ReadModule(typeof(Terraria.Item).Assembly.Location);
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
        ItemTemplates.Finish();
        if (tested == 0 || ItemTemplates.Apply(actual, 1, 1)) throw new Exception("Invalid template lifetime");
        Console.WriteLine($"Verified {tested} constant item cases against original defaults");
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
            var restored = type.GetMethod("Read", BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, new object[] { path });
            return (byte[])type.GetMethod("Find").Invoke(restored, new object[] { "item", 4, identity });
        }
        if (!Read(key).SequenceEqual(packed) || Read(new byte[32]) != null) throw new Exception("Snapshot validation failed");
        var bytes = File.ReadAllBytes(path);
        bytes[^1] ^= 1;
        File.WriteAllBytes(path, bytes);
        if (Read(key) != null) throw new Exception("Corrupt snapshot accepted");
        File.WriteAllBytes(path, bytes[..6]);
        if (Read(key) != null) throw new Exception("Short snapshot accepted");
        Console.WriteLine("Verified snapshot identity, corruption, truncation and ordered recipe restoration");
    }

    static void CheckItemHeaders()
    {
        var cache = new RecipeItems();
        var item = new Terraria.Item { netID = 530, type = 0, prefix = 3, stack = 200, favorited = true };
        foreach (int n in new[] { 200, 1, 200, 65537 }) {
            item.stack = n;
            cache.WriteHeader(item);
            using var expected = new MemoryStream();
            Terraria.ModLoader.IO.ItemIO.Send(item, new BinaryWriter(expected), true, true);
            if (!cache.HeaderBytes.SequenceEqual(expected.ToArray())) throw new Exception("Item template changed a stack, prefix or favorite");
        }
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
        add("prepared.rawimg", bytes);
        add("AutoloadedEffects/Filters/Moon.xnb", bytes);
        add("Compiler/AutoloadedEffects/Filters/Skip.xnb", bytes);
        add("Localization/en-US.hjson", Encoding.UTF8.GetBytes("{\"Greeting\":\"Hello\"}"));
        typeof(TmodFile).GetMethod("Save", hidden).Invoke(source, null);
        Startup.ReadHeader(path);
        var file = Startup.Archive(path);
        Startup.Precheck(file);
        if (!Startup.CheckArchive(file)) throw new Exception("Valid archive rejected");
        var original = File.ReadAllBytes(path);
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
            var data = new byte[bytes.Length];
            image.ReadExactly(data);
            if (!data.SequenceEqual(bytes) || image.ReadByte() != -1) throw new Exception("Changed prepared image");
            if (StartupCache.Current.TextureHits != (warm ? 1 : 0) || StartupCache.Current.IndexHits != (warm ? 1 : 0))
                throw new Exception("Incorrect cache reuse");
            StartupCache.Finish();
        }
        Verify(false);
        Verify(true);
        foreach (string slot in new[] { "textures", Forge.Slot(file) + ".types" }) {
            string saved = Path.Combine(folder, slot);
            var corrupt = File.ReadAllBytes(saved);
            corrupt[^1] ^= 1;
            File.WriteAllBytes(saved, corrupt);
        }
        Verify(false);
        Verify(true);
        var dependency = Archive(null);
        using (dependency.Open()) { }
        var other = new StartupCache(folder, new[] { file, dependency });
        other.Classify(file, types, key, () => null);
        if (other.IndexHits != 1) throw new Exception("Unrelated pack change discarded current metadata");
        key[0] ^= 1;
        other.Classify(file, types, key, () => null);
        if (other.IndexHits != 1) throw new Exception("Changed dependency reused old metadata");
        Console.WriteLine("Verified persistent startup data, damage recovery and pack invalidation");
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
        var mod = new TestMod();
        if (mod.ModIcon != null || mod.SmallModIcon != null) throw new Exception("Unloaded mod requested graphics before autoload");
        var recipes = Loading.RecipeIndex(new List<int>[] { null, new() { 7, 2 }, new(), new() { 19 } });
        if (recipes[0].Length != 0 || recipes[2].Length != 0 || recipes[3].Single() != 19 || !recipes[1].SequenceEqual(new[] { 7, 2 }))
            throw new Exception("Crafting recipe order or empty groups changed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static int BatchTarget() => 7;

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
        async Task Exercise(MethodInfo[] methods, string expected = null) {
            log.Clear();
            var visits = new int[methods.Length];
            await run(methods, m => Interlocked.Increment(ref visits[Array.IndexOf(methods, m)]), CancellationToken.None);
            if (visits.Any(n => n != 1)) throw new Exception("Skipped or repeated method");
            if (expected != null && !log.GetEvents().Any(e => e.RenderedMessage.Contains(expected)))
                throw new Exception($"Expected JIT plan {expected}");
        }
        foreach (int count in new[] { 0, 1, 7, 8, 9, 255, 256, 257 }) await Exercise(candidates[..count]);
        await Exercise(candidates);
        await Exercise(candidates, "3/3 windows reused");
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
        Console.WriteLine("Verified exactly-once batches, selection invalidation and truncated plan recovery");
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
            CheckSelection();
            CheckSchedule();
            CheckItemHeaders();
            CheckCompiler();
            CheckTemplates();
            CheckSnapshot();
            CheckRegistration();
            CheckArchive();
            CheckOpcodes();
            CheckMedia();
            CheckDaybreak();
            CheckHookBatch();
            CheckHookPreparation();
            PackChecks.Run();
            CheckTransfers();
            CheckStartupWork();
            await CheckPlans(log);
        }
    }
}
