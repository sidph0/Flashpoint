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
using Microsoft.Win32.SafeHandles;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Content;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.ModLoader.Core;
using Terraria.ModLoader.Config;
using Translations = System.Collections.Generic.List<(string Key, string Value)>;

public static class Loading
{
    // tML's nested ModLoadContext is private. Keep its resolver, byte ownership,
    // validation and exception annotations intact; only schedule independent work.
    private static readonly Type Context = typeof(AssemblyManager).GetNestedType("ModLoadContext", BindingFlags.NonPublic);
    private static readonly FieldInfo Dependencies = Context.GetField("dependencies");
    private static readonly FieldInfo MainAssembly = Context.GetField("assembly");
    private static readonly FieldInfo Archive = Context.GetField("modFile");
    private static readonly MethodInfo Load = Context.GetMethod("LoadAssemblies");
    internal static TmodFile FileOf(AssemblyLoadContext context) => (TmodFile)Archive.GetValue(context);
    internal static Assembly CodeOf(AssemblyLoadContext context) => (Assembly)MainAssembly.GetValue(context);
    internal static IEnumerable<AssemblyLoadContext> Parents(AssemblyLoadContext context) => (IEnumerable<AssemblyLoadContext>)Dependencies.GetValue(context);

    public static void PrepareGroup(IReadOnlyList<AssemblyLoadContext> contexts, int next, CancellationToken token)
    {
        int start = next - 1; // SetCurrentMod already advanced the progress counter.
        if (CodeOf(contexts[start]) != null) return;
        if (start == 0) {
            var files = new TmodFile[contexts.Count];
            for (int i = 0; i < files.Length; i++) files[i] = FileOf(contexts[i]);
            FixedPack.Begin(files);
            StartupCache.Start(files);
        }

        // Let tML initialize its process-wide redirects before any concurrent loads.
        // Do not reorder a forward reference, or run the debugger's dump path concurrently.
        void Prepare(int index)
        {
            token.ThrowIfCancellationRequested();
            var context = contexts[index];
            Load.CreateDelegate<Action>(context)();
            var assembly = CodeOf(context);
            Metadata.Add(assembly, new Candidates(assembly, context));
            AssetIndex.For(FileOf(context));
        }
        if (Debugger.IsAttached || Terraria.Program.LaunchParameters.ContainsKey("-dumpasm")) {
            Prepare(start);
            if (next == contexts.Count) FixedPack.ReleasePins();
            return;
        }
        try {
            if (start == 0) Prepare(start++);
            var order = new Dictionary<AssemblyLoadContext, int>();
            for (int i = 0; i < contexts.Count; i++) order.Add(contexts[i], i);
            var parents = new int[contexts.Count][];
            for (int i = start; i < contexts.Count; i++)
                parents[i] = Parents(contexts[i]).Select(p => order[p]).ToArray();
            Schedule(parents, start, Prepare, token);
        }
        finally { FixedPack.ReleasePins(); }
    }

