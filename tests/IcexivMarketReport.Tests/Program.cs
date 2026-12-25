using System.Text.Json;
using IcexivMarketReport.Models;
using IcexivMarketReport.Services;

namespace IcexivMarketReport.Tests;

internal static class Program
{
    private static readonly DateTimeOffset Now = new(2026, 11, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly PlayerContext Player = new(74, "9007199254740993");

    private static int Main()
    {
        (string Name, Action Test)[] tests =
        [
            ("history before offerings and multiple pages", () =>
            {
                var h = new Harness();
                h.Start(11);
                h.History();
                h.Offerings(Enumerable.Range(1, 10).Select(i => Listing((ulong)i)).ToArray());
                Equal(0, h.Reports.Count);
                h.Offerings([Listing(11)]);
                Equal(1, h.Reports.Count);
                Equal(11, h.Market.Listings.Length);
                Equal(1, h.Market.Entries.Length);
                h.History();
                Equal(1, h.Reports.Count);
            }),
            ("offerings before history", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.Offerings([Listing(1)]);
                Equal(0, h.Reports.Count);
                h.History();
                Equal(1, h.Reports.Count);
            }),
            ("explicitly empty market and history", () =>
            {
                var h = new Harness();
                h.Start(0);
                Equal(0, h.Reports.Count);
                h.History(entries: []);
                Equal(0, h.Market.Listings.Length);
                Equal(0, h.Market.Entries.Length);
                var json = ReportJson.Serialize(h.Market);
                Check(json.Contains("\"listings\":[]") && json.Contains("\"entries\":[]"));
            }),
            ("no start means no complete snapshot", () =>
            {
                var h = new Harness();
                h.Offerings([Listing(1)]);
                h.History();
                Equal(0, h.Reports.Count);
            }),
            ("empty offerings callback is valid for an explicitly empty query", () =>
            {
                var h = new Harness();
                h.Start(0);
                h.Offerings([]);
                h.History(entries: []);
                Equal(1, h.Reports.Count);
                Equal(0, h.Market.Listings.Length);
            }),
            ("empty page is not a positive-count query completion", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.Offerings([]);
                h.History();
                Equal(0, h.Reports.Count);
            }),
            ("partial pages are not an empty snapshot", () =>
            {
                var h = new Harness();
                h.Start(2);
                h.History();
                h.Offerings([Listing(1)]);
                Equal(0, h.Reports.Count);
            }),
            ("different page request ID is rejected", () =>
            {
                var h = new Harness();
                h.Start(2);
                h.History();
                h.Offerings([Listing(1)], requestId: 7);
                h.Offerings([Listing(2)], requestId: 8);
                Equal(0, h.Reports.Count);
                Check(h.Diagnostics.Count > 0);
            }),
            ("too many listings are rejected", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.History();
                h.Offerings([Listing(1), Listing(2)]);
                Equal(0, h.Reports.Count);
            }),
            ("duplicate listings are rejected", () =>
            {
                var h = new Harness();
                h.Start(2);
                h.Offerings([Listing(1)]);
                h.Offerings([Listing(1)]);
                h.History();
                Equal(0, h.Reports.Count);
            }),
            ("mixed items in one page are rejected", () =>
            {
                var h = new Harness();
                h.Start(2);
                h.Offerings([Listing(1), Listing(2) with { ItemId = 6 }]);
                h.History();
                Equal(0, h.Reports.Count);
            }),
            ("history item mismatch is rejected", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.Offerings([Listing(1)]);
                h.History(itemId: 6);
                Equal(0, h.Reports.Count);
            }),
            ("duplicate history is rejected", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.History();
                h.History();
                h.Offerings([Listing(1)]);
                Equal(0, h.Reports.Count);
            }),
            ("world and uploader changes invalidate pairing", () =>
            {
                foreach (var player in new[] { new PlayerContext(75, Player.UploaderId), new PlayerContext(74, "other") })
                {
                    var h = new Harness();
                    h.Start(1);
                    h.Processor.Process(new HistoryReceived(Now, player, 5, [Sale()]));
                    h.Offerings([Listing(1)]);
                    Equal(0, h.Reports.Count);
                }
            }),
            ("overlapping queries are not mixed", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.Start(1);
                h.Offerings([Listing(1)]);
                h.History();
                Equal(0, h.Reports.Count);
                h.At = Now.AddSeconds(11);
                h.Start(1);
                h.History();
                h.Offerings([Listing(2)]);
                Equal(1, h.Reports.Count);
            }),
            ("timeout discards partial query and recovers", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.At = Now.AddSeconds(11);
                h.Processor.Process(new Tick(h.At, Player));
                h.History();
                h.Offerings([Listing(1)]);
                Equal(0, h.Reports.Count);
                h.At = Now.AddSeconds(22);
                h.Start(0);
                h.History(entries: []);
                Equal(1, h.Reports.Count);
            }),
            ("failed and oversized starts are rejected", () =>
            {
                foreach (var start in new[]
                {
                    new QueryStarted(Now, Player, 0x70000003, 1, ""),
                    new QueryStarted(Now, Player, 0, MarketReportProcessor.MaximumListings + 1, ""),
                    new QueryStarted(Now, new PlayerContext(0, "0"), 0, 1, ""),
                })
                {
                    var h = new Harness();
                    h.Processor.Process(start);
                    h.History();
                    h.Offerings([Listing(1)]);
                    Equal(0, h.Reports.Count);
                }
            }),
            ("queue loss invalidates query and purchase", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.RequestPurchase();
                h.Processor.Invalidate(Now, "lost event");
                h.History();
                h.Offerings([Listing(1)]);
                h.ConfirmPurchase();
                Equal(0, h.Reports.Count);
            }),
            ("session reset discards in-flight observations", () =>
            {
                var h = new Harness();
                h.Start(1);
                h.RequestPurchase();
                h.Processor.Process(new SessionChanged(Now, Player));
                h.History();
                h.Offerings([Listing(1)]);
                h.ConfirmPurchase();
                Equal(0, h.Reports.Count);
            }),
            ("successful purchase only prepares deletion", () =>
            {
                var h = new Harness();
                h.RequestPurchase();
                h.ConfirmPurchase();
                Equal("purchase-delete", h.Reports.Single().Kind);
                Equal("/api/74/5/delete", h.Reports.Single().Path);
                Check(h.Reports.Single().Payload is DeleteListingUpload);
                h.ConfirmPurchase();
                Equal(1, h.Reports.Count);
            }),
            ("HQ confirmation offset is accepted", () =>
            {
                var h = new Harness();
                h.RequestPurchase();
                h.ConfirmPurchase(itemId: 1_000_005);
                Equal(1, h.Reports.Count);
            }),
            ("unmatched and failed confirmations never delete", () =>
            {
                var h = new Harness();
                h.ConfirmPurchase();
                h.RequestPurchase();
                h.ConfirmPurchase(quantity: 0);
                h.ConfirmPurchase();
                Equal(0, h.Reports.Count);
            }),
            ("wrong-item confirmation never deletes", () =>
            {
                var h = new Harness();
                h.RequestPurchase();
                h.ConfirmPurchase(itemId: 6);
                Equal(0, h.Reports.Count);
            }),
            ("overlapping and expired purchases never delete", () =>
            {
                var h = new Harness();
                h.RequestPurchase();
                h.RequestPurchase();
                h.ConfirmPurchase();
                Equal(0, h.Reports.Count);
                h.At = Now.AddSeconds(11);
                h.RequestPurchase();
                h.At = Now.AddSeconds(22);
                h.ConfirmPurchase();
                Equal(0, h.Reports.Count);
            }),
            ("eight tax values use the upstream JSON contract", () =>
            {
                var h = new Harness();
                h.Processor.Process(new TaxesReceived(Now, Player,
                    new TaxSnapshot(9, 1, 2, 3, 4, 5, 6, 7, 8, Now.UtcDateTime)));
                var report = h.Reports.Single();
                Equal("tax", report.Kind);
                using var json = JsonDocument.Parse(ReportJson.Serialize(report.Payload));
                var root = json.RootElement;
                Equal(74u, root.GetProperty("worldID").GetUInt32());
                Equal(8u, root.GetProperty("marketTaxRates").GetProperty("tuliyollal").GetUInt32());
                Check(!root.TryGetProperty("validUntil", out _));
            }),
            ("tax report requires a valid current world", () =>
            {
                var h = new Harness();
                h.Processor.Process(new TaxesReceived(Now, new PlayerContext(0, "0"),
                    new TaxSnapshot(9, 1, 2, 3, 4, 5, 6, 7, 8, Now.UtcDateTime)));
                Equal(0, h.Reports.Count);
            }),
            ("payload preserves big IDs, materia, dyes and Unix seconds", () =>
            {
                var listing = Listing(ulong.MaxValue) with
                {
                    RetainerId = 9007199254740993,
                    IsHq = true,
                    Stain1Id = 3,
                    Stain2Id = 4,
                    Materia = [new MateriaSnapshot(212, 2)],
                };
                var payload = ReportPayloads.Market(Player, 5, [listing], [Sale()], Now);
                using var document = JsonDocument.Parse(ReportJson.Serialize(payload));
                var root = document.RootElement;
                Equal(Player.UploaderId, root.GetProperty("uploaderID").GetString());
                var l = root.GetProperty("listings")[0];
                Equal("18446744073709551615", l.GetProperty("listingID").GetString());
                Equal("9007199254740993", l.GetProperty("retainerID").GetString());
                Check(l.GetProperty("hq").GetBoolean());
                Equal(1027, l.GetProperty("stainID").GetInt32());
                Equal(2, l.GetProperty("materia")[0].GetProperty("slotID").GetInt32());
                Equal(Now.ToUnixTimeSeconds(), l.GetProperty("lastReviewTime").GetInt64());
                Equal(Now.AddMinutes(-1).ToUnixTimeSeconds(), root.GetProperty("entries")[0].GetProperty("timestamp").GetInt64());
            }),
            ("missing owner is omitted rather than fabricated", () =>
            {
                var payload = ReportPayloads.Market(Player, 5, [Listing(1) with { RetainerOwnerId = null }], [], Now);
                using var json = JsonDocument.Parse(ReportJson.Serialize(payload));
                Check(!json.RootElement.GetProperty("listings")[0].TryGetProperty("sellerID", out _));
            }),
            ("raw events keep decoded fields and observation context", () =>
            {
                var data = new OfferingsReceived(Now, Player, 7, [Listing(1)]);
                using var json = JsonDocument.Parse(ReportJson.Serialize(data));
                Equal(7, json.RootElement.GetProperty("requestId").GetInt32());
                Equal(5u, json.RootElement.GetProperty("listings")[0].GetProperty("itemId").GetUInt32());
                Equal(Player.UploaderId, json.RootElement.GetProperty("player").GetProperty("uploaderId").GetString());
                Check(json.RootElement.TryGetProperty("observedAt", out _));
            }),
        ];

        var failures = 0;
        foreach (var (name, test) in tests)
        {
            try
            {
                test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {name}: {ex}");
            }
        }
        Console.WriteLine($"{tests.Length - failures}/{tests.Length} market report tests passed.");
        return failures == 0 ? 0 : 1;
    }

    private static ListingSnapshot Listing(ulong id) => new(
        5, id, 100, 200, 0, false, 24, 10, "雇员", 1,
        false, 0, 0, 12, 0, []);

    private static SaleSnapshot Sale() => new(
        "买家", false, false, 25, 20, Now.AddMinutes(-1).UtcDateTime);

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual}.");
    }

    private static void Check(bool condition)
    {
        if (!condition)
            throw new InvalidOperationException("Assertion failed.");
    }

    private sealed class Harness
    {
        public readonly List<PreparedReport> Reports = [];
        public readonly List<string> Diagnostics = [];
        public readonly MarketReportProcessor Processor;
        public DateTimeOffset At = Now;
        public MarketUpload Market => (MarketUpload)Reports.Single().Payload;

        public Harness() => Processor = new MarketReportProcessor(Reports.Add, Diagnostics.Add);
        public void Start(uint expected) => Processor.Process(new QueryStarted(At, Player, 0, expected, "00000000"));
        public void Offerings(ListingSnapshot[] listings, int requestId = 7) =>
            Processor.Process(new OfferingsReceived(At, Player, requestId, listings));
        public void History(uint itemId = 5, SaleSnapshot[]? entries = null) =>
            Processor.Process(new HistoryReceived(At, Player, itemId, entries ?? [Sale()]));
        public void RequestPurchase() => Processor.Process(new PurchaseRequested(At, Player,
            new PurchaseSnapshot(1, 100, 5, 10, 24, false, 12, 1)));
        public void ConfirmPurchase(uint itemId = 5, uint quantity = 10) =>
            Processor.Process(new PurchaseConfirmed(At, Player, itemId, quantity));
    }
}
