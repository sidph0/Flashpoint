using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Audio;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;

public static class Startup
{
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Stamp, TmodFile File)> Headers = new();
    private static readonly ConstructorInvoker CreateFile = ConstructorInvoker.Create(typeof(TmodFile)
        .GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance)[0]);
    private static Task discovery;
    private static int reused;
    private static readonly Func<TmodFile, bool> Verify = typeof(TmodFile)
        .GetMethod("_VerifyHash", BindingFlags.NonPublic | BindingFlags.Instance).CreateDelegate<Func<TmodFile, bool>>();
    private static readonly ConcurrentDictionary<TmodFile, (FileStream Pin, bool Match)> Checks = new();
    private static Task verification;
    private static int checkedEarly;

    // Hold the same read-only Windows file open until tML consumes the result.
    // A different file object (Workshop, update, reload) uses tML's ordinary path.
    public static void Precheck(TmodFile file)
    {
        FileStream pin = File.OpenRead(file.path);
        try {
            bool match = Verify(file);
            if (Checks.TryAdd(file, (pin, match))) pin = null;
        }
        finally { pin?.Dispose(); }
    }

    public static bool CheckArchive(TmodFile file)
    {
        if (!Checks.TryRemove(file, out var result)) return Verify(file);
        result.Pin.Dispose();
        checkedEarly++;
        return result.Match;
    }

    public static void EndChecks()
    {
        if (discovery == null) return;
        EndDiscovery();
        if (verification == null) return;
        try { verification.GetAwaiter().GetResult(); }
        finally {
            verification = null;
            foreach (var pair in Checks.Values) pair.Pin.Dispose();
            Checks.Clear();
        }
        FastLoad.Mark($"Verified {checkedEarly} selected archives during startup");
    }

    // Reuse a Workshop snapshot only within one startup menu frame. Browser,
    // download, multiplayer and reload scans outside that frame remain live.
    [ThreadStatic] private static object workshop;
    [ThreadStatic] private static bool checking;
    public static void BeginMenu() => checking = Main.menuMode == 10002;
    public static void EndMenu() { checking = false; workshop = null; WorkshopPages.End(); }
    internal static bool CheckingWorkshop => checking && !FixedPack.Collectible();
    public static object Snapshot() => checking ? workshop : null;
    public static void Remember(object result) { if (checking) workshop = result; }

    // The game previously advanced one track per rendered frame. Keep wave bank
    // preparation on its owning thread and yield after 3 ms or 16 steps.
    public static bool AdvanceMusic(IEnumerator steps)
    {
        long start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 16; i++) {
            if (!steps.MoveNext()) return false;
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= 3) break;
        }
        return true;
    }

    public static void BeginDiscovery()
    {
        if (Main.dedServ || discovery != null) return;
        if (!FixedPack.Collectible()) FontPreparation.Start(Main.instance.Content.RootDirectory);
        StartupCache.BeginRead();
        FixedPack.PrepareEarly();
        string folder = ModLoader.ModPath;
        discovery = Task.Run(() => {
            try {
                var candidates = new List<TmodFile>();
                foreach (var path in Directory.EnumerateFiles(folder, "*.tmod")) {
                    try {
                        ReadHeader(path);
                        if (Headers.TryGetValue(path, out var entry) && ServerProfiles.RequiredAtStartup(entry.File))
                            candidates.Add(entry.File);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ArgumentException or OverflowException) {
                        // The normal scan still owns all errors, upgrades and status messages.
                    }
                }
                if (candidates.Count > 0) {
                    verification = Task.Run(() => Parallel.ForEach(candidates.OrderByDescending(f => f.Count),
                        new ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4) }, file => {
                            try { Precheck(file); }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                                // Only the selected archive is authoritative. Its ordinary check will retry.
                            }
                        }));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                FastLoad.Mark("Local header discovery deferred to tModLoader.");
            }
        });
    }

    [ThreadStatic] private static bool selecting;
    public static void BeginSelection() => selecting = !FixedPack.Collectible();

    // Only the initial selection may use the compiled file list. Browsing,
    // network requests and command-line modpack overrides keep normal discovery.
    public static string[] SelectedPaths(HashSet<string> enabled, string pack, string commandLinePack)
    {
        if (!selecting) return null;
        selecting = false;
        var paths = LocalPaths(enabled, pack, commandLinePack);
        if (paths != null) FastLoad.Mark($"Compiled discovery: {paths.Length} local archives; retaining live version, dependency, trust and hash checks");
        return paths;
    }

    private static bool localStartup;
    public static bool LocalStartup() => localStartup;
    public static bool CheckLocalPack(HashSet<string> enabled, string pack, string commandLinePack)
    {
        // Workshop notices are about the user's subscriptions, not these local
        // archives. Preserve their last-seen file until the next normal launch.
        localStartup = checking && LocalPaths(enabled, pack, commandLinePack) != null;
        return localStartup;
    }

    private static string[] LocalPaths(HashSet<string> enabled, string pack, string commandLinePack)
    {
        if (discovery?.IsCompletedSuccessfully != true || !FixedPack.Covers(enabled) ||
            !string.IsNullOrEmpty(pack) || !string.IsNullOrEmpty(commandLinePack)) return null;
        var paths = new string[enabled.Count];
        int i = 0;
        foreach (string name in enabled) {
            string path = Path.Combine(ModLoader.ModPath, name + ".tmod");
            if (!Headers.TryGetValue(path, out var entry) || entry.File.Name != name || !FixedPack.Selected(entry.File)) return null;
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != entry.Length || info.LastWriteTimeUtc != entry.Stamp) return null;
            paths[i++] = path;
        }
        return paths;
    }

    public static void ReadHeader(string path)
    {
        using var input = File.OpenRead(path);
        var file = ReadCurrent(input);
        if (file != null) Headers[path] = (input.Length, File.GetLastWriteTimeUtc(path), file);
    }

    internal static TmodFile ReadCurrent(FileStream input)
    {
        // Pin the file while checking its format. Older archive versions can be
        // upgraded by Open(), which must never run on a background worker.
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt32() != 0x444F4D54 || !Version.TryParse(reader.ReadString(), out var version) || version < new Version(0, 11)) return null;
        var file = (TmodFile)CreateFile.Invoke(input.Name, null, null);
        using (file.Open()) return file;
    }

    public static TmodFile Archive(string path)
    {
        if (Headers.TryGetValue(path, out var cached)) {
            if (discovery == null) Headers.TryRemove(path, out _);
            var info = new FileInfo(path);
            if (info.Length == cached.Length && info.LastWriteTimeUtc == cached.Stamp) {
                Interlocked.Increment(ref reused);
                return cached.File; // Open() rechecks the header; tML still verifies the full hash and trust.
            }
        }
        return (TmodFile)CreateFile.Invoke(path, null, null);
    }

    public static void EndDiscovery()
    {
        if (discovery == null) return;
        try { discovery.GetAwaiter().GetResult(); }
        catch (Exception e) when (e.GetType() == typeof(Exception)) {
            FastLoad.Mark("Malformed early header; normal discovery remains authoritative");
        }
        discovery = null;
        Headers.Clear();
        FastLoad.Mark($"Reused {reused} local archive indexes during graphics startup");
    }
}

