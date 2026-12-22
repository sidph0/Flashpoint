using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using MonoMod.RuntimeDetour;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

// This release scans raw IL for 0x8d (newarr) before it can install a pool.
// Include operand bytes as well as opcodes, exactly as its live scanner does.
internal static class DiscoveryIndex
{
    internal const string Name = "TempestHighFPSAndPerformance";
    private static readonly Guid Version = new("4eab4274-e65d-47e8-bcca-b88d1232f847");
    private const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly ConditionalWeakTable<Type[], Type[]> Candidates = new();
    private static readonly MethodInfo Query = typeof(AssemblyManager).GetMethod(nameof(AssemblyManager.GetLoadableTypes), new[] { typeof(Assembly) });
    private static MethodInfo inspect;
    private static readonly MethodInfo ModName = typeof(Mod).GetProperty(nameof(Mod.Name)).GetMethod;

    internal static bool Unavailable(Exception ex) => ex is TypeLoadException or ReflectionTypeLoadException or
        System.IO.FileNotFoundException or System.IO.FileLoadException or MissingMemberException or NotSupportedException;

    // The assembly scan passes requireBoth:true: the same method must contain
    // tokens resolving to both VertexPositionColorTexture and Int16. Reject
    // impossible pairs without resolving any (potentially optional) dependency.
    private static bool Pair(ReadOnlySpan<byte> il)
    {
        int first = 0;
        while (il.Length > 5) {
            int offset = il[..^5].IndexOf((byte)0x8d);
            if (offset < 0) break;
            il = il[(offset + 1)..];
            int token = BinaryPrimitives.ReadInt32LittleEndian(il);
            if ((token & 0xffffff) == 0 || token >> 24 is not (1 or 2 or 0x1b)) continue;
            if (first != 0 && first != token) return true;
            first = token;
        }
        return false;
    }

    private static bool Possible(Type type)
    {
        if (type.IsInterface || type.ContainsGenericParameters) return false;
        try {
            foreach (var method in type.GetMethods(Declared)) {
                if (method.IsAbstract || method.ContainsGenericParameters || method.ReturnType != typeof(void)) continue;
                var bytes = method.GetMethodBody()?.GetILAsByteArray();
                if (Pair(bytes)) return true;
            }
            return false;
        }
        catch (Exception ex) when (Unavailable(ex)) {
            // Optional references may become available after Forge runs.
            return true;
        }
    }

    internal static byte[] Compile(Type[] types)
    {
        var data = new byte[types.Length * sizeof(int)];
        for (int i = 0; i < types.Length; i++) {
            int token = types[i].MetadataToken;
            BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(i * sizeof(int)), Possible(types[i]) ? token : -token);
        }
        return data;
    }

    internal static Type[] Filter(Type[] types, byte[] data)
    {
        if (data == null || data.Length != types.Length * sizeof(int)) return types;
        var matches = new List<Type>();
        for (int i = 0; i < types.Length; i++) {
            int token = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(i * sizeof(int)));
            if (token == types[i].MetadataToken) matches.Add(types[i]);
            else if (token != -types[i].MetadataToken) return types;
        }
        return matches.ToArray();
    }

    internal static void Bind(TmodFile file, Type[] types, byte[] key)
    {
        var data = StartupCache.Current.Read(Forge.Slot(file) + ".discovery", types.Length * sizeof(int), key);
        if (data != null) Candidates.AddOrUpdate(types, Filter(types, data));
    }

    internal static ILHook Install()
    {
        if (!FixedPack.Active() || !ModLoader.TryGetMod(Name, out var tempest) || tempest.Code.ManifestModule.ModuleVersionId != Version) return null;
        TempestRegistration.Start(tempest.Code);
        if (!PackPrograms.Hooked(Query)) TempestPlan.Start(tempest.Code);
        var owner = tempest.Code.GetType(Name + ".SmartRamGovernorSystem", true);
        var scan = owner.GetMethod("ScanAndPatchModLohAllocations", Declared);
        inspect = owner.GetMethod("TryInspectAndPatchMethod", Declared);
        if (PackPrograms.Hooked(scan) || PackPrograms.Hooked(inspect)) return null;
        return new ILHook(scan, il => {
            var cursor = new ILCursor(il);
            if (il.Body.Variables.Count > 4 && il.Body.Variables[4].VariableType.FullName == typeof(Mod).FullName &&
                cursor.TryGotoNext(MoveType.After, op => op.MatchCall(typeof(AssemblyManager), nameof(AssemblyManager.GetLoadableTypes)))) {
                // Keep the original query and exception handling. Restrict only
                // the scanner's private enumeration, never the engine's type list.
                cursor.Emit(OpCodes.Ldloc, il.Body.Variables[4]);
                cursor.EmitDelegate<Func<Type[], Mod, Type[]>>(Select);
            }
        });
    }

    private static Type[] Select(Type[] live, Mod mod)
    {
        if (live == null || !Candidates.TryGetValue(live, out var result) || PackPrograms.Hooked(Query) ||
            PackPrograms.Hooked(inspect) || PackPrograms.Hooked(ModName) ||
            mod.GetType().GetProperty(nameof(Mod.Name)).DeclaringType != typeof(Mod)) return live;
        if (LoadProfile.Audit) {
            int index = 0;
            foreach (var type in live) {
                if (index < result.Length && result[index] == type) index++;
                else if (Possible(type)) throw new InvalidOperationException("Missing allocation candidate: " + type.FullName);
            }
            if (index != result.Length) throw new InvalidOperationException("Changed discovery order");
        }
        return result;
    }
}
