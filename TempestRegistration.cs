using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Terraria;
using Terraria.ModLoader;
using Terraria.Net.Sockets;

// These image methods contain calls into the fixed pack, not saved tokens or
// copies of mod code. The actual manipulators run before MixedCompiler compares
// their complete output to the variant, including the targets of every branch.
public static class TempestRegistration
{
    private const BindingFlags Static = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
    private static readonly Guid Subworld = new("27fb62bf-b7e3-4596-b5fd-21a6bdd72dba");
    private static readonly Guid BuffDisplay = new("aca14b1c-5ace-403e-9ecf-82bfcbe378c7");
    private static readonly Dictionary<MethodInfo, MemberInfo> Calls = new();
    private static Task<Dictionary<(MethodBase, int), MethodInfo>> preparation;
    private static Func<float, float> move, scale;
    private static Action slots;
    private static Func<float, GameTime, float> speed;
    private static Func<bool> stars, hidden;
    private static Func<Gore, bool> gore;
    private static Func<RemoteClient, SocketSendCallback> server;
    private static Func<RemoteServer, SocketSendCallback> client;
    private static Func<bool[]> sync, equip;
    private static Func<Main, bool> background;
    private static Func<Stopwatch> timer;
    private static Func<Color[]> colors;
    private static Func<int[]> slot17, slot18, slot29;

    public static float ModifyMenuXMovement(float x) => move(x);
    public static float UISpeedScale(float x) => scale(x);
    public static void ManuallyDrawMiscSlots() => slots();
    public static float ModifyLogoSpeed(float x, GameTime t) => speed(x, t);
    public static bool ShouldSkipStarUpdate() => stars();
    public static bool TryRunFastGoreUpdate(Gore value) => gore(value);
    public static SocketSendCallback GetCachedServerWriteCallback(RemoteClient value) => server(value);
    public static SocketSendCallback GetCachedClientWriteCallback(RemoteServer value) => client(value);
    public static bool[] RentSyncNpcBool4() => sync();
    public static bool[] RentSingleBoolBuffer() => equip();
    public static bool HideUnderworld() => hidden();
    public static bool TryRunFastDrawBackground(Main value) => background(value);
    public static Stopwatch GetSharedDrawBgStopwatch() => timer();
    public static Color[] RentBgColor9() => colors();
    public static int[] RentBgSlot17() => slot17();
    public static int[] RentBgSlot18() => slot18();
    public static int[] RentBgSlot29() => slot29();

    private static T Bind<T>(Type owner, string name) where T : Delegate
    {
        var bridge = typeof(TempestRegistration).GetMethod(name);
        var method = owner?.GetMethod(name, Static, null, Array.ConvertAll(bridge.GetParameters(), p => p.ParameterType), null);
        if (method == null || method.ReturnType != bridge.ReturnType || method.ContainsGenericParameters) return null;
        var result = method.CreateDelegate<T>();
        Calls.Add(bridge, method);
        return result;
    }

