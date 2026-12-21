using System;
using System.IO;
using System.Linq;

static class ForgeMain
{
    static void Main(string[] args)
    {
        if (args.Length is not (2 or 3) || args[0].Length is 0 or > 48 || !args[0].All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Expected a profile alias and local mod directory");
        var enabled = Path.Combine(AppContext.BaseDirectory, "Profiles", "server-" + args[0], "enabled.json");
        Forge.Build(Path.GetFullPath(args[1]), enabled, args[0], args.Length == 3 ? Path.GetFullPath(args[2]) : null);
    }
}
