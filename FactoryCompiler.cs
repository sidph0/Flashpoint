using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Terraria.ModLoader;

// The generated assembly is local to the pinned pack, not an extra tML mod.
// Each module has its own reference context, so identical type names in two
// packs never alias. User code runs only in tML's original ordered callback.
internal static class FactoryCompiler
{
    internal static void Write(string source, string output) => WritePack(source, output, null);

    internal static void WritePack(string source, string output, IReadOnlyDictionary<string, string> references)
    {
        using var mod = ModuleDefinition.ReadModule(source);
        using var code = ModuleDefinition.CreateModule("Flashpoint." + mod.Mvid.ToString("N"), ModuleKind.Dll);
        var owner = new TypeDefinition("Flashpoint", "Constructors", Mono.Cecil.TypeAttributes.Public |
            Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, code.TypeSystem.Object);
        code.Types.Add(owner);
        const Mono.Cecil.MethodAttributes exported = Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static;
        var begin = code.ImportReference(typeof(Registrar.Batch).GetMethod(nameof(Registrar.Batch.Begin)));
        var add = code.ImportReference(typeof(Registrar.Batch).GetMethod(nameof(Registrar.Batch.Add)));
        // Do not resolve optional dependencies here. Namespace-local proposals
        // limit the impact of holes; only a complete live match can execute one.
        var constructors = mod.GetTypes().Where(t => t.IsPublic && !t.IsAbstract && !t.IsValueType && !t.HasGenericParameters)
            .Select(t => t.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.IsPublic && !m.HasParameters))
            .Where(m => m != null).GroupBy(m => m.DeclaringType.Namespace);
        foreach (var space in constructors)
        foreach (var group in space.OrderBy(m => m.DeclaringType.FullName, StringComparer.InvariantCulture).Chunk(24)) {
            ILProcessor block = null;
            if (group.Length > 1) {
                var method = new MethodDefinition("Batch" + group[0].DeclaringType.MetadataToken.ToInt32(), exported, code.TypeSystem.Void);
                method.Parameters.Add(new ParameterDefinition(begin.DeclaringType));
                block = method.Body.GetILProcessor();
            }
            foreach (var ctor in group) {
                var t = ctor.DeclaringType;
                var target = code.ImportReference(ctor);
                var factory = new MethodDefinition("Create" + t.MetadataToken.ToInt32(), exported, target.DeclaringType);
                var il = factory.Body.GetILProcessor();
                il.Emit(OpCodes.Newobj, target);
                il.Emit(OpCodes.Ret);
                owner.Methods.Add(factory);
                if (block == null) continue;
                var next = Instruction.Create(OpCodes.Nop);
                block.Emit(OpCodes.Ldarg_0);
                block.Emit(OpCodes.Call, begin);
                block.Emit(OpCodes.Brfalse_S, next);
                block.Emit(OpCodes.Ldarg_0);
                block.Emit(OpCodes.Newobj, target);
                block.Emit(OpCodes.Call, add);
                block.Append(next);
            }
            // The preceding Create rows identify every newobj in this block.
            if (block != null) {
                block.Emit(OpCodes.Ret);
                owner.Methods.Add(block.Body.Method);
            }
        }
        PackPrograms.Emit(mod, owner, references);
        RecipePlan.Emit(mod, owner);
        code.Write(output);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, Type> Factories = new();
    internal static Type Helpers(Assembly mod) => Factories.GetValue(mod, static assembly => {
        var (pin, index) = FixedPack.Factories(assembly);
        var loaded = AssemblyLoadContext.GetLoadContext(assembly).LoadFromAssemblyPath(pin.Name);
        if (loaded.ManifestModule.ModuleVersionId != index.ModuleId) throw new InvalidDataException("Factory module identity changed");
        return loaded.GetType("Flashpoint.Constructors", true);
    });

    internal static void Bind(Assembly mod, List<Type> types)
    {
        if (types.Count == 0) return;
        BindFactories(Helpers(mod), types, FixedPack.Factories(mod).Index);
    }

    internal static void BindFactories(Type factory, List<Type> types, FactoryIndex index)
    {
        var methods = index.Methods(factory);
        foreach (var type in types) {
            if (!type.IsPublic) continue;
            if (!index.Constructors.TryGetValue(type.MetadataToken, out int row) || methods[row] is not { } create || create.ReturnType != type)
                throw new InvalidDataException("Factory type does not match mod");
            Registrar.BindFactory(type, create, index.Batches.TryGetValue(row, out int end) ? methods[end] : null);
        }
    }
}
