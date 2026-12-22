using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Terraria;
using Terraria.ModLoader;

public static class RecipePlan
{
    // The pinned factory carries declarations, never numeric mod IDs or live recipes.
    // Only complete, straight-line CreateRecipe(...).Add...().Register() chains qualify.
    internal const string Resource = "Flashpoint.Recipes";
    private enum Kind : byte { Create, Item, ModItem, Tile, ModTile, Group, NamedGroup, GroupField, Condition, Disable, Sort, Register }
    private readonly record struct Step(Kind Op, int Value = 0, int Stack = 0, object Target = null);
    private sealed record Program(MethodInfo Method, Step[] Steps);
    private static readonly ConcurrentDictionary<Type, Program> Programs = new();
    private static int applied;

    private static bool Number(Instruction op, out int value)
    {
        value = op.OpCode.Code switch {
            Code.Ldc_I4 => (int)op.Operand,
            Code.Ldc_I4_S => (sbyte)op.Operand,
            _ => op.OpCode.Code - Code.Ldc_I4_0
        };
        return op.OpCode.Code is >= Code.Ldc_I4_M1 and <= Code.Ldc_I4;
    }

    private static bool Lower(MethodDefinition method, List<Step> steps)
    {
        if (!method.HasBody || !method.IsPublic || !method.IsVirtual || method.IsNewSlot || method.HasOverrides ||
            method.IsSynchronized || method.HasParameters || method.HasGenericParameters || method.Body.HasExceptionHandlers ||
            method.ReturnType.MetadataType != MetadataType.Void) return false;
        var code = method.Body.Instructions;
        if (code.Count < 6 || code[^1].OpCode.Code != Code.Ret) return false;
        int i = 0;
        while (i < code.Count - 1) {
            if (i + 4 >= code.Count || code[i++].OpCode.Code != Code.Ldarg_0 || !Number(code[i++], out int amount) ||
                code[i].OpCode.Code != Code.Call || code[i++].Operand is not MethodReference create ||
                create.DeclaringType.Scope.Name != "tModLoader" || create.FullName != "Terraria.Recipe Terraria.ModLoader.ModItem::CreateRecipe(System.Int32)") return false;
            steps.Add(new(Kind.Create, amount));
            while (true) {
                int start = i;
                while (i < code.Count && code[i].OpCode.Code != Code.Callvirt && i - start < 3) i++;
                int args = i - start;
                if (args > 2 || i >= code.Count || code[i++].Operand is not MethodReference call || !call.HasThis ||
                    call.DeclaringType.Scope.Name != "tModLoader" || call.DeclaringType.FullName != "Terraria.Recipe" ||
                    call.ReturnType.FullName != "Terraria.Recipe" || call.Parameters.Count != args) return false;
                var first = code[start];
                int count = 0;
                if (args == 2 && (call.Parameters[1].ParameterType.MetadataType != MetadataType.Int32 || !Number(code[start + 1], out count))) return false;
                if (call is GenericInstanceMethod generic) {
                    if (generic.GenericArguments.Count != 1 || generic.GenericArguments[0] is not TypeDefinition type ||
                        type.Module != method.Module || type.HasGenericParameters) return false;
                    if (call.Name == "AddIngredient" && args == 1 && call.Parameters[0].ParameterType.MetadataType == MetadataType.Int32 && Number(first, out count))
                        steps.Add(new(Kind.ModItem, generic.MetadataToken.ToInt32(), count, type));
                    else if (call.Name == "AddTile" && args == 0) steps.Add(new(Kind.ModTile, generic.MetadataToken.ToInt32(), 0, type));
                    else return false;
                }
                else if (args == 0 && call.Name == "Register") {
                    if (i >= code.Count || code[i++].OpCode.Code != Code.Pop) return false;
                    steps.Add(new(Kind.Register));
                    break;
                }
                else if (args == 0 && call.Name == "DisableDecraft") steps.Add(new(Kind.Disable));
                else if (args > 0 && call.Parameters[0].ParameterType.MetadataType == MetadataType.Int32 && Number(first, out int id)) {
                    if (args == 2 && call.Name == "AddIngredient") steps.Add(new(Kind.Item, id, count));
                    else if (args == 2 && call.Name == "AddRecipeGroup") steps.Add(new(Kind.Group, id, count));
                    else if (args == 1 && call.Name == "AddTile") steps.Add(new(Kind.Tile, id));
                    else if (args == 1 && call.Name == "SortBeforeFirstRecipesOf") steps.Add(new(Kind.Sort, id));
                    else return false;
                }
                else if (args == 2 && call.Name == "AddRecipeGroup" && call.Parameters[0].ParameterType.MetadataType == MetadataType.String && first.OpCode.Code == Code.Ldstr)
                    steps.Add(new(Kind.NamedGroup, 0, count, first.Operand));
                else if (args > 0 && first.OpCode.Code == Code.Ldsfld && first.Operand is FieldReference field &&
                    call.Parameters[0].ParameterType.FullName == field.FieldType.FullName) {
                    bool engine = field.DeclaringType.Scope.Name == "tModLoader";
                    if (engine && args == 1 && call.Name == "AddCondition" && field.DeclaringType.FullName == "Terraria.Condition" && field.FieldType.FullName == "Terraria.Condition")
                        steps.Add(new(Kind.Condition, field.MetadataToken.ToInt32()));
                    else if (args == 2 && call.Name == "AddRecipeGroup" && field.FieldType.MetadataType == MetadataType.Int32) {
                        if (engine && field.DeclaringType.FullName == "Terraria.ID.RecipeGroupID")
                            steps.Add(new(Kind.GroupField, field.MetadataToken.ToInt32(), count));
                        else if (field is FieldDefinition slot && slot.IsStatic && slot.Module == method.Module &&
                            (slot.IsPublic || slot.IsAssembly) && !slot.DeclaringType.HasGenericParameters)
                            steps.Add(new(Kind.GroupField, slot.MetadataToken.ToInt32(), count, slot.DeclaringType));
                        else return false;
                    }
                    else return false;
                }
                else return false;
            }
        }
        return i == code.Count - 1;
    }

