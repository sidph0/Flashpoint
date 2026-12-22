using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

// Only metadata from the verified, pinned image is read during graphics startup.
// Resolve tokens later, in the owning mod's context after tML selects its types.
internal sealed class FactoryIndex
{
    internal readonly Dictionary<int, int> Constructors = new();
    internal readonly Dictionary<int, int> Batches = new();
    internal readonly List<(int Source, int Helper)> Defaults = new();
    internal readonly RecipePlan.Declarations Recipes;
    internal readonly Guid ModuleId;
    private MethodInfo[] methods;

    // Resolving each method token separately repeatedly walks a large declaring
    // type. Enumerate its public methods once, including optional signatures
    // without asking the runtime to resolve their return types.
    internal MethodInfo[] Methods(Type owner)
    {
        if (owner.Module.ModuleVersionId != ModuleId) throw new InvalidDataException("Factory module identity changed");
        if (methods == null) {
            var table = new MethodInfo[methodCount + 1];
            foreach (var method in owner.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                table[method.MetadataToken & 0xffffff] = method;
            methods = table;
        }
        return methods;
    }
    private readonly int methodCount;

    internal FactoryIndex(FileStream file)
    {
        file.Position = 0;
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        var metadata = pe.GetMetadataReader();
        ModuleId = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
        methodCount = metadata.MethodDefinitions.Count;
        foreach (var handle in metadata.TypeDefinitions) {
            var type = metadata.GetTypeDefinition(handle);
            if (!metadata.StringComparer.Equals(type.Namespace, "Flashpoint") || !metadata.StringComparer.Equals(type.Name, "Constructors")) continue;
            var methods = type.GetMethods();
            Constructors.EnsureCapacity(methods.Count);
            foreach (var row in methods) {
                var method = metadata.GetMethodDefinition(row);
                if ((method.Attributes & (MethodAttributes.MemberAccessMask | MethodAttributes.Static)) != (MethodAttributes.Public | MethodAttributes.Static)) continue;
                var name = metadata.GetString(method.Name);
                if (name.StartsWith("Create", StringComparison.Ordinal)) Constructors.Add(int.Parse(name.AsSpan(6)), MetadataTokens.GetRowNumber(row));
                else if (name.StartsWith("Batch", StringComparison.Ordinal)) Batches.Add(Constructors[int.Parse(name.AsSpan(5))], MetadataTokens.GetRowNumber(row));
                else if (name.StartsWith("Apply", StringComparison.Ordinal)) Defaults.Add((int.Parse(name.AsSpan(5)), MetadataTokens.GetRowNumber(row)));
            }
            break;
        }
        foreach (var row in metadata.ManifestResources) {
            var resource = metadata.GetManifestResource(row);
            if (!resource.Implementation.IsNil || !metadata.StringComparer.Equals(resource.Name, RecipePlan.Resource)) continue;
            var dir = pe.PEHeaders.CorHeader.ResourcesDirectory;
            if (!pe.PEHeaders.TryGetDirectoryOffset(dir, out int start) || resource.Offset > dir.Size - sizeof(int))
                throw new InvalidDataException("Invalid recipe section");
            file.Position = start + resource.Offset;
            using var reader = new BinaryReader(file, System.Text.Encoding.UTF8, leaveOpen: true);
            int size = reader.ReadInt32();
            if (size < 0 || size > dir.Size - resource.Offset - sizeof(int)) throw new InvalidDataException("Invalid recipe length");
            Recipes = new RecipePlan.Declarations(reader, size);
            break;
        }
    }
}
