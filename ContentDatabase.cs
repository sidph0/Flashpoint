using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

// Only complete, branch-free overrides consisting of constant field stores.
// The loader still constructs live instances and executes globals, variants and
// every nonliteral SetDefaults. Never serialize a mod object or managed pointer.
public static class ContentDatabase
{
    private readonly record struct Store(FieldInfo Field, object Value);
    private sealed record Defaults(MethodInfo Method, Store[] Stores);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Defaults> Rows = new();
    private static int items, npcs, projectiles;
    private static volatile bool active;
    // GetDetourInfo creates a trampoline even for methods without hooks. Check
    // the pinned runtime's existing states without creating thousands of them.
    private static readonly System.Collections.IDictionary Detours = (System.Collections.IDictionary)
        typeof(DetourManager).GetField("detourStates", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
    private static readonly bool Audit = Array.IndexOf(Environment.GetCommandLineArgs(), "-auditload") >= 0;

    private static Type EntityType(string name) => name switch {
        "Terraria.ModLoader.ModItem" => typeof(Item),
        "Terraria.ModLoader.ModNPC" => typeof(NPC),
        "Terraria.ModLoader.ModProjectile" => typeof(Projectile),
        _ => null
    };

    private static bool Literal(Instruction op, out int value)
    {
        switch (op.OpCode.Code) {
            case Code.Ldc_I4: value = (int)op.Operand; return true;
            case Code.Ldc_I4_S: value = (sbyte)op.Operand; return true;
            case Code.Ldc_R4: value = BitConverter.SingleToInt32Bits((float)op.Operand); return true;
            case >= Code.Ldc_I4_M1 and <= Code.Ldc_I4_8: value = op.OpCode.Code - Code.Ldc_I4_0; return true;
            default: value = 0; return false;
        }
    }

    internal static void Compile(ModuleDefinition mod, TmodFile file, byte[] key)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var type in mod.GetTypes()) {
            var entity = EntityType(type.BaseType?.FullName);
            if (entity == null || type.HasGenericParameters || type.IsAbstract) continue;
            foreach (var method in type.Methods) {
                if (method.Name != "SetDefaults" || !method.IsVirtual || method.IsNewSlot || method.HasParameters ||
                    !method.HasBody || method.Body.HasExceptionHandlers || method.IsSynchronized) continue;
                var il = method.Body.Instructions;
                if (il.Count < 5 || il.Count % 4 != 1 || il[^1].OpCode != OpCodes.Ret) continue;
                var row = new List<(int Field, int Value)>();
                for (int i = 0; i < il.Count - 1; i += 4) {
                    if (il[i].OpCode != OpCodes.Ldarg_0 || il[i + 1].OpCode != OpCodes.Call ||
                        il[i + 1].Operand is not MethodReference getter || getter.Name != "get_" + entity.Name ||
                        getter.DeclaringType.FullName != type.BaseType.FullName || !Literal(il[i + 2], out int value) ||
                        il[i + 3].OpCode != OpCodes.Stfld || il[i + 3].Operand is not FieldReference dest) break;
                    var field = entity.GetField(dest.Name, BindingFlags.Public | BindingFlags.Instance);
                    if (field == null || field.IsInitOnly || field.DeclaringType.FullName != dest.DeclaringType.FullName ||
                        (il[i + 2].OpCode == OpCodes.Ldc_R4 ? field.FieldType != typeof(float) :
                            field.FieldType != typeof(int) && (field.FieldType != typeof(bool) || value is not (0 or 1)))) break;
                    if (row.Exists(x => x.Field == field.MetadataToken)) break;
                    row.Add((field.MetadataToken, value));
                }
                if (row.Count * 4 + 1 != il.Count) continue;
                writer.Write(method.MetadataToken.ToInt32());
                writer.Write(row.Count);
                foreach (var store in row) { writer.Write(store.Field); writer.Write(store.Value); }
            }
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".defaults", stream.GetBuffer().AsSpan(0, (int)stream.Length), key);
    }

    internal static void Bind(Assembly mod, TmodFile file, byte[] key)
    {
        if (!FixedPack.Active()) return;
        var data = StartupCache.Current.Read(Forge.Slot(file) + ".defaults", 8 << 20, key);
        if (data == null || data.Length == 0) return;
        active = true;
        using var reader = new BinaryReader(new MemoryStream(data, false));
        while (reader.BaseStream.Position < data.Length) {
            var method = (MethodInfo)mod.ManifestModule.ResolveMethod(reader.ReadInt32());
            Type type = method.DeclaringType;
            Type entity = EntityType(type.BaseType.FullName);
            int count = reader.ReadInt32();
            if (method.Name != "SetDefaults" || entity == null || count <= 0 || count > (data.Length - reader.BaseStream.Position) / 8)
                throw new InvalidDataException("Invalid default snapshot");
            var stores = new Store[count];
            for (int i = 0; i < count; i++) {
                var field = typeof(Entity).Module.ResolveField(reader.ReadInt32());
                int value = reader.ReadInt32();
                if (!field.IsPublic || field.IsStatic || !field.DeclaringType.IsAssignableFrom(entity)) throw new InvalidDataException("Invalid snapshot field");
                object literal = field.FieldType == typeof(float) ? (object)BitConverter.Int32BitsToSingle(value) :
                    field.FieldType == typeof(bool) ? (object)(value != 0) : value;
                stores[i] = new Store(field, literal);
            }
            Rows.TryAdd(type, new Defaults(method, stores));
        }
    }

    public static bool Restore(ModType mod, Entity entity)
    {
        if (!active || !Rows.TryGetValue(mod.GetType(), out var row) ||
            Detours.Contains(MonoMod.Core.Platforms.PlatformTriple.Current.GetIdentifiable(row.Method))) return false;
        if (entity is Item) items++;
        else if (entity is NPC) npcs++;
        else projectiles++;
        if (Audit) {
            row.Method.Invoke(mod, null);
            foreach (var store in row.Stores)
                if (!store.Value.Equals(store.Field.GetValue(entity))) throw new InvalidDataException($"Default snapshot differs for {mod.FullName}");
        }
        else foreach (var store in row.Stores) store.Field.SetValue(entity, store.Value);
        return true;
    }

    public static void Finish()
    {
        active = false;
        if (Rows.IsEmpty) return;
        FastLoad.Mark($"Snapshot defaults: {Rows.Count} types; restored {items} items, {npcs} NPCs, {projectiles} projectiles");
        Rows.Clear();
        items = npcs = projectiles = 0;
    }
}
