using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using System;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game;
using GilTracker.Sources;
using GilTracker.Windows;

namespace GilTracker;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IGameInventory GameInventory { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IAddonLifecycle AddonLifecycle { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/gil";

    public Configuration Configuration { get; init; }
    public readonly WindowSystem WindowSystem = new("GilTracker");
    private ConfigWindow ConfigWindow { get; init; }
    private MainWindow MainWindow { get; init; }
    public readonly GilSourceManager SourceManager = new();

    public Plugin()
    {
        Configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();

        ConfigWindow = new ConfigWindow(this);
        MainWindow = new MainWindow(this);

        WindowSystem.AddWindow(ConfigWindow);
        WindowSystem.AddWindow(MainWindow);

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Toggle the Gil Tracker window."
        });

        PluginInterface.UiBuilder.Draw += WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi += ToggleMainUi;

        GameInventory.InventoryChangedRaw += OnInventoryChangedRaw;
        ClientState.Login += OnLogin;

        SourceManager.Register(new RetainerSource());
        SourceManager.Register(new QuestSource(AddonLifecycle));
        SourceManager.Register(new MarketBoardSource(AddonLifecycle));
        SourceManager.Register(new TeleportSource(AddonLifecycle));

        AddonLifecycle.RegisterListener(AddonEvent.PostSetup, OnAnyAddonOpen);
        AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, OnAnyAddonClose);

        if (ClientState.IsLoggedIn)
        {
            CheckUnknownDelta("plugin load");
        }
    }

    public void Dispose()
    {
        GameInventory.InventoryChangedRaw -= OnInventoryChangedRaw;
        ClientState.Login -= OnLogin;
        AddonLifecycle.UnregisterListener(AddonEvent.PostSetup, OnAnyAddonOpen);
        AddonLifecycle.UnregisterListener(AddonEvent.PreFinalize, OnAnyAddonClose);
        SourceManager.Dispose();
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;

        WindowSystem.RemoveAllWindows();
        ConfigWindow.Dispose();
        MainWindow.Dispose();

        CommandManager.RemoveHandler(CommandName);

        if (ClientState.IsLoggedIn)
        {
            var currentGil = GetCurrentGil();
            if (currentGil != 0)
            {
                Configuration.LastKnownGil = (int)currentGil;
                Configuration.Save();
            }
        }
    }

    private void OnInventoryChangedRaw(System.Collections.Generic.IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (!ClientState.IsLoggedIn) return;

        foreach (var args in events)
        {
            if (args is InventoryItemChangedArgs changed2)
                Log.Debug($"[GilTracker] raw: event={args.Type} container={args.Item.ContainerType} itemId={args.Item.ItemId} qty={changed2.OldItemState.Quantity}->{changed2.Item.Quantity}");
            else
                Log.Debug($"[GilTracker] raw: event={args.Type} container={args.Item.ContainerType} itemId={args.Item.ItemId} qty={args.Item.Quantity}");
        }

        foreach (var args in events)
        {
            if (args.Item.ContainerType != GameInventoryType.Currency || args.Item.ItemId != 1) continue;
            if (args is not InventoryItemChangedArgs changed) continue;

            if (Configuration.LastKnownGil == -1)
            {
                Configuration.LastKnownGil = changed.OldItemState.Quantity;
            }
            else if (changed.OldItemState.Quantity != Configuration.LastKnownGil)
            {
                var unknownDelta = changed.OldItemState.Quantity - Configuration.LastKnownGil;
                var unknownRecord = new GilRecord
                {
                    Time = DateTime.Now,
                    Delta = unknownDelta,
                    Total = changed.OldItemState.Quantity,
                    Note = "unknown",
                };
                GilStorage.Append(unknownRecord);
                MainWindow.AddRecord(unknownRecord);
                Log.Information($"[GilTracker] unknown delta detected: {unknownDelta:+#;-#;0} total={changed.OldItemState.Quantity}");
                Configuration.LastKnownGil = changed.OldItemState.Quantity;
            }

            var delta = changed.Item.Quantity - changed.OldItemState.Quantity;
            if (delta == 0) continue;

            var source = SourceManager.Detect(delta, events);

            var record = new GilRecord
            {
                Time = DateTime.Now,
                Delta = delta,
                Total = changed.Item.Quantity,
                Note = source ?? string.Empty,
            };
            GilStorage.Append(record);
            MainWindow.AddRecord(record);
            Log.Information($"[GilTracker] delta={delta:+#;-#;0} total={changed.Item.Quantity} source={source ?? "未知"}");
            Configuration.LastKnownGil = changed.Item.Quantity;
        }
    }

    private unsafe void OnLogin()
    {
        if (!ClientState.IsLoggedIn) return;
        CheckUnknownDelta("login");
    }

    private void CheckUnknownDelta(string context)
    {
        var currentGil = GetCurrentGil();
        if (currentGil == 0) return;

        if (Configuration.LastKnownGil != -1 && currentGil != Configuration.LastKnownGil)
        {
            var unknownDelta = (int)currentGil - Configuration.LastKnownGil;
            var unknownRecord = new GilRecord
            {
                Time = DateTime.Now,
                Delta = unknownDelta,
                Total = (int)currentGil,
                Note = "unknown",
            };
            GilStorage.Append(unknownRecord);
            MainWindow.AddRecord(unknownRecord);
            Log.Information($"[GilTracker] unknown delta detected at {context}: {unknownDelta:+#;-#;0} total={currentGil}");
        }

        Configuration.LastKnownGil = (int)currentGil;
        Configuration.Save();
    }

    private unsafe uint GetCurrentGil()
    {
        try
        {
            var inventoryManager = InventoryManager.Instance();
            if (inventoryManager == null) return 0;
            return inventoryManager->GetGil();
        }
        catch (Exception ex)
        {
            Log.Error($"[GilTracker] Failed to get current gil: {ex.Message}");
        }
        return 0;
    }

    private void OnAnyAddonOpen(AddonEvent type, AddonArgs args)
    {
        Log.Debug($"[GilTracker] addon opened: {args.AddonName}");
    }

    private void OnAnyAddonClose(AddonEvent type, AddonArgs args)
    {
        Log.Debug($"[GilTracker] addon closed: {args.AddonName}");
    }

    private void OnCommand(string command, string args) => MainWindow.Toggle();
    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