    internal static void Emit(ModuleDefinition mod, TypeDefinition owner)
    {
        var steps = new List<Step>();
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var type in mod.Types) {
            if (!type.IsPublic || type.IsAbstract || type.HasGenericParameters || type.BaseType?.FullName != "Terraria.ModLoader.ModItem" ||
                type.BaseType.Scope.Name != "tModLoader") continue;
            foreach (var method in type.Methods) {
                if (method.Name != "AddRecipes") continue;
                steps.Clear();
                if (!Lower(method, steps)) continue;
                writer.Write(type.MetadataToken.ToInt32());
                writer.Write(method.MetadataToken.ToInt32());
                writer.Write7BitEncodedInt(steps.Count);
                foreach (var step in steps) {
                    writer.Write((byte)step.Op);
                    writer.Write7BitEncodedInt(step.Value);
                    writer.Write7BitEncodedInt(step.Stack);
                    if (step.Target is string name) writer.Write(name);
                    else if (step.Target is TypeDefinition dep) writer.Write(dep.MetadataToken.ToInt32());
                    else if (step.Op == Kind.GroupField) writer.Write(0);
                }
            }
        }
        if (stream.Length != 0) owner.Module.Resources.Add(new EmbeddedResource(Resource, Mono.Cecil.ManifestResourceAttributes.Private, stream.ToArray()));
    }

    internal sealed class Declarations
    {
        private readonly List<(int Type, int Method, Step[] Steps, int[] Owners)> rows = new();

        internal Declarations(BinaryReader reader, int length)
        {
            long end = reader.BaseStream.Position + length;
            while (reader.BaseStream.Position < end) {
                int type = reader.ReadInt32(), method = reader.ReadInt32();
                var steps = new Step[reader.Read7BitEncodedInt()];
                List<int> owners = null;
                for (int i = 0; i < steps.Length; i++) {
                    Kind op = (Kind)reader.ReadByte();
                    int id = reader.Read7BitEncodedInt(), count = reader.Read7BitEncodedInt();
                    string name = op == Kind.NamedGroup ? reader.ReadString() : null;
                    if (op is Kind.GroupField or Kind.ModItem or Kind.ModTile) {
                        int owner = reader.ReadInt32();
                        if (owner != 0) (owners ??= new()).Add(owner);
                    }
                    steps[i] = new(op, id, count, name);
                }
                rows.Add((type, method, steps, owners?.ToArray()));
            }
            if (reader.BaseStream.Position != end) throw new InvalidDataException("Recipe section crossed resource boundary");
        }

        internal void Bind(Assembly mod, HashSet<Type> valid)
        {
            var module = mod.ManifestModule;
            var types = new HashSet<int>(valid.Count);
            foreach (var type in valid) if (type.Module == module) types.Add(type.MetadataToken);
            var calls = new Dictionary<int, Delegate>();
            foreach (var (type, token, steps, owners) in rows) {
                if (!types.Contains(type) || (owners != null && !types.IsSupersetOf(owners))) continue;
                for (int i = 0; i < steps.Length; i++) {
                    var step = steps[i];
                    if (step.Op is Kind.GroupField or Kind.Condition)
                        steps[i] = step with { Target = module.ResolveField(step.Value) };
                    else if (step.Op is Kind.ModItem or Kind.ModTile) {
                        if (!calls.TryGetValue(step.Value, out var invoke)) {
                            var method = (MethodInfo)module.ResolveMethod(step.Value);
                            invoke = step.Op == Kind.ModItem ? method.CreateDelegate<Func<Recipe, int, Recipe>>() : method.CreateDelegate<Func<Recipe, Recipe>>();
                            calls.Add(step.Value, invoke);
                        }
                        steps[i] = step with { Target = invoke };
                    }
                }
                var callback = (MethodInfo)module.ResolveMethod(token);
                Programs.TryAdd(callback.DeclaringType, new(callback, steps));
            }
        }
    }

    public static bool UseVanillaDeclarations() => FixedPack.Active() && !GlobalPlan.Control &&
        !PackPrograms.Hooked(((Action)Recipe.SetupRecipes).Method);

    // Enter at the loader's original callback, preserving CurrentMod, aggregation,
    // registration order, engine validation and mod-supplied recipe detours.
    public static void AddRecipes(ModItem item)
    {
        if (!Programs.TryGetValue(item.GetType(), out var program) || PackPrograms.Hooked(program.Method)) {
            item.AddRecipes();
            return;
        }
        Recipe recipe = null;
        foreach (var step in program.Steps) {
            recipe = step.Op switch {
                Kind.Create => item.CreateRecipe(step.Value),
                Kind.Item => recipe.AddIngredient(step.Value, step.Stack),
                Kind.ModItem => ((Func<Recipe, int, Recipe>)step.Target)(recipe, step.Stack),
                Kind.Tile => recipe.AddTile(step.Value),
                Kind.ModTile => ((Func<Recipe, Recipe>)step.Target)(recipe),
                Kind.Group => recipe.AddRecipeGroup(step.Value, step.Stack),
                Kind.NamedGroup => recipe.AddRecipeGroup((string)step.Target, step.Stack),
                Kind.GroupField => recipe.AddRecipeGroup((int)((FieldInfo)step.Target).GetValue(null), step.Stack),
                Kind.Condition => recipe.AddCondition((Condition)((FieldInfo)step.Target).GetValue(null)),
                Kind.Disable => recipe.DisableDecraft(),
                Kind.Sort => recipe.SortBeforeFirstRecipesOf(step.Value),
                Kind.Register => recipe.Register(),
                _ => throw new InvalidDataException("Unknown recipe operation")
            };
        }
        applied++;
    }

    internal static void Clear()
    {
        if (Programs.IsEmpty) return;
        FastLoad.Mark($"Recipe declarations: {applied}/{Programs.Count} callbacks replayed");
        Programs.Clear();
        applied = 0;
    }

    // Verify every output against this run's recipe order and current disable flags.
    public static int[][] Build()
    {
        var output = new int[Recipe.numRecipes];
        for (int i = 0; i < output.Length; i++) {
            var r = Main.recipe[i];
            output[i] = r.DecraftDisabled || r.Disabled ? -1 : r.createItem.type;
        }
        return Compile(output, ItemLoader.ItemCount, StartupCache.Current);
    }

    public static int[][] Compile(int[] outputs, int itemCount, StartupCache cache)
    {
        int capacity = checked((itemCount + outputs.Length + 1) * sizeof(int));
        byte[] data = cache?.Read("recipe-index", capacity);
        if (data != null && Restore(data, outputs, itemCount) is { } restored) {
            FastLoad.Mark($"Snapshot recipes: restored {outputs.Length} slots");
            return restored;
        }
        var counts = new int[itemCount];
        foreach (int type in outputs) if (type != -1) counts[type]++;
        var result = new int[itemCount][];
        for (int i = 0; i < counts.Length; i++) result[i] = counts[i] == 0 ? Array.Empty<int>() : new int[counts[i]];
        for (int i = outputs.Length - 1; i >= 0; i--) {
            int type = outputs[i];
            if (type != -1) result[type][--counts[type]] = i;
        }
        if (cache != null) {
            using var stream = new MemoryStream(capacity);
            using var writer = new BinaryWriter(stream);
            writer.Write(outputs.Length);
            foreach (var group in result) {
                writer.Write(group.Length);
                stream.Write(MemoryMarshal.AsBytes(group.AsSpan()));
            }
            cache.Save("recipe-index", stream.GetBuffer().AsSpan(0, (int)stream.Length));
        }
        FastLoad.Mark($"Snapshot recipes: rebuilt {outputs.Length} slots");
        return result;
    }

    private static int[][] Restore(byte[] data, int[] outputs, int itemCount)
    {
        if (data.Length % sizeof(int) != 0) return null;
        var raw = MemoryMarshal.Cast<byte, int>(data);
        if (raw.Length < itemCount + 1 || raw[0] != outputs.Length) return null;
        int total = 0, pos = 1;
        foreach (int id in outputs) if (id != -1) total++;
        if (raw.Length != itemCount + total + 1) return null;
        var result = new int[itemCount][];
        for (int id = 0; id < itemCount; id++) {
            int n = raw[pos++];
            if ((uint)n > total) return null;
            var slots = raw.Slice(pos, n);
            int last = -1;
            foreach (int index in slots) {
                if (index <= last || index >= outputs.Length || outputs[index] != id) return null;
                last = index;
            }
            result[id] = slots.ToArray();
            pos += n;
            total -= n;
        }
        return total == 0 ? result : null;
    }
}
