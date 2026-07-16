using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Component.Exd;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;

namespace XivLocalBridge;

using CabinetRow = Lumina.Excel.Sheets.Cabinet;

public sealed class CollectionService : IDisposable
{
    private static readonly InventoryType[] PlayerInventoryTypes =
    [
        InventoryType.Inventory1,
        InventoryType.Inventory2,
        InventoryType.Inventory3,
        InventoryType.Inventory4,
        InventoryType.EquippedItems,
    ];

    private static readonly InventoryType[] ArmouryTypes =
    [
        InventoryType.ArmoryMainHand,
        InventoryType.ArmoryOffHand,
        InventoryType.ArmoryHead,
        InventoryType.ArmoryBody,
        InventoryType.ArmoryHands,
        InventoryType.ArmoryWaist,
        InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets,
        InventoryType.ArmoryEar,
        InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist,
        InventoryType.ArmoryRings,
        InventoryType.ArmorySoulCrystal,
    ];

    private static readonly InventoryType[] SaddlebagTypes =
    [
        InventoryType.SaddleBag1,
        InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1,
        InventoryType.PremiumSaddleBag2,
    ];

    private static readonly InventoryType[] RetainerTypes =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
        InventoryType.RetainerEquippedItems,
        InventoryType.RetainerMarket,
    ];

    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IDataManager dataManager;
    private readonly IPluginLog log;
    private readonly EventHub events;
    private readonly Dictionary<string, CollectionSourceSnapshot> lastSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<uint>> observedSourceItems = new(StringComparer.Ordinal);
    private readonly HashSet<uint> watchedLockedItems = [];
    private readonly Queue<uint> unlockScanQueue = [];
    private DateTime nextSourceScanUtc;
    private DateTime nextUnlockScanUtc;

    public CollectionService(
        IFramework framework,
        IClientState clientState,
        IDataManager dataManager,
        IPluginLog log,
        EventHub events)
    {
        this.framework = framework;
        this.clientState = clientState;
        this.dataManager = dataManager;
        this.log = log;
        this.events = events;
        framework.Update += OnFrameworkUpdate;
        clientState.Logout += OnLogout;
    }

    public unsafe IReadOnlyList<ItemUnlockStatus> GetItemUnlockStatuses(IReadOnlyList<uint> itemIds)
    {
        EnsureReady();

        var uiState = UIState.Instance();
        if (uiState == null)
            throw new CollectionNotReadyException();
        var exdModule = Framework.Instance()->ExdModule;
        var itemSheet = exdModule == null ? null : exdModule->GetSheetByName("Item");
        if (exdModule == null || itemSheet == null)
            throw new CollectionNotReadyException();

        var statuses = new List<ItemUnlockStatus>(itemIds.Count);
        foreach (var itemId in itemIds)
        {
            var row = exdModule->GetRowBySheetAndRowId(itemSheet, itemId);
            var status = row == null ? ItemUnlockState.NotFound : uiState->IsItemActionUnlocked(row) switch
            {
                1 => ItemUnlockState.Unlocked,
                2 => ItemUnlockState.Locked,
                3 => ItemUnlockState.NotReady,
                _ => ItemUnlockState.Unsupported,
            };
            statuses.Add(new ItemUnlockStatus(itemId, status));
            if (status == ItemUnlockState.Locked)
            {
                if (watchedLockedItems.Add(itemId))
                    unlockScanQueue.Enqueue(itemId);
            }
            else
                watchedLockedItems.Remove(itemId);
        }
        return statuses;
    }

    public unsafe IReadOnlyList<CollectionSourceSnapshot> GetSourceSnapshots()
    {
        EnsureReady();

        return new[]
        {
            ReadInventorySource("inventory", PlayerInventoryTypes),
            ReadInventorySource("armoury", ArmouryTypes),
            ReadInventorySource("saddlebag", SaddlebagTypes),
            ReadInventorySource("retainer", RetainerTypes),
            ReadCabinetSource(),
            ReadGlamourDresserSource(),
        }.Select(CaptureObservedItems).ToArray();
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        var now = DateTime.UtcNow;
        if (now >= nextSourceScanUtc)
        {
            nextSourceScanUtc = now.AddSeconds(1);
            PublishChangedSources();
        }
        if (now >= nextUnlockScanUtc)
        {
            nextUnlockScanUtc = now.AddSeconds(1);
            PublishNewUnlocks();
        }
    }

    private void PublishChangedSources()
    {
        if (!IsReady())
        {
            lastSources.Clear();
            return;
        }

        try
        {
            foreach (var snapshot in GetSourceSnapshots())
            {
                if (lastSources.TryGetValue(snapshot.Source, out var previous) && previous.Equals(snapshot))
                    continue;
                lastSources[snapshot.Source] = snapshot;
                log.Debug(
                    $"[CollectionService] Source changed: source={snapshot.Source}, " +
                    $"availability={snapshot.Availability}, items={snapshot.ItemIds.Length}, " +
                    $"observed={snapshot.ObservedItemIds?.Length ?? 0}, " +
                    $"loaded=[{string.Join(',', snapshot.LoadedContainers)}]");
                events.Publish("collection.source.changed", snapshot);
            }
        }
        catch (Exception ex)
        {
            log.Debug($"[CollectionService] Source scan skipped: {ex.Message}");
        }
    }

    private unsafe void PublishNewUnlocks()
    {
        if (!IsReady() || watchedLockedItems.Count == 0)
            return;

        try
        {
            var uiState = UIState.Instance();
            if (uiState == null)
                return;
            var exdModule = Framework.Instance()->ExdModule;
            var itemSheet = exdModule == null ? null : exdModule->GetSheetByName("Item");
            if (exdModule == null || itemSheet == null)
                return;

            const int maxChecksPerScan = 64;
            var checks = Math.Min(maxChecksPerScan, unlockScanQueue.Count);
            for (var index = 0; index < checks; index++)
            {
                var itemId = unlockScanQueue.Dequeue();
                if (!watchedLockedItems.Contains(itemId))
                    continue;
                var row = exdModule->GetRowBySheetAndRowId(itemSheet, itemId);
                if (row != null && uiState->IsItemActionUnlocked(row) == 1)
                {
                    watchedLockedItems.Remove(itemId);
                    events.Publish("collection.item.unlocked", new { itemId });
                }
                else
                {
                    unlockScanQueue.Enqueue(itemId);
                }
            }
        }
        catch (Exception ex)
        {
            log.Debug($"[CollectionService] Unlock scan skipped: {ex.Message}");
        }
    }

    private bool IsReady()
    {
        unsafe
        {
            var playerState = PlayerState.Instance();
            return clientState.IsLoggedIn && playerState != null && playerState->IsLoaded;
        }
    }

    private CollectionSourceSnapshot CaptureObservedItems(CollectionSourceSnapshot snapshot)
    {
        if (!observedSourceItems.TryGetValue(snapshot.Source, out var observed))
        {
            observed = [];
            observedSourceItems.Add(snapshot.Source, observed);
        }
        observed.UnionWith(snapshot.ItemIds);
        return snapshot with { ObservedItemIds = observed.Order().ToArray() };
    }

    private void OnLogout(int _, int __)
    {
        lastSources.Clear();
        observedSourceItems.Clear();
        watchedLockedItems.Clear();
        unlockScanQueue.Clear();
    }

    private void EnsureReady()
    {
        if (!clientState.IsLoggedIn)
            throw new CollectionNotLoggedInException();
        if (!IsReady())
            throw new CollectionNotReadyException();
    }

    private static unsafe CollectionSourceSnapshot ReadInventorySource(string source, InventoryType[] types)
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return new CollectionSourceSnapshot(source, CollectionSourceAvailability.NotLoaded, [], []);

        var loaded = new List<string>();
        var itemIds = new HashSet<uint>();
        foreach (var type in types)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded || container->Items == null)
                continue;

            loaded.Add(type.ToString());
            for (var slot = 0; slot < container->Size; slot++)
            {
                var item = container->Items + slot;
                if (item->ItemId != 0)
                    itemIds.Add(item->GetBaseItemId());
            }
        }

        var availability = loaded.Count == 0
            ? CollectionSourceAvailability.NotLoaded
            : loaded.Count == types.Length
                ? CollectionSourceAvailability.Available
                : CollectionSourceAvailability.Partial;
        return Snapshot(source, availability, itemIds, loaded);
    }

    private unsafe CollectionSourceSnapshot ReadCabinetSource()
    {
        var uiState = UIState.Instance();
        if (uiState == null || !uiState->Cabinet.IsCabinetLoaded())
            return new CollectionSourceSnapshot("cabinet", CollectionSourceAvailability.NotLoaded, [], []);

        var itemIds = new HashSet<uint>();
        var sheet = dataManager.GetExcelSheet<CabinetRow>();
        foreach (var row in sheet)
        {
            if (uiState->Cabinet.IsItemInCabinet(row.RowId) && row.Item.RowId != 0)
                itemIds.Add(row.Item.RowId);
        }
        return Snapshot("cabinet", CollectionSourceAvailability.Available, itemIds, ["Cabinet"]);
    }

    private static unsafe CollectionSourceSnapshot ReadGlamourDresserSource()
    {
        var manager = MirageManager.Instance();
        if (manager == null || !manager->PrismBoxLoaded)
            return new CollectionSourceSnapshot("glamourDresser", CollectionSourceAvailability.NotLoaded, [], []);

        var itemIds = manager->PrismBoxItemIds
            .ToArray()
            .Where(itemId => itemId != 0)
            .Select(NormalizeItemId)
            .ToHashSet();
        return Snapshot("glamourDresser", CollectionSourceAvailability.Available, itemIds, ["PrismBox"]);
    }

    private static uint NormalizeItemId(uint itemId) => itemId > 1_000_000 ? itemId - 1_000_000 : itemId;

    private static CollectionSourceSnapshot Snapshot(
        string source,
        CollectionSourceAvailability availability,
        IEnumerable<uint> itemIds,
        IEnumerable<string> loadedContainers)
        => new(
            source,
            availability,
            itemIds.Order().ToArray(),
            loadedContainers.Order(StringComparer.Ordinal).ToArray());

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        clientState.Logout -= OnLogout;
    }
}

public sealed class CollectionNotReadyException : Exception;
public sealed class CollectionNotLoggedInException : Exception;

public enum ItemUnlockState
{
    Unlocked,
    Locked,
    NotReady,
    Unsupported,
    NotFound,
}

public sealed record ItemUnlockStatus(uint ItemId, ItemUnlockState Status);

public enum CollectionSourceAvailability
{
    Available,
    Partial,
    NotLoaded,
}

public sealed record CollectionSourceSnapshot(
    string Source,
    CollectionSourceAvailability Availability,
    uint[] ItemIds,
    string[] LoadedContainers,
    uint[]? ObservedItemIds = null)
{
    public bool Equals(CollectionSourceSnapshot? other)
        => other != null &&
           Source == other.Source &&
           Availability == other.Availability &&
           ItemIds.AsSpan().SequenceEqual(other.ItemIds) &&
           LoadedContainers.AsSpan().SequenceEqual(other.LoadedContainers) &&
           (ObservedItemIds ?? []).AsSpan().SequenceEqual(other.ObservedItemIds ?? []);

    public override int GetHashCode() => HashCode.Combine(Source, Availability, ItemIds.Length, LoadedContainers.Length, ObservedItemIds?.Length ?? 0);
}
