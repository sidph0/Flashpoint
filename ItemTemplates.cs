using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.RuntimeDetour;
using Terraria;

// Specialize only constant field stores. The game's reset, variant, global item,
// mod default and tooltip logic still surrounds the original SetDefaultsN call.
public static class ItemTemplates
{
    private const string Slot = "item-literals";
    private enum Field : byte { width, height, defense, headSlot, bodySlot, legSlot, rare, value, accessory, vanity, shoeSlot, wingSlot, waistSlot }
    private readonly record struct Store(Field Field, int Value);
    private static readonly byte[] Key = typeof(ItemTemplates).Module.ModuleVersionId.ToByteArray().Concat(typeof(Item).Module.ModuleVersionId.ToByteArray()).ToArray();
    private static Dictionary<int, Store[]> templates;
    private static int applied;

    private static int? Constant(Instruction op) => op.OpCode.Code switch {
        Code.Ldc_I4 => (int)op.Operand,
        Code.Ldc_I4_S => (sbyte)op.Operand,
        Code.Ldc_I4_M1 => -1,
        >= Code.Ldc_I4_0 and <= Code.Ldc_I4_8 => op.OpCode.Code - Code.Ldc_I4_0,
        _ => null
    };

    internal static void Compile(ModuleDefinition engine)
    {
        var item = engine.GetType("Terraria.Item");
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        int total = 0;
        for (int part = 1; part <= 5; part++) {
            var entry = item.Methods.Single(m => m.Name == "SetDefaults" + part).Body.Instructions[0];
            var fields = new List<Store>();
            for (int id = 1; id < Terraria.ID.ItemID.Count; id++) {
                fields.Clear();
                var cursor = entry;
                // Follow only forward branches and switches on the unmodified
                // integer argument. Any other control flow fails the literal test.
                while (true) {
                    if (cursor.OpCode.Code is Code.Br or Code.Br_S && cursor.Operand is Instruction next && next.Offset > cursor.Offset) {
                        cursor = next;
                        continue;
                    }
                    if (cursor.OpCode != OpCodes.Ldarg_1 || Constant(cursor.Next) is not int start ||
                        cursor.Next.Next.OpCode != OpCodes.Sub || cursor.Next.Next.Next.Operand is not Instruction[] targets) break;
                    var jump = cursor.Next.Next.Next;
                    var selected = (uint)(id - start) < targets.Length ? targets[id - start] : jump.Next;
                    if (selected.Offset <= jump.Offset) break;
                    cursor = selected;
                }
                while (cursor.OpCode == OpCodes.Ldarg_0 && Constant(cursor.Next) is int value &&
                    cursor.Next.Next.OpCode == OpCodes.Stfld && cursor.Next.Next.Operand is FieldReference member &&
                    member.DeclaringType.FullName is "Terraria.Item" or "Terraria.Entity" &&
                    Enum.TryParse<Field>(member.Name, out var field)) {
                    fields.Add(new Store(field, value));
                    cursor = cursor.Next.Next.Next;
                }
                if (cursor.OpCode != OpCodes.Ret || fields.Count is 0 or > 32) continue;
                writer.Write(part);
                writer.Write(id);
                writer.Write(fields.Count);
                foreach (var store in fields) { writer.Write((byte)store.Field); writer.Write(store.Value); }
                total++;
            }
        }
        StartupCache.Current.Save(Slot, data.GetBuffer().AsSpan(0, (int)data.Length), Key);
        Console.WriteLine($"Forge: {total} constant-only vanilla default templates");
    }

    public static void Begin()
    {
        if (!FixedPack.Active()) return;
        Load();
    }

    public static void Load()
    {
        applied = 0;
        templates = null;
        var data = StartupCache.Current?.Read(Slot, 1 << 20, Key);
        if (data == null) return;
        var blocked = new bool[6];
        for (int i = 1; i <= 5; i++)
            blocked[i] = DetourManager.GetDetourInfo(typeof(Item).GetMethod("SetDefaults" + i)).IsDetoured;
        using var reader = new BinaryReader(new MemoryStream(data, false));
        templates = new();
        while (reader.BaseStream.Position < data.Length) {
            int part = reader.ReadInt32(), id = reader.ReadInt32(), n = reader.ReadInt32();
            if (part is < 1 or > 5 || id is < 1 or > 65535 || n is < 1 or > 32) throw new InvalidDataException("Invalid item template");
            var stores = new Store[n];
            for (int i = 0; i < n; i++) stores[i] = new((Field)reader.ReadByte(), reader.ReadInt32());
            if (!blocked[part]) templates.Add((part << 16) | id, stores);
        }
    }

    public static void Finish()
    {
        if (templates != null) FastLoad.Mark($"Item templates: {templates.Count} eligible, {applied} uses");
        templates = null;
    }

    public static bool Apply(Item item, int id, int part)
    {
        if (templates == null || (uint)id > ushort.MaxValue || !templates.TryGetValue((part << 16) | id, out var stores)) return false;
        foreach (var store in stores) {
            switch (store.Field) {
                case Field.width: item.width = store.Value; break;
                case Field.height: item.height = store.Value; break;
                case Field.defense: item.defense = store.Value; break;
                case Field.headSlot: item.headSlot = store.Value; break;
                case Field.bodySlot: item.bodySlot = store.Value; break;
                case Field.legSlot: item.legSlot = store.Value; break;
                case Field.rare: item.rare = store.Value; break;
                case Field.value: item.value = store.Value; break;
                case Field.accessory: item.accessory = store.Value != 0; break;
                case Field.vanity: item.vanity = store.Value != 0; break;
                case Field.shoeSlot: item.shoeSlot = store.Value; break;
                case Field.wingSlot: item.wingSlot = store.Value; break;
                case Field.waistSlot: item.waistSlot = store.Value; break;
                default: throw new InvalidDataException("Unknown template field");
            }
        }
        applied++;
        return true;
    }
}
