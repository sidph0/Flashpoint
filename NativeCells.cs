using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using MonoMod.Cil;
using MonoMod.Utils;
using Terraria;

// A variant has the original signature plus the reference cell pairs for this
// installation. Never embed a delegate, handle, or mod address in an image.
public static class NativeCells
{
    internal sealed record Site(MethodInfo Read, MethodInfo Invoke, bool Virtual);
    private static readonly Dictionary<MethodInfo, Site> Sites = new();
    private static readonly Func<int, int, bool> Seed = Bind<Func<int, int, bool>>(nameof(Homing), typeof(Func<bool>));
    private static readonly Func<int, int, float> Jump = Bind<Func<int, int, float>>(nameof(JumpSpeed), typeof(Func<float>));
    private static readonly Func<bool, Player, int, int, int> Boost = Bind<Func<bool, Player, int, int, int>>(nameof(Acceleration), null, "InvokeTypeVal2", typeof(int), typeof(bool), typeof(Player));
    private static readonly Func<bool, int, int, bool> Zoom = Bind<Func<bool, int, int, bool>>(nameof(Scope), null, "InvokeTypeVal1", typeof(bool), typeof(bool));
    private static readonly Func<short[], int, int, short[]> Choices = Bind<Func<short[], int, int, short[]>>(nameof(Statue), null, "InvokeTypeVal1", typeof(short[]), typeof(short[]));
    private static readonly Func<Player, int, int, bool> Dust = Bind<Func<Player, int, int, bool>>(nameof(Magma), null, "InvokeTypeVal1", typeof(bool), typeof(Player));
    private static readonly Func<Player, int, int, int> Equipped = Bind<Func<Player, int, int, int>>(nameof(Dash), null, "InvokeTypeVal1", typeof(int), typeof(Player));
    private static readonly Func<int, int, int, int> Limit = Bind<Func<int, int, int, int>>(nameof(WorldX), null, "InvokeTypeVal1", typeof(int), typeof(int));
    private static Func<int, int> splash;
    private static Action<Player, int> debuff;
    private static readonly MethodInfo SplashCall = typeof(NativeCells).GetMethod(nameof(Splash));
    private static readonly MethodInfo DebuffCall = typeof(NativeCells).GetMethod(nameof(Debuff));

