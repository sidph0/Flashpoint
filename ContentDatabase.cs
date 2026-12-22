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

// Prefer typed programs; constant field snapshots cover remaining literal
// overrides. Never serialize a mod object or managed pointer.
public static class ContentDatabase
{
    private readonly record struct Store(FieldInfo Field, object Value);
    private sealed record Defaults(MethodInfo Method, MethodBase Key, Store[] Stores, bool Price);
    private static readonly MethodInfo Buy = typeof(Item).GetMethod(nameof(Item.buyPrice));
    private static readonly MethodInfo Sell = typeof(Item).GetMethod(nameof(Item.sellPrice));
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, Defaults> Rows = new();
    private static int items, npcs, projectiles;
    internal static bool HasProgram(Type type) => Rows.ContainsKey(type);
    private static volatile bool active;
    // The four pinned base Texture getters have the same operation. Compile
    // their shared folder once per run of neighbouring types. Name is still a
    // virtual read on *every* call, including the second one for an item flame.
    private static volatile TextureRoute route;
    private sealed class TextureRoute
    {
        internal readonly int Thread = Environment.CurrentManagedThreadId;
        internal string Namespace, Folder, Qualifier, Name, Primary, Suffix, Alternate, Relative;
    }

    // CleanPath is called by the request and again by content source probes.
    // On Windows every other operation in its pinned body requires a dot.
    public static string CleanTexturePath(string path) =>
        active && Path.DirectorySeparatorChar == '\\' && !string.IsNullOrEmpty(path) && !path.Contains('.')
            ? path.Replace('/', '\\') : null;
    public static string TexturePath(string ns, string name)
    {
        if (!active || string.IsNullOrEmpty(ns) || string.IsNullOrEmpty(name) || name.Contains('.'))
            return string.Concat(ns, ".", name).Replace('.', '/');
        var current = route;
        if (current == null || current.Thread != Environment.CurrentManagedThreadId)
            return string.Concat(ns, ".", name).Replace('.', '/');
        if (current.Namespace != ns) {
            string folder = ns.Replace('.', '/') + "/";
            int separator = folder.AsSpan().IndexOfAny('/', ' ', ':');
            current.Namespace = ns;
            current.Folder = folder;
            current.Qualifier = folder[..separator];
            current.Name = null;
        }
        if (current.Name != name) {
            current.Name = name;
            current.Primary = current.Folder + name;
            current.Alternate = current.Relative = null;
        }
        return current.Primary;
    }

    public static string TextureVariant(string path, string suffix)
    {
        if (path == null || route is not { } current || current.Thread != Environment.CurrentManagedThreadId || !ReferenceEquals(path, current.Primary)) return path + suffix;
        if (current.Alternate == null || current.Suffix != suffix) {
            current.Suffix = suffix;
            current.Alternate = path + suffix;
            current.Relative = null;
        }
        return current.Alternate;
    }

    // A nested request or a texture override can replace the current path.
    // Reuse only an exact match. Never cache HasAsset, rejection or source
    // decisions; the live request still sees pack overrides and custom readers.
    public static bool SplitTexture(string path, ref string mod, ref string asset, char[] separators)
    {
        if (path == null || route is not { } current || current.Thread != Environment.CurrentManagedThreadId || separators is not ['/', ' ', ':']) return false;
        bool candidate = ReferenceEquals(path, current.Alternate);
        if (!candidate && !ReferenceEquals(path, current.Primary)) return false;
        mod = current.Qualifier;
        asset = candidate ? (current.Relative ??= path[(mod.Length + 1)..]) : path[(mod.Length + 1)..];
        return true;
    }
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

    // Fold only a closed integer stack. Ignore arbitrary calls, static field
    // reads, conversions with overflow checks, and branches. The two vanilla
    // price helpers use unchecked integer arithmetic in this pinned release.
    public static bool Evaluate(IList<Instruction> code, ref int offset, out int value, out bool price)
    {
        value = 0;
        price = false;
        Span<int> stack = stackalloc int[8];
        int top = 0;
        for (; offset < code.Count; offset++) {
            var op = code[offset];
            if (op.OpCode == OpCodes.Stfld) {
                if (top != 1) return false;
                value = stack[0];
                return true;
            }
            if (op.OpCode != OpCodes.Ldc_R4 && Literal(op, out int number)) {
                if (top == stack.Length) return false;
                stack[top++] = number;
            }
            else if (op.OpCode == OpCodes.Call && op.Operand is MethodReference helper && helper.DeclaringType.FullName == "Terraria.Item" &&
                helper.DeclaringType.Scope.Name == typeof(Item).Assembly.GetName().Name && helper.Name is "buyPrice" or "sellPrice" &&
                helper.Parameters.Count == 4 && top >= 4) {
                price = true;
                top -= 4;
                int coins = unchecked(stack[top] * 1000000 + stack[top+1] * 10000 + stack[top+2] * 100 + stack[top+3]);
                stack[top++] = helper.Name == "sellPrice" ? unchecked(coins * 5) : coins;
            }
            else if (top >= 2 && op.OpCode.Code is Code.Add or Code.Sub or Code.Mul) {
                int b = stack[--top];
                ref int a = ref stack[top - 1];
                a = unchecked(op.OpCode.Code == Code.Add ? a + b : op.OpCode.Code == Code.Sub ? a - b : a * b);
            }
            else return false;
        }
        return false;
    }

