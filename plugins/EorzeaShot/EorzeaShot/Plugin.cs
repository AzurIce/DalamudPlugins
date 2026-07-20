using Dalamud.Game.Command;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace EorzeaShot;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/eorzeashot";

    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;

    private readonly Configuration configuration;
    private readonly GameSnapshotProvider snapshots;
    private readonly MetadataProcessor processor;
    private readonly ScreenshotWatcher watcher;
    private readonly GposeProbeService gposeProbe;
    private readonly NativeScreenshotService? nativeScreenshots;

    public Plugin()
    {
        configuration = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        snapshots = new GameSnapshotProvider(Framework, ClientState, ObjectTable, DataManager, GameGui);
        processor = new MetadataProcessor(Log);
        watcher = new ScreenshotWatcher(snapshots, processor, Log);
        gposeProbe = new GposeProbeService(GameGui, Log);

        try
        {
            nativeScreenshots = new NativeScreenshotService(GameInterop, snapshots, processor, Log);
            nativeScreenshots.SetEnabled(configuration.Enabled);
        }
        catch (Exception exception)
        {
            Log.Error(exception, "[EorzeaShot] Native screenshot hook could not be initialized.");
        }

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "status | on | off | fallback <on|off> | path <目录> | scan | probe",
        });

        if (configuration.Enabled && configuration.EnableFilesystemFallback)
            StartWatcher();
    }

    public void Dispose()
    {
        CommandManager.RemoveHandler(CommandName);
        nativeScreenshots?.Dispose();
        watcher.Dispose();
        snapshots.Dispose();
        processor.Dispose();
    }

    private void OnCommand(string command, string arguments)
    {
        var trimmed = arguments.Trim();
        var split = trimmed.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        switch (split.FirstOrDefault()?.ToLowerInvariant())
        {
            case "on":
                configuration.Enabled = true;
                configuration.Save();
                nativeScreenshots?.SetEnabled(true);
                if (configuration.EnableFilesystemFallback)
                    StartWatcher();
                Log.Information("[EorzeaShot] Enabled.");
                break;
            case "off":
                configuration.Enabled = false;
                configuration.Save();
                nativeScreenshots?.SetEnabled(false);
                watcher.Stop();
                Log.Information("[EorzeaShot] Disabled.");
                break;
            case "fallback":
                SetFallback(split.Length > 1 ? split[1] : string.Empty);
                break;
            case "path":
                SetScreenshotPath(split.Length > 1 ? split[1] : string.Empty);
                break;
            case "scan":
                ProcessNewestScreenshot();
                break;
            case "probe":
                if (split.Length > 1 && split[1].Trim().Equals("reset", StringComparison.OrdinalIgnoreCase))
                    gposeProbe.Reset();
                else
                    LogGposeProbe();
                break;
            default:
                LogStatus();
                break;
        }
    }

    private void SetFallback(string argument)
    {
        var enabled = argument.Trim().ToLowerInvariant() switch
        {
            "on" => true,
            "off" => false,
            _ => (bool?)null,
        };
        if (!enabled.HasValue)
        {
            Log.Warning("[EorzeaShot] Usage: /eorzeashot fallback <on|off>");
            return;
        }

        configuration.EnableFilesystemFallback = enabled.Value;
        configuration.Save();
        if (configuration.Enabled && enabled.Value)
            StartWatcher();
        else
            watcher.Stop();
        Log.Information($"[EorzeaShot] Filesystem fallback {(enabled.Value ? "enabled" : "disabled")}.");
    }

    private void SetScreenshotPath(string argument)
    {
        var path = Unquote(argument);
        if (!Directory.Exists(path))
        {
            Log.Warning("[EorzeaShot] Usage: /eorzeashot path <existing screenshot directory>");
            return;
        }
        configuration.ScreenshotDirectory = Path.GetFullPath(path);
        configuration.Save();
        if (configuration.Enabled && configuration.EnableFilesystemFallback)
            StartWatcher();
    }

    private void StartWatcher()
    {
        var directory = ResolveScreenshotDirectory();
        if (directory is null)
        {
            Log.Warning("[EorzeaShot] Fallback directory was not found. Set it with /eorzeashot path <directory>.");
            return;
        }
        try
        {
            watcher.Start(directory);
        }
        catch (Exception exception)
        {
            Log.Error(exception, $"[EorzeaShot] Could not watch {directory}");
        }
    }

    private void ProcessNewestScreenshot()
    {
        var directory = watcher.DirectoryPath ?? ResolveScreenshotDirectory();
        var snapshot = snapshots.GetLatest();
        if (directory is null || snapshot is null)
        {
            Log.Warning("[EorzeaShot] A screenshot directory and a logged-in character are required.");
            return;
        }
        var newest = Directory.EnumerateFiles(directory)
            .Where(MetadataProcessor.IsSupportedImage)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (newest is null)
        {
            Log.Warning("[EorzeaShot] No PNG or JPEG screenshot was found.");
            return;
        }
        watcher.Process(newest, snapshot);
    }

    private void LogGposeProbe()
    {
        var snapshot = snapshots.CaptureNow(CorrelationKind.ManualScan);
        if (snapshot?.Gpose is not { } gpose)
        {
            Log.Warning("[EorzeaShot] Enter Group Pose before using probe.");
            return;
        }
        Log.Information(
            $"[EorzeaShot] GPose raw: flag48={gpose.RawFlag48}, flag49={gpose.RawFlag49}, " +
            $"float4C={gpose.RawFloat4C:R}, float50={gpose.RawFloat50:R}, dof={gpose.DepthOfFieldEnabled}");
        gposeProbe.Capture();
    }

    private void LogStatus()
    {
        Log.Information(
            $"[EorzeaShot] Enabled={configuration.Enabled}, nativeHook={nativeScreenshots?.Enabled == true}, " +
            $"fallback={configuration.EnableFilesystemFallback}, directory={watcher.DirectoryPath ?? "not watching"}");
        Log.Information("[EorzeaShot] Commands: on | off | fallback <on|off> | path <directory> | scan | probe | status");
    }

    private string? ResolveScreenshotDirectory()
    {
        if (Directory.Exists(configuration.ScreenshotDirectory))
            return configuration.ScreenshotDirectory;

        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var myGames = Path.Combine(documents, "My Games");
        if (!Directory.Exists(myGames))
            return null;
        return Directory.EnumerateDirectories(myGames, "FINAL FANTASY XIV*", SearchOption.TopDirectoryOnly)
            .Select(directory => Path.Combine(directory, "screenshots"))
            .FirstOrDefault(Directory.Exists);
    }

    private static string Unquote(string value) => value.Trim().Trim('"');
}
