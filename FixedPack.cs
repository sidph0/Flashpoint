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
    private sealed record Image(string Archive, long Length, string Native, string Factories, string Closure);
    private sealed record Pack(string Engine, Dictionary<string, Image> Images, string Compiler);
    private static readonly string Root = Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "FixedPacks");
    // The launcher adds -nofixed when the pack could not be prepared.
    private static readonly bool Requested = Array.IndexOf(Environment.GetCommandLineArgs(), "-fixed") >= 0 &&
        Array.IndexOf(Environment.GetCommandLineArgs(), "-nofixed") < 0 &&
        Assembly.GetEntryAssembly() == typeof(Mod).Assembly;
    // Logging hooks run this static constructor before Program.SetSavePath.
    // Reading Main there would freeze its save paths at vanilla Terraria's.
    private static bool Enabled => Requested && !Main.dedServ;
    private static Pack active;
    private static string folder;
    private static int loaded;
    // Dedicated marker: an empty embedded library is not the primary mod DLL.
    private static readonly byte[] Native = new byte[0];
    public static bool Collectible() => !Enabled;
    public static bool Active() => active != null;
    public static ReLogic.Content.AssetRequestMode SplashTextureMode(ReLogic.Content.AssetRequestMode requested)
    {
        if (!Enabled || requested != ReLogic.Content.AssetRequestMode.ImmediateLoad) return requested;
        // Readers marshal graphics work back to the main thread. Limit pending
        // files while it is still inside LoadTextures, before Draw can pump them.
        // Drain finished transfers before a full queue forces a synchronous load.
        int pending = Main.Assets.PendingAssets;
        if (pending >= 48) Main.Assets.TransferCompletedAssets();
        return pending < 64 || Main.Assets.PendingAssets < 64 ? ReLogic.Content.AssetRequestMode.AsyncLoad : requested;
    }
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
    private static string DirectoryFor(string profile)
    {
        if (profile.Length is 0 or > 48 || !profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Invalid fixed pack profile.");
        return Path.Combine(Root, "server-" + profile);
    }
    private static string ImagePath(string dir, string name) => Path.Combine(dir, name + ".dll");

    private static bool Matches(string path, string expected)
    {
        if (!File.Exists(path)) return false;
        using var file = File.OpenRead(path);
        return Hash(file) == expected;
    }

    // This only decides whether Forge is needed. ReadPack and tML still verify
    // native images, archive integrity and trust before executing mod code.
    public static bool IsCurrent(string profile, string mods, string[] enabled)
    {
        string dir = DirectoryFor(profile);
        string manifest = Path.Combine(dir, "pack.json");
        if (!File.Exists(manifest)) return false;
        Pack pack;
        try { pack = JsonSerializer.Deserialize<Pack>(File.ReadAllBytes(manifest)); }
        catch (JsonException) { return false; }
        if (pack?.Engine != Engine || pack.Images?.Count != enabled.Length) return false;
        Span<byte> hash = stackalloc byte[20];
        foreach (var name in enabled) {
            if (!pack.Images.TryGetValue(name, out var image) || image == null) return false;
            string path = ImagePath(dir, name);
            if (!File.Exists(path) || !File.Exists(path + ".factories")) return false;
            using var archive = File.OpenRead(Path.Combine(mods, name + ".tmod"));
            using var reader = new BinaryReader(archive);
            if (reader.ReadUInt32() != 0x444F4D54) throw new InvalidDataException($"Invalid mod archive: {name}");
            reader.ReadString(); // tML version, followed by the embedded archive hash
            archive.ReadExactly(hash);
            if (image.Archive != Convert.ToHexString(hash)) return false;
        }
        return true;
    }

    public static void Prepare(string profile, string compiler, IReadOnlyDictionary<string, TmodFile> files)
    {
        var dir = DirectoryFor(profile);
        Directory.CreateDirectory(dir);
        using var compilerFile = File.OpenRead(compiler);
        string tool = Hash(compilerFile);
        string destination = Path.Combine(dir, "pack.json");
        Pack previous = null;
        if (File.Exists(destination)) {
            try { previous = JsonSerializer.Deserialize<Pack>(File.ReadAllText(destination)); }
            catch (JsonException) { Console.WriteLine("Forge: rebuilding unreadable native manifest"); }
        }
        var rebuild = new HashSet<string>(StringComparer.Ordinal);
        string input = Directory.CreateDirectory(Path.Combine(dir, "input-" + Guid.NewGuid().ToString("N"))).FullName;
        var images = new Dictionary<string, Image>();
        try {
            foreach (var (name, file) in files) {
                string archive = Convert.ToHexString(file.Hash);
                string closure = Convert.ToHexString(Forge.Key(file));
                string path = ImagePath(dir, name);
                if (previous?.Engine == Engine && previous.Compiler == tool && previous.Images != null &&
                    previous.Images.TryGetValue(name, out var old) && old?.Archive == archive && old.Closure == closure &&
                    Matches(path, old.Native) && Matches(path + ".factories", old.Factories)) {
                    images.Add(name, old);
                    continue;
                }
                rebuild.Add(name);
                using var opened = file.Open();
                byte[] bytes = file.GetModAssembly();
                File.WriteAllBytes(ImagePath(input, name), bytes);
                images.Add(name, new Image(archive, bytes.LongLength, null, null, closure));
            }
            if (rebuild.Count == 0 && previous?.Images.Count == images.Count) {
                Console.WriteLine($"Fixed pack: {images.Count} native mod images ready, 0 rebuilt, {images.Count} reused");
                return;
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
            var references = files.Keys.ToDictionary(name => name, name => ImagePath(rebuild.Contains(name) ? input : dir, name));
            File.WriteAllLines(response, refs.Values.Concat(references.Values).Select(path => "-r:\"" + path + "\""));
            void Compile(string source) {
                var start = new ProcessStartInfo(compiler) { UseShellExecute = false };
                foreach (string arg in new[] { source, "@" + response, "--targetos", "windows", "--targetarch", "x64", "--parallelism", "2", "-O", "-o", source + ".r2r" })
                    start.ArgumentList.Add(arg);
                using var job = Process.Start(start);
                job.WaitForExit();
                if (job.ExitCode != 0) throw new InvalidOperationException($"Crossgen2 failed for {source}");
            }
            // Keep generated helpers separate from mod references.
            string helpers = Directory.CreateDirectory(Path.Combine(input, "helpers")).FullName;
            var names = rebuild.ToArray();
            var outputs = new Image[names.Length];
            Parallel.For(0, names.Length, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i => {
                var name = names[i];
                string original = ImagePath(input, name);
                Compile(original);
                using var file = File.OpenRead(original + ".r2r");
                string factories = ImagePath(helpers, name);
                FactoryCompiler.WritePack(original, factories, references);
                Compile(factories);
                using var built = File.OpenRead(factories + ".r2r");
                outputs[i] = images[name] with { Native = Hash(file), Factories = Hash(built) };
            });
            for (int i = 0; i < names.Length; i++) {
                var name = names[i];
                images[name] = outputs[i];
                File.Move(ImagePath(input, name) + ".r2r", ImagePath(dir, name), true);
                File.Move(ImagePath(helpers, name) + ".r2r", ImagePath(dir, name) + ".factories", true);
            }
            var manifest = Path.Combine(input, "pack.json");
            File.WriteAllText(manifest, JsonSerializer.Serialize(new Pack(Engine, images, tool)));
            File.Move(manifest, destination, true);
            Console.WriteLine($"Fixed pack: {images.Count} native mod images ready, {names.Length} rebuilt, {images.Count - names.Length} reused");
        }
        finally { Directory.Delete(input, true); }
    }

    private sealed class Prepared : IDisposable
    {
        internal readonly Pack Pack;
        internal readonly Dictionary<string, FileStream> Handles = new(StringComparer.OrdinalIgnoreCase);
        internal Prepared(Pack pack) => Pack = pack;
        internal readonly Dictionary<string, (FileStream Pin, FactoryIndex Index)> Helpers = new();
        internal void IndexHelpers()
        {
            foreach (var (name, image) in Pack.Images) {
                var file = File.OpenRead(ImagePath(folder, name) + ".factories");
                try {
                    if (Hash(file) != image.Factories) throw new InvalidDataException("Changed registration assembly");
                    Helpers.Add(name, (file, new FactoryIndex(file)));
                }
                catch { file.Dispose(); throw; }
            }
        }
        public void Dispose()
        {
            foreach (var pin in Handles.Values) pin.Dispose();
            Handles.Clear();
            foreach (var row in Helpers.Values) row.Pin.Dispose();
            Helpers.Clear();
        }
    }
    private static Task<Prepared> prepared;
    private static Prepared pinned;
    public static void PrepareEarly()
    {
        if (Enabled && prepared == null) prepared = Task.Run(ReadPack);
    }

    private static Prepared ReadPack()
    {
        var args = Environment.GetCommandLineArgs();
        int index = Array.IndexOf(args, "-profile");
        if (index < 0 || index + 1 >= args.Length) throw new InvalidOperationException("Use -fixed with a prepared -profile.");
        folder = DirectoryFor(args[index + 1]);
        string path = Path.Combine(folder, "pack.json");
        var pack = File.Exists(path) ? JsonSerializer.Deserialize<Pack>(File.ReadAllText(path)) : null;
        if (pack?.Engine != Engine) throw new InvalidOperationException("Fixed pack missing or changed. Run Forge -Fixed again.");
        var result = new Prepared(pack);
        try {
            // Read and pin in the splash window, before loading any executable
            // code. The selected archive set is still checked on the loader thread.
            foreach (var (name, image) in pack.Images) {
                if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || result.Handles.ContainsKey(name))
                    throw new InvalidDataException("Invalid fixed pack name");
                var pin = File.OpenRead(ImagePath(folder, name));
                result.Handles.Add(name, pin);
                if (Hash(pin) != image.Native) throw new InvalidDataException("Fixed image changed. Rebuild the pack.");
            }
            result.IndexHelpers();
            if (pack.Images.ContainsKey("CalamityMod")) CalamityPlan.PrepareEngineStates();
            if (pack.Images.ContainsKey("CalamityMod") || pack.Images.ContainsKey("FargowiltasSouls")) NativeCells.Prepare();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static bool Covers(HashSet<string> enabled) => prepared?.IsCompletedSuccessfully == true &&
        enabled.Count > 0 && enabled.SetEquals(prepared.Result.Pack.Images.Keys);

    internal static bool Selected(TmodFile file)
    {
        var task = prepared;
        return task?.IsCompletedSuccessfully == true && task.Result.Pack.Images.TryGetValue(file.Name, out var image) &&
            image.Archive == Convert.ToHexString(file.Hash);
    }

    public static void Begin(TmodFile[] files)
    {
        if (!Enabled) return;
        var staged = Interlocked.Exchange(ref prepared, null)?.GetAwaiter().GetResult() ?? ReadPack();
        var pack = staged.Pack;
        if (pack.Images.Count != files.Length || files.Any(file =>
            !pack.Images.TryGetValue(file.Name, out var image) || image.Archive != Convert.ToHexString(file.Hash))) {
            staged.Dispose();
            throw new InvalidOperationException("Fixed pack missing or changed. Close Flashpoint and run Forge with -Fixed, or start without -fixed.");
        }
        pinned = staged;
        active = pack;
        FastLoad.Mark($"Fixed pack validated: {files.Length} archives");
    }

    internal static (FileStream Pin, FactoryIndex Index) Factories(Assembly mod) =>
        pinned.Helpers[AssemblyLoadContext.GetLoadContext(mod).Name];

    public static void ReleasePins()
    {
        var pending = Interlocked.Exchange(ref prepared, null);
        if (pending != null) _ = pending.ContinueWith(job => job.Result.Dispose(), TaskContinuationOptions.OnlyOnRanToCompletion);
        Interlocked.Exchange(ref pinned, null)?.Dispose();
    }

    // These substitutions apply only to the mod's primary DLL. Embedded libraries
    // still use tML's byte streams and remain available to its metadata resolver.
    public static byte[] Primary(TmodFile file) => active == null || Debugger.IsAttached || Program.LaunchParameters.ContainsKey("-dumpasm")
        ? file.GetModAssembly() : Native;
    public static byte[] Symbols(TmodFile file) => active == null || Debugger.IsAttached || Program.LaunchParameters.ContainsKey("-dumpasm")
        ? file.GetModPdb() : null;

    public static Assembly Load(AssemblyLoadContext context, Stream code, Stream symbols, byte[] bytes)
    {
        if (active == null || !ReferenceEquals(bytes, Native)) return context.LoadFromStream(code, symbols);
        var assembly = context.LoadFromAssemblyPath(pinned.Handles[context.Name].Name);
        Interlocked.Increment(ref loaded);
        return assembly;
    }

    public static long CodeSize(byte[] code, AssemblyLoadContext context) => ReferenceEquals(code, Native) && active != null
        ? active.Images[context.Name].Length : code.LongLength;

    public static void CheckLoaded()
    {
        if (active == null) return;
        ReleasePins();
        if (Debugger.IsAttached || Program.LaunchParameters.ContainsKey("-dumpasm")) return;
        if (loaded != active.Images.Count) throw new InvalidDataException("Not all fixed-pack assemblies were loaded");
        FastLoad.Mark($"Loaded {loaded} fixed-pack mod images");
    }
}