public static class Standby
{
    private static readonly bool Enabled = Array.IndexOf(Environment.GetCommandLineArgs(), "-standby") >= 0;
    private static IntPtr window;
    private static bool sleeping;
    private static float volume;
    private static readonly string Host = HostKey(Environment.GetCommandLineArgs());
    private static string[] sources;
    private static byte[] loaded;

    internal static void Capture(TmodFile[] files)
    {
        if (Host == null || Main.dedServ) return;
        var profile = ServerProfiles.Folder;
        string configs = Path.Combine(profile ?? Program.SavePath, "ModConfigs");
        var paths = new List<string> { ModLoader.ModPath, configs, Path.Combine(configs, "Server"),
            Path.Combine(profile ?? ModLoader.ModPath, "enabled.json") };
        if (profile != null) {
            paths.Add(Path.Combine(profile, "server.json"));
            if (FixedPack.Active()) paths.Add(Path.Combine(AppContext.BaseDirectory, "FixedPacks", Path.GetFileName(profile), "pack.json"));
        }
        foreach (var file in files)
            if (!string.Equals(Path.GetDirectoryName(file.path), ModLoader.ModPath, StringComparison.OrdinalIgnoreCase)) paths.Add(file.path);
        sources = paths.ToArray();
        loaded = Stamp(sources);
    }

