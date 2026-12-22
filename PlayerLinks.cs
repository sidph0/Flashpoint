using System;
using System.Reflection;
using System.Reflection.Emit;
using Terraria;
using Code = Mono.Cecil.Cil.Code;

// Player.Update states after SubworldLibrary, then Fargo. No subworld object or
// configuration value survives a call. Match the exact live members and opcodes.
public static class PlayerLinks
{
    private static readonly Guid Subworld = new("27fb62bf-b7e3-4596-b5fd-21a6bdd72dba");
    private static readonly Guid Souls = new("060d5ccf-8791-4a07-92d3-4294d3a036d3");
    private static FieldInfo current;
    private static MethodInfo normal, gravity;
    private static Func<object> getCurrent;
    private static Func<object, bool> getNormal;
    private static Func<object, Entity, float> getGravity;
    private static Func<Player, bool> canFall;

    public static object Current() => getCurrent();
    public static bool Normal(object world) => getNormal(world);
    public static float Gravity(object world, Entity player) => getGravity(world, player);
    public static bool Fallthrough(Player player) => canFall(player);

    internal static bool Match(string name, Mono.Cecil.Cil.OpCode op, MemberInfo actual) => actual != null && name switch {
        nameof(Current) => op.Code == Code.Ldsfld && actual == current,
        nameof(Normal) => op.Code == Code.Callvirt && actual == normal,
        nameof(Gravity) => op.Code == Code.Callvirt && actual == gravity,
        nameof(Fallthrough) => op.Code == Code.Call && actual == canFall?.Method,
        _ => false
    };

    internal static void Bind(Assembly assembly)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
        var version = assembly.ManifestModule.ModuleVersionId;
        if (version == Souls) {
            canFall = assembly.GetType("FargowiltasSouls.ILEditUtils_Souls", true).GetMethod("CanFallthrough", flags)
                .CreateDelegate<Func<Player, bool>>();
        }
        if (version != Subworld) return;
        current = assembly.GetType("SubworldLibrary.SubworldSystem", true).GetField("current", flags);
        var world = current.FieldType;
        normal = world.GetMethod("get_NormalUpdates", Type.EmptyTypes);
        gravity = world.GetMethod("GetGravity", new[] { typeof(Entity) });
        var getter = new DynamicMethod("CurrentWorld", typeof(object), Type.EmptyTypes, world, true);
        var il = getter.GetILGenerator();
        il.Emit(OpCodes.Ldsfld, current);
        il.Emit(OpCodes.Ret);
        getCurrent = getter.CreateDelegate<Func<object>>();
        getNormal = Virtual<Func<object, bool>>(normal, new[] { typeof(object) });
        getGravity = Virtual<Func<object, Entity, float>>(gravity, new[] { typeof(object), typeof(Entity) });
    }

    private static T Virtual<T>(MethodInfo method, Type[] args) where T : Delegate
    {
        var adapter = new DynamicMethod(method.Name, method.ReturnType, args, method.DeclaringType, true);
        var il = adapter.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Castclass, method.DeclaringType);
        if (args.Length > 1) il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Callvirt, method);
        il.Emit(OpCodes.Ret);
        return adapter.CreateDelegate<T>();
    }
}
