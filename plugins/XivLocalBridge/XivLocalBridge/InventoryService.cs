using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;
using System.Linq;

namespace XivLocalBridge;

using CabinetRow = Lumina.Excel.Sheets.Cabinet;

public sealed class InventoryService : IDisposable
{
    private static readonly LiveContainerDefinition[] LiveContainers =
    [
        new("inventory:1", InventoryContainerKind.Inventory, null, null, 1, InventoryType.Inventory1),
        new("inventory:2", InventoryContainerKind.Inventory, null, null, 2, InventoryType.Inventory2),
        new("inventory:3", InventoryContainerKind.Inventory, null, null, 3, InventoryType.Inventory3),
        new("inventory:4", InventoryContainerKind.Inventory, null, null, 4, InventoryType.Inventory4),
        new("equipped", InventoryContainerKind.Equipped, null, null, null, InventoryType.EquippedItems),
        new("currency", InventoryContainerKind.Currency, null, null, null, InventoryType.Currency),
        new("crystals", InventoryContainerKind.Crystals, null, null, null, InventoryType.Crystals),
        new("keyItems", InventoryContainerKind.KeyItems, null, null, null, InventoryType.KeyItems),
        new("armoury:mainHand", InventoryContainerKind.Armoury, "mainHand", null, null, InventoryType.ArmoryMainHand),
        new("armoury:offHand", InventoryContainerKind.Armoury, "offHand", null, null, InventoryType.ArmoryOffHand),
        new("armoury:head", InventoryContainerKind.Armoury, "head", null, null, InventoryType.ArmoryHead),
        new("armoury:body", InventoryContainerKind.Armoury, "body", null, null, InventoryType.ArmoryBody),
        new("armoury:hands", InventoryContainerKind.Armoury, "hands", null, null, InventoryType.ArmoryHands),
        new("armoury:waist", InventoryContainerKind.Armoury, "waist", null, null, InventoryType.ArmoryWaist),
        new("armoury:legs", InventoryContainerKind.Armoury, "legs", null, null, InventoryType.ArmoryLegs),
        new("armoury:feet", InventoryContainerKind.Armoury, "feet", null, null, InventoryType.ArmoryFeets),
        new("armoury:earrings", InventoryContainerKind.Armoury, "earrings", null, null, InventoryType.ArmoryEar),
        new("armoury:necklace", InventoryContainerKind.Armoury, "necklace", null, null, InventoryType.ArmoryNeck),
        new("armoury:bracelets", InventoryContainerKind.Armoury, "bracelets", null, null, InventoryType.ArmoryWrist),
        new("armoury:rings", InventoryContainerKind.Armoury, "rings", null, null, InventoryType.ArmoryRings),
        new("armoury:soulCrystal", InventoryContainerKind.Armoury, "soulCrystal", null, null, InventoryType.ArmorySoulCrystal),
    ];

