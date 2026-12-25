using System.Globalization;
using System.Text.Json.Serialization;

namespace IcexivMarketUploader.Models;

// The destination is only a description of the upstream contract. No uploader,
// API key, HTTP client, or other network transport exists in this plugin.
public sealed record PreparedReport(
    string Kind, string Path, DateTimeOffset ObservedAt,
    int? RequestId, object Payload);

public sealed record MarketUpload(
    [property: JsonPropertyName("worldID")] uint WorldId,
    [property: JsonPropertyName("itemID")] uint ItemId,
    [property: JsonPropertyName("uploaderID")] string UploaderId,
    ListingUpload[] Listings,
    [property: JsonPropertyName("entries")] SaleUpload[] Entries);

public sealed record ListingUpload(
    [property: JsonPropertyName("listingID")] string ListingId,
    [property: JsonPropertyName("retainerID")] string RetainerId,
    [property: JsonPropertyName("sellerID")] string? SellerId,
    [property: JsonPropertyName("creatorID")] string CreatorId,
    bool Hq,
    uint PricePerUnit,
    uint Quantity,
    string RetainerName,
    [property: JsonPropertyName("retainerCity")] int RetainerCity,
    bool OnMannequin,
    long LastReviewTime,
    [property: JsonPropertyName("stainID")] int StainId,
    MateriaUpload[] Materia);

public sealed record MateriaUpload(
    [property: JsonPropertyName("materiaID")] int MateriaId,
    [property: JsonPropertyName("slotID")] int SlotId);

public sealed record SaleUpload(
    string BuyerName, bool Hq, bool OnMannequin,
    uint PricePerUnit, uint Quantity, long Timestamp);

public sealed record DeleteListingUpload(
    [property: JsonPropertyName("uploaderID")] string UploaderId,
    [property: JsonPropertyName("listingID")] string ListingId,
    [property: JsonPropertyName("retainerID")] string RetainerId,
    uint PricePerUnit, uint Quantity);

public sealed record TaxUpload(
    [property: JsonPropertyName("worldID")] uint WorldId,
    [property: JsonPropertyName("uploaderID")] string UploaderId,
    TaxRatesUpload MarketTaxRates);

public sealed record TaxRatesUpload(
    uint LimsaLominsa, uint Gridania, uint Uldah, uint Ishgard,
    uint Kugane, uint Crystarium, uint Sharlayan, uint Tuliyollal);

public static class ReportPayloads
{
    public static MarketUpload Market(
        PlayerContext player, uint itemId,
        IEnumerable<ListingSnapshot> listings,
        IEnumerable<SaleSnapshot> sales,
        DateTimeOffset observedAt)
    {
        return new MarketUpload(
            player.WorldId, itemId, player.UploaderId,
            listings.Select(l => new ListingUpload(
                Id(l.ListingId), Id(l.RetainerId),
                l.RetainerOwnerId is { } owner ? Id(owner) : null,
                Id(l.ArtisanId), l.IsHq, l.PricePerUnit, l.Quantity,
                l.RetainerName, l.RetainerCityId, l.OnMannequin,
                observedAt.ToUnixTimeSeconds(), (l.Stain2Id << 8) | l.Stain1Id,
                l.Materia.Select(m => new MateriaUpload(m.MateriaId, m.Index)).ToArray())).ToArray(),
            sales.Select(s => new SaleUpload(
                s.BuyerName, s.IsHq, s.OnMannequin, s.PricePerUnit,
                s.Quantity, Utc(s.PurchaseTime).ToUnixTimeSeconds())).ToArray());
    }

    public static string Id(ulong value) => value.ToString(CultureInfo.InvariantCulture);

    private static DateTimeOffset Utc(DateTime value) =>
        new(value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value);
}
