namespace IcexivMarketUploader.Models;

// These are immediate copies of decoded Dalamud events, never native pointers
// or references to mutable game/Dalamud collections.
public sealed record PlayerContext(uint WorldId, string UploaderId)
{
    public bool IsValid => WorldId != 0 && !string.IsNullOrEmpty(UploaderId) && UploaderId != "0";
}

public abstract record MarketEvent(DateTimeOffset ObservedAt, PlayerContext Player);

public sealed record QueryStarted(
    DateTimeOffset ObservedAt, PlayerContext Player,
    uint Status, uint ExpectedListings, string HeaderHex)
    : MarketEvent(ObservedAt, Player);

public sealed record OfferingsReceived(
    DateTimeOffset ObservedAt, PlayerContext Player,
    int RequestId, ListingSnapshot[] Listings)
    : MarketEvent(ObservedAt, Player);

public sealed record HistoryReceived(
    DateTimeOffset ObservedAt, PlayerContext Player,
    uint ItemId, SaleSnapshot[] Entries)
    : MarketEvent(ObservedAt, Player);

public sealed record PurchaseRequested(
    DateTimeOffset ObservedAt, PlayerContext Player, PurchaseSnapshot Purchase)
    : MarketEvent(ObservedAt, Player);

public sealed record PurchaseConfirmed(
    DateTimeOffset ObservedAt, PlayerContext Player, uint ItemId, uint Quantity)
    : MarketEvent(ObservedAt, Player);

public sealed record TaxesReceived(
    DateTimeOffset ObservedAt, PlayerContext Player, TaxSnapshot Taxes)
    : MarketEvent(ObservedAt, Player);

public sealed record Tick(DateTimeOffset ObservedAt, PlayerContext Player)
    : MarketEvent(ObservedAt, Player);

public sealed record SessionChanged(DateTimeOffset ObservedAt, PlayerContext Player)
    : MarketEvent(ObservedAt, Player);

public sealed record MateriaSnapshot(int MateriaId, int Index);

public sealed record ListingSnapshot(
    uint ItemId,
    ulong ListingId,
    ulong RetainerId,
    ulong? RetainerOwnerId,
    ulong ArtisanId,
    bool IsHq,
    uint PricePerUnit,
    uint Quantity,
    string RetainerName,
    int RetainerCityId,
    bool OnMannequin,
    int Stain1Id,
    int Stain2Id,
    uint TotalTax,
    int MateriaCount,
    MateriaSnapshot[] Materia);

public sealed record SaleSnapshot(
    string BuyerName, bool IsHq, bool OnMannequin,
    uint PricePerUnit, uint Quantity, DateTime PurchaseTime);

public sealed record PurchaseSnapshot(
    ulong ListingId, ulong RetainerId, uint ItemId,
    uint Quantity, uint PricePerUnit, bool IsHq,
    uint TotalTax, int RetainerCityId);

public sealed record TaxSnapshot(
    uint Category,
    uint LimsaLominsa, uint Gridania, uint Uldah, uint Ishgard,
    uint Kugane, uint Crystarium, uint Sharlayan, uint Tuliyollal,
    DateTime ValidUntil);