    private static readonly InventoryType[] RetainerInventoryTypes =
    [
        InventoryType.RetainerPage1,
        InventoryType.RetainerPage2,
        InventoryType.RetainerPage3,
        InventoryType.RetainerPage4,
        InventoryType.RetainerPage5,
        InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IPluginLog log;
    private readonly EventHub events;
    private readonly (uint RowId, uint ItemId)[] cabinetItems;
    private readonly Dictionary<ulong, string> retainerAliases = [];
    private Dictionary<string, InventoryContainerSnapshot> snapshots = new(StringComparer.Ordinal);
    private DateTime nextScanUtc;
    private long revision;
    private int nextRetainerAlias = 1;

    public InventoryService(
        IFramework framework,
        IClientState clientState,
        IDataManager dataManager,
        IPluginLog log,
        EventHub events)
    {
        this.framework = framework;
        this.clientState = clientState;
        this.log = log;
        this.events = events;
        cabinetItems = dataManager.GetExcelSheet<CabinetRow>()
            .Where(row => row.RowId != 0 && row.Item.RowId != 0)
            .Select(row => (row.RowId, row.Item.RowId))
            .ToArray();

        framework.Update += OnFrameworkUpdate;
        clientState.Logout += OnLogout;
    }

    public InventoryContainerDirectory GetContainers()
    {
        EnsureReady();
        Refresh();
        return Directory();
    }

    public InventoryContainerSnapshot GetContainer(string containerId)
    {
        EnsureReady();
        Refresh();
        if (!snapshots.TryGetValue(containerId, out var snapshot))
            throw new InventoryContainerNotFoundException(containerId);
        return snapshot;
    }

    private void OnFrameworkUpdate(IFramework _)
    {
        var now = DateTime.UtcNow;
        if (now < nextScanUtc || !IsReady())
            return;

        nextScanUtc = now.AddSeconds(1);
        try
        {
            Refresh();
        }
        catch (Exception ex)
        {
            log.Debug($"[InventoryService] Scan skipped: {ex.Message}");
        }
    }

    private void Refresh()
    {
        var captured = CaptureAll().ToDictionary(snapshot => snapshot.ContainerId, StringComparer.Ordinal);
        var changedIds = captured
            .Where(pair => !snapshots.TryGetValue(pair.Key, out var previous) || !previous.ContentEquals(pair.Value))
            .Select(pair => pair.Key)
            .ToHashSet(StringComparer.Ordinal);
        var removedIds = snapshots.Keys.Except(captured.Keys, StringComparer.Ordinal).ToArray();
        var directoryChanged = removedIds.Length > 0 || captured.Any(pair =>
            !snapshots.TryGetValue(pair.Key, out var previous) || !previous.DirectoryEquals(pair.Value));

        if (changedIds.Count == 0 && removedIds.Length == 0)
            return;

        revision++;
        foreach (var pair in captured.ToArray())
        {
            if (changedIds.Contains(pair.Key))
                captured[pair.Key] = pair.Value with { Revision = revision };
            else if (snapshots.TryGetValue(pair.Key, out var previous))
                captured[pair.Key] = previous;
        }

        snapshots = captured;
        if (directoryChanged)
            events.Publish("inventory.containers.changed", Directory());

        foreach (var containerId in changedIds.Order(StringComparer.Ordinal))
        {
            var snapshot = snapshots[containerId];
            log.Debug(
                $"[InventoryService] Container changed: id={containerId}, " +
                $"availability={snapshot.Availability}, items={snapshot.Items.Length}, " +
                $"quantity={snapshot.TotalQuantity}, revision={snapshot.Revision}");
            events.Publish("inventory.container.changed", snapshot);
        }
    }

    private InventoryContainerDirectory Directory()
        => new(
            revision,
            snapshots.Values
                .Select(snapshot => snapshot.Descriptor())
                .OrderBy(descriptor => descriptor.ContainerId, StringComparer.Ordinal)
                .ToArray());

    private unsafe IReadOnlyList<InventoryContainerSnapshot> CaptureAll()
    {
        var result = new List<InventoryContainerSnapshot>();
        var inventoryManager = InventoryManager.Instance();
        foreach (var definition in LiveContainers)
            result.Add(ReadLiveContainer(inventoryManager, definition) ?? Empty(definition));

        var itemFinder = ItemFinderModule.Instance();
        AddSaddlebags(result, inventoryManager, itemFinder);
        AddRetainers(result, inventoryManager, itemFinder);
        result.Add(ReadCabinet(itemFinder));
        result.Add(ReadGlamourDresser(itemFinder));
        return result;
    }

    private static unsafe InventoryContainerSnapshot? ReadLiveContainer(
        InventoryManager* manager,
        LiveContainerDefinition definition)
    {
        if (manager == null)
            return null;
        var container = manager->GetInventoryContainer(definition.InventoryType);
        if (container == null || !container->IsLoaded || container->Items == null)
            return null;

        var items = new List<InventoryItemEntry>();
        for (var slot = 0; slot < container->Size; slot++)
        {
            var item = container->GetInventorySlot(slot);
            if (item == null || item->ItemId == 0)
                continue;
            items.Add(new InventoryItemEntry(
                slot,
                item->GetBaseItemId(),
                Math.Max(1, (int)item->GetQuantity()),
                item->IsHighQuality()));
        }
        return Snapshot(definition, InventoryContainerAvailability.Live, container->Size, items);
    }

    private static InventoryContainerSnapshot Empty(LiveContainerDefinition definition)
        => Snapshot(definition, InventoryContainerAvailability.NotLoaded, null, []);

    private static unsafe void AddSaddlebags(
        List<InventoryContainerSnapshot> result,
        InventoryManager* manager,
        ItemFinderModule* itemFinder)
    {
        var definitions = new[]
        {
            new LiveContainerDefinition("saddlebag:1", InventoryContainerKind.Saddlebag, null, null, 1, InventoryType.SaddleBag1),
            new LiveContainerDefinition("saddlebag:2", InventoryContainerKind.Saddlebag, null, null, 2, InventoryType.SaddleBag2),
            new LiveContainerDefinition("premiumSaddlebag:1", InventoryContainerKind.PremiumSaddlebag, null, null, 1, InventoryType.PremiumSaddleBag1),
            new LiveContainerDefinition("premiumSaddlebag:2", InventoryContainerKind.PremiumSaddlebag, null, null, 2, InventoryType.PremiumSaddleBag2),
        };

        foreach (var definition in definitions)
        {
            var live = ReadLiveContainer(manager, definition);
            if (live != null)
            {
                result.Add(live);
                continue;
            }

            var premium = definition.Kind == InventoryContainerKind.PremiumSaddlebag;
            if (itemFinder == null || !itemFinder->IsSaddleBagCached)
            {
                result.Add(Empty(definition));
                continue;
            }

            var itemIds = premium ? itemFinder->PremiumSaddleBagItemIds : itemFinder->SaddleBagItemIds;
            var counts = premium ? itemFinder->PremiumSaddleBagItemCount : itemFinder->SaddleBagItemCount;
            const int pageSize = 35;
            var offset = ((definition.Index ?? 1) - 1) * pageSize;
            result.Add(ReadCachedItems(definition, itemIds, counts, offset, pageSize));
        }
    }

    private unsafe void AddRetainers(
        List<InventoryContainerSnapshot> result,
        InventoryManager* manager,
        ItemFinderModule* itemFinder)
    {
        if (itemFinder == null || !itemFinder->IsRetainerManagerReady)
            return;

        foreach (var entry in itemFinder->RetainerInventories)
        {
            var retainerId = entry.Item1;
            var inventory = entry.Item2.Value;
            if (inventory == null)
                continue;

            var ownerId = RetainerAlias(retainerId);
            var isCurrent = itemFinder->IsRetainerCurrent(retainerId);
            var inventoryDefinition = new LiveContainerDefinition(
                $"{ownerId}:inventory",
                InventoryContainerKind.RetainerInventory,
                null,
                ownerId,
                null,
                InventoryType.RetainerPage1);
            var equippedDefinition = new LiveContainerDefinition(
                $"{ownerId}:equipped",
                InventoryContainerKind.RetainerEquipped,
                null,
                ownerId,
                null,
                InventoryType.RetainerEquippedItems);

            var liveInventory = isCurrent
                ? ReadCombinedLive(manager, inventoryDefinition, RetainerInventoryTypes)
                : null;
            result.Add(liveInventory ?? ReadCachedItems(
                inventoryDefinition,
                inventory->ItemIds,
                inventory->ItemCount,
                0,
                inventory->ItemIds.Length));

            var liveEquipped = isCurrent ? ReadLiveContainer(manager, equippedDefinition) : null;
            if (liveEquipped != null)
            {
                result.Add(liveEquipped);
            }
            else
            {
                var items = inventory->EquippedItemIds
                    .ToArray()
                    .Select((itemId, slot) => CachedEntry(slot, itemId, 1))
                    .Where(item => item.ItemId != 0)
                    .ToArray();
                result.Add(Snapshot(
                    equippedDefinition,
                    InventoryContainerAvailability.Cached,
                    inventory->EquippedItemIds.Length,
                    items));
            }

            if (!isCurrent)
                continue;

            var marketDefinition = new LiveContainerDefinition(
                $"{ownerId}:market",
                InventoryContainerKind.RetainerMarket,
                null,
                ownerId,
                null,
                InventoryType.RetainerMarket);
            var market = ReadLiveContainer(manager, marketDefinition);
            if (market != null)
                result.Add(market);

            var crystalsDefinition = new LiveContainerDefinition(
                $"{ownerId}:crystals",
                InventoryContainerKind.RetainerCrystals,
                null,
                ownerId,
                null,
                InventoryType.RetainerCrystals);
            var crystals = ReadLiveContainer(manager, crystalsDefinition);
            if (crystals != null)
                result.Add(crystals);
        }
    }

    private static unsafe InventoryContainerSnapshot? ReadCombinedLive(
        InventoryManager* manager,
        LiveContainerDefinition definition,
        IReadOnlyList<InventoryType> inventoryTypes)
    {
        if (manager == null)
            return null;

        var items = new List<InventoryItemEntry>();
        var capacity = 0;
        var loadedContainers = 0;
        foreach (var inventoryType in inventoryTypes)
        {
            var container = manager->GetInventoryContainer(inventoryType);
            if (container == null || !container->IsLoaded || container->Items == null)
                continue;
            loadedContainers++;
            for (var slot = 0; slot < container->Size; slot++)
            {
                var item = container->GetInventorySlot(slot);
                if (item != null && item->ItemId != 0)
                {
                    items.Add(new InventoryItemEntry(
                        capacity + slot,
                        item->GetBaseItemId(),
                        Math.Max(1, (int)item->GetQuantity()),
                        item->IsHighQuality()));
                }
            }
            capacity += container->Size;
        }
        return loadedContainers == inventoryTypes.Count
            ? Snapshot(definition, InventoryContainerAvailability.Live, capacity, items)
            : null;
    }

    private unsafe InventoryContainerSnapshot ReadCabinet(ItemFinderModule* itemFinder)
    {
        var definition = new LiveContainerDefinition(
            "cabinet", InventoryContainerKind.Cabinet, null, null, null, InventoryType.Invalid);
        var uiState = UIState.Instance();
        if (uiState != null && uiState->Cabinet.IsCabinetLoaded())
        {
            var items = cabinetItems
                .Where(item => uiState->Cabinet.IsItemInCabinet(item.RowId))
                .Select(item => new InventoryItemEntry((int)item.RowId, item.ItemId, 1, false))
                .ToArray();
            return Snapshot(definition, InventoryContainerAvailability.Live, cabinetItems.Length, items);
        }

        if (itemFinder == null || itemFinder->CabinetState == 0)
            return Empty(definition);

        var bits = itemFinder->CabinetItemUnlockBits;
        var cachedItems = new List<InventoryItemEntry>();
        foreach (var item in cabinetItems)
        {
            if (IsBitSet(bits, item.RowId))
                cachedItems.Add(new InventoryItemEntry((int)item.RowId, item.ItemId, 1, false));
        }
        return Snapshot(definition, InventoryContainerAvailability.Cached, cabinetItems.Length, cachedItems);
    }

    private static unsafe InventoryContainerSnapshot ReadGlamourDresser(ItemFinderModule* itemFinder)
    {
        var definition = new LiveContainerDefinition(
            "glamourDresser", InventoryContainerKind.GlamourDresser, null, null, null, InventoryType.Invalid);
        var manager = MirageManager.Instance();
        if (manager != null && manager->PrismBoxLoaded)
        {
            var items = manager->PrismBoxItemIds
                .ToArray()
                .Select((itemId, slot) => CachedEntry(slot, itemId, 1))
                .Where(item => item.ItemId != 0)
                .ToArray();
            return Snapshot(definition, InventoryContainerAvailability.Live, manager->PrismBoxItemIds.Length, items);
        }

        if (itemFinder == null || !itemFinder->IsGlamourDresserCached)
            return Empty(definition);

        var cachedItems = itemFinder->GlamourDresserItemIds
            .ToArray()
            .Select((itemId, slot) => CachedEntry(slot, itemId, 1))
            .Where(item => item.ItemId != 0)
            .ToArray();
        return Snapshot(
            definition,
            InventoryContainerAvailability.Cached,
            itemFinder->GlamourDresserItemIds.Length,
            cachedItems);
    }

    private string RetainerAlias(ulong retainerId)
    {
        if (retainerAliases.TryGetValue(retainerId, out var alias))
            return alias;
        alias = $"retainer:{nextRetainerAlias++}";
        retainerAliases.Add(retainerId, alias);
        return alias;
    }

    private static InventoryContainerSnapshot ReadCachedItems(
        LiveContainerDefinition definition,
        Span<uint> itemIds,
        Span<ushort> quantities,
        int offset,
        int length)
    {
        var items = new List<InventoryItemEntry>();
        var limit = Math.Min(Math.Min(itemIds.Length, quantities.Length), offset + length);
        for (var index = offset; index < limit; index++)
        {
            if (itemIds[index] == 0 || quantities[index] == 0)
                continue;
            items.Add(CachedEntry(index - offset, itemIds[index], quantities[index]));
        }
        return Snapshot(definition, InventoryContainerAvailability.Cached, length, items);
    }

    private static InventoryItemEntry CachedEntry(int slot, uint rawItemId, int quantity)
    {
        var hq = rawItemId >= 1_000_000;
        var itemId = hq ? rawItemId - 1_000_000 : rawItemId;
        return new InventoryItemEntry(slot, itemId, Math.Max(1, quantity), hq);
    }

    private static bool IsBitSet(Span<uint> bits, uint bit)
    {
        var index = (int)(bit >> 5);
        return index >= 0 && index < bits.Length && (bits[index] & (1u << (int)(bit & 31))) != 0;
    }

    private static InventoryContainerSnapshot Snapshot(
        LiveContainerDefinition definition,
        InventoryContainerAvailability availability,
        int? capacity,
        IEnumerable<InventoryItemEntry> items)
    {
        var array = items.OrderBy(item => item.Slot).ToArray();
        return new InventoryContainerSnapshot(
            definition.ContainerId,
            definition.Kind,
            definition.Category,
            definition.OwnerId,
            definition.Index,
            availability,
            capacity,
            array.Length,
            array.Sum(item => item.Quantity),
            0,
            array);
    }

    private bool IsReady()
    {
        unsafe
        {
            var playerState = PlayerState.Instance();
            return clientState.IsLoggedIn && playerState != null && playerState->IsLoaded;
        }
    }

    private void EnsureReady()
    {
        if (!clientState.IsLoggedIn)
            throw new CollectionNotLoggedInException();
        if (!IsReady())
            throw new CollectionNotReadyException();
    }

    private void OnLogout(int _, int __)
    {
        if (snapshots.Count > 0)
        {
            snapshots.Clear();
            revision++;
            events.Publish("inventory.containers.changed", Directory());
        }
        retainerAliases.Clear();
        nextRetainerAlias = 1;
    }

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        clientState.Logout -= OnLogout;
    }

