using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Text.Json;

static class ForgeMain
{
    static string Enabled(string profile)
    {
        if (profile.Length is 0 or > 48 || !profile.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Invalid profile name");
        return Path.Combine(AppContext.BaseDirectory, "Profiles", "server-" + profile, "enabled.json");
    }

    static int Main(string[] args)
    {
        if (args.FirstOrDefault() == "--ensure") {
            if (!args.Contains("-fixed") || args.Contains("-server")) return 0;
            try { Ensure(args); }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or
                ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {
                Console.Error.WriteLine("Flashpoint: " + e.Message);
                return 1;
            }
            return 0;
        }
        bool sync = args.Length == 4 && args[3] == "--sync-enabled";
        if (!sync && args.Length is not (2 or 3)) throw new ArgumentException("Expected a profile alias and local mod directory");
        string mods = Path.GetFullPath(args[1]);
        string enabled = Enabled(args[0]);
        string compiler = args.Length >= 3 ? Path.GetFullPath(args[2]) : null;
        if (!sync) {
            Forge.Build(mods, enabled, args[0], compiler);
            return 0;
        }
        // Build from a stable copy. A missing dependency or compiler error must
        // not replace the last working profile with a partial update.
        Directory.CreateDirectory(Path.GetDirectoryName(enabled));
        string pending = enabled + "." + Guid.NewGuid().ToString("N");
        try {
            File.Copy(Path.Combine(mods, "enabled.json"), pending);
            ReadNames(pending);
            Forge.Build(mods, pending, args[0], compiler);
            File.Move(pending, enabled, true);
        }
        finally { File.Delete(pending); }
        return 0;
    }

    static string[] ReadNames(string path)
    {
        var names = JsonSerializer.Deserialize<string[]>(File.ReadAllText(path));
        if (names == null || names.Length == 0 || names.Any(n => string.IsNullOrWhiteSpace(n) || n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Length)
            throw new InvalidDataException("Invalid enabled list: " + path);
        return names;
    }

    static HashSet<string> ReleaseNames(string path)
    {
        using var release = JsonDocument.Parse(File.ReadAllText(path));
        using var body = JsonDocument.Parse(release.RootElement.GetProperty("body").GetBytesFromBase64());
        return body.RootElement.GetProperty("mods").EnumerateArray().Select(m => m.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
    }

    static void Ensure(string[] args)
    {
        string Option(string key) {
            int i = Array.IndexOf(args, key);
            return i < 0 ? null : i + 1 < args.Length ? args[i + 1] : throw new ArgumentException("Missing value for " + key);
        }
        string profile = Option("-profile") ?? throw new ArgumentException("Fixed mode needs -profile.");
        string terraria = Option("-savedirectory") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "My Games", "Terraria");
        string root = Option("-tmlsavedirectory") ?? (File.Exists("savehere.txt") ? "tModLoader" : Path.Combine(terraria, "tModLoader"));
        string mods = Path.GetFullPath(Path.Combine(root, "Mods"));
        string enabled = Enabled(profile);
        // Only the Fargo updater owns this list. Other profiles and ordinary
        // tML mod selections must not replace a saved server selection. Each
        // launch rewrites both lists, so compare names instead of timestamps.
        string revision = Path.Combine(root, "TmlSync", "revision.txt");
        string manifest = Path.Combine(AppContext.BaseDirectory, "FixedPacks", "server-" + profile, "pack.json");
        string localList = Path.Combine(mods, "enabled.json");
        bool updated = false;
        if (profile.Equals("Fargo", StringComparison.OrdinalIgnoreCase) && File.GetLastWriteTimeUtc(revision) > File.GetLastWriteTimeUtc(manifest)) {
            var release = ReleaseNames(Path.Combine(root, "TmlSync", "release.json"));
            string[] local = ReadNames(localList);
            // The updater keeps this mod enabled although it is not in the release.
            if (local.Contains("TerrariaUtils")) release.Add("TerrariaUtils");
            updated = release.SetEquals(local);
        }
        var names = ReadNames(updated ? localList : enabled);
        bool sync = updated && (!File.Exists(enabled) || !names.ToHashSet(StringComparer.Ordinal).SetEquals(ReadNames(enabled)));
        if (!sync && FixedPack.IsCurrent(profile, mods, names)) return;

        Console.WriteLine($"Flashpoint: preparing changed {profile} pack...");
        var start = new ProcessStartInfo("pwsh") { UseShellExecute = false };
        foreach (string arg in new[] { "-NoProfile", "-File", Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "Forge.ps1")),
            "-Profile", profile, "-Mods", mods, "-Fixed", "-Automatic" }) start.ArgumentList.Add(arg);
        if (sync) start.ArgumentList.Add("-SyncEnabled");
        using var child = Process.Start(start);
        child.WaitForExit();
        if (child.ExitCode != 0 || !FixedPack.IsCurrent(profile, mods, names))
            throw new InvalidOperationException("Pack preparation failed. Close the game, finish the update and retry.");
    }
}