    private static void BindHidden(FieldInfo field)
    {
        // This is a mutable SubworldLibrary field, not its value at startup.
        var method = new System.Reflection.Emit.DynamicMethod(nameof(HideUnderworld), typeof(bool), Type.EmptyTypes,
            typeof(TempestRegistration), true);
        var il = method.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, field);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        hidden = method.CreateDelegate<Func<bool>>();
        Calls.Add(typeof(TempestRegistration).GetMethod(nameof(HideUnderworld)), field);
    }

    // Only the private comparison graph changes. A missing helper leaves the
    // variant ineligible, even when another assembly exports the same names.
    internal static bool BindCalls(MethodDefinition copy, Dictionary<MemberReference, MemberInfo> resolved)
    {
        if (resolved == null) return true;
        foreach (var op in copy.Body.Instructions) {
            if (op.OpCode != OpCodes.Call || op.Operand is not MethodReference key ||
                resolved[key] is not MethodInfo bridge || bridge.DeclaringType != typeof(TempestRegistration)) continue;
            if (!Calls.TryGetValue(bridge, out var actual)) return false;
            if (actual is FieldInfo) op.OpCode = OpCodes.Ldsfld;
            resolved[key] = actual;
        }
        return true;
    }

    // Called after mod binding, not by the offline pack reader. Fixed packs
    // require a restart, so the published bridges live as long as the hooks.
    internal static void Start(Assembly tempest)
    {
        if (preparation != null || Main.dedServ || StartupCache.Current?.Hooks == null) return;
        var subworld = ModLoader.TryGetMod("SubworldLibrary", out var mod) && mod.Code.ManifestModule.ModuleVersionId == Subworld
            ? mod.Code.GetType("SubworldLibrary.SubworldSystem")?.GetField("hideUnderworld", Static) : null;
        bool calamity = ModLoader.TryGetMod("CalamityMod", out mod) && mod.Code.ManifestModule.ModuleVersionId == CalamityPlan.Version;
        var inventory = ModLoader.TryGetMod("BuffDisplay", out mod) && mod.Code.ManifestModule.ModuleVersionId == BuffDisplay &&
            ModLoader.TryGetMod("Daybreak", out mod) && mod.Code.ManifestModule.ModuleVersionId == HookLoading.DaybreakBuild
                ? mod.Code.GetType("Daybreak.Common.Features.Inventory.EquipSlotLoader") : null;
        preparation = Task.Run(() => Prepare(tempest, subworld, calamity, inventory));
    }

    private static Dictionary<(MethodBase, int), MethodInfo> Prepare(Assembly tempest, FieldInfo subworld, bool calamity, Type inventory)
    {
        var links = new Dictionary<(MethodBase, int), MethodInfo>();
        Type Owner(string name) => tempest.GetType(DiscoveryIndex.Name + "." + name);
        void Add(Type type, string name, int count = 1, string suffix = null, string prefix = "Tempest_") {
            var variant = type.GetNestedType("<Flashpoint>", BindingFlags.NonPublic)?.GetMethod(prefix + name + suffix, Static);
            var target = type.GetMethod(name, Static | BindingFlags.Instance);
            if (variant == null || target == null) return;
            MixedCompiler.Prepare(variant);
            links.Add((target, count), variant);
        }
        try {
            var motion = Owner("MotionInterpolationSystem");
            if (inventory != null) {
                slots = Bind<Action>(inventory, nameof(ManuallyDrawMiscSlots));
                scale = Bind<Func<float, float>>(motion, nameof(UISpeedScale));
                Add(typeof(Main), "DrawInventory", 1, "1", "Cell_Tempest_");
                Add(typeof(Main), "DrawInventory", 2, "2", "Cell_Tempest_");
                Add(typeof(Main), "DrawInventory", 3, "3", "Cell_Tempest_");
            }
            move = Bind<Func<float, float>>(motion, nameof(ModifyMenuXMovement));
            speed = Bind<Func<float, GameTime, float>>(motion, nameof(ModifyLogoSpeed));
            stars = Bind<Func<bool>>(motion, nameof(ShouldSkipStarUpdate));
            Add(typeof(Main), "DrawMenu");
            gore = Bind<Func<Gore, bool>>(Owner("DustCullingSystem"), nameof(TryRunFastGoreUpdate));
            Add(typeof(Gore), "Update");
            var network = Owner("ProjectileAndNetworkSystem");
            server = Bind<Func<RemoteClient, SocketSendCallback>>(network, nameof(GetCachedServerWriteCallback));
            client = Bind<Func<RemoteServer, SocketSendCallback>>(network, nameof(GetCachedClientWriteCallback));
            sync = Bind<Func<bool[]>>(network, nameof(RentSyncNpcBool4));
            Add(typeof(NetMessage), "SendData");
            var memory = Owner("MemoryOptimizationSystem");
            if (calamity) {
                equip = Bind<Func<bool[]>>(memory, nameof(RentSingleBoolBuffer));
                Add(typeof(Player), "ApplyEquipFunctional", 2, prefix: "Cell_Tempest_");
            }
            if (subworld is { IsStatic: true, IsLiteral: false } && subworld.FieldType == typeof(bool)) {
                BindHidden(subworld);
                background = Bind<Func<Main, bool>>(Owner("OffThreadBackgroundMeshSystem"), nameof(TryRunFastDrawBackground));
                timer = Bind<Func<Stopwatch>>(memory, nameof(GetSharedDrawBgStopwatch));
                colors = Bind<Func<Color[]>>(memory, nameof(RentBgColor9));
                slot17 = Bind<Func<int[]>>(memory, nameof(RentBgSlot17));
                slot18 = Bind<Func<int[]>>(memory, nameof(RentBgSlot18));
                slot29 = Bind<Func<int[]>>(memory, nameof(RentBgSlot29));
                Add(typeof(Main), "DrawBackground", 1, "1");
                Add(typeof(Main), "OldDrawBackground", 1, "1");
                Add(typeof(Main), "DrawBackground", 2, "2");
                Add(typeof(Main), "OldDrawBackground", 2, "2");
                Add(typeof(Main), "DrawBackground", 3, "3");
            }
        }
        catch (Exception ex) when (DiscoveryIndex.Unavailable(ex) || ex is ArgumentException or AmbiguousMatchException or InvalidProgramException or BadImageFormatException) {
            FastLoad.Mark($"Tempest variant unavailable: {ex.GetType().Name}");
        }
        return links;
    }

    internal static MethodInfo Select(MethodBase target, int edits)
    {
        if (target == null || preparation is not { IsCompletedSuccessfully: true } task ||
            !task.Result.TryGetValue((target, edits), out var variant) || PackPrograms.Hooked(variant)) return null;
        foreach (var pair in Calls)
            if (PackPrograms.Hooked(pair.Key) || pair.Value is MethodInfo method && PackPrograms.Hooked(method)) return null;
        return variant;
    }

    internal static void Stop() => preparation?.GetAwaiter().GetResult();
}