    private sealed record LiveContainerDefinition(
        string ContainerId,
        InventoryContainerKind Kind,
        string? Category,
        string? OwnerId,
        int? Index,
        InventoryType InventoryType);
}

public sealed class InventoryContainerNotFoundException(string containerId) : Exception(containerId)
{
    public string ContainerId { get; } = containerId;
}

public enum InventoryContainerKind
{
    Inventory,
    Equipped,
    Armoury,
    Currency,
    Crystals,
    KeyItems,
    Saddlebag,
    PremiumSaddlebag,
    RetainerInventory,
    RetainerEquipped,
    RetainerMarket,
    RetainerCrystals,
    Cabinet,
    GlamourDresser,
}

public enum InventoryContainerAvailability
{
    Live,
    Cached,
    NotLoaded,
}

public sealed record InventoryItemEntry(int Slot, uint ItemId, int Quantity, bool Hq);

public sealed record InventoryContainerDescriptor(
    string ContainerId,
    InventoryContainerKind Kind,
    string? Category,
    string? OwnerId,
    int? Index,
    InventoryContainerAvailability Availability,
    int? Capacity,
    int OccupiedSlots,
    int TotalQuantity,
    long Revision);

public sealed record InventoryContainerDirectory(long Revision, InventoryContainerDescriptor[] Containers);

public sealed record InventoryContainerSnapshot(
    string ContainerId,
    InventoryContainerKind Kind,
    string? Category,
    string? OwnerId,
    int? Index,
    InventoryContainerAvailability Availability,
    int? Capacity,
    int OccupiedSlots,
    int TotalQuantity,
    long Revision,
    InventoryItemEntry[] Items)
{
    public InventoryContainerDescriptor Descriptor()
        => new(
            ContainerId,
            Kind,
            Category,
            OwnerId,
            Index,
            Availability,
            Capacity,
            OccupiedSlots,
            TotalQuantity,
            Revision);

    public bool DirectoryEquals(InventoryContainerSnapshot other)
        => ContainerId == other.ContainerId &&
           Kind == other.Kind &&
           Category == other.Category &&
           OwnerId == other.OwnerId &&
           Index == other.Index &&
           Availability == other.Availability &&
           Capacity == other.Capacity;

    public bool ContentEquals(InventoryContainerSnapshot other)
        => DirectoryEquals(other) &&
           OccupiedSlots == other.OccupiedSlots &&
           TotalQuantity == other.TotalQuantity &&
           Items.AsSpan().SequenceEqual(other.Items);
}
