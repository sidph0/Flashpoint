using System;
using System.Collections.Generic;
using System.IO;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

// This stream belongs to one recipe refresh, never to a network packet. Global
// frames and all real payloads still go through ItemIO's live hook enumerators.
public sealed class RecipeItems
{
    [ThreadStatic] private static RecipeItems current;
    private readonly MemoryStream buffer = new(64);
    private readonly BinaryWriter writer;
    private readonly BinaryReader reader;
    private readonly Dictionary<Type, bool> empty = new();
    private bool busy, omitted;
    private int refreshes, skipped, direct;

    private RecipeItems()
    {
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
        if (session == null || output != session.writer || !session.Empty(item)) return false;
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
        if (session != null) FastLoad.Mark($"Recipe item refresh: {session.refreshes} reconstructed, {session.skipped} empty mod frames, {session.direct} payload-free");
    }

    public static void Refresh(Item item, bool variantOnly)
    {
        var session = current;
        if (session == null || session.busy || variantOnly || RefreshHook.IsDetoured || Send.IsDetoured || Receive.IsDetoured ||
            WriteData.IsDetoured || ReadData.IsDetoured || Air.IsDetoured) {
            item.Refresh(variantOnly);
            return;
        }
        int? price = item.shopCustomPrice;
        int currency = item.shopSpecialCurrency;
        if (!item.IsAir) {
            session.busy = true;
            try { session.Rebuild(item); }
            finally { session.busy = false; }
        }
        item.shopCustomPrice = price;
        item.shopSpecialCurrency = currency;
    }

    private void Rebuild(Item item)
    {
        // Capture fields before NetSend. netDefaults (including variants, mod
        // defaults and globals) and Prefix still run exactly once, in stock order.
        int id = item.netID, prefix = item.prefix, stack = item.stack;
        bool favorite = item.favorited;
        buffer.SetLength(0);
        omitted = false;
        ItemIO.SendModData(item, writer);
        if (Receive.IsDetoured) {
            using var stream = RestoreHeader(id, prefix, stack, favorite, false);
            ItemIO.Receive(item, new BinaryReader(stream), true, true);
            return;
        }
        item.netDefaults(id);
        item.Prefix(prefix);
        item.stack = stack;
        item.favorited = favorite;
        if (ReadData.IsDetoured) {
            using var stream = RestoreHeader(id, prefix, stack, favorite, true);
            ItemIO.ReceiveModData(item, new BinaryReader(stream));
        }
        else {
            buffer.Position = 0;
            ItemIO.ReceiveModData(item, reader);
            if (buffer.Length == 0 && omitted) direct++;
        }
        refreshes++;
    }

    // A detour installed by NetSend or SetDefaults must see the full stock
    // stream, at the stock offset, without replaying any earlier callback.
    private MemoryStream RestoreHeader(int id, int prefix, int stack, bool favorite, bool consumed)
    {
        var stream = new MemoryStream(64);
        var header = new BinaryWriter(stream);
        header.Write7BitEncodedInt(id);
        header.Write7BitEncodedInt(prefix);
        header.Write7BitEncodedInt(stack);
        header.Write(favorite);
        long offset = stream.Position;
        if (omitted) header.Write((byte)0);
        buffer.WriteTo(stream);
        stream.Position = consumed ? offset : 0;
        return stream;
    }
}
