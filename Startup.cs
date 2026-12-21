using System;
using System.Collections;
using System.Collections.Concurrent;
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

    // Reuse a Workshop snapshot only within one startup menu frame. Browser,
    // download, multiplayer and reload scans outside that frame remain live.
    [ThreadStatic] private static object workshop;
    [ThreadStatic] private static bool checking;
    public static void BeginMenu() => checking = Main.menuMode == 10002;
    public static void EndMenu() { checking = false; workshop = null; }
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
        string folder = ModLoader.ModPath;
        discovery = Task.Run(() => {
            try {
                foreach (var path in Directory.EnumerateFiles(folder, "*.tmod")) {
                    try { ReadHeader(path); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException or ArgumentException or OverflowException) {
                        // The normal scan still owns all errors, upgrades and status messages.
                    }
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
            }
            else {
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
