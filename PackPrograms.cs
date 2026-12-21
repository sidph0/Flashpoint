using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

// Programs contain calls to the same public engine helpers and references to the
// current pack's IDs. Never import arbitrary behavior from an observed trace.
public static class PackPrograms
{
    private const BindingFlags Hidden = BindingFlags.NonPublic | BindingFlags.Static;
    internal static readonly bool Audit = Environment.GetCommandLineArgs().Contains("-auditload");
    private static readonly IDictionary Detours = (IDictionary)typeof(DetourManager).GetField("detourStates", Hidden).GetValue(null);
    private sealed record ProgramRow(MethodInfo Method, Action<ModType> Apply);
    private static readonly ConcurrentDictionary<Type, ProgramRow> Static = new(), Defaults = new();
    private static readonly ConcurrentDictionary<Type, string[]> Aliases = new();
    private static int names, statics, defaults;
    private static readonly ConcurrentDictionary<Type, int> Sizes = new();
    private static readonly Type[] Roots = { typeof(ModItem), typeof(ModNPC), typeof(ModProjectile), typeof(ModBuff), typeof(ModTile), typeof(ModWall) };
    internal static bool Hooked(MethodInfo method) => Detours.Contains(MonoMod.Core.Platforms.PlatformTriple.Current.GetIdentifiable(method));
    private static bool Integer(Instruction op) => op.OpCode.Code is >= Code.Ldc_I4_M1 and <= Code.Ldc_I4;
    private static bool Call(Instruction op, string owner, string name) => op.OpCode.Code is Code.Call or Code.Callvirt &&
        op.Operand is MethodReference method && method.DeclaringType.FullName == owner && method.Name == name &&
        method.DeclaringType.Scope.Name == typeof(Mod).Assembly.GetName().Name;

    private static bool Eligible(TypeDefinition type, MethodDefinition method)
    {
        if (!method.HasBody || method.HasParameters || !method.IsVirtual || method.IsNewSlot || method.IsSynchronized || method.Body.HasExceptionHandlers) return false;
        var ops = method.Body.Instructions;
        if (ops.Count < 4 || ops[^1].OpCode.Code != Code.Ret) return false;
        string parent = type.BaseType.FullName;
        if (parent == "Terraria.ModLoader.ModItem") {
            if (ops[0].OpCode != OpCodes.Ldarg_0 || !Call(ops[1], parent, "get_Item")) return false;
            if (method.Name == "SetStaticDefaults")
                return ops.Count == 5 && Integer(ops[2]) && Call(ops[3], "Terraria.Item", "set_ResearchUnlockCount");
            if (method.Name != "SetDefaults" || ops[2].Operand is not GenericInstanceMethod id ||
                id.GenericArguments[0] is not TypeDefinition dep || !dep.IsPublic || dep.Module != type.Module) return false;
            if (ops.Count == 5) return Call(ops[2], "Terraria.ModLoader.ModContent", "WallType") && Call(ops[3], "Terraria.Item", "DefaultToPlaceableWall");
            if (!Call(ops[2], "Terraria.ModLoader.ModContent", "TileType") || !Integer(ops[3]) || !Call(ops[4], "Terraria.Item", "DefaultToPlaceableTile")) return false;
            return ops.Count == 6 || (ops.Count == 14 && ops[5].OpCode == OpCodes.Ldarg_0 && Call(ops[6], parent, "get_Item") &&
                Integer(ops[7]) && Integer(ops[8]) && Integer(ops[9]) && Integer(ops[10]) && Call(ops[11], "Terraria.Item", "sellPrice") &&
                ops[12].OpCode == OpCodes.Stfld && ops[12].Operand is FieldReference value && value.FullName == "System.Int32 Terraria.Item::value");
        }
        if (method.Name != "SetStaticDefaults" || ops.Count % 5 != 1 || parent is not ("Terraria.ModLoader.ModProjectile" or "Terraria.ModLoader.ModNPC")) return false;
        for (int i = 0; i < ops.Count - 1; i += 5) {
            if (ops[i].OpCode != OpCodes.Ldsfld || ops[i].Operand is not FieldReference f || f.DeclaringType.Scope.Name != "tModLoader" ||
                ops[i + 1].OpCode != OpCodes.Ldarg_0 || !Call(ops[i + 2], parent, "get_Type") || !Integer(ops[i + 3])) return false;
            bool npc = parent.EndsWith("NPC", StringComparison.Ordinal);
            if (f.DeclaringType.FullName == "Terraria.Main") {
                if (f.Name != (npc ? "npcFrameCount" : "projFrames")) return false;
            }
            else if (f.DeclaringType.FullName != (npc ? "Terraria.ID.NPCID/Sets" : "Terraria.ID.ProjectileID/Sets") ||
                f.Name is not ("TrailCacheLength" or "TrailingMode" or "CultistIsResistantTo")) return false;
            if (ops[i + 4].OpCode != (f.FieldType.FullName == "System.Boolean[]" ? OpCodes.Stelem_I1 : OpCodes.Stelem_I4)) return false;
        }
        return true;
    }

