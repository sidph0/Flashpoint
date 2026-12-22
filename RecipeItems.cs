using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

// This stream belongs to one recipe refresh, never to a network packet. Global
// frames and all real payloads still go through ItemIO's live hook enumerators.
public sealed class RecipeItems
{
    [ThreadStatic] private static RecipeItems current;
    private MemoryStream buffer;
    private BinaryWriter writer;
    private BinaryReader reader;
    private (int Id, int Prefix, int Stack, bool Favorite) header;
    private int headerLength;
    private readonly Dictionary<Type, bool> empty = new();
    private readonly Dictionary<Type, Layout> layouts = new();
    private sealed record Layout(int Size, MethodDetourInfo Send, MethodDetourInfo Receive);
    private bool busy, omitted;
    private int refreshes, skipped, direct, written, read;

    private RecipeItems() => NewStream();

    private void NewStream()
    {
        headerLength = 0;
        buffer = new MemoryStream(64);
        writer = new BinaryWriter(buffer);
        reader = new BinaryReader(buffer);
    }

    // Keep the live states, not a decision made before AddRecipes runs. A mod
    // may install an IL hook or detour during any one of the setup callbacks.
    private static MethodDetourInfo Watch(Type type, string name, params Type[] args) =>
        DetourManager.GetDetourInfo(args.Length == 0 ? type.GetMethod(name) : type.GetMethod(name, args));
    private static readonly MethodDetourInfo RefreshHook = Watch(typeof(Item), nameof(Item.Refresh), typeof(bool));
    private static readonly MethodDetourInfo Send = Watch(typeof(ItemIO), nameof(ItemIO.Send));
    private static readonly MethodDetourInfo Receive = Watch(typeof(ItemIO), nameof(ItemIO.Receive), typeof(Item), typeof(BinaryReader), typeof(bool), typeof(bool));
    private static readonly MethodDetourInfo WriteData = Watch(typeof(ItemIO), nameof(ItemIO.SendModData));
    private static readonly MethodDetourInfo ReadData = Watch(typeof(ItemIO), nameof(ItemIO.ReceiveModData));
    private static readonly MethodDetourInfo Air = Watch(typeof(Item), "get_IsAir");
    private static readonly MethodDetourInfo Getter = Watch(typeof(Item), "get_ModItem");
    private static readonly MethodDetourInfo NetSend = Watch(typeof(ModItem), nameof(ModItem.NetSend));
    private static readonly MethodDetourInfo NetReceive = Watch(typeof(ModItem), nameof(ModItem.NetReceive));
    private static readonly MethodDetourInfo SafeWrite = Watch(typeof(BinaryIO), nameof(BinaryIO.SafeWrite));
    private static readonly MethodDetourInfo SafeRead = Watch(typeof(BinaryIO), nameof(BinaryIO.SafeRead));
    private static readonly MethodDetourInfo ToStream = Watch(typeof(BinaryIO), nameof(BinaryIO.ToMemoryStream));
    private static MethodDetourInfo Frame(string owner, string method) => DetourManager.GetDetourInfo(typeof(ItemIO)
        .GetNestedType(owner, System.Reflection.BindingFlags.NonPublic).GetMethod(method,
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));
    private static readonly MethodDetourInfo WriteFrame = Frame("<>c__DisplayClass17_0", "<SendModData>b__0");
    private static readonly MethodDetourInfo ReadFrame = Frame("<>c__DisplayClass18_0", "<ReceiveModData>b__0");
    private static readonly MethodDetourInfo WriteGlobalFrame = Frame("<>c__DisplayClass17_1", "<SendModData>b__1");
    private static readonly MethodDetourInfo ReadGlobalFrame = Frame("<>c__DisplayClass18_1", "<ReceiveModData>b__1");
    private static MethodDetourInfo FrameConstructor(string name) => DetourManager.GetDetourInfo(typeof(ItemIO)
        .GetNestedType(name, BindingFlags.NonPublic).GetConstructor(Type.EmptyTypes));
    private static readonly MethodDetourInfo SendClosure = FrameConstructor("<>c__DisplayClass17_1");
    private static readonly MethodDetourInfo ReceiveClosure = FrameConstructor("<>c__DisplayClass18_1");

    // A frame is local to one ItemIO loop, never to the whole refresh. Only the
    // direct path consumes it without exposing its identity to a delegate.
    public static bool ShareSendFrame(BinaryWriter stream) => current is { headerLength: 0 } s && s.writer == stream && !SendClosure.IsDetoured;
    public static bool ShareReceiveFrame(BinaryReader stream) => current is { headerLength: 0 } s && s.reader == stream && !ReceiveClosure.IsDetoured;

    private static readonly MethodDetourInfo BaseSend = Watch(typeof(GlobalItem), nameof(GlobalItem.NetSend));
    private static readonly MethodDetourInfo BaseReceive = Watch(typeof(GlobalItem), nameof(GlobalItem.NetReceive));