    internal static void BindLava(Assembly mod)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        if (mod.ManifestModule.ModuleVersionId != CalamityPlan.Version) return;
        var type = mod.GetType("CalamityMod.Systems.Graphic.LiquidSystem.ModLavaStyleSystem");
        if (type == null) return;
        splash = type.GetMethod("GetSplashDustID", flags).CreateDelegate<Func<int, int>>();
        debuff = type.GetMethod("InflictDebuff", flags).CreateDelegate<Action<Player, int>>();
    }

    internal static bool SameCall(MemberInfo actual, MemberInfo expected) => actual != null &&
        (expected == SplashCall ? actual == splash?.Method : expected == DebuffCall ? actual == debuff?.Method : actual == expected);

    public static bool Scope(bool hidden, int id, int hash) => Zoom(hidden, id, hash);
    public static short[] Statue(short[] choices, int id, int hash) => Choices(choices, id, hash);
    public static bool Magma(Player player, int id, int hash) => Dust(player, id, hash);
    public static int Dash(Player player, int id, int hash) => Equipped(player, id, hash);
    public static int WorldX(int x, int id, int hash) => Limit(x, id, hash);
    public static int Splash(int value) => splash(value);
    public static void Debuff(Player player, int id) => debuff(player, id);
    private static readonly Action<Player, int, int> Fall = Bind<Action<Player, int, int>>(nameof(MaxFallSpeed), null, "InvokeVoidVal1", typeof(Player));
    public static void MaxFallSpeed(Player player, int id, int hash) => Fall(player, id, hash);
    public static float JumpSpeed(int id, int hash) => Jump(id, hash);
    public static int Acceleration(bool flag, Player player, int id, int hash) => Boost(flag, player, id, hash);
    private static readonly Action<int, int> Draw = Bind<Action<int, int>>(nameof(Overlay), typeof(Action));
    private static readonly Func<int, bool, int, int, int> Crit = Bind<Func<int, bool, int, int, int>>(nameof(Tag), null, "InvokeTypeVal2", typeof(int), typeof(int), typeof(bool));
    private static readonly Action<SpriteBatch, NPC, Vector2, SpriteEffects, Rectangle, Vector2, Texture2D, int, int> Fist =
        Bind<Action<SpriteBatch, NPC, Vector2, SpriteEffects, Rectangle, Vector2, Texture2D, int, int>>(nameof(Glow), null, "InvokeVoidVal7",
            typeof(SpriteBatch), typeof(NPC), typeof(Vector2), typeof(SpriteEffects), typeof(Rectangle), typeof(Vector2), typeof(Texture2D));
    private static readonly Func<float, Projectile, int, bool, int, int, float> Distance =
        Bind<Func<float, Projectile, int, bool, int, int, float>>(nameof(Aggro), null, "InvokeTypeVal4", typeof(float), typeof(float), typeof(Projectile), typeof(int), typeof(bool));
    private static readonly Func<float, Projectile, NPC, bool, int, int, float> Hitbox =
        Bind<Func<float, Projectile, NPC, bool, int, int, float>>(nameof(Closest), null, "InvokeTypeVal4", typeof(float), typeof(float), typeof(Projectile), typeof(NPC), typeof(bool));

    private static readonly Func<int, int, int, bool> BuffPredicate = Bind<Func<int, int, int, bool>>(nameof(Buff), null, "InvokeTypeVal1", typeof(bool), typeof(int));
    public static bool Buff(int type, int id, int hash) => BuffPredicate(type, id, hash);
    public static bool Homing(int id, int hash) => Seed(id, hash);
    public static void Overlay(int id, int hash) => Draw(id, hash);
    public static int Tag(int value, bool whip, int id, int hash) => Crit(value, whip, id, hash);
    public static void Glow(SpriteBatch sb, NPC npc, Vector2 position, SpriteEffects effects, Rectangle rect, Vector2 origin, Texture2D texture, int id, int hash) =>
        Fist(sb, npc, position, effects, rect, origin, texture, id, hash);
    public static float Aggro(float distance, Projectile p, int target, bool flag, int id, int hash) => Distance(distance, p, target, flag, id, hash);
    public static float Closest(float distance, Projectile p, NPC target, bool flag, int id, int hash) => Hitbox(distance, p, target, flag, id, hash);

    internal static Site Lookup(MethodInfo method) => Sites[method];

    private static readonly Dictionary<(MethodBase, int), MethodInfo> Links = new();
    internal static void Prepare()
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        foreach (var owner in new[] { typeof(Main), typeof(Projectile), typeof(Player), typeof(Wiring), typeof(WorldGen) }) {
            foreach (var variant in owner.GetNestedType("<Flashpoint>", BindingFlags.NonPublic).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)) {
                if (!variant.Name.StartsWith("Cell_", StringComparison.Ordinal) || variant.Name.StartsWith("Cell_Tempest_", StringComparison.Ordinal)) continue;
                int count = variant.Name switch { "Cell_Damage2" or "Cell_Update2" => 2, "Cell_Update3" => 3, "Cell_Update4" => 4, _ => 1 };
                var method = owner.GetMethod(count > 1 ? variant.Name[5..^1] : variant.Name[5..], all);
                Links[(method, count)] = variant;
            }
        }
        Parallel.ForEach(Links.Values, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 4, 1, 3) }, MixedCompiler.Prepare);
    }

    internal static MethodInfo Select(MethodBase target, int edits) => target != null &&
        Links.TryGetValue((target, edits), out var variant) && (CalamityPlan.Bound || target.Name is not ("ApplyEquipFunctional" or
            "HitWireSingle" or "ItemCheck_EmitUseVisuals" or "EmitEnchantmentVisualsAt" or "DashMovement" or "GrowLivingTree" or "DungeonHalls")) &&
        !PackPrograms.Hooked(variant) ? variant : null;

    private static T Bind<T>(string name, Type direct, string invoker = null, params Type[] parameters) where T : Delegate
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var wrapper = typeof(NativeCells).GetMethod(name);
        var read = typeof(DynamicReferenceManager).GetMethod("GetValueTUnsafe", flags).MakeGenericMethod(direct ?? typeof(Delegate));
        var invoke = direct?.GetMethod("Invoke") ?? typeof(FastDelegateInvokers).GetMethod(invoker, flags).MakeGenericMethod(parameters);
        Sites.Add(wrapper, new(read, invoke, direct != null));
        var inputs = Array.ConvertAll(wrapper.GetParameters(), p => p.ParameterType);
        var adapter = new DynamicMethod(name, wrapper.ReturnType, inputs, typeof(NativeCells), true);
        var il = adapter.GetILGenerator();
        for (int i = 0; i < inputs.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
        il.Emit(OpCodes.Call, read);
        if (direct == null) il.Emit(OpCodes.Castclass, invoke.GetParameters()[^1].ParameterType);
        il.Emit(direct == null ? OpCodes.Call : OpCodes.Callvirt, invoke);
        il.Emit(OpCodes.Ret);
        return (T)adapter.CreateDelegate<T>();
    }

    internal static MethodInfo Link(MethodInfo variant, int[] cells)
    {
        var args = variant.GetParameters();
        var signature = new Type[args.Length - cells.Length];
        for (int i = 0; i < signature.Length; i++) signature[i] = args[i].ParameterType;
        var thunk = new DynamicMethod(variant.Name, variant.ReturnType, signature, variant.DeclaringType, true);
        var il = thunk.GetILGenerator();
        for (int i = 0; i < signature.Length; i++) il.Emit(OpCodes.Ldarg, (short)i);
        foreach (int value in cells) il.Emit(OpCodes.Ldc_I4, value);
        il.Emit(OpCodes.Call, variant);
        il.Emit(OpCodes.Ret);
        MonoMod.Core.Platforms.PlatformTriple.Current.Compile(thunk);
        return thunk;
    }
}
