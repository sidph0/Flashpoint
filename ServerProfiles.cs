using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;
using Terraria.ModLoader.Core;

public static class ServerProfiles
{
    public sealed record Pin(string Version, string Hash, string[] Dependencies, bool Required)
    {
        public bool Matches(TmodFile file) => Version == file.Version.ToString() && Hash == Convert.ToHexString(file.Hash);
    }

    public sealed record Snapshot(string Endpoint, Dictionary<string, Pin> Mods, Dictionary<string, string> Configs)
    {
        // Invalidate only settings whose mod or dependency closure changed. Never keep
        // references to Mod objects or collectible assemblies in the profile.
        public bool Compatible(string name, Func<string, TmodFile> lookup)
        {
            var visited = new HashSet<string>();
            bool Check(string key) => !visited.Add(key) || (Mods.TryGetValue(key, out var pin) &&
                lookup(key) is TmodFile file && pin.Matches(file) && pin.Dependencies.All(Check));
            return Check(name);
        }
    }

    internal static readonly string Folder = SelectedFolder();
    private static readonly string Manifest = Folder == null ? null : Path.Combine(Folder, "server.json");
    private static Snapshot active = Read();
    private static readonly PropertyInfo ModFile = typeof(Mod).GetProperty("File", BindingFlags.Instance | BindingFlags.NonPublic);

    private static string SelectedFolder()
    {
        var args = Environment.GetCommandLineArgs();
        int i = Array.IndexOf(args, "-profile");
        if (i < 0 || args.Contains("-server") || args.Contains("-build") || args.Contains("-terrariasteamclient")) return null;
        if (i + 1 >= args.Length || args[i+1].Length is 0 or > 48 ||
            !args[i+1].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Use -profile followed by a short local alias (letters, digits, '-' or '_').");
        return Path.Combine(Path.GetDirectoryName(Assembly.GetEntryAssembly().Location), "Profiles", "server-" + args[i+1]);
    }

    private static Snapshot Read()
    {
        if (!File.Exists(Manifest)) return null;
        var state = JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(Manifest));
        if (state?.Mods == null || state.Configs == null || state.Mods.Values.Any(p => p?.Dependencies == null))
            throw new InvalidDataException("Invalid Flashpoint server profile. Start without -profile to use the original settings.");
        return state;
    }

    internal static bool RequiredAtStartup(TmodFile file) => active != null &&
        active.Mods.TryGetValue(file.Name, out var pin) && pin.Matches(file);

    public static string EnabledPath(string original)
    {
        if (Folder == null) return original;
        Directory.CreateDirectory(Folder);
        string path = Path.Combine(Folder, "enabled.json");
        if (!File.Exists(path) && File.Exists(original)) File.Copy(original, path);
        return path;
    }

    public static string ConfigPath(string original)
    {
        if (Folder == null) return original;
        string path = Path.Combine(Folder, "ModConfigs");
        if (Directory.Exists(path)) return path;
        Directory.CreateDirectory(Folder);
        string temp = Directory.CreateDirectory(Path.Combine(Folder, Guid.NewGuid().ToString("N"))).FullName;
        if (Directory.Exists(original))
            foreach (string file in Directory.EnumerateFiles(original, "*.json"))
                File.Copy(file, Path.Combine(temp, Path.GetFileName(file)));
        Directory.Move(temp, path);
        return path;
    }

    public static string ServerConfigPath(string original) => Folder == null ? original : Path.Combine(Folder, "ModConfigs", "Server");

    // Called only from the non-network branch of tML's version preference.
    public static bool PreferOtherVersion(TmodFile file) => active != null &&
        active.Mods.TryGetValue(file.Name, out var pin) && !pin.Matches(file);

    private static TmodFile Lookup(string name) => ModLoader.TryGetMod(name, out var mod) ? (TmodFile)ModFile.GetValue(mod) : null;

    public static string LoadConfig(ModConfig config, bool liveReload)
    {
        if (active == null || liveReload || config.Mode != ConfigScope.ServerSide ||
            !active.Configs.TryGetValue(config.FullName, out string json) || !active.Compatible(config.Mod.Name, Lookup)) return null;
        return json;
    }

    static void Write(string path, string text)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    public static void Remember(Snapshot state)
    {
        if (Folder == null || (active?.Endpoint != null && active.Endpoint != state.Endpoint)) return;
        Directory.CreateDirectory(Folder);
        var manifest = JsonSerializer.Serialize(state);
        if (active != null && manifest == JsonSerializer.Serialize(active)) return;
        Write(Path.Combine(Folder, "enabled.json"), JsonSerializer.Serialize(state.Mods.Keys));
        Write(Manifest, manifest);
        active = state;
    }

    // Learn only from the local player's successful world entry, not an offer to
    // download mods. Never turn server-provided names into filesystem paths.
    public static void EnterWorld(int player)
    {
        if (Folder == null || Main.netMode != 1 || Main.myPlayer != player) return;
        var remote = Netplay.Connection.Socket?.GetRemoteAddress();
        if (remote == null) return;
        string endpoint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remote is Terraria.Net.TcpAddress ? remote.ToString() : remote.GetIdentifier())));
        if (active?.Endpoint != null && endpoint != active.Endpoint) {
            FastLoad.Mark("Different server: keeping the selected server snapshot.");
            return;
        }
        static IEnumerable<object> Values(string field) => (IEnumerable<object>)typeof(ModNet)
            .GetField(field, BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        static string Field(object item, string field) => (string)item.GetType().GetField(field).GetValue(item);
        var required = Values("SyncModHeaders").Select(h => Field(h, "name")).ToHashSet();
        var mods = new Dictionary<string, Pin>();
        foreach (var mod in ModLoader.Mods) {
            if (ModFile.GetValue(mod) is not TmodFile file) continue;
            var dependencies = AssemblyManager.GetDependencies(mod).Select(d => d.Name).ToArray();
            mods.Add(mod.Name, new Pin(file.Version.ToString(), Convert.ToHexString(file.Hash), dependencies, required.Contains(mod.Name)));
        }
        if (!required.IsSubsetOf(mods.Keys)) return;
        var configs = new Dictionary<string, string>();
        foreach (var item in Values("pendingConfigs")) {
            string mod = Field(item, "modname");
            if (required.Contains(mod)) configs[mod + "/" + Field(item, "configname")] = Field(item, "json");
        }
        try { Remember(new Snapshot(endpoint, mods, configs)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            FastLoad.Mark("Cannot write the selected server profile. Check local folder permissions.");
        }
    }
}
