using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

public static class FixedPack
{
    private sealed record Image(string Archive, string IL, string Native);
    private sealed record Pack(string Engine, Dictionary<string, Image> Images);
    private static readonly string Root = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "FixedPacks");
    private static readonly bool Enabled = Array.IndexOf(Environment.GetCommandLineArgs(), "-fixed") >= 0 &&
        Assembly.GetEntryAssembly() == typeof(Mod).Assembly && !Main.dedServ;
    private static Pack active;
    private static string folder;
    private static int loaded;
    public static bool Collectible() => !Enabled;
    public static bool RequireRestart(bool network)
    {
        if (active == null) return false;
        if (network) Netplay.Disconnect = true;
        string message = "Flashpoint fixed pack cannot reload mods in this process. Exit the game and run Forge -Fixed after updates, or relaunch without -fixed to sync with the server.";
        var ui = typeof(Mod).Assembly.GetType("Terraria.ModLoader.UI.Interface", true);
        var error = ui.GetField("errorMessage", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).GetValue(null);
        error.GetType().GetMethod("Show", BindingFlags.Instance | BindingFlags.NonPublic)
            .Invoke(error, new object[] { message, -1, null, "", false, false, null });
        return true;
    }

    public static void Unload(AssemblyLoadContext context)
    {
        if (context.IsCollectible) context.Unload();
    }

    private static string Hash(Stream input) => Convert.ToHexString(SHA256.HashData(input));
    private static string Engine => typeof(Mod).Module.ModuleVersionId + ":" + typeof(FixedPack).Module.ModuleVersionId + ":" + Environment.Version;
    private static string DirectoryFor(string profile) => Path.Combine(Root, "server-" + profile);
    private static string ImagePath(string dir, string name) => Path.Combine(dir, name + ".dll");

    public static void Prepare(string profile, string compiler, IReadOnlyDictionary<string, TmodFile> files)
    {
        var dir = DirectoryFor(profile);
        Directory.CreateDirectory(dir);
        string input = Directory.CreateDirectory(Path.Combine(dir, "input-" + Guid.NewGuid().ToString("N"))).FullName;
        var images = new Dictionary<string, Image>();
        try {
            foreach (var (name, file) in files) {
                using var opened = file.Open();
                byte[] bytes = file.GetModAssembly();
                File.WriteAllBytes(ImagePath(input, name), bytes);
                images.Add(name, new Image(Convert.ToHexString(file.Hash), Convert.ToHexString(SHA256.HashData(bytes)), null));
            }
            var client = Path.GetDirectoryName(typeof(Mod).Assembly.Location);
            var refs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(Path.GetDirectoryName(typeof(object).Assembly.Location), "*.dll")
                .Concat(Directory.EnumerateFiles(Path.Combine(client, "Libraries"), "*.dll", SearchOption.AllDirectories))
                .Append(typeof(Mod).Assembly.Location).Append(typeof(FixedPack).Assembly.Location)) {
                if (path.Contains("\\Native\\") || path.Contains("BuildHost") || path.EndsWith(".resources.dll")) continue;
                refs.TryAdd(Path.GetFileName(path), path);
            }
            string response = Path.Combine(input, "references.rsp");
            File.WriteAllLines(response, refs.Values.Append(Path.Combine(input, "*.dll")).Select(path => "-r:\"" + path + "\""));
            var names = files.Keys.ToArray();
            var outputs = new Image[names.Length];
            Parallel.For(0, names.Length, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i => {
                var name = names[i];
                string original = ImagePath(input, name);
                string output = original + ".r2r";
                var start = new ProcessStartInfo(compiler) { UseShellExecute = false };
                foreach (string arg in new[] { original, "@" + response, "--targetos", "windows", "--targetarch", "x64", "--parallelism", "2", "-O", "-o", output })
                    start.ArgumentList.Add(arg);
                using var job = Process.Start(start);
                job.WaitForExit();
                if (job.ExitCode != 0) throw new InvalidOperationException($"Crossgen2 failed for {name}");
                using var file = File.OpenRead(output);
                outputs[i] = images[name] with { Native = Hash(file) };
            });
            for (int i = 0; i < names.Length; i++) {
                var name = names[i];
                images[name] = outputs[i];
                File.Move(ImagePath(input, name) + ".r2r", ImagePath(dir, name), true);
            }
            var manifest = Path.Combine(input, "pack.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new Pack(Engine, images)));
            File.Move(manifest, Path.Combine(dir, "pack.json"), true);
            Console.WriteLine($"Fixed pack: {names.Length} native mod images ready");
        }
        finally { Directory.Delete(input, true); }
    }

    public static void Begin(TmodFile[] files)
    {
        if (!Enabled) return;
        var args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "-profile");
        if (index < 0 || index + 1 >= args.Length) throw new InvalidOperationException("Use -fixed with a prepared -profile.");
        folder = DirectoryFor(args[index + 1]);
        string path = Path.Combine(folder, "pack.json");
        var pack = File.Exists(path) ? JsonSerializer.Deserialize<Pack>(File.ReadAllText(path)) : null;
        if (pack?.Engine != Engine || pack.Images.Count != files.Length || files.Any(file =>
            !pack.Images.TryGetValue(file.Name, out var image) || image.Archive != Convert.ToHexString(file.Hash)))
            throw new InvalidOperationException("Fixed pack missing or changed. Close Flashpoint and run Forge with -Fixed, or start without -fixed.");
        foreach (var file in files) {
            using var image = File.OpenRead(ImagePath(folder, file.Name));
            if (Hash(image) != pack.Images[file.Name].Native) throw new InvalidDataException("Fixed image changed. Rebuild the pack.");
        }
        active = pack;
        FastLoad.Mark($"Fixed pack validated: {files.Length} archives");
    }

    public static Assembly Load(AssemblyLoadContext context, Stream code, Stream symbols)
    {
        if (active == null) return context.LoadFromStream(code, symbols);
        var image = active.Images[context.Name];
        var signature = Hash(code);
        code.Position = 0;
        if (signature != image.IL) return context.LoadFromStream(code, symbols); // Embedded library.
        string path = ImagePath(folder, context.Name);
        using var pin = File.OpenRead(path);
        if (Hash(pin) != image.Native) throw new InvalidDataException("Fixed image changed during launch");
        var assembly = context.LoadFromAssemblyPath(path);
        Interlocked.Increment(ref loaded);
        return assembly;
    }

    public static void CheckLoaded()
    {
        if (active == null) return;
        if (loaded != active.Images.Count) throw new InvalidDataException("Not all fixed-pack assemblies were loaded");
        FastLoad.Mark($"Loaded {loaded} fixed-pack mod images");
    }
}
