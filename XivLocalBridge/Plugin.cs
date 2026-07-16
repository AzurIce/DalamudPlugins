using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using System;

namespace XivLocalBridge;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static ICondition Condition { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private const string CommandName = "/xivbridge";
    private readonly Configuration configuration;
    private readonly EventHub events = new();
    private readonly GameEventSource gameEvents;
    private readonly FishingEventSource fishingEvents;
    private readonly CollectionService collectionService;
    private readonly LocalWebSocketServer server;

    public Plugin()
    {
        configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        collectionService = new CollectionService(Framework, ClientState, DataManager, Log, events);
        var requests = new RequestRouter(Framework, Log, collectionService);
        server = new LocalWebSocketServer(configuration, Log, events, requests);
        gameEvents = new GameEventSource(ClientState, Condition, events);
        fishingEvents = new FishingEventSource(Framework, ClientState, Log, events);
        server.EnsureDesiredState();
        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "status | on | off | token | test",
        });
    }

    private void OnCommand(string command, string arguments)
    {
        switch (arguments.Trim().ToLowerInvariant())
        {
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
                Log.Information($"[XivLocalBridge] New URL: {server.Url}");
                break;
            case "test":
                events.Publish("bridge.test", new { message = "hello", source = "command" });
                break;
            default:
                Log.Information($"[XivLocalBridge] Running={server.IsRunning}, clients={server.ClientCount}");
                Log.Information($"[XivLocalBridge] URL: {server.Url}");
                break;
        }
    }

    public void Dispose()
    {
        CommandManager.RemoveHandler(CommandName);
        gameEvents.Dispose();
        fishingEvents.Dispose();
        collectionService.Dispose();
        server.Dispose();
    }
}
