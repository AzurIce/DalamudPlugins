using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using IcexivMarketReport.Services;

namespace IcexivMarketReport;

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IMarketBoard MarketBoard { get; private set; } = null!;
    [PluginService] internal static IPlayerState PlayerState { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;

    private static readonly string[] Commands = ["/icexivmarketreport", "/imreport"];
    private readonly Configuration configuration;
    private readonly MarketCollector collector;

    public Plugin()
    {
        configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        collector = new MarketCollector(MarketBoard, PlayerState, Framework, GameInterop, Log, configuration);
        foreach (var command in Commands)
            CommandManager.AddHandler(command, new CommandInfo(OnCommand)
            {
                HelpMessage = "本地市场数据日志：status | on | off | raw on/off | reports on/off。不会上传数据。",
            });
        Log.Information("[icexiv-market-report] Loaded in log-only mode. Collection={Enabled}, raw={Raw}, reports={Reports}, queryStartHook={Hook}.",
            configuration.Enabled, configuration.LogRawEvents, configuration.LogPreparedReports, collector.StartHookAvailable);
        Log.Warning("[icexiv-market-report] Logs may contain character IDs, retainer IDs and player names. Do not share them without redaction. Dalamud's built-in Universalis uploader is independent and is not modified by this plugin.");
    }

    private void OnCommand(string command, string arguments)
    {
        var parts = arguments.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts is ["status"])
        {
            Print($"仅日志；采集={configuration.Enabled}，原始事件={configuration.LogRawEvents}，待上报={configuration.LogPreparedReports}，查询开始Hook={collector.StartHookAvailable}；已收={collector.ReceivedCount}，已组装={collector.ReportCount}，队列丢弃={collector.DroppedCount}。");
            Print("命令：on | off | raw on/off | reports on/off；在 /xllog 中筛选 IcexivMarketReport。");
            return;
        }

        if (parts is ["on"] or ["off"])
        {
            configuration.Enabled = parts[0] == "on";
            collector.SetEnabled(configuration.Enabled);
        }
        else if (parts.Length == 2 && (parts[0] is "raw" or "reports") && (parts[1] is "on" or "off"))
        {
            var value = parts[1] == "on";
            if (parts[0] == "raw")
            {
                configuration.LogRawEvents = value;
                collector.SetRawLogging(value);
            }
            else
            {
                configuration.LogPreparedReports = value;
                collector.SetReportLogging(value);
            }
        }
        else
        {
            Print("用法：/imreport status | on | off | raw on/off | reports on/off");
            return;
        }

        PluginInterface.SavePluginConfig(configuration);
        Print($"采集={configuration.Enabled}，原始事件={configuration.LogRawEvents}，待上报={configuration.LogPreparedReports}；不会发送 HTTP 请求。");
    }

    private static void Print(string text) => Chat.Print($"[icexiv-market-report] {text}");

    public void Dispose()
    {
        foreach (var command in Commands)
            CommandManager.RemoveHandler(command);
        collector.Dispose();
    }
}