    internal static void Emit(ModuleDefinition mod, TypeDefinition owner)
    {
        var code = owner.Module;
        foreach (var type in mod.Types) {
            if (type.IsAbstract || !type.IsPublic || type.HasGenericParameters || type.BaseType == null) continue;
            foreach (var method in type.Methods) {
                if (method.Name is not ("SetDefaults" or "SetStaticDefaults") || !Eligible(type, method)) continue;
                var target = new MethodDefinition("Apply" + method.MetadataToken.ToInt32(), Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, code.TypeSystem.Void);
                target.Parameters.Add(new ParameterDefinition(code.ImportReference(typeof(ModType))));
                owner.Methods.Add(target);
                var il = target.Body.GetILProcessor();
                foreach (var op in method.Body.Instructions) {
                    switch (op.Operand) {
                        case null:
                            il.Emit(op.OpCode);
                            if (op.OpCode == OpCodes.Ldarg_0) il.Emit(OpCodes.Castclass, code.ImportReference(type.BaseType));
                            break;
                        case int n: il.Emit(op.OpCode, n); break;
                        case sbyte b: il.Emit(op.OpCode, b); break;
                        case FieldReference field: il.Emit(op.OpCode, code.ImportReference(field)); break;
                        case MethodReference call: il.Emit(op.OpCode, code.ImportReference(call)); break;
                        default: throw new InvalidDataException("Unexpected initialization opcode");
                    }
                }
            }
        }
    }

    // Capture only immutable, engine-defined attribute results. Name, FullName,
    // duplicate checks and mod ownership still come from the live registration.
    internal static void Compile(TmodFile file, Type[] types, byte[] key)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        foreach (var root in Roots) writer.Write(types.Count(t => !t.IsAbstract && t.IsSubclassOf(root)));
        foreach (var type in types) {
            if (type.IsAbstract || !typeof(IModType).IsAssignableFrom(type)) continue;
            var aliases = LegacyNameAttribute.GetLegacyNamesOfType(type).ToArray();
            writer.Write(type.MetadataToken);
            writer.Write(aliases.Length);
            foreach (var alias in aliases) writer.Write(alias);
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".aliases", data.ToArray(), key);
    }

    internal static void Bind(Assembly mod, TmodFile file, byte[] key)
    {
        if (!FixedPack.Active()) return;
        var data = StartupCache.Current.Read(Forge.Slot(file) + ".aliases", 4 << 20, key);
        var valid = AssemblyManager.GetLoadableTypes(mod).ToHashSet();
        if (data != null) {
            using var reader = new BinaryReader(new MemoryStream(data, false));
            foreach (var root in Roots) {
                int count = reader.ReadInt32();
                if (count > 0 && count <= valid.Count) Sizes.AddOrUpdate(root, count, (_, prior) => prior + count);
            }
            while (reader.BaseStream.Position < data.Length) {
                var type = mod.ManifestModule.ResolveType(reader.ReadInt32());
                int n = reader.ReadInt32();
                if ((uint)n > data.Length - reader.BaseStream.Position) throw new InvalidDataException("Malformed legacy names");
                var row = n == 0 ? Array.Empty<string>() : new string[n];
                for (int i = 0; i < n; i++) row[i] = reader.ReadString();
                if (valid.Contains(type)) Aliases.TryAdd(type, row);
            }
        }
        foreach (var generated in FactoryCompiler.Helpers(mod).GetMethods(BindingFlags.Static | BindingFlags.Public)) {
            if (!generated.Name.StartsWith("Apply", StringComparison.Ordinal)) continue;
            var method = (MethodInfo)mod.ManifestModule.ResolveMethod(int.Parse(generated.Name.AsSpan(5)));
            if (!valid.Contains(method.DeclaringType)) continue;
            var table = method.Name == "SetStaticDefaults" ? Static : Defaults;
            table.TryAdd(method.DeclaringType, new ProgramRow(method, generated.CreateDelegate<Action<ModType>>()));
        }
    }

    internal static void Reserve()
    {
        foreach (var pair in Sizes) {
            var dict = typeof(ModTypeLookup<>).MakeGenericType(pair.Key).GetField("dict", Hidden).GetValue(null);
            dict.GetType().GetMethod("EnsureCapacity").Invoke(dict, new object[] { pair.Value });
        }
        FastLoad.Mark($"Reserved {Sizes.Values.Sum()} lookup slots across {Sizes.Count} content types");
        Sizes.Clear();
    }

    public static string[] Legacy(Type type)
    {
        if (FixedPack.Active() && Aliases.TryGetValue(type, out var result) && !Hooked(LegacyMethod)) {
            if (Audit && !result.SequenceEqual(LegacyNameAttribute.GetLegacyNamesOfType(type))) throw new InvalidDataException("Registration replay differs");
            names++;
            return result;
        }
        return LegacyNameAttribute.GetLegacyNamesOfType(type).ToArray();
    }
    private static readonly MethodInfo LegacyMethod = typeof(LegacyNameAttribute).GetMethod(nameof(LegacyNameAttribute.GetLegacyNamesOfType));
    public static void StaticDefaults(ModType content)
    {
        if (FixedPack.Active() && Static.TryGetValue(content.GetType(), out var row) && !Hooked(row.Method)) {
            row.Apply(content);
            statics++;
        } else content.SetStaticDefaults();
    }
    internal static bool TryDefaults(ModType content)
    {
        if (!Defaults.TryGetValue(content.GetType(), out var row) || Hooked(row.Method)) return false;
        row.Apply(content);
        defaults++;
        return true;
    }
    internal static void Finish()
    {
        ResourcePlan.Finish();
        if (Aliases.IsEmpty && Static.IsEmpty && Defaults.IsEmpty) return;
        FastLoad.Mark($"Compiled replay: {names} registration lookups, {statics} static programs, {defaults} placeable defaults");
        Static.Clear(); Defaults.Clear(); Aliases.Clear();
        names = statics = defaults = 0;
    }
}
