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

    public static void ReadHeader(string path)
    {
        // Pin the file while checking its format. Older archive versions can be
        // upgraded by Open(), which must never run on a background worker.
        using var input = File.OpenRead(path);
        using var reader = new BinaryReader(input);
        if (reader.ReadUInt32() != 0x444F4D54 || !Version.TryParse(reader.ReadString(), out var version) || version < new Version(0, 11)) return;
        var file = (TmodFile)CreateFile.Invoke(path, null, null);
        using (file.Open())
            Headers[path] = (input.Length, File.GetLastWriteTimeUtc(path), file);
    }

    public static TmodFile Archive(string path)
    {
        if (Headers.TryRemove(path, out var cached)) {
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
                if (Host != null) SetProp(window, Host, Environment.ProcessId);
            }
            else {
                if (Host != null) RemoveProp(window, Host);
                SoundEffect.MasterVolume = volume;
                game.ResetElapsedTime();
            }
            sleeping = minimized;
            FastLoad.Mark(sleeping ? "Standby entered" : "Standby resumed");
        }
        return sleeping;
    }

    public static bool SkipDraw()
    {
        if (!sleeping) return false;
        Thread.Sleep(80);
        return true;
    }
}
