using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Channels;
using Dalamud.Game.Network.Structures;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Network;
using IcexivMarketUploader.Models;

namespace IcexivMarketUploader.Services;

public sealed class MarketCollector : IDisposable
{
    private const int QueueCapacity = 128;

    private readonly IMarketBoard marketBoard;
    private readonly IPlayerState playerState;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly ObservationUploader uploader;
    private readonly object enqueueGate = new();
    private readonly Channel<QueuedEvent> events = Channel.CreateBounded<QueuedEvent>(
        new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task worker;
    private Hook<PacketDispatcher.Delegates.HandleMarketBoardItemRequestStartPacket>? startHook;
    private PlayerContext lastPlayer;
    private DateTimeOffset lastTick;
    private long sequence;
    private long epoch;
    private long receivedCount;
    private long droppedCount;
    private long reportCount;
    private long captureErrorCount;
    private int enabled;
    private int logRawEvents;
    private int logPreparedReports;
    private int disposed;

    public MarketCollector(
        IMarketBoard marketBoard,
        IPlayerState playerState,
        IFramework framework,
        IGameInteropProvider interop,
        IPluginLog log,
        Configuration configuration,
        ObservationUploader uploader)
    {
        this.marketBoard = marketBoard;
        this.playerState = playerState;
        this.framework = framework;
        this.log = log;
        this.uploader = uploader;
        enabled = configuration.Enabled ? 1 : 0;
        logRawEvents = configuration.LogRawEvents ? 1 : 0;
        logPreparedReports = configuration.LogPreparedReports ? 1 : 0;
        lastPlayer = GetPlayer();
        worker = Task.Run(ProcessEvents);

        marketBoard.OfferingsReceived += OnOfferings;
        marketBoard.HistoryReceived += OnHistory;
        marketBoard.PurchaseRequested += OnPurchaseRequested;
        marketBoard.ItemPurchased += OnPurchaseConfirmed;
        marketBoard.TaxRatesReceived += OnTaxes;
        framework.Update += OnUpdate;
        InitializeStartHook(interop);
    }

    public bool Enabled => Volatile.Read(ref enabled) != 0;
    public bool StartHookAvailable => startHook != null;
    public long ReceivedCount => Interlocked.Read(ref receivedCount);
    public long DroppedCount => Interlocked.Read(ref droppedCount);
    public long ReportCount => Interlocked.Read(ref reportCount);

    public void SetEnabled(bool value)
    {
        lock (enqueueGate)
        {
            Volatile.Write(ref enabled, value ? 1 : 0);
            Interlocked.Increment(ref epoch);
        }
    }

    public void SetRawLogging(bool value) => Volatile.Write(ref logRawEvents, value ? 1 : 0);
    public void SetReportLogging(bool value) => Volatile.Write(ref logPreparedReports, value ? 1 : 0);

    private unsafe void InitializeStartHook(IGameInteropProvider interop)
    {
        try
        {
            startHook = interop.HookFromAddress<PacketDispatcher.Delegates.HandleMarketBoardItemRequestStartPacket>(
                PacketDispatcher.Addresses.HandleMarketBoardItemRequestStartPacket.Value,
                OnQueryStarted);
            startHook.Enable();
        }
        catch (Exception ex)
        {
            startHook?.Dispose();
            startHook = null;
            log.Warning(ex,
                "[icexiv-market-uploader] Query-start hook unavailable. Raw events, purchases and taxes remain observable; complete market reports are disabled.");
        }
    }

    private void OnQueryStarted(uint targetId, nint packetData)
    {
        try
        {
            Capture((now, player) =>
            {
                // This function receives the decoded market request payload, not
                // an IPC header. Only its verified first two uint32s are copied.
                if (packetData == 0)
                    throw new InvalidOperationException("Null market request payload.");
                var header = new byte[8];
                Marshal.Copy(packetData, header, 0, header.Length);
                return new QueryStarted(now, player,
                    BinaryPrimitives.ReadUInt32LittleEndian(header),
                    BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4)),
                    Convert.ToHexString(header));
            });
        }
        finally
        {
            // Observation must not suppress or replace the game's processing.
            startHook!.OriginalDisposeSafe(targetId, packetData);
        }
    }

    private void OnOfferings(IMarketBoardCurrentOfferings data) => Capture((now, player) =>
        new OfferingsReceived(now, player, data.RequestId, data.ItemListings.Select(CopyListing).ToArray()));

    private void OnHistory(IMarketBoardHistory data) => Capture((now, player) =>
        new HistoryReceived(now, player, data.ItemId,
            data.HistoryListings.Select(s => new SaleSnapshot(
                s.BuyerName, s.IsHq, s.OnMannequin, s.SalePrice, s.Quantity, s.PurchaseTime)).ToArray()));

    private void OnPurchaseRequested(IMarketBoardPurchaseHandler data) => Capture((now, player) =>
        new PurchaseRequested(now, player, new PurchaseSnapshot(
            data.ListingId, data.RetainerId, data.CatalogId, data.ItemQuantity,
            data.PricePerUnit, data.IsHq, data.TotalTax, data.RetainerCityId)));

    private void OnPurchaseConfirmed(IMarketBoardPurchase data) => Capture((now, player) =>
        new PurchaseConfirmed(now, player, data.CatalogId, data.ItemQuantity));

    private void OnTaxes(IMarketTaxRates data) => Capture((now, player) =>
        new TaxesReceived(now, player, new TaxSnapshot(
            data.Category, data.LimsaLominsaTax, data.GridaniaTax, data.UldahTax,
            data.IshgardTax, data.KuganeTax, data.CrystariumTax,
            data.SharlayanTax, data.TuliyollalTax, data.ValidUntil)));

    private static ListingSnapshot CopyListing(IMarketBoardItemListing data)
    {
        // The public interface omits RetainerOwnerId. Preserve it if the runtime
        // also supplies Dalamud's concrete decoded type; otherwise omit sellerID.
        ulong? owner = data is MarketBoardCurrentOfferings.MarketBoardItemListing concrete
            ? concrete.RetainerOwnerId : null;
        return new ListingSnapshot(
            data.ItemId, data.ListingId, data.RetainerId, owner, data.ArtisanId,
            data.IsHq, data.PricePerUnit, data.ItemQuantity, data.RetainerName,
            data.RetainerCityId, data.OnMannequin, data.Stain1Id, data.Stain2Id,
            data.TotalTax, data.MateriaCount,
            data.Materia.Select(m => new MateriaSnapshot(m.MateriaId, m.Index)).ToArray());
    }

    private PlayerContext GetPlayer() => playerState.IsLoaded
        ? new PlayerContext(playerState.CurrentWorld.RowId, ReportPayloads.Id(playerState.ContentId))
        : new PlayerContext(0, "0");

    private void OnUpdate(IFramework _)
    {
        if (!Enabled || Volatile.Read(ref disposed) != 0)
            return;
        var now = DateTimeOffset.UtcNow;
        var player = GetPlayer();
        if (player != lastPlayer)
        {
            lastPlayer = player;
            Capture((time, context) => new SessionChanged(time, context));
        }
        if (now - lastTick >= TimeSpan.FromSeconds(1))
        {
            lastTick = now;
            Capture((time, context) => new Tick(time, context));
        }
    }

    private void Capture(Func<DateTimeOffset, PlayerContext, MarketEvent> snapshot)
    {
        if (!Enabled || Volatile.Read(ref disposed) != 0)
            return;
        try
        {
            var generation = Interlocked.Read(ref epoch);
            // Copy all data while the event is valid; serialization and report
            // assembly happen on the worker, never inside the native detour.
            var data = snapshot(DateTimeOffset.UtcNow, GetPlayer());
            lock (enqueueGate)
            {
                if (!Enabled || Volatile.Read(ref disposed) != 0 || generation != Interlocked.Read(ref epoch))
                    return;
                // Assigning a sequence and enqueueing must be atomic relative
                // to other producers, otherwise normal scheduling looks like
                // a missing/reordered packet to the single-reader assembler.
                var number = Interlocked.Increment(ref sequence);
                if (data is not Tick and not SessionChanged)
                    Interlocked.Increment(ref receivedCount);
                if (!events.Writer.TryWrite(new QueuedEvent(number, generation, data)))
                    Interlocked.Increment(ref droppedCount);
            }
        }
        catch (Exception ex)
        {
            // Missing an event invalidates pending pairs just like a full queue.
            lock (enqueueGate)
                Interlocked.Increment(ref sequence);
            if (Interlocked.Increment(ref captureErrorCount) == 1)
                log.Error(ex, "[icexiv-market-uploader] Failed to copy a market event; further capture errors are suppressed.");
        }
    }

    private async Task ProcessEvents()
    {
        long previousSequence = 0;
        long activeEpoch = -1;
        long reportedDrops = 0;
        var processor = new MarketReportProcessor(
            report =>
            {
                if (!Enabled || activeEpoch != Interlocked.Read(ref epoch))
                    return;
                Interlocked.Increment(ref reportCount);
                if (report.Kind == "market")
                    uploader.Enqueue(report);
                if (Volatile.Read(ref logPreparedReports) != 0)
                    log.Information("[report] kind={Kind} method=POST path={Path} observedAt={ObservedAt} requestId={RequestId} payload={Payload}",
                        report.Kind, report.Path, report.ObservedAt, report.RequestId?.ToString() ?? "none", ReportJson.Serialize(report.Payload));
            },
            message => log.Warning("[assembly] {Diagnostic}", message));

        try
        {
            await foreach (var entry in events.Reader.ReadAllAsync(cancellation.Token))
            {
                if (!Enabled || entry.Epoch != Interlocked.Read(ref epoch))
                    continue;
                try
                {
                    if (activeEpoch != entry.Epoch)
                    {
                        processor.Reset("collection enabled/disabled");
                        activeEpoch = entry.Epoch;
                        previousSequence = entry.Sequence - 1;
                    }
                    if (entry.Sequence != previousSequence + 1)
                        processor.Invalidate(entry.Data.ObservedAt, "capture queue gap or failed event copy");
                    previousSequence = entry.Sequence;

                    var drops = DroppedCount;
                    if (drops != reportedDrops)
                    {
                        log.Warning("[assembly] Dropped {Count} events due to a full capture queue; partial observations are not reported.", drops - reportedDrops);
                        reportedDrops = drops;
                    }

                    if (entry.Data is not Tick and not SessionChanged && Volatile.Read(ref logRawEvents) != 0)
                        log.Information("[raw] event={Event} sequence={Sequence} data={Data}",
                            entry.Data.GetType().Name, entry.Sequence, ReportJson.Serialize(entry.Data));
                    processor.Process(entry.Data);
                }
                catch (Exception ex)
                {
                    processor.Invalidate(entry.Data.ObservedAt, "event processing failed");
                    log.Error(ex, "[icexiv-market-uploader] Failed to process a captured market event.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // Plugin shutdown; do not complete or emit partial observations.
        }
        finally
        {
            processor.Reset("collector stopped");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        lock (enqueueGate)
        {
            Volatile.Write(ref enabled, 0);
            Interlocked.Increment(ref epoch);
        }
        framework.Update -= OnUpdate;
        marketBoard.OfferingsReceived -= OnOfferings;
        marketBoard.HistoryReceived -= OnHistory;
        marketBoard.PurchaseRequested -= OnPurchaseRequested;
        marketBoard.ItemPurchased -= OnPurchaseConfirmed;
        marketBoard.TaxRatesReceived -= OnTaxes;
        startHook?.Disable();
        startHook?.Dispose();
        events.Writer.TryComplete();
        cancellation.Cancel();
        worker.GetAwaiter().GetResult();
        cancellation.Dispose();
    }

    private sealed record QueuedEvent(long Sequence, long Epoch, MarketEvent Data);
}
