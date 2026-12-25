using IcexivMarketUploader.Models;

namespace IcexivMarketUploader.Services;

// Single-reader state machine, deliberately independent of Dalamud and logging.
// Ambiguous or interrupted observations never become complete-snapshot reports.
public sealed class MarketReportProcessor(
    Action<PreparedReport> report,
    Action<string> diagnostic)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    public const uint MaximumListings = 1000;

    private PendingQuery? query;
    private PurchaseRequested? purchase;
    private DateTimeOffset queryBlockedUntil;
    private DateTimeOffset purchaseBlockedUntil;

    public void Reset(string reason)
    {
        if (query != null || purchase != null)
            diagnostic($"Discarding pending observations: {reason}.");
        query = null;
        purchase = null;
        queryBlockedUntil = default;
        purchaseBlockedUntil = default;
    }

    public void Invalidate(DateTimeOffset now, string reason)
    {
        Reset(reason);
        queryBlockedUntil = now + Timeout;
        purchaseBlockedUntil = now + Timeout;
    }

    public void Process(MarketEvent data)
    {
        Expire(data.ObservedAt);
        switch (data)
        {
            case QueryStarted start:
                Start(start);
                break;
            case OfferingsReceived offerings:
                Offerings(offerings);
                break;
            case HistoryReceived history:
                History(history);
                break;
            case PurchaseRequested request:
                Purchase(request);
                break;
            case PurchaseConfirmed confirmation:
                ConfirmPurchase(confirmation);
                break;
            case TaxesReceived taxes:
                Taxes(taxes);
                break;
            case SessionChanged:
                Reset("player/world changed");
                break;
        }
    }

    private void Start(QueryStarted data)
    {
        if (data.Status != 0)
        {
            // The server explicitly rejected/failed this request (for example
            // 0x70000003 rate limiting -> in-game "try again later"). No pages
            // or history will arrive for it; drop any partial state and do not
            // start a cooldown that would swallow the user's next valid retry.
            query = null;
            diagnostic($"Server rejected market query: status=0x{data.Status:X8}; waiting for a fresh query.");
            return;
        }

        if (query != null || data.ObservedAt < queryBlockedUntil)
        {
            RejectQuery(data.ObservedAt, "overlapping query starts; cannot safely pair the responses");
            return;
        }

        if (data.ExpectedListings > MaximumListings || !data.Player.IsValid)
        {
            RejectQuery(data.ObservedAt,
                $"invalid start: expected={data.ExpectedListings}, playerValid={data.Player.IsValid}");
            return;
        }

        query = new PendingQuery(data);
    }

    private void Offerings(OfferingsReceived data)
    {
        if (query == null)
            return;
        if (!Matches(query.Start, data))
        {
            RejectQuery(data.ObservedAt, "player/world changed during query");
            return;
        }

        // A zero-result response may still have an empty offerings callback.
        // This is not a missing page when the start explicitly announced zero.
        if (data.Listings.Length == 0 && query.Start.ExpectedListings == 0)
        {
            Complete(data.ObservedAt);
            return;
        }

        if (data.Listings.Length is 0 or > 10 ||
            (query.RequestId != null && query.RequestId != data.RequestId))
        {
            RejectQuery(data.ObservedAt, "empty/oversized offerings page or mismatched request ID");
            return;
        }

        query.RequestId = data.RequestId;
        foreach (var listing in data.Listings)
        {
            if (listing.ItemId == 0 || listing.ListingId == 0 ||
                (query.ItemId != null && query.ItemId != listing.ItemId) ||
                !query.ListingIds.Add(listing.ListingId))
            {
                RejectQuery(data.ObservedAt, "mixed item IDs or duplicate/invalid listing IDs");
                return;
            }
            query.ItemId = listing.ItemId;
            query.Listings.Add(listing);
        }

        if (query.Listings.Count > query.Start.ExpectedListings)
        {
            RejectQuery(data.ObservedAt, "received more listings than announced");
            return;
        }
        Complete(data.ObservedAt);
    }

    private void History(HistoryReceived data)
    {
        if (query == null)
            return;
        if (!Matches(query.Start, data) || data.ItemId == 0 || data.Entries.Length > 20 ||
            query.History != null || (query.ItemId != null && query.ItemId != data.ItemId))
        {
            RejectQuery(data.ObservedAt, "mismatched/duplicate history or player/world");
            return;
        }

        query.ItemId = data.ItemId;
        query.History = data.Entries;
        Complete(data.ObservedAt);
    }

    private void Complete(DateTimeOffset observedAt)
    {
        if (query?.History == null || query.ItemId == null ||
            query.Listings.Count != query.Start.ExpectedListings)
            return;

        var completed = query;
        query = null;
        report(new PreparedReport(
            "market", "/upload/{apiKey}", observedAt, completed.RequestId,
            ReportPayloads.Market(completed.Start.Player, completed.ItemId.Value,
                completed.Listings, completed.History, completed.Start.ObservedAt)));
    }

    private void Purchase(PurchaseRequested data)
    {
        if (purchase != null || data.ObservedAt < purchaseBlockedUntil)
        {
            purchase = null;
            purchaseBlockedUntil = data.ObservedAt + Timeout;
            diagnostic("Discarding overlapping purchase requests; cannot safely pair the confirmation.");
            return;
        }
        if (!data.Player.IsValid || data.Purchase.ItemId == 0 || data.Purchase.Quantity == 0)
        {
            diagnostic("Ignoring purchase request without a valid player/item/quantity.");
            return;
        }
        purchase = data;
    }

    private void ConfirmPurchase(PurchaseConfirmed data)
    {
        var pending = purchase;
        purchase = null;
        if (pending == null)
            return;

        var item = pending.Purchase;
        if (!Matches(pending, data) || item.Quantity != data.Quantity ||
            (data.ItemId != item.ItemId && (ulong)data.ItemId != (ulong)item.ItemId + 1_000_000))
        {
            diagnostic("Purchase confirmation did not match the request; no deletion report generated.");
            purchaseBlockedUntil = data.ObservedAt + Timeout;
            return;
        }

        report(new PreparedReport(
            "purchase-delete", $"/api/{pending.Player.WorldId}/{item.ItemId}/delete",
            data.ObservedAt, null,
            new DeleteListingUpload(pending.Player.UploaderId,
                ReportPayloads.Id(item.ListingId), ReportPayloads.Id(item.RetainerId),
                item.PricePerUnit, item.Quantity)));
    }

    private void Taxes(TaxesReceived data)
    {
        if (!data.Player.IsValid)
        {
            diagnostic("Ignoring tax report without a valid player/world.");
            return;
        }
        var t = data.Taxes;
        report(new PreparedReport(
            "tax", "/upload/{apiKey}", data.ObservedAt, null,
            new TaxUpload(data.Player.WorldId, data.Player.UploaderId,
                new TaxRatesUpload(t.LimsaLominsa, t.Gridania, t.Uldah, t.Ishgard,
                    t.Kugane, t.Crystarium, t.Sharlayan, t.Tuliyollal))));
    }

    private void Expire(DateTimeOffset now)
    {
        if (query != null && now - query.Start.ObservedAt >= Timeout)
            RejectQuery(now, $"query timed out with {query.Listings.Count}/{query.Start.ExpectedListings} listings and history={query.History != null}");
        if (purchase != null && now - purchase.ObservedAt >= Timeout)
        {
            purchase = null;
            purchaseBlockedUntil = now + Timeout;
            diagnostic("Purchase request timed out without a matching confirmation.");
        }
    }

    private void RejectQuery(DateTimeOffset now, string reason)
    {
        query = null;
        queryBlockedUntil = now + Timeout;
        diagnostic($"Discarding market query: {reason}. Waiting for a fresh query after a 10-second cooldown.");
    }

    private static bool Matches(MarketEvent first, MarketEvent next) =>
        first.Player == next.Player && next.ObservedAt >= first.ObservedAt;

    private sealed class PendingQuery(QueryStarted start)
    {
        public QueryStarted Start { get; } = start;
        public uint? ItemId { get; set; }
        public int? RequestId { get; set; }
        public List<ListingSnapshot> Listings { get; } = [];
        public HashSet<ulong> ListingIds { get; } = [];
        public SaleSnapshot[]? History { get; set; }
    }
}
