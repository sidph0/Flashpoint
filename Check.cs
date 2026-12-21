using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;
using System.Threading.Tasks;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

static class Check
{
    sealed class Selection : PreJITFilter
    {
        public readonly List<int> Methods = new();
        public override bool ShouldJIT(MemberInfo member)
        {
            if (member is MethodBase method) Methods.Add(method.MetadataToken);
            return base.ShouldJIT(member);
        }
    }

    static Assembly ReadMod(string file)
    {
        var archive = (TmodFile)Activator.CreateInstance(typeof(TmodFile), BindingFlags.NonPublic | BindingFlags.Instance,
            null, new object[] { file, null, null }, null);
        using var opened = archive.Open();
        Console.WriteLine($"Testing {archive.Name} {archive.Version}");
        using var dll = new MemoryStream(archive.GetBytes(archive.Name + ".dll"), writable: false);
        return new AssemblyLoadContext(archive.Name, isCollectible: true).LoadFromStream(dll);
    }

    static async Task Main(string[] args)
    {
        var loader = typeof(AssemblyManager).Assembly;
        if (!String.Equals(loader.Location, Path.Combine(args[0], "tModLoader.dll"), StringComparison.OrdinalIgnoreCase))
            throw new Exception($"Wrong assembly: {loader.Location}");
        Console.WriteLine(loader.Location);
        foreach (var type in new[] { typeof(ModContent), typeof(Terraria.Program) })
            foreach (var method in type.GetMethods(BindingFlags.Static | BindingFlags.NonPublic))
                if (method.Name is "Load" or "LoadModContent" or "ForceLoadThread")
                    RuntimeHelpers.PrepareMethod(method.MethodHandle);

        var assemblies = new[] { args.Length == 2 ? ReadMod(args[1]) : typeof(Mono.Cecil.ModuleDefinition).Assembly };
        var selection = new Selection();
        var timer = Stopwatch.StartNew();
        await AssemblyManager.JITAssembliesAsync(assemblies, selection, CancellationToken.None);
        Console.WriteLine($"First pass: {timer.Elapsed.TotalMilliseconds:F1} ms; {selection.Methods.Count} candidates");
        if (selection.Methods.Count < (args.Length == 2 ? 1 : 1000)) throw new Exception("Missing assembly methods");
        Console.WriteLine("Selection=" + string.Join(',', selection.Methods));

        var filter = new PreJITFilter();
        var times = new double[5];
        long before = GC.GetTotalAllocatedBytes(true);
        for (int i = 0; i < times.Length; ++i) {
            timer.Restart();
            await AssemblyManager.JITAssembliesAsync(assemblies, filter, CancellationToken.None);
            times[i] = timer.Elapsed.TotalMilliseconds;
        }
        long bytes = (GC.GetTotalAllocatedBytes(true) - before) / times.Length;
        Array.Sort(times);
        Console.WriteLine($"Warm median: {times[2]:F1} ms; process allocations/pass: {bytes:N0} bytes");

        try {
            await AssemblyManager.JITAssembliesAsync(assemblies, filter, new CancellationToken(true));
            throw new Exception("Pre-cancelled load was not cancelled");
        }
        catch (OperationCanceledException) { }

        if (loader.GetReferencedAssemblies().Any(a => a.Name == "FastLoad")) {
            var run = Assembly.Load("FastLoad").GetType("FastLoad").GetMethod("Prepare")
                .CreateDelegate<Func<MethodBase[], Action<MethodBase>, CancellationToken, Task>>();
            var candidates = typeof(Mono.Cecil.ModuleDefinition).Assembly.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.Instance))
                .Take(257).ToArray();
            foreach (int count in new[] { 0, 1, 7, 8, 9, 257 }) {
                var methods = candidates[..count];
                var visits = new int[count];
                await run(methods, m => Interlocked.Increment(ref visits[Array.IndexOf(methods, m)]), CancellationToken.None);
                if (visits.Any(n => n != 1)) throw new Exception("Skipped or repeated method");
            }
            Console.WriteLine("Batch boundaries and exactly-once delivery passed");
        }
    }
}
