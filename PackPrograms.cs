using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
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
    private sealed record ProgramRow(MethodBase Key, Action<ModType> Apply);
    // The pinned wrappers call ModType<TEntity>.Entity, itself an auto-property.
    // Never coalesce loads if either level has been hooked.
    private sealed class Accessors
    {
        private readonly MethodBase wrapper, entity;
        internal Accessors(Type type, string property)
        {
            var platform = MonoMod.Core.Platforms.PlatformTriple.Current;
            wrapper = platform.GetIdentifiable(type.GetProperty(property).GetMethod);
            entity = platform.GetIdentifiable(type.GetProperty("Entity").GetMethod);
        }
        internal bool Hooked => Detours.Contains(wrapper) || Detours.Contains(entity);
    }
    private static readonly Accessors ItemAccess = new(typeof(ModItem), nameof(ModItem.Item)),
        NpcAccess = new(typeof(ModNPC), nameof(ModNPC.NPC)), ProjectileAccess = new(typeof(ModProjectile), nameof(ModProjectile.Projectile));
    internal static bool EntityHooked(ModType mod) => mod switch {
        ModItem => ItemAccess.Hooked, ModNPC => NpcAccess.Hooked, ModProjectile => ProjectileAccess.Hooked, _ => false
    };
    private static readonly ConcurrentDictionary<Type, ProgramRow> Static = new(), Defaults = new();
    private static readonly ConcurrentDictionary<Type, string[]> Aliases = new();
    private static int names, statics, defaults;
    internal static bool Hooked(MethodBase method) => Detours.Contains(MonoMod.Core.Platforms.PlatformTriple.Current.GetIdentifiable(method)) &&
        DetourManager.GetDetourInfo(method).IsDetoured;
    private const string Engine = "tModLoader";
    private const string Bestiary = "Terraria.ID.NPCID/Sets/NPCBestiaryDrawModifiers";
    private const string DrawOffsets = "System.Collections.Generic.Dictionary`2<System.Int32," + Bestiary + ">";

    private static bool ValueType(TypeReference type) => type.Scope?.Name switch {
        "System.Runtime" or "mscorlib" or "System.Private.CoreLib" => type.FullName is
            "System.Byte" or "System.SByte" or "System.Int16" or "System.UInt16" or "System.UInt32" or "System.Int64" or
            "System.Int32" or "System.Boolean" or "System.Single" or "System.Double" or
            "System.Nullable`1<System.Single>" or "System.Nullable`1<System.Int32>" or
            "System.Nullable`1<System.Boolean>" or "System.Nullable`1<Terraria.Audio.SoundStyle>",
        Engine => type.FullName is Bestiary or "Terraria.Audio.SoundStyle" or "Terraria.DataStructures.AnchorData" or "Terraria.DataStructures.Point16",
        "FNA" => type.FullName is "Microsoft.Xna.Framework.Color" or "Microsoft.Xna.Framework.Vector2",
        _ => false
    };

    private static bool Global(TypeReference type) => type is TypeDefinition { IsPublic: true, HasGenericParameters: false } global &&
        global.BaseType?.Scope?.Name == Engine && global.BaseType.FullName is
            "Terraria.ModLoader.GlobalItem" or "Terraria.ModLoader.GlobalNPC" or "Terraria.ModLoader.GlobalProjectile";

    private static bool Lookup(GenericInstanceMethod call) => call.DeclaringType.Scope?.Name == Engine &&
        call.DeclaringType.FullName is "Terraria.Item" or "Terraria.Projectile" or "Terraria.NPC" &&
        call.Name == "GetGlobal" + call.DeclaringType.Name && !call.HasParameters && call.GenericArguments.Count == 1 && Global(call.GenericArguments[0]);

    // Calamity and Fargo expose current prices and per-entity globals via tiny
    // public accessors. Verify their shape, but retain the live call and hooks.
    private static bool ModHelper(MethodDefinition method)
    {
        if (!method.IsPublic || !method.DeclaringType.IsPublic || method.DeclaringType.HasGenericParameters ||
            method.HasGenericParameters || !method.HasBody || method.IsSynchronized || method.Body.HasExceptionHandlers) return false;
        var ops = method.Body.Instructions;
        if (ops.Count < 2 || ops[^1].OpCode != OpCodes.Ret) return false;
        // Retain the public merge calls, including their server checks and any detours.
        if (method.IsStatic && method.Module.Assembly.Name.Name == "CalamityMod" && method.FullName is
            "System.Void CalamityMod.CalamityUtils::RegisterBlendMergeWith(Terraria.ModLoader.ModTile,System.Int32)" or
            "System.Void CalamityMod.CalamityUtils::MergeWithGeneral(System.Int32)") return true;
        if (method.IsStatic && ValueType(method.ReturnType) && method.Parameters.All(p => ValueType(p.ParameterType))) {
            // Preserve live getters and helper detours; admit only closed arithmetic
            // over parameters, primitive fields and vanilla price calculations.
            for (int i = 0; i < ops.Count - 1; i++) {
                var op = ops[i];
                if (op.OpCode.Code is >= Code.Ldarg_0 and <= Code.Ldarg_3 or >= Code.Ldc_I4_M1 and <= Code.Ldc_R8 or
                    Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Neg or Code.Conv_I4 or Code.Conv_R4) continue;
                if (op.OpCode == OpCodes.Ldsfld && op.Operand is FieldDefinition f && ValueType(f.FieldType)) continue;
                if (op.OpCode == OpCodes.Call && op.Operand is MethodReference price && price.DeclaringType.Scope?.Name == Engine &&
                    price.DeclaringType.FullName == "Terraria.Item" && price.Name is "buyPrice" or "sellPrice" && EngineApi.Public.Contains(price.FullName)) continue;
                return false;
            }
            return true;
        }
        if (ops[0].OpCode != OpCodes.Ldarg_0 || method.Parameters.Count != 1) return false;
        if (method.IsStatic)
            return ops.Count == 3 && ops[1].OpCode == OpCodes.Callvirt && ops[1].Operand is GenericInstanceMethod get &&
                Lookup(get) && get.GenericArguments[0] == method.ReturnType;
        if (!method.IsSetter || method.IsVirtual || !Global(method.DeclaringType)) return false;
        if (ops.Count == 4) return ops[1].OpCode == OpCodes.Ldarg_1 && ops[2].OpCode == OpCodes.Stfld;
        return ops.Count == 6 && ops[1].OpCode == OpCodes.Ldflda && ops[2].OpCode.Code is >= Code.Ldc_I4_0 and <= Code.Ldc_I4_7 &&
            ops[3].OpCode == OpCodes.Ldarg_1 && ops[4].OpCode == OpCodes.Call && ops[4].Operand is MethodReference bit &&
            bit.DeclaringType.Scope?.Name == Engine && bit.FullName == "System.Void Terraria.BitsByte::set_Item(System.Int32,System.Boolean)";
    }

    private static bool Helper(MethodReference call, Func<TypeReference, bool> external)
    {
        var owner = call.DeclaringType;
        string name = call.Name;
        if (call is MethodDefinition local) return ModHelper(local);
        if (name == ".ctor" && ValueType(owner)) return true;
        if (owner.Scope?.Name == "System.Collections" && owner.FullName == DrawOffsets) return name is "Add" or "set_Item";
        if (IntList(owner)) return name is ".ctor" or "Add";
        if (owner.Scope?.Name is "System.Runtime.InteropServices" or "System.Private.CoreLib" && owner.FullName == "System.Runtime.InteropServices.CollectionsMarshal" &&
            call is GenericInstanceMethod marshal && marshal.GenericArguments.Count == 1 && marshal.GenericArguments[0].MetadataType == MetadataType.Int32)
            return name is "SetCount" or "AsSpan";
        if (owner.Scope?.Name is "System.Runtime" or "System.Private.CoreLib" && owner.FullName == "System.Span`1<System.Int32>") return name == "get_Item";
        if (owner.Scope?.Name != Engine) return false;
        if (call is GenericInstanceMethod id)
            return Lookup(id) || owner.FullName == "Terraria.ModLoader.ModContent" && id.GenericArguments.Count == 1 &&
                !id.HasParameters && !id.HasThis && (id.GenericArguments[0] is TypeDefinition { IsPublic: true, HasGenericParameters: false } && name == "GetInstance" ||
                id.ReturnType.MetadataType == MetadataType.Int32 && name is ("ItemType" or "ProjectileType" or "NPCType" or "TileType" or "WallType" or "BuffType" or
                    "DustType" or "RarityType" or "MountType" or "PrefixType" or "GoreType" or "CloudType" or "TileEntityType" or "EmoteBubbleType") &&
                (id.GenericArguments[0] is TypeDefinition localType ? localType.IsPublic && !localType.HasGenericParameters : external?.Invoke(id.GenericArguments[0]) == true));
        bool setter = name.StartsWith("set_", StringComparison.Ordinal);
        return owner.FullName switch {
            "Terraria.ModLoader.ModItem" => name is "get_Item" or "get_Type",
            "Terraria.ModLoader.ModNPC" => name is "get_NPC" or "get_Type" || setter,
            "Terraria.ModLoader.ModProjectile" => name is "get_Projectile" or "get_Type" || setter,
            "Terraria.ModLoader.ModBuff" or "Terraria.ModLoader.ModSceneEffect" => name == "get_Type",
            "Terraria.ModLoader.ModBlockType" => name is "get_Type" or "set_DustType" or "set_HitSound",
            "Terraria.ModLoader.ModTile" or "Terraria.ModLoader.ModWall" => name is "AddMapEntry" or "RegisterItemDrop" || setter,
            "Terraria.ModLoader.DamageClass" => name.StartsWith("get_", StringComparison.Ordinal),
            "Terraria.Item" => setter || name is "buyPrice" or "sellPrice" or "MakeUsableWithChlorophyteExtractinator" or
                "get_DamageType" or "get_ArmorPenetration" or "get_ResearchUnlockCount" || name.StartsWith("DefaultTo", StringComparison.Ordinal),
            "Terraria.Projectile" => setter || name is "get_MaxUpdates" or "DefaultToWhip" or "DefaultToSpray",
            "Terraria.NPC" or "Terraria.Audio.SoundStyle" => setter,
            "Terraria.Main" => name == "RegisterItemAnimation",
            "Terraria.DataStructures.DrawAnimationVertical" => name == ".ctor",
            "Terraria.ObjectData.TileObjectData" => setter || name is "CopyFrom" or "addTile" or "addAlternate" or "addSubTile" or "get_Width" or "get_Height",
            _ => false
        };
    }

    // A mod may have access to engine internals which its separate factory
    // assembly does not (e.g. Projectile.set_magic). Check exact signatures.
    // This index is built once by Forge, never by the startup dispatcher.
    private static class EngineApi
    {
        internal static readonly HashSet<string> Public = Read();

        private static HashSet<string> Read()
        {
            using var engine = ModuleDefinition.ReadModule(typeof(Mod).Assembly.Location);
            var members = new HashSet<string>();
            foreach (var type in engine.Types) {
                if (!type.IsPublic) continue;
                if (type.Namespace == "Terraria.ID" || type.FullName is "Terraria.Item" or "Terraria.Projectile" or
                    "Terraria.NPC" or "Terraria.Entity" or "Terraria.Main" or "Terraria.ModLoader.DamageClass" or
                    "Terraria.ModLoader.ModItem" or "Terraria.ModLoader.ModProjectile" or "Terraria.ModLoader.ModNPC" or
                    "Terraria.ModLoader.ModSceneEffect" or "Terraria.ModLoader.ModBlockType" or "Terraria.ModLoader.ModTile" or
                    "Terraria.ModLoader.ModWall" or "Terraria.ModLoader.ModBuff" or "Terraria.Audio.SoundStyle" or
                    "Terraria.DataStructures.DrawAnimationVertical" or "Terraria.DataStructures.AnchorData" or
                    "Terraria.DataStructures.Point16" or "Terraria.ObjectData.TileObjectData") Add(type);
            }
            return members;

            void Add(TypeDefinition type) {
                foreach (var field in type.Fields) if (field.IsPublic && !field.IsLiteral) members.Add(field.FullName);
                foreach (var method in type.Methods) if (method.IsPublic) members.Add(method.FullName);
                foreach (var nested in type.NestedTypes) if (nested.IsNestedPublic) Add(nested);
            }
        }
    }

    private static bool StaticField(FieldReference field)
    {
        var owner = field.DeclaringType;
        if (owner.Scope?.Name != Engine) return false;
        if (owner.FullName == "Terraria.Main") return field.FieldType.IsArray;
        if (owner.FullName == "Terraria.DataStructures.AnchorData") return field.Name == "Empty";
        if (owner.FullName == "Terraria.Item") return field.Name is "CommonMaxStack" or "staff";
        if (owner.FullName == "Terraria.ObjectData.TileObjectData") return field.FieldType.FullName == owner.FullName;
        return owner.FullName.StartsWith("Terraria.ID.", StringComparison.Ordinal) &&
            (field.FieldType.IsArray || field.FieldType.FullName is DrawOffsets or "System.Collections.Generic.List`1<System.Int32>" || owner.Name is "SoundID" or "AmmoID");
    }

    private static bool Data(TypeReference type) => ValueType(type) ||
        type is ArrayType { IsVector: true } array && (ValueType(array.ElementType) || IntList(array.ElementType)) || IntList(type);
    private static bool IntList(TypeReference type) => type.Scope?.Name is "System.Collections" or "System.Private.CoreLib" &&
        type.FullName == "System.Collections.Generic.List`1<System.Int32>";

    private static bool DamageInstance(FieldDefinition field) => field.IsAssembly && field.IsStatic && field.Name == "Instance" &&
        field.FieldType == field.DeclaringType && field.DeclaringType.IsPublic && !field.DeclaringType.HasGenericParameters &&
        field.DeclaringType.BaseType?.Scope?.Name == Engine && field.DeclaringType.BaseType.FullName == "Terraria.ModLoader.DamageClass";

    private static TypeReference Root(TypeDefinition type)
    {
        var parent = type.BaseType;
        while (parent is TypeDefinition local && !local.HasGenericParameters) parent = local.BaseType;
        return parent;
    }

    // Copy only complete straight-line programs. Keep the CLR's typed stack,
    // including overflow, narrowing, repeated reads and chained assignments.
    private static bool Eligible(TypeDefinition type, MethodDefinition method, Func<TypeReference, bool> external)
    {
        var root = Root(type);
        if (root?.Scope?.Name != Engine || !method.HasBody || method.HasParameters || method.HasGenericParameters ||
            method.IsStatic || !method.IsPublic || !method.IsVirtual || method.IsNewSlot || method.IsSynchronized ||
            method.ReturnType.MetadataType != MetadataType.Void || method.Body.HasExceptionHandlers) return false;
        if (root.FullName is not ("Terraria.ModLoader.ModItem" or "Terraria.ModLoader.ModNPC" or "Terraria.ModLoader.ModProjectile") &&
            (method.Name != "SetStaticDefaults" || root.FullName is not ("Terraria.ModLoader.ModBuff" or "Terraria.ModLoader.ModTile" or "Terraria.ModLoader.ModWall"))) return false;
        var ops = method.Body.Instructions;
        if (ops.Count < 4 || ops[^1].OpCode != OpCodes.Ret) return false;
        foreach (var local in method.Body.Variables) if (!Data(local.VariableType) && local.VariableType.FullName != "System.Span`1<System.Int32>") return false;
        for (int i = 0; i < ops.Count - 1; i++) {
            var op = ops[i];
            bool allowed = op.OpCode.Code switch {
                Code.Ldarg_0 or Code.Dup or Code.Pop or Code.Nop or Code.Ldnull or
                >= Code.Ldc_I4_M1 and <= Code.Ldc_R8 or >= Code.Ldloc_0 and <= Code.Stloc_3 or
                Code.Ldloc_S or Code.Stloc_S or Code.Ldloca_S or Code.Ldloc or Code.Stloc or Code.Ldloca or
                Code.Add or Code.Sub or Code.Mul or Code.Div or Code.Div_Un or Code.Rem or Code.Rem_Un or
                Code.Neg or Code.And or Code.Or or Code.Xor or Code.Not or Code.Shl or Code.Shr or Code.Shr_Un or
                Code.Conv_I1 or Code.Conv_I2 or Code.Conv_I4 or Code.Conv_I8 or Code.Conv_U1 or Code.Conv_U2 or
                Code.Conv_U4 or Code.Conv_U8 or Code.Conv_R4 or Code.Conv_R8 or Code.Conv_R_Un or
                Code.Stelem_I1 or Code.Stelem_I2 or Code.Stelem_I4 or Code.Stelem_R4 or Code.Stelem_Ref or
                Code.Ldelem_I4 or Code.Ldelem_U1 or Code.Ldelem_Ref or Code.Ldelem_R4 or Code.Ldelem_U2 or Code.Ldelem_I2 or
                Code.Stind_I4 or Code.Ceq or Code.Cgt or Code.Clt or Code.Cgt_Un or Code.Clt_Un => true,
                Code.Ldsfld when op.Operand is FieldDefinition damage && DamageInstance(damage) => true,
                Code.Ldsfld or Code.Stsfld when op.Operand is FieldDefinition data => data.IsPublic && data.IsStatic && !data.IsLiteral &&
                    data.DeclaringType.IsPublic && !data.DeclaringType.HasGenericParameters && Data(data.FieldType) &&
                    (op.OpCode == OpCodes.Ldsfld || method.Name == "SetStaticDefaults" && !data.IsInitOnly),
                Code.Ldsfld => StaticField((FieldReference)op.Operand),
                Code.Ldfld or Code.Stfld when op.Operand is FieldDefinition local => local.IsPublic && !local.IsStatic &&
                    !local.IsInitOnly && Global(local.DeclaringType) && ValueType(local.FieldType),
                Code.Ldfld or Code.Stfld => op.Operand is FieldReference field && field.DeclaringType.Scope?.Name == Engine &&
                    field.DeclaringType.FullName is "Terraria.Entity" or "Terraria.Item" or "Terraria.Projectile" or "Terraria.NPC" or Bestiary,
                Code.Call or Code.Callvirt or Code.Newobj => Helper((MethodReference)op.Operand, external),
                Code.Newarr or Code.Initobj or Code.Stelem_Any or Code.Ldelem_Any => ValueType((TypeReference)op.Operand),
                _ => false
            };
            if (!allowed) return false;
            if (op.Operand is MemberReference member and not (GenericInstanceMethod or TypeReference) &&
                member.DeclaringType.Scope?.Name == Engine && !EngineApi.Public.Contains(member.FullName)) return false;
        }
        return true;
    }

    // A run ends at any read, helper, or nonliteral RHS. Keep every store in
    // order (even repeats); only the unhooked entity receiver is shared.
    private static IEnumerable<Instruction> Lower(MethodDefinition method)
    {
        var ops = method.Body.Instructions;
        string receiver = method.Name == "SetDefaults" ? Root(method.DeclaringType).FullName : null;
        string getter = receiver switch {
            "Terraria.ModLoader.ModItem" => "get_Item", "Terraria.ModLoader.ModNPC" => "get_NPC",
            "Terraria.ModLoader.ModProjectile" => "get_Projectile", _ => null
        };
        bool Receiver(int i) => i + 1 < ops.Count && ops[i].OpCode == OpCodes.Ldarg_0 && ops[i + 1].OpCode == OpCodes.Call &&
            ops[i + 1].Operand is MethodReference call && call.Name == getter && call.DeclaringType.Scope?.Name == Engine &&
            call.DeclaringType.FullName == receiver && !call.HasParameters && call.HasThis;
        for (int i = 0; i < ops.Count;) {
            if (getter == null || !Receiver(i)) { yield return ops[i++]; continue; }
            yield return ops[i++];
            yield return ops[i++];
            // Both a following literal store and the receiver stack for
            // width = height = ... can reuse this exact unhooked wrapper.
            // Leave the RHS, locals and store order untouched.
            while (true) {
                if (Receiver(i)) {
                    yield return Instruction.Create(OpCodes.Dup);
                    i += 2;
                }
                else if (Receiver(i + 2) && ops[i].OpCode.Code is >= Code.Ldc_I4_M1 and <= Code.Ldc_R8 && ops[i + 1].OpCode == OpCodes.Stfld) {
                    yield return Instruction.Create(OpCodes.Dup);
                    yield return ops[i];
                    yield return ops[i + 1];
                    i += 4;
                }
                else break;
            }
        }
    }

    // .NET 8 resolves only this exact field on the imported class. Do not bake
    // the singleton into the factory; Load/Unload can replace it at any time.
    private static MethodDefinition DamageAccessor(TypeDefinition owner, FieldDefinition field)
    {
        var code = owner.Module;
        var type = code.ImportReference(field.DeclaringType);
        var method = new MethodDefinition("Instance" + field.MetadataToken.ToInt32(),
            Mono.Cecil.MethodAttributes.Private | Mono.Cecil.MethodAttributes.Static | Mono.Cecil.MethodAttributes.HideBySig,
            new ByReferenceType(type));
        method.Parameters.Add(new ParameterDefinition(type));
        var attr = new CustomAttribute(code.ImportReference(typeof(UnsafeAccessorAttribute).GetConstructors().Single()));
        attr.ConstructorArguments.Add(new CustomAttributeArgument(code.TypeSystem.Int32, (int)UnsafeAccessorKind.StaticField));
        attr.Properties.Add(new Mono.Cecil.CustomAttributeNamedArgument(nameof(UnsafeAccessorAttribute.Name), new CustomAttributeArgument(code.TypeSystem.String, field.Name)));
        method.CustomAttributes.Add(attr);
        owner.Methods.Add(method);
        return method;
    }

    internal static void Emit(ModuleDefinition mod, TypeDefinition owner, IReadOnlyDictionary<string, string> paths = null)
    {
        var code = owner.Module;
        var accessors = new Dictionary<FieldDefinition, MethodDefinition>();
        var dependencies = new Dictionary<string, HashSet<string>>();
        // Only inspect pinned inputs. Never resolve optional assemblies through
        // the process search path, or turn a live ModContent call into an ID.
        bool External(TypeReference type) {
            if (paths == null || type is TypeSpecification || type.Scope is not AssemblyNameReference assembly ||
                !paths.TryGetValue(assembly.Name, out string path)) return false;
            if (!dependencies.TryGetValue(assembly.FullName, out var names)) {
                using var image = ModuleDefinition.ReadModule(path);
                if (image.Assembly.Name.FullName != assembly.FullName) return false;
                names = image.Types.Where(t => t.IsPublic && !t.HasGenericParameters).Select(t => t.FullName).ToHashSet();
                dependencies.Add(assembly.FullName, names);
            }
            return names.Contains(type.FullName);
        }
        foreach (var type in mod.Types) {
            if (type.IsAbstract || !type.IsPublic || type.HasGenericParameters || type.BaseType == null) continue;
            foreach (var method in type.Methods) {
                if (method.Name is not ("SetDefaults" or "SetStaticDefaults") || !Eligible(type, method, External)) continue;
                var target = new MethodDefinition("Apply" + method.MetadataToken.ToInt32(), Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, code.TypeSystem.Void);
                target.Parameters.Add(new ParameterDefinition(code.ImportReference(typeof(ModType))));
                owner.Methods.Add(target);
                var il = target.Body.GetILProcessor();
                target.Body.InitLocals = method.Body.InitLocals;
                foreach (var local in method.Body.Variables)
                    target.Body.Variables.Add(new VariableDefinition(code.ImportReference(local.VariableType)));
                var receiver = code.ImportReference(Root(type));
                VariableDefinition cached = null;
                foreach (var op in Lower(method)) {
                    switch (op.Operand) {
                        case null when op.OpCode == OpCodes.Ldarg_0:
                            if (cached != null) { il.Emit(OpCodes.Ldloc_S, cached); break; }
                            il.Emit(OpCodes.Ldarg_0);
                            il.Emit(OpCodes.Castclass, receiver);
                            if (CacheReceiver(method)) {
                                cached = new VariableDefinition(receiver);
                                target.Body.Variables.Add(cached);
                                il.Emit(OpCodes.Dup);
                                il.Emit(OpCodes.Stloc_S, cached);
                            }
                            break;
                        case null: il.Emit(op.OpCode); break;
                        case FieldDefinition field when DamageInstance(field):
                            if (!accessors.TryGetValue(field, out var accessor))
                                accessors.Add(field, accessor = DamageAccessor(owner, field));
                            il.Emit(OpCodes.Ldnull);
                            il.Emit(OpCodes.Call, accessor);
                            il.Emit(OpCodes.Ldind_Ref);
                            break;
                        case int n: il.Emit(op.OpCode, n); break;
                        case sbyte b: il.Emit(op.OpCode, b); break;
                        case long n: il.Emit(op.OpCode, n); break;
                        case float n: il.Emit(op.OpCode, n); break;
                        case double n: il.Emit(op.OpCode, n); break;
                        case VariableDefinition v: il.Emit(op.OpCode, target.Body.Variables[v.Index]); break;
                        case TypeReference t: il.Emit(op.OpCode, code.ImportReference(t)); break;
                        case FieldReference field: il.Emit(op.OpCode, code.ImportReference(field)); break;
                        case MethodReference call: il.Emit(op.OpCode, code.ImportReference(call)); break;
                        default: throw new InvalidDataException("Unexpected initialization opcode");
                    }
                }
            }
        }
    }

    // The ModType argument never changes. Cache its checked cast, not the
    // mutable entity, Type property, or an ID returned by ModContent.
    private static bool CacheReceiver(MethodDefinition method) => method.Body.Variables.Count < 256 &&
        Lower(method).Where(op => op.OpCode == OpCodes.Ldarg_0).Skip(1).Any();

    // Capture only immutable, engine-defined attribute results. Name, FullName,
    // duplicate checks and mod ownership still come from the live registration.
    internal static void Compile(TmodFile file, Type[] types, byte[] key)
    {
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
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
        var index = FixedPack.Factories(mod).Index;
        index.Recipes?.Bind(mod, valid);
        if (data != null) {
            using var reader = new BinaryReader(new MemoryStream(data, false));
            var byToken = valid.ToDictionary(t => t.MetadataToken);
            while (reader.BaseStream.Position < data.Length) {
                int token = reader.ReadInt32();
                int n = reader.ReadInt32();
                if ((uint)n > data.Length - reader.BaseStream.Position) throw new InvalidDataException("Malformed legacy names");
                var row = n == 0 ? Array.Empty<string>() : new string[n];
                for (int i = 0; i < n; i++) row[i] = reader.ReadString();
                if (byToken.TryGetValue(token, out var type)) Aliases.TryAdd(type, row);
            }
        }
        BindPrograms(mod, FactoryCompiler.Helpers(mod), valid, Audit, index);
    }

    // Audit the actual loaded programs without running any setup effect twice.
    private static bool Matches(MethodDefinition source, MethodDefinition target)
    {
        static string Scope(MemberReference member) {
            // Primitive locals and generic arguments encode an element kind, not
            // an assembly reference. Cecil may synthesize a different core scope.
            if (member is TypeReference { IsPrimitive: true } primitive) return primitive.MetadataType.ToString();
            var scope = (member as TypeReference ?? member.DeclaringType).Scope;
            return scope is ModuleDefinition module ? module.Assembly.Name.FullName : scope.ToString();
        }
        static bool Same(object a, object b) => a switch {
            GenericInstanceMethod x => b is GenericInstanceMethod y && x.FullName == y.FullName && Scope(x) == Scope(y) &&
                x.GenericArguments.Select(Scope).SequenceEqual(y.GenericArguments.Select(Scope)),
            MemberReference x => b is MemberReference y && x.FullName == y.FullName && Scope(x) == Scope(y),
            VariableDefinition x => b is VariableDefinition y && x.Index == y.Index,
            _ => Equals(a, b)
        };
        if (!Eligible(source.DeclaringType, source, t => t.Scope is AssemblyNameReference && t is not TypeSpecification)) return false;
        var root = Root(source.DeclaringType);
        bool cache = CacheReceiver(source), stored = false;
        int locals = source.Body.Variables.Count;
        if (source.Body.InitLocals != target.Body.InitLocals || target.Body.Variables.Count != locals + (cache ? 1 : 0) ||
            cache && !Same(root, target.Body.Variables[locals].VariableType)) return false;
        for (int n = 0; n < locals; n++)
            if (!Same(source.Body.Variables[n].VariableType, target.Body.Variables[n].VariableType)) return false;
        var code = target.Body.Instructions;
        int i = 0;
        bool Take(OpCode op, object operand = null) => i < code.Count && code[i].OpCode == op && Same(operand, code[i++].Operand);
        foreach (var op in Lower(source)) {
            if (op.Operand is FieldDefinition field && DamageInstance(field)) {
                if (!Take(OpCodes.Ldnull) || i >= code.Count || code[i].OpCode != OpCodes.Call ||
                    code[i++].Operand is not MethodDefinition read || read.Name != "Instance" + field.MetadataToken.ToInt32() ||
                    !read.IsStatic || read.RVA != 0 || read.Parameters.Count != 1 || !Same(field.DeclaringType, read.Parameters[0].ParameterType) ||
                    read.ReturnType is not ByReferenceType result || !Same(field.FieldType, result.ElementType) ||
                    read.CustomAttributes.Single().AttributeType.FullName != typeof(UnsafeAccessorAttribute).FullName || !Take(OpCodes.Ldind_Ref)) return false;
            }
            else if (op.OpCode == OpCodes.Ldarg_0) {
                if (stored) { if (!Take(OpCodes.Ldloc_S, target.Body.Variables[locals])) return false; continue; }
                if (!Take(OpCodes.Ldarg_0) || !Take(OpCodes.Castclass, root)) return false;
                if (cache && (!Take(OpCodes.Dup) || !Take(OpCodes.Stloc_S, target.Body.Variables[locals]))) return false;
                stored = cache;
            }
            else if (!Take(op.OpCode, op.Operand)) return false;
        }
        return i == code.Count;
    }

    private static void BindPrograms(Assembly mod, Type helpers, HashSet<Type> valid, bool audit, FactoryIndex index)
    {
        using var original = audit ? ModuleDefinition.ReadModule(mod.Location) : null;
        using var compiled = audit ? ModuleDefinition.ReadModule(helpers.Assembly.Location) : null;
        var module = mod.ManifestModule;
        var methods = index.Methods(helpers);
        foreach (var (source, helper) in index.Defaults) {
            var generated = methods[helper];
            var method = (MethodInfo)module.ResolveMethod(source);
            if (method.Name is not ("SetDefaults" or "SetStaticDefaults") || !method.IsVirtual || method.IsStatic || method.ReturnType != typeof(void))
                throw new InvalidDataException("Invalid initialization callback");
            if (!valid.Contains(method.DeclaringType)) continue;
            if (audit && !Matches((MethodDefinition)original.LookupToken(method.MetadataToken), (MethodDefinition)compiled.LookupToken(generated.MetadataToken)))
                throw new InvalidDataException($"Initialization program differs for {method.DeclaringType}.{method.Name}");
            var table = method.Name == "SetStaticDefaults" ? Static : Defaults;
            var key = MonoMod.Core.Platforms.PlatformTriple.Current.GetIdentifiable(method);
            table.TryAdd(method.DeclaringType, new ProgramRow(key, generated.CreateDelegate<Action<ModType>>()));
        }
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
        if (FixedPack.Active() && Static.TryGetValue(content.GetType(), out var row) && !Detours.Contains(row.Key)) {
            row.Apply(content);
            statics++;
        } else content.SetStaticDefaults();
    }
    internal static bool HasDefaults(Type type) => Defaults.ContainsKey(type);
    internal static bool TryDefaults(ModType content)
    {
        if (!Defaults.TryGetValue(content.GetType(), out var row) || Detours.Contains(row.Key) || EntityHooked(content)) return false;
        row.Apply(content);
        defaults++;
        return true;
    }
    internal static void Finish()
    {
        ResourcePlan.Finish();
        if (Aliases.IsEmpty && Static.IsEmpty && Defaults.IsEmpty) return;
        FastLoad.Mark($"Compiled replay: {names} registration lookups, {statics} static programs, {defaults} entity defaults");
        Static.Clear(); Defaults.Clear(); Aliases.Clear();
        names = statics = defaults = 0;
    }
}
