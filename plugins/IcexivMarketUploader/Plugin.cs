using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using IcexivMarketUploader.Services;

namespace IcexivMarketUploader;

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

    private static readonly string[] Commands = ["/icexivmarketuploader", "/imupl"];
    private readonly Configuration configuration;
    private readonly ObservationUploader uploader;
    private readonly MarketCollector collector;

    public Plugin()
    {
        configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        uploader = new ObservationUploader(configuration, Log);
        collector = new MarketCollector(MarketBoard, PlayerState, Framework, GameInterop, Log, configuration, uploader);
        foreach (var command in Commands)
            CommandManager.AddHandler(command, new CommandInfo(OnCommand)
            {
                HelpMessage = "市场观测上报：status | on/off | upload on/off | url <地址> | raw on/off | reports on/off。",
            });
        Log.Information("[icexiv-market-uploader] Loaded. Collection={Enabled}, upload={Upload}, server={Server}, queryStartHook={Hook}.",
            configuration.Enabled, configuration.UploadEnabled, configuration.ServerUrl, collector.StartHookAvailable);
    }

    private void OnCommand(string command, string arguments)
    {
        var trimmed = arguments.Trim();
        var parts = trimmed.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts is ["status"])
        {
            Print($"采集={configuration.Enabled}，上报={configuration.UploadEnabled}，服务器={configuration.ServerUrl}，原始事件={configuration.LogRawEvents}，待上报日志={configuration.LogPreparedReports}，查询开始Hook={collector.StartHookAvailable}。");
            Print($"事件接收={collector.ReceivedCount}，已组装={collector.ReportCount}，采集丢弃={collector.DroppedCount}；上报成功={uploader.UploadedCount}，失败={uploader.FailedCount}，队列丢弃={uploader.DroppedCount}，最近HTTP={uploader.LastStatus}。");
            Print("命令：on | off | upload on/off | url <地址> | raw on/off | reports on/off");
            return;
        }

        if (parts is ["on"] or ["off"])
        {
            configuration.Enabled = parts[0] == "on";
            collector.SetEnabled(configuration.Enabled);
        }
        else if (parts.Length == 2 && parts[0] == "upload" && parts[1] is "on" or "off")
        {
            configuration.UploadEnabled = parts[1] == "on";
        }
        else if (parts.Length >= 2 && parts[0] == "url")
        {
            var rawUrl = trimmed["url".Length..].Trim();
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                Print($"无效的服务器地址：{rawUrl}");
                return;
            }
            configuration.ServerUrl = rawUrl.TrimEnd('/');
        }
        else if (parts.Length == 2 && (parts[0] is "raw" or "reports") && parts[1] is "on" or "off")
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
            Print("用法：/imupl status | on/off | upload on/off | url <地址> | raw on/off | reports on/off");
            return;
        }

        PluginInterface.SavePluginConfig(configuration);
        Print($"采集={configuration.Enabled}，上报={configuration.UploadEnabled}，服务器={configuration.ServerUrl}。");
    }

    private static void Print(string text) => Chat.Print($"[icexiv-market-uploader] {text}");

    public void Dispose()
    {
        foreach (var command in Commands)
            CommandManager.RemoveHandler(command);
        collector.Dispose();
        uploader.Dispose();
    }
}