    internal static void Compile(ModuleDefinition mod, TmodFile file, byte[] key)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var type in mod.GetTypes()) {
            // Public literal overrides are a subset of the typed compiler's
            // straight-line stores. Don't walk or resolve those bodies twice.
            if (type.IsPublic || type.HasGenericParameters || type.IsAbstract) continue;
            var entity = EntityType(type.BaseType?.FullName);
            if (entity == null) continue;
            foreach (var method in type.Methods) {
                if (method.Name != "SetDefaults" || !method.IsVirtual || method.IsNewSlot || method.HasParameters ||
                    !method.HasBody || method.Body.HasExceptionHandlers || method.IsSynchronized) continue;
                var il = method.Body.Instructions;
                if (il.Count < 5 || il[^1].OpCode != OpCodes.Ret) continue;
                var row = new List<(int Field, int Value)>();
                int i = 0;
                bool usesPrice = false;
                for (; i + 3 < il.Count; i++) {
                    if (il[i].OpCode != OpCodes.Ldarg_0 || il[i + 1].OpCode != OpCodes.Call ||
                        il[i + 1].Operand is not MethodReference getter || getter.Name != "get_" + entity.Name ||
                        getter.DeclaringType.FullName != type.BaseType.FullName) break;
                    i += 2;
                    bool floating = il[i].OpCode == OpCodes.Ldc_R4;
                    int value;
                    if (floating) { Literal(il[i++], out value); }
                    else {
                        if (!Evaluate(il, ref i, out value, out bool price)) break;
                        usesPrice |= price;
                    }
                    if (il[i].OpCode != OpCodes.Stfld || il[i].Operand is not FieldReference dest) break;
                    var field = entity.GetField(dest.Name, BindingFlags.Public | BindingFlags.Instance);
                    if (field == null || field.IsInitOnly || field.DeclaringType.FullName != dest.DeclaringType.FullName ||
                        (floating ? field.FieldType != typeof(float) :
                            field.FieldType != typeof(int) && (field.FieldType != typeof(bool) || value is not (0 or 1)))) break;
                    if (row.Exists(x => x.Field == field.MetadataToken)) break;
                    row.Add((field.MetadataToken, value));
                }
                if (i != il.Count - 1 || row.Count == 0 || il[i-1].OpCode != OpCodes.Stfld) continue;
                writer.Write(method.MetadataToken.ToInt32());
                writer.Write(usesPrice);
                writer.Write(row.Count);
                foreach (var store in row) { writer.Write(store.Field); writer.Write(store.Value); }
            }
        }
        StartupCache.Current.Save(Forge.Slot(file) + ".defaults", stream.GetBuffer().AsSpan(0, (int)stream.Length), key);
    }

    internal static void BeginRoutes() => route = new TextureRoute();

    internal static void Bind(Assembly mod, TmodFile file, byte[] key)
    {
        if (!FixedPack.Active()) return;
        PackPrograms.Bind(mod, file, key);
        active = true;
        var data = StartupCache.Current.Read(Forge.Slot(file) + ".defaults", 8 << 20, key);
        if (data == null || data.Length == 0) return;
        using var reader = new BinaryReader(new MemoryStream(data, false));
        var module = mod.ManifestModule;
        var fields = new Dictionary<int, FieldInfo>();
        while (reader.BaseStream.Position < data.Length) {
            var method = (MethodInfo)module.ResolveMethod(reader.ReadInt32());
            Type type = method.DeclaringType;
            Type entity = EntityType(type.BaseType.FullName);
            bool price = reader.ReadBoolean();
            int count = reader.ReadInt32();
            if (method.Name != "SetDefaults" || entity == null || count <= 0 || count > (data.Length - reader.BaseStream.Position) / 8)
                throw new InvalidDataException("Invalid default snapshot");
            if (PackPrograms.HasDefaults(type)) {
                reader.BaseStream.Position += count * 8;
                continue;
            }
            var stores = new Store[count];
            for (int i = 0; i < count; i++) {
                int token = reader.ReadInt32();
                if (!fields.TryGetValue(token, out var field)) fields.Add(token, field = typeof(Entity).Module.ResolveField(token));
                int value = reader.ReadInt32();
                if (!field.IsPublic || field.IsStatic || field.IsInitOnly || !field.DeclaringType.IsAssignableFrom(entity) ||
                    field.FieldType != typeof(float) && field.FieldType != typeof(int) && (field.FieldType != typeof(bool) || value is not (0 or 1)))
                    throw new InvalidDataException("Invalid snapshot field");
                object literal = field.FieldType == typeof(float) ? (object)BitConverter.Int32BitsToSingle(value) :
                    field.FieldType == typeof(bool) ? (object)(value != 0) : value;
                stores[i] = new Store(field, literal);
            }
            Rows.TryAdd(type, new Defaults(method, MonoMod.Core.Platforms.PlatformTriple.Current.GetIdentifiable(method), stores, price));
        }
    }

    public static bool Restore(ModType mod, Entity entity)
    {
        if (!active) return false;
        if (PackPrograms.TryDefaults(mod)) return true;
        if (!Rows.TryGetValue(mod.GetType(), out var row) ||
            Detours.Contains(row.Key) || PackPrograms.EntityHooked(mod) ||
            row.Price && (Detours.Contains(Buy) || Detours.Contains(Sell))) return false;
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
        PackPrograms.Finish();
        active = false;
        route = default;
        if (Rows.IsEmpty) return;
        FastLoad.Mark($"Snapshot defaults: {Rows.Count} types; restored {items} items, {npcs} NPCs, {projectiles} projectiles");
        Rows.Clear();
        items = npcs = projectiles = 0;
    }
}
