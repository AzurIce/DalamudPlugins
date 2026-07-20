using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;

namespace ApiBridge;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/apibridge";
    private const string LegacyCommandName = "/xivbridge";
    private readonly Configuration configuration;
    private readonly EventHub events = new();
    private readonly GameEventSource gameEvents;
    private readonly FishingEventSource fishingEvents;
    private readonly InventoryService inventoryService;
    private readonly CollectionService collectionService;
    private readonly LocalWebSocketServer server;
    private readonly WindowSystem windowSystem = new("ApiBridge");
    private readonly SettingsWindow settingsWindow;

    internal Configuration Configuration => configuration;
    internal LocalWebSocketServer Server => server;

    public Plugin()
    {
        configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        inventoryService = new InventoryService(Framework, ClientState, DataManager, Log, events);
        collectionService = new CollectionService(Framework, ClientState, DataManager, Log, events);
        var requests = new RequestRouter(Framework, Log, collectionService, inventoryService);
        server = new LocalWebSocketServer(configuration, Log, events, requests);
        gameEvents = new GameEventSource(ClientState, Condition, events);
        fishingEvents = new FishingEventSource(Framework, ClientState, Log, events);
        settingsWindow = new SettingsWindow(this);
        windowSystem.AddWindow(settingsWindow);
        PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi += OpenSettings;
        server.EnsureDesiredState();
        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "打开设置 | status | on | off | token | test",
        });
        CommandManager.AddHandler(LegacyCommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "API Bridge 的兼容命令；请改用 /apibridge",
            ShowInHelp = false,
        });
    }

    private void OnCommand(string command, string arguments)
    {
        switch (arguments.Trim().ToLowerInvariant())
        {
            case "":
            case "config":
            case "settings":
                OpenSettings();
                break;
            case "on":
                configuration.Enabled = true;
                configuration.Save();
                server.Start();
                break;
            case "off":
                configuration.Enabled = false;
                configuration.Save();
                server.Stop();
                break;
            case "token":
                server.RegenerateToken();
                Log.Information($"[ApiBridge] New URL: {server.Url}");
                break;
            case "test":
                events.Publish("bridge.test", new { message = "hello", source = "command" });
                break;
            default:
                Log.Information($"[ApiBridge] Running={server.IsRunning}, clients={server.ClientCount}");
                Log.Information($"[ApiBridge] URL: {server.Url}");
                break;
        }
    }

    private void OpenSettings() => settingsWindow.IsOpen = true;

    public void Dispose()
    {
        CommandManager.RemoveHandler(CommandName);
        CommandManager.RemoveHandler(LegacyCommandName);
        PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        PluginInterface.UiBuilder.OpenConfigUi -= OpenSettings;
        windowSystem.RemoveAllWindows();
        gameEvents.Dispose();
        fishingEvents.Dispose();
        collectionService.Dispose();
        inventoryService.Dispose();
        server.Dispose();
    }
}
