using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using System;
using Dalamud.Game.Inventory;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using SamplePlugin.Sources;
using SamplePlugin.Windows;

namespace SamplePlugin;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IGameInventory GameInventory { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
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
    }

    public void Dispose()
    {
        GameInventory.InventoryChangedRaw -= OnInventoryChangedRaw;
        PluginInterface.UiBuilder.Draw -= WindowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= ToggleConfigUi;
        PluginInterface.UiBuilder.OpenMainUi -= ToggleMainUi;

        WindowSystem.RemoveAllWindows();
        ConfigWindow.Dispose();
        MainWindow.Dispose();

        CommandManager.RemoveHandler(CommandName);
    }

    private void OnInventoryChangedRaw(System.Collections.Generic.IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (!ClientState.IsLoggedIn) return;

        foreach (var args in events)
            Log.Debug($"[GilTracker] raw: event={args.Type} container={args.Item.ContainerType} itemId={args.Item.ItemId} qty={args.Item.Quantity}");

        var hasRetainerGil = false;
        foreach (var args in events)
            if (args.Item.ContainerType == GameInventoryType.RetainerGil && args.Item.ItemId == 1)
                hasRetainerGil = true;

        foreach (var args in events)
        {
            if (args.Item.ContainerType != GameInventoryType.Currency || args.Item.ItemId != 1) continue;
            if (args is not InventoryItemChangedArgs changed) continue;

            var delta = changed.Item.Quantity - changed.OldItemState.Quantity;
            if (delta == 0) continue;

            var source = hasRetainerGil ? "雇员" : null;

            Configuration.Records.Add(new GilRecord
            {
                Time = DateTime.Now,
                Delta = delta,
                Total = changed.Item.Quantity,
                Note = source ?? string.Empty,
            });
            Configuration.Save();
            Log.Information($"[GilTracker] delta={delta:+#;-#;0} total={changed.Item.Quantity} source={source ?? "未知"}");
        }
    }

    private void OnCommand(string command, string args) => MainWindow.Toggle();
    public void ToggleConfigUi() => ConfigWindow.Toggle();
    public void ToggleMainUi() => MainWindow.Toggle();
}
