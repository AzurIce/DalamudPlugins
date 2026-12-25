using System.Text.Json.Serialization;

namespace IcexivMarketUploader.Models;

public sealed record ObservationPayload(
    [property: JsonPropertyName("world_id")] uint WorldId,
    [property: JsonPropertyName("item_id")] uint ItemId,
    [property: JsonPropertyName("listings")] ListingPayload[] Listings,
    [property: JsonPropertyName("history")] SalePayload[] History);

public sealed record ListingPayload(
    [property: JsonPropertyName("listing_id")] string ListingId,
    [property: JsonPropertyName("price_per_unit")] uint PricePerUnit,
    [property: JsonPropertyName("quantity")] uint Quantity,
    [property: JsonPropertyName("hq")] bool Hq,
    [property: JsonPropertyName("on_mannequin")] bool OnMannequin,
    [property: JsonPropertyName("retainer_id")] long RetainerId,
    [property: JsonPropertyName("retainer_name")] string RetainerName,
    [property: JsonPropertyName("retainer_city_id")] int RetainerCityId,
    [property: JsonPropertyName("stain1_id")] int Stain1Id,
    [property: JsonPropertyName("stain2_id")] int Stain2Id,
    [property: JsonPropertyName("materia_raw")] long[] MateriaRaw);

public sealed record SalePayload(
    [property: JsonPropertyName("sold_at")] long SoldAt,
    [property: JsonPropertyName("price_per_unit")] uint PricePerUnit,
    [property: JsonPropertyName("quantity")] uint Quantity,
    [property: JsonPropertyName("hq")] bool Hq,
    [property: JsonPropertyName("on_mannequin")] bool OnMannequin,
    [property: JsonPropertyName("buyer_name")] string BuyerName);

public static class ObservationPayloads
{
    public static ObservationPayload FromMarketUpload(MarketUpload upload)
    {
        return new ObservationPayload(
            upload.WorldId,
            upload.ItemId,
            upload.Listings.Select(FromListing).ToArray(),
            upload.Entries.Select(e => new SalePayload(
                e.Timestamp, e.PricePerUnit, e.Quantity, e.Hq, e.OnMannequin, e.BuyerName ?? "")).ToArray());
    }

    private static ListingPayload FromListing(ListingUpload l)
    {
        // The server keeps the 5-slot raw materia encoding (slot = array index,
        // materia_id = value >> 4, tier = (value & 0xF) + 1). Dalamud's
        // MateriaUpload.SlotId is the 0-based tier (Dalamud's "Index" field).
        var materiaRaw = new long[5];
        for (var slot = 0; slot < l.Materia.Length && slot < 5; slot++)
        {
            var m = l.Materia[slot];
            if (m.MateriaId <= 0)
                continue;
            materiaRaw[slot] = ((long)m.MateriaId << 4) | (uint)(m.SlotId & 0xF);
        }

        return new ListingPayload(
            l.ListingId,
            l.PricePerUnit,
            l.Quantity,
            l.Hq,
            l.OnMannequin,
            ParseId(l.RetainerId),
            l.RetainerName ?? "",
            l.RetainerCity,
            l.StainId & 0xFF,
            (l.StainId >> 8) & 0xFF,
            materiaRaw);
    }

    private static long ParseId(string id) =>
        ulong.TryParse(id, out var value) ? unchecked((long)value) : 0;
}