    // The private stream may be lent only to callbacks that consume fixed-size
    // primitives and never inspect or retain the stream. Greed and Catalyst are
    // simple field pairs. Match the complete IL, not a sampled payload length.
    private static int FieldBytes(MethodInfo send, MethodInfo receive)
    {
        if (send.Module != receive.Module || send.Module.Assembly.IsDynamic || send.DeclaringType.IsGenericType || receive.DeclaringType.IsGenericType ||
            send.GetMethodBody() is not { ExceptionHandlingClauses.Count: 0 } write ||
            receive.GetMethodBody() is not { ExceptionHandlingClauses.Count: 0 } read) return 0;
        ReadOnlySpan<byte> w = write.GetILAsByteArray(), r = read.GetILAsByteArray();
        int size = 0;
        // writer.Write(this.field); this.field = reader.Read...();
        while (w is [4, 2, 0x7b, _, _, _, _, 0x6f, _, _, _, _, ..] &&
               r is [2, 4, 0x6f, _, _, _, _, 0x7d, _, _, _, _, ..] && w.Slice(3, 4).SequenceEqual(r.Slice(8, 4))) {
            var getter = receive.Module.ResolveMethod(BitConverter.ToInt32(r[3..])) as MethodInfo;
            if (getter?.DeclaringType != typeof(BinaryReader)) return 0;
            var type = getter.ReturnType;
            int width = getter.Name switch {
                nameof(BinaryReader.ReadBoolean) or nameof(BinaryReader.ReadByte) => 1,
                nameof(BinaryReader.ReadInt16) or nameof(BinaryReader.ReadHalf) => 2,
                nameof(BinaryReader.ReadInt32) or nameof(BinaryReader.ReadSingle) => 4,
                _ => 0
            };
            if (width == 0 || send.Module.ResolveMethod(BitConverter.ToInt32(w[8..])) !=
                typeof(BinaryWriter).GetMethod(nameof(BinaryWriter.Write), new[] { type })) return 0;
            size += width;
            w = w[12..];
            r = r[12..];
        }
        return w is [0x2a] && r is [0x2a] && size < 128 ? size : 0;
    }

    private Layout For(GlobalItem global)
    {
        var type = global.GetType();
        if (layouts.TryGetValue(type, out var layout)) return layout;
        var send = new Action<Item, BinaryWriter>(global.NetSend).Method;
        var receive = new Action<Item, BinaryReader>(global.NetReceive).Method;
        // These reviewed releases also convert Half/Int16, look up the current
        // global, or invoke enchantment creation effects. Always run the methods.
        var version = type.Module.ModuleVersionId;
        int size = type.FullName switch {
            "CalamityMod.Items.CalamityGlobalItem" when version == new Guid("7614607c-68d0-4303-b15c-f81f41595072") => 12,
            "CalamityMod.NPCs.Providence.ProvItemFloating" when version == new Guid("7614607c-68d0-4303-b15c-f81f41595072") => 3,
            "Fargowiltas.Content.Items.FargoGlobalItem" when version == new Guid("2314995d-a9be-4f0e-a65b-b063289b73ed") => 3,
            "NoxusBoss.Core.GlobalInstances.InstancedGlobalItem" when version == new Guid("90c999de-75fd-46fe-aa1b-fbfc3e5f4dbe") => 1,
            _ => FieldBytes(send, receive)
        };
        layout = size == 0 ? null : new(size, DetourManager.GetDetourInfo(send), DetourManager.GetDetourInfo(receive));
        layouts.Add(type, layout);
        return layout;
    }

    public static bool WriteGlobal(Item item, GlobalItem global, BinaryWriter output)
    {
        var session = current;
        if (session == null || output != session.writer || session.headerLength != 0) return false;
        if (SafeWrite.IsDetoured) { session.RestoreHeader(); return false; }
        if (WriteGlobalFrame.IsDetoured || BaseSend.IsDetoured || session.For(global) is not { } layout || layout.Send.IsDetoured) return false;
        output.Write((byte)layout.Size); // one-byte 7-bit length, including on fallback reads
        global.NetSend(item, output);
        session.written++;
        return true;
    }

    public static bool ReadGlobal(Item item, GlobalItem global, BinaryReader input)
    {
        var session = current;
        if (session == null || input != session.reader || session.headerLength != 0) return false;
        if (SafeRead.IsDetoured || ToStream.IsDetoured) { session.RestoreHeader(); return false; }
        if (ReadGlobalFrame.IsDetoured || BaseReceive.IsDetoured || session.For(global) is not { } layout || layout.Receive.IsDetoured) return false;
        var stream = session.buffer;
        int position = (int)stream.Position;
        // SetDefaults can replace the set of globals. Leave the original frame
        // untouched for SafeRead if its length no longer matches this receiver.
        if (stream.Length - position <= layout.Size || stream.GetBuffer()[position] != layout.Size) return false;
        stream.Position = position + 1;
        try { global.NetReceive(item, input); }
        catch (IOException) {
            // SafeRead advances past the entire frame before invoking the mod.
            stream.Position = position + 1 + layout.Size;
            throw;
        }
        session.read++;
        return true;
    }

