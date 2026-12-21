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
        code.Write(output);
    }

    internal static void Bind(Assembly mod, List<Type> types)
    {
        if (types.Count == 0) return;
        using var input = FixedPack.OpenFactories(mod);
        if (input == null) return;
        var factory = AssemblyLoadContext.GetLoadContext(mod).LoadFromStream(input).GetType("Flashpoint.Constructors", true);
        foreach (var type in types) {
            if (!type.IsPublic) continue;
            var create = factory.GetMethod("Create" + type.MetadataToken, BindingFlags.Public | BindingFlags.Static);
            if (create?.ReturnType != type) throw new InvalidDataException("Factory type does not match mod");
            Registrar.Bind(type, create.CreateDelegate<Func<ILoadable>>());
        }
    }
}