    // Do not reload mods in a running fixed client. Changed inputs require a new
    // process. The server's live validation still runs on every join.
    internal static byte[] Stamp(string[] paths)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        void Include(string path) {
            var info = new FileInfo(path);
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(info.FullName));
            if (!info.Exists) { hash.AppendData(new byte[] { 0 }); return; }
            hash.AppendData(BitConverter.GetBytes(info.Length));
            hash.AppendData(BitConverter.GetBytes(info.LastWriteTimeUtc.Ticks));
            if (info.Extension.Equals(".json", StringComparison.OrdinalIgnoreCase)) {
                using var stream = info.OpenRead();
                hash.AppendData(System.Security.Cryptography.SHA256.HashData(stream));
            }
        }
        try {
            foreach (var path in paths) {
                if (!Directory.Exists(path)) { Include(path); continue; }
                foreach (var file in Directory.EnumerateFiles(path, "*.tmod").Order(StringComparer.Ordinal)) Include(file);
                foreach (var file in Directory.EnumerateFiles(path, "*.json").Order(StringComparer.Ordinal)) Include(file);
            }
            return hash.GetHashAndReset();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    // Only plain menu launches are reusable. Join, build, debug, modpack and
    // server arguments must never be dropped or forwarded to another process.
    public static string HostKey(string[] args)
    {
        if (!Array.Exists(args, a => a == "-standby")) return null;
        for (int i = 1; i < args.Length; i++) {
            switch (args[i]) {
                case "-steam": case "-standby": case "-fixed": case "-auditload": break;
                case "-profile": case "-savedirectory": case "-tmlsavedirectory":
                    if (++i >= args.Length) return null;
                    break;
                default: return null;
            }
        }
        var identity = typeof(Standby).Module.ModuleVersionId + "\0" + AppContext.BaseDirectory + "\0" + string.Join('\0', args);
        return "Flashpoint." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetProp(IntPtr hwnd, string name, IntPtr value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetProp(IntPtr hwnd, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr RemoveProp(IntPtr hwnd, string name);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    public static bool TryResume()
    {
        if (Host == null) return false;
        foreach (var process in Process.GetProcessesByName("dotnet")) {
            using (process) {
                if (process.Id == Environment.ProcessId) continue;
                IntPtr handle;
                try { handle = process.MainWindowHandle; }
                catch (InvalidOperationException) { continue; } // Another process exited during enumeration.
                if (handle == IntPtr.Zero || GetProp(handle, Host) != process.Id || !IsIconic(handle)) continue;
                // Ask the sleeping client to verify its own actual paths. The new
                // process has not initialized tML's save directory or Workshop yet.
                using var reply = new EventWaitHandle(false, EventResetMode.AutoReset, Host + "." + Environment.ProcessId);
                if (!SetProp(handle, Host + ".check", Environment.ProcessId)) continue;
                if (!reply.WaitOne(1500) || GetProp(handle, Host) != process.Id || !IsIconic(handle)) continue;
                if (!ShowWindowAsync(handle, 9)) continue; // SW_RESTORE
                SetForegroundWindow(handle);
                return true;
            }
        }
        return false;
    }

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    // Leave FNA's outer event pump running so Windows can restore or close the
    // window. Never pause a live game, a connection attempt or a loading screen.
    public static bool Pause(Game game)
    {
        if (!Enabled) return false;
        bool eligible = Main.gameMenu && Main.menuMode == 0 && Main.netMode == 0 && !game.IsActive;
        if (eligible && window == IntPtr.Zero) {
            using var process = Process.GetCurrentProcess();
            window = process.MainWindowHandle;
        }
        bool minimized = eligible && IsIconic(window);
        if (minimized != sleeping) {
            if (minimized) {
                volume = SoundEffect.MasterVolume;
                SoundEffect.MasterVolume = 0;
                if (loaded != null) SetProp(window, Host, Environment.ProcessId);
            }
            else {
                if (Host != null) {
                    RemoveProp(window, Host);
                    RemoveProp(window, Host + ".check");
                }
                SoundEffect.MasterVolume = volume;
                game.ResetElapsedTime();
            }
            sleeping = minimized;
            FastLoad.Mark(sleeping ? "Standby entered" : "Standby resumed");
        }
        if (sleeping && loaded != null) {
            var requester = RemoveProp(window, Host + ".check");
            if (requester != IntPtr.Zero) {
                if (!loaded.AsSpan().SequenceEqual(Stamp(sources))) RemoveProp(window, Host);
                if (EventWaitHandle.TryOpenExisting(Host + "." + requester, out var reply)) {
                    using (reply) reply.Set();
                }
            }
        }
        return sleeping;
    }

    public static bool SkipDraw()
    {
        if (!sleeping) return false;
        Thread.Sleep(160);
        return true;
    }
}
