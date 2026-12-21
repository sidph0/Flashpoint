using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ModLoader.IO;
using MonoMod.RuntimeDetour;

// Only the recipe/sample refresh pass uses this cache. Never share a mutable
// Item or GlobalItem, and never reuse mod payloads or skip their callbacks.
public sealed class RecipeItems
{
    [ThreadStatic] private static RecipeItems current;
    public static void Reset() => current = null;
    private readonly Dictionary<int, Header> templates = new();
    private readonly MemoryStream buffer = new(64);
    private readonly BinaryWriter writer;
    private readonly BinaryReader reader;
    private int refreshes, hits;
    private bool busy;

    public RecipeItems()
    {
        writer = new BinaryWriter(buffer);
        reader = new BinaryReader(buffer);
    }

    // Packed immutable representation of the vanilla item header. The payload
    // starts at exactly the offset used by ItemIO.Send, even for multi-byte IDs.
    private readonly record struct Header(int Prefix, int Stack, bool Favorite, ReadOnlyMemory<byte> Bytes);

    public void WriteHeader(Item item)
    {
        buffer.SetLength(0);
        refreshes++;
        if (templates.TryGetValue(item.netID, out var header) && header.Prefix == item.prefix &&
            header.Stack == item.stack && header.Favorite == item.favorited) {
            buffer.Write(header.Bytes.Span);
            hits++;
            return;
        }
        // Use one immutable value per ID; a recipe with a different stack,
        // prefix or favorite must not inherit another instance's values.
        writer.Write7BitEncodedInt(item.netID);
        writer.Write7BitEncodedInt(item.prefix);
        writer.Write7BitEncodedInt(item.stack);
        writer.Write(item.favorited);
        if (header.Bytes.IsEmpty)
            templates.Add(item.netID, new Header(item.prefix, item.stack, item.favorited, buffer.ToArray()));
    }

    public ReadOnlySpan<byte> HeaderBytes => buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
    public static void Begin()
    {
        current = null;
        if (DetourManager.GetDetourInfo(typeof(Item).GetMethod(nameof(Item.Refresh), new[] { typeof(bool) })).IsDetoured ||
            DetourManager.GetDetourInfo(typeof(ItemIO).GetMethod(nameof(ItemIO.Send))).IsDetoured) return;
        current = new();
    }
    public static void Finish()
    {
        var session = current;
        current = null;
        if (session != null) FastLoad.Mark($"Recipe item refresh: {session.refreshes} instances, {session.templates.Count} IDs, {session.hits} matching headers");
    }

    public static void Refresh(Item item, bool variantOnly)
    {
        var session = current;
        if (session == null || session.busy || variantOnly || item.IsAir) {
            item.Refresh(variantOnly);
            return;
        }
        int? price = item.shopCustomPrice;
        int currency = item.shopSpecialCurrency;
        session.busy = true;
        try {
            session.WriteHeader(item);
            ItemIO.SendModData(item, session.writer);
            session.buffer.Position = 0;
            ItemIO.Receive(item, session.reader, readStack: true, readFavorite: true);
            item.shopCustomPrice = price;
            item.shopSpecialCurrency = currency;
        }
        finally { session.busy = false; }
    }
}