    private bool Empty(Item item)
    {
        if (Getter.IsDetoured || SafeWrite.IsDetoured || SafeRead.IsDetoured || ToStream.IsDetoured ||
            WriteFrame.IsDetoured || ReadFrame.IsDetoured) return false;
        var mod = item.ModItem;
        if (mod == null) return true;
        if (NetSend.IsDetoured || NetReceive.IsDetoured) return false;
        var type = mod.GetType();
        if (!empty.TryGetValue(type, out bool result)) {
            // Delegate binding observes the actual virtual slot, including inherited
            // overrides. Never infer purity from a previous zero-length payload.
            result = new Action<BinaryWriter>(mod.NetSend).Method.DeclaringType == typeof(ModItem) &&
                new Action<BinaryReader>(mod.NetReceive).Method.DeclaringType == typeof(ModItem);
            empty.Add(type, result);
        }
        return result;
    }

    // Called immediately before the first SafeWrite / SafeRead only. Even nested
    // ItemIO operations inside a callback must retain their ordinary wire format.
    public static bool SkipWrite(Item item, BinaryWriter output)
    {
        var session = current;
        if (session == null || output != session.writer || session.headerLength != 0 || !session.Empty(item)) return false;
        session.omitted = true;
        return true;
    }

    public static bool SkipRead(Item item, BinaryReader input)
    {
        var session = current;
        if (session == null || input != session.reader || !session.omitted) return false;
        if (session.Empty(item)) {
            session.skipped++;
            return true;
        }
        // SetDefaults selected a different receiver (or installed a callback).
        // Restore the omitted zero-length frame before its live SafeRead.
        var stream = session.buffer;
        int length = (int)stream.Length;
        stream.SetLength(length + 1);
        var data = stream.GetBuffer();
        data.AsSpan(0, length).CopyTo(data.AsSpan(1));
        data[0] = 0;
        session.omitted = false;
        return false;
    }

    public static void Reset()
    {
        current = null;
        Ingredients.Clear();
    }
    public static void Begin() => current = new();
    public static void Finish()
    {
        var session = current;
        Reset();
        if (session != null) FastLoad.Mark($"Recipe item refresh: {session.refreshes} reconstructed, {session.skipped} empty mod frames, {session.direct} payload-free, {session.written}/{session.read} inline global writes/reads");
    }

    public static void Refresh(Item item, bool variantOnly)
    {
        var session = current;
        if (session == null || session.busy || variantOnly || RefreshHook.IsDetoured || Send.IsDetoured || Receive.IsDetoured ||
            WriteData.IsDetoured || ReadData.IsDetoured || Air.IsDetoured || SafeWrite.IsDetoured || SafeRead.IsDetoured || ToStream.IsDetoured) {
            item.Refresh(variantOnly);
            return;
        }
        int? price = item.shopCustomPrice;
        int currency = item.shopSpecialCurrency;
        if (!item.IsAir) {
            session.busy = true;
            try { session.Rebuild(item); }
            finally {
                if (session.headerLength != 0) {
                    session.buffer.Dispose(); // exposed to a hook; never lend it again
                    session.NewStream();
                }
                session.busy = false;
            }
        }
        item.shopCustomPrice = price;
        item.shopSpecialCurrency = currency;
    }

    private void Rebuild(Item item)
    {
        // Capture fields before NetSend. netDefaults (including variants, mod
        // defaults and globals) and Prefix still run exactly once, in stock order.
        header = (item.netID, item.prefix, item.stack, item.favorited);
        buffer.SetLength(0);
        omitted = false;
        ItemIO.SendModData(item, writer);
        if (Receive.IsDetoured) {
            RestoreHeader();
            buffer.Position = 0;
            ItemIO.Receive(item, reader, true, true);
            return;
        }
        item.netDefaults(header.Id);
        item.Prefix(header.Prefix);
        item.stack = header.Stack;
        item.favorited = header.Favorite;
        if (ReadData.IsDetoured || SafeRead.IsDetoured || ToStream.IsDetoured) RestoreHeader();
        buffer.Position = headerLength;
        ItemIO.ReceiveModData(item, reader);
        if (omitted && buffer.Length == 0) direct++;
        refreshes++;
    }

    // A detour installed by NetSend, SetDefaults or an earlier NetReceive must
    // see the stock stream at the stock offset, without replaying any callback.
    private void RestoreHeader()
    {
        if (headerLength != 0) return;
        var payload = buffer.ToArray();
        long position = buffer.Position;
        buffer.SetLength(0);
        writer.Write7BitEncodedInt(header.Id);
        writer.Write7BitEncodedInt(header.Prefix);
        writer.Write7BitEncodedInt(header.Stack);
        writer.Write(header.Favorite);
        headerLength = (int)buffer.Position;
        if (omitted) writer.Write((byte)0);
        omitted = false;
        position += buffer.Position;
        writer.Write(payload);
        buffer.Position = position;
    }
}
