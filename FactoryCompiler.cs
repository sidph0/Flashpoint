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
    internal static void Write(string source, string output)
    {
        using var mod = ModuleDefinition.ReadModule(source);
        using var code = ModuleDefinition.CreateModule("Flashpoint." + mod.Mvid.ToString("N"), ModuleKind.Dll);
        var owner = new TypeDefinition("Flashpoint", "Constructors", Mono.Cecil.TypeAttributes.Public |
            Mono.Cecil.TypeAttributes.Abstract | Mono.Cecil.TypeAttributes.Sealed, code.TypeSystem.Object);
        code.Types.Add(owner);
        foreach (var t in mod.GetTypes()) {
            if (!t.IsPublic || t.IsAbstract || t.IsValueType || t.HasGenericParameters) continue;
            var ctor = t.Methods.FirstOrDefault(m => m.IsConstructor && !m.IsStatic && m.IsPublic && !m.HasParameters);
            if (ctor == null) continue;
            // A typed constructor has no dependence on gameplay state until called.
            var factory = new MethodDefinition("Create" + t.MetadataToken.ToInt32(),
                Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, code.ImportReference(t));
            var il = factory.Body.GetILProcessor();
            il.Emit(OpCodes.Newobj, code.ImportReference(ctor));
            il.Emit(OpCodes.Ret);
            owner.Methods.Add(factory);
        }
        PackPrograms.Emit(mod, owner);
        RecipePlan.Emit(mod, owner);
        code.Write(output);
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Assembly, Type> Factories = new();
    internal static Type Helpers(Assembly mod) => Factories.GetValue(mod, static assembly => {
        using var input = FixedPack.OpenFactories(assembly);
        // Loading by validated, pinned path lets CoreCLR map the ReadyToRun image.
        return AssemblyLoadContext.GetLoadContext(assembly).LoadFromAssemblyPath(input.Name).GetType("Flashpoint.Constructors", true);
    });

    internal static void Bind(Assembly mod, List<Type> types)
    {
        if (types.Count == 0) return;
        BindFactories(Helpers(mod), types);
    }

    // Named reflection scans the entire generated method table for every type.
    // Index names once; resolving every return type would load optional dependencies.
    internal static void BindFactories(Type factory, List<Type> types)
    {
        var constructors = new Dictionary<int, MethodInfo>(types.Count);
        foreach (var method in factory.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)) {
            if (method.Name.StartsWith("Create", StringComparison.Ordinal))
                constructors.Add(int.Parse(method.Name.AsSpan(6)), method);
        }
        foreach (var type in types) {
            if (!type.IsPublic) continue;
            if (!constructors.TryGetValue(type.MetadataToken, out var create) || create.ReturnType != type)
                throw new InvalidDataException("Factory type does not match mod");
            Registrar.Bind(type, create.CreateDelegate<Func<ILoadable>>());
        }
    }
}
