using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.RuntimeDetour;
using Terraria;

// Specialize only literals and the vanilla placeable prefix (live stack limit).
// Keep reset, variants, globals, mod defaults and tooltips around SetDefaultsN.
public static class ItemTemplates
{
    private const string Slot = "item-literals";
    private enum Field : byte { width, height, defense, headSlot, bodySlot, legSlot, rare, value, accessory, vanity, shoeSlot, wingSlot, waistSlot, createTile, createWall, placeStyle, Placeable }
    private readonly record struct Store(Field Field, int Value);
    private readonly record struct Slice(int Part, int Start, int Count);
    private static readonly (string Name, int? Value)[] Placement = {
        ("useStyle", 1), ("useTurn", 1), ("useAnimation", 15), ("useTime", 10), ("autoReuse", 1), ("maxStack", null), ("consumable", 1)
    };
    private static readonly byte[] Key = typeof(ItemTemplates).Module.ModuleVersionId.ToByteArray().Concat(typeof(Item).Module.ModuleVersionId.ToByteArray()).ToArray();
    private sealed record Table(Slice[] Index, Store[] Stores, int Count);
    private static Table templates;
    private static readonly MethodDetourInfo[] Parts = new MethodDetourInfo[6];
    private static int applied;

    private static int? Constant(Instruction op) => op.OpCode.Code switch {
        Code.Ldc_I4 => (int)op.Operand,
        Code.Ldc_I4_S => (sbyte)op.Operand,
        Code.Ldc_I4_M1 => -1,
        >= Code.Ldc_I4_0 and <= Code.Ldc_I4_8 => op.OpCode.Code - Code.Ldc_I4_0,
        _ => null
    };

    private static Instruction AfterPlacement(Instruction op)
    {
        foreach (var (name, value) in Placement) {
            if (op.OpCode != OpCodes.Ldarg_0 || op.Next.Next.OpCode != OpCodes.Stfld ||
                op.Next.Next.Operand is not FieldReference field || field.DeclaringType.FullName != "Terraria.Item" || field.Name != name) return null;
            if (value != null ? Constant(op.Next) != value : op.Next.OpCode != OpCodes.Ldsfld ||
                op.Next.Operand is not FieldReference limit || limit.FullName != "System.Int32 Terraria.Item::CommonMaxStack") return null;
            op = op.Next.Next.Next;
        }
        return op;
    }

    internal static void Compile(ModuleDefinition engine)
    {
        var item = engine.GetType("Terraria.Item");
        using var data = new MemoryStream();
        using var writer = new BinaryWriter(data);
        int total = 0;
        // SetDefaults(int,bool,ItemVariant) dispatches each ID to just one part.
        int[] last = { 0, 1000, 2001, 3000, 3989, Terraria.ID.ItemID.Count - 1 };
        for (int part = 1; part <= 5; part++) {
            var entry = item.Methods.Single(m => m.Name == "SetDefaults" + part).Body.Instructions[0];
            var fields = new List<Store>();
            for (int id = last[part - 1] + 1; id <= last[part]; id++) {
                fields.Clear();
                var cursor = entry;
                // Follow only forward branches and switches on the unmodified
                // integer argument. Any other control flow fails the literal test.
                while (true) {
                    if (cursor.OpCode.Code is Code.Br or Code.Br_S && cursor.Operand is Instruction next && next.Offset > cursor.Offset) {
                        cursor = next;
                        continue;
                    }
                    if (cursor.OpCode == OpCodes.Ldarg_0) {
                        if (AfterPlacement(cursor) is { } after) {
                            fields.Add(new(Field.Placeable, 0));
                            cursor = after;
                            continue;
                        }
                        if (Constant(cursor.Next) is not int value || cursor.Next.Next.OpCode != OpCodes.Stfld ||
                            cursor.Next.Next.Operand is not FieldReference member || member.DeclaringType.FullName is not ("Terraria.Item" or "Terraria.Entity") ||
                            !Enum.TryParse<Field>(member.Name, out var field) || field == Field.Placeable) break;
                        fields.Add(new(field, value));
                        cursor = cursor.Next.Next.Next;
                        continue;
                    }
                    if (cursor.OpCode != OpCodes.Ldarg_1 || Constant(cursor.Next) is not int start) break;
                    var test = cursor.Next.Next;
                    Instruction selected;
                    if (test.OpCode == OpCodes.Sub && test.Next.Operand is Instruction[] targets)
                        selected = (uint)(id - start) < targets.Length ? targets[id - start] : test.Next.Next;
                    else if (test.OpCode.Code is Code.Beq or Code.Beq_S) selected = id == start ? (Instruction)test.Operand : test.Next;
                    else if (test.OpCode.Code is Code.Bne_Un or Code.Bne_Un_S) selected = id != start ? (Instruction)test.Operand : test.Next;
                    else break;
                    if (selected.Offset <= test.Offset) break;
                    cursor = selected;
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
        Console.WriteLine($"Forge: {total} vanilla field templates");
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
        for (int i = 1; i <= 5; i++)
            Parts[i] ??= DetourManager.GetDetourInfo(typeof(Item).GetMethod("SetDefaults" + i));
        using var reader = new BinaryReader(new MemoryStream(data, false));
        var index = new Slice[Terraria.ID.ItemID.Count];
        var values = new Store[data.Length / 5];
        int pos = 0, eligible = 0;
        while (reader.BaseStream.Position < data.Length) {
            if (data.Length - reader.BaseStream.Position < 12) return;
            int part = reader.ReadInt32(), id = reader.ReadInt32(), n = reader.ReadInt32();
            if (part is < 1 or > 5 || id < 1 || id >= index.Length || index[id].Count != 0 || n is < 1 or > 32 ||
                data.Length - reader.BaseStream.Position < 5 * n) return;
            index[id] = new(part, pos, n);
            for (int i = 0; i < n; i++) {
                var field = (Field)reader.ReadByte();
                if (field > Field.Placeable) return;
                values[pos++] = new(field, reader.ReadInt32());
            }
            eligible++;
        }
        templates = new(index, values, eligible);
    }

    public static void Finish()
    {
        if (templates != null) FastLoad.Mark($"Item templates: {templates.Count} eligible, {applied} uses");
        templates = null;
    }

    public static bool Apply(Item item, int id, int part)
    {
        var table = templates;
        if (table == null || (uint)id >= table.Index.Length) return false;
        var slice = table.Index[id];
        if (slice.Count == 0 || slice.Part != part || Parts[part].IsDetoured) return false;
        foreach (var store in table.Stores.AsSpan(slice.Start, slice.Count)) {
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
                case Field.createTile: item.createTile = store.Value; break;
                case Field.createWall: item.createWall = store.Value; break;
                case Field.placeStyle: item.placeStyle = store.Value; break;
                case Field.Placeable:
                    item.useStyle = 1;
                    item.useTurn = true;
                    item.useAnimation = 15;
                    item.useTime = 10;
                    item.autoReuse = true;
                    item.maxStack = Item.CommonMaxStack;
                    item.consumable = true;
                    break;
                default: throw new InvalidDataException("Unknown template field");
            }
        }
        applied++;
        return true;
    }
}