    // Only the assembly and metadata preparation phase runs out of order. Keep
    // the first load serial and preserve tML's ordering for forward weak references.
    public static void Schedule(int[][] parents, int start, Action<int> prepare, CancellationToken token)
    {
        int n = parents.Length;
        var dependents = new List<int>[n];
        var remaining = new int[n];
        var ready = new Queue<int>();
        for (int i = start; i < n; i++) {
            foreach (int p in parents[i]) {
                if (p < start) continue;
                if (p >= i) {
                    for (int j = start; j < n; j++) { token.ThrowIfCancellationRequested(); prepare(j); }
                    return;
                }
                (dependents[p] ??= new()).Add(i);
                remaining[i]++;
            }
            if (remaining[i] == 0) ready.Enqueue(i);
        }
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(4, Environment.ProcessorCount), CancellationToken = token };
        while (ready.Count != 0) {
            token.ThrowIfCancellationRequested();
            var wave = ready.ToArray();
            ready.Clear();
            if (wave.Length == 1) prepare(wave[0]);
            else Parallel.ForEach(wave, options, prepare);
            foreach (int i in wave) {
                if (dependents[i] == null) continue;
                foreach (int child in dependents[i])
                    if (--remaining[child] == 0) ready.Enqueue(child);
            }
        }
    }

    // Pure type inspection only. Attribute constructors, user code, stable sorting
    // and the actual registrations still run in the original tML sequence.
    private sealed class Candidates
    {
        public readonly List<Type> Content = new();
        public readonly List<Type> Config = new();
        public Candidates(Assembly assembly, AssemblyLoadContext context = null)
        {
            var types = AssemblyManager.GetLoadableTypes(assembly);
            var flags = context == null ? null : Forge.Index(context, assembly, types, offline: false);
            for (int i = 0; i < types.Length; i++) {
                int kind = flags == null ? Classification(types[i]) : flags[i * 5 + 4];
                if ((kind & 1) != 0) Config.Add(types[i]);
                if ((kind & 2) != 0) Content.Add(types[i]);
            }
        }
    }

    internal static byte Classification(Type type) => (byte)(type.IsAbstract ? 0 :
        (type.IsSubclassOf(typeof(ModConfig)) ? 1 : 0) | (FastLoad.HasAutoloader(type) ? 2 : 0));
    private static readonly ConditionalWeakTable<Assembly, Candidates> Metadata = new();
    public static IEnumerable<Type> ContentTypes(Assembly assembly) => Metadata.GetValue(assembly, static a => new Candidates(a)).Content;
    public static IEnumerable<Type> ConfigTypes(Assembly assembly) => Metadata.GetValue(assembly, static a => new Candidates(a)).Config;

    // Only the two read-only registration/language passes share this result. Keep
    // developer overrides and localization tooling on the live parser.
    private static readonly Func<TmodFile, GameCulture, Translations> Parse = typeof(LocalizationLoader)
        .GetMethod("LoadTranslations", BindingFlags.Static | BindingFlags.NonPublic, new[] { typeof(TmodFile), typeof(GameCulture) })
        .CreateDelegate<Func<TmodFile, GameCulture, Translations>>();
    private static readonly ConditionalWeakTable<TmodFile, Translations> English = new();

    public static Translations Translate(TmodFile file, GameCulture culture, HashSet<(string Mod, string Path)> changes)
    {
        if (file == null || changes.Count != 0) return Parse(file, culture);
        if (culture != GameCulture.DefaultCulture) return Forge.Translate(file, culture, Parse);
        return English.GetValue(file, static f => Forge.Translate(f, GameCulture.DefaultCulture, Parse));
    }

    // This Luminance release requests these compiled effects synchronously in
    // PostSetupContent. Queue reads after all Load callbacks have installed readers.
    private static readonly Guid LuminanceBuild = new("bc59d7c8-7225-4673-8112-a2654cdc9f3f");

    public static bool IsEffect(string path) =>
        (path.EndsWith(".fxc", StringComparison.Ordinal) || path.EndsWith(".xnb", StringComparison.Ordinal)) &&
        (path.Contains("AutoloadedEffects/Shaders/") || path.Contains("AutoloadedEffects/Filters/")) &&
        !path.Contains("Compiler/");

    public static void QueueEffects()
    {
        if (Terraria.Main.dedServ || !ModLoader.TryGetMod("Luminance", out var luminance) ||
            luminance.Code.ManifestModule.ModuleVersionId != LuminanceBuild) return;
        int queued = 0;
        foreach (var mod in ModLoader.Mods) {
            if (AssemblyLoadContext.GetLoadContext(mod.Code) is not { } context || !Context.IsInstanceOfType(context)) continue;
            foreach (var entry in AssetIndex.For(FileOf(context)).Effects) {
                mod.Assets.Request<Effect>(entry.Name[..^4], AssetRequestMode.AsyncLoad);
                queued++;
            }
        }
        FastLoad.Mark($"Queued {queued} Luminance effects before content setup");
    }

    // Keep tML's live eligibility decisions, but avoid creating empty lists
    // and LINQ iterators for the majority of items with no crafting recipe.
    public static int[][] RecipeIndex(List<int>[] lists)
    {
        var result = new int[lists.Length][];
        for (int i = 0; i < lists.Length; i++) result[i] = lists[i]?.ToArray() ?? Array.Empty<int>();
        return result;
    }

    public static void ReserveSamples()
    {
        int items = ItemLoader.ItemCount;
        int npcs = NPCLoader.NPCCount + 65; // Includes vanilla's negative net IDs.
        Terraria.ID.ContentSamples.ItemsByType.EnsureCapacity(items);
        Terraria.ID.ContentSamples.ItemNetIdsByPersistentIds.EnsureCapacity(items);
        Terraria.ID.ContentSamples.ItemPersistentIdsByNetIds.EnsureCapacity(items);
        Terraria.ID.ContentSamples.ItemCreativeSortingId.EnsureCapacity(items);
        Terraria.ID.ContentSamples.ProjectilesByType.EnsureCapacity(ProjectileLoader.ProjectileCount);
        Terraria.ID.ContentSamples.NpcsByNetId.EnsureCapacity(npcs);
        Terraria.ID.ContentSamples.NpcNetIdsByPersistentIds.EnsureCapacity(npcs);
        Terraria.ID.ContentSamples.NpcPersistentIdsByNetIds.EnsureCapacity(npcs);
    }

    public static void Clear()
    {
        ItemTemplates.Finish();
        StartupCache.Reset();
        English.Clear();
    }

    public static IEnumerable<string> Discover(string path, string pattern, SearchOption mode) =>
        Directory.EnumerateFiles(path, pattern, mode);

    public static void ReserveIndex(IDictionary<string, TmodFile.FileEntry> index, TmodFile.FileEntry[] entries) =>
        ((Dictionary<string, TmodFile.FileEntry>)index).EnsureCapacity(entries.Length);

    public static byte[] ReadEntry(Stream stream, int length)
    {
        byte[] result = GC.AllocateUninitializedArray<byte>(length);
        stream.ReadExactly(result, 0, length);
        return result;
    }

    // EntryReadStream still bounds each entry and tracks outstanding readers.
    // Use positional reads instead of opening and seeking the archive for every
    // texture. Only tML's owner closes the handle.
    public static FileStream OpenArchive(string path, out SafeFileHandle handle)
    {
        var stream = File.OpenRead(path);
        // FileStream.SafeFileHandle flushes its read buffer. Get it once before
        // any concurrent readers can be using the ordinary shared cursor.
        handle = stream.SafeFileHandle;
        return stream;
    }

    public static Stream OpenAsset(SafeFileHandle handle) => new AssetReader(handle);

    private sealed class AssetReader : Stream
    {
        private readonly SafeFileHandle handle;
        public AssetReader(SafeFileHandle handle) => this.handle = handle;
        public override long Position { get; set; }
        public override long Length => RandomAccess.GetLength(handle);
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = RandomAccess.Read(handle, buffer.AsSpan(offset, count), Position);
            Position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            SeekOrigin.End => Length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
