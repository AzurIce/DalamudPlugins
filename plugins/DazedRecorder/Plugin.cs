using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;

namespace DazedRecorder;

public sealed class Plugin : IDalamudPlugin
{
    private const string Command = "/dazedrec";
    private const string TargetGameVersion = "2026.11.25.0000.0000";
    private readonly IFramework framework;
    private readonly IClientState client;
    private readonly IObjectTable objects;
    private readonly ICommandManager commands;
    private readonly IChatGui chat;
    private readonly IPluginLog log;
    private readonly string dalamudVersion;
    private readonly string clientStructsVersion;
    private readonly string exportDirectory;
    private readonly object gate = new();
    private ActiveRecording? active;
    private Recording? pendingExport;
    private bool disposed;

    public Plugin(IDalamudPluginInterface pluginInterface, IFramework framework, IClientState client,
        IObjectTable objects, ICommandManager commands, IChatGui chat, IPluginLog log)
    {
        this.framework = framework;
        this.client = client;
        this.objects = objects;
        this.commands = commands;
        this.chat = chat;
        this.log = log;
        dalamudVersion = pluginInterface.GetDalamudVersion().Version.ToString();
        clientStructsVersion = typeof(Character).Assembly.GetName().Version?.ToString() ?? "unknown";
        exportDirectory = Path.Combine(pluginInterface.GetPluginConfigDirectory(), "recordings");
        if (!commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = "Record a local emote. Use start [Emote ID], mark <label>, or stop.",
        }))
            throw new InvalidOperationException($"Could not register {Command}.");

        framework.Update += OnUpdate;
    }

    public void Dispose()
    {
        commands.RemoveHandler(Command);
        framework.Update -= OnUpdate;
        lock (gate)
        {
            disposed = true;
            Finish("plugin_unloaded", notify: false);
        }
    }

    private void OnCommand(string _, string args)
    {
        var parts = args.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lock (gate)
        {
            if (disposed)
                return;

            switch (parts)
            {
                case ["start"]:
                    Start(RecordingTarget.Dazed);
                    break;
                case ["start", var id] when RecordingTarget.Find(id) is { } target:
                    Start(target);
                    break;
                case ["mark", var label] when label.Length <= Recording.MaxMarkLength:
                    if (active is null)
                        Print("No recording in progress.");
                    else if (active.Recording.Mark(label))
                        Print($"Marked {label}.");
                    else
                        Print($"Mark limit reached ({Recording.MaxMarks}).");
                    break;
                case ["stop"]:
                    if (active is null && pendingExport is null)
                        Print("No recording in progress.");
                    else
                        Finish("command");
                    break;
                default:
                    Print($"Use {Command} start [Emote ID: 293, 322, 264, 311, 323, 324], {Command} mark <1–{Recording.MaxMarkLength} characters>, or {Command} stop.");
                    break;
            }
        }
    }

    private void Start(RecordingTarget target)
    {
        if (active is not null || pendingExport is not null)
        {
            Print($"Use {Command} stop to save the previous recording first.");
            return;
        }

        var version = ReadGameVersion();
        if (version != TargetGameVersion)
        {
            Print($"Recording requires game version {TargetGameVersion}. Detected {version ?? "unknown"}.");
            return;
        }

        var address = objects.LocalPlayer?.Address ?? 0;
        if (!client.IsLoggedIn || address == 0)
        {
            Print("Log in on the character you want to record, then try again.");
            return;
        }

        active = new(new Recording(target, version, dalamudVersion, clientStructsVersion), new Observation(target), address, client.TerritoryType);
        Print($"Recording for up to {Recording.DurationSeconds} seconds. Play {target.Name} (Emote {target.EmoteId}) when ready.");
    }

    private void OnUpdate(IFramework _)
    {
        lock (gate)
        {
            if (disposed || active is not { } capture)
                return;

            var atMs = capture.Recording.ElapsedMs;
            if (atMs >= Recording.DurationSeconds * 1000)
            {
                Finish("time_limit");
                return;
            }

            if (!capture.Recording.IsSampleDue(atMs))
                return;

            var address = objects.LocalPlayer?.Address ?? 0;
            if (!client.IsLoggedIn || address != capture.LocalPlayer || client.TerritoryType != capture.Territory)
            {
                Finish("local_player_unavailable_or_changed");
                return;
            }

            if (capture.Observation.Read(address) is { } sample)
                capture.Recording.AddSample(atMs, sample);
            else
                Finish("sequencer_owner_mismatch");
        }
    }

    private void Finish(string reason, bool notify = true)
    {
        if (active is { } capture)
        {
            capture.Recording.Stop(reason);
            pendingExport = capture.Recording;
            active = null;
        }

        if (pendingExport is null)
            return;

        try
        {
            var path = pendingExport.Save(exportDirectory);
            pendingExport = null;
            log.Information($"Dazed recording saved to {path}");
            if (notify)
                Print($"Recording saved to {path}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Error(ex, $"Could not export a Dazed recording to {exportDirectory}");
            if (notify)
                Print($"Could not save to {exportDirectory}. Use {Command} stop to retry.");
        }
    }

    private string? ReadGameVersion()
    {
        var directory = Path.GetDirectoryName(Environment.ProcessPath);
        if (directory is null)
            return null;

        try
        {
            return File.ReadAllText(Path.Combine(directory, "ffxivgame.ver")).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warning(ex, "Could not read ffxivgame.ver beside the game executable");
            return null;
        }
    }

    private void Print(string text) => chat.Print($"[Dazed Recorder] {text}");

    private sealed record ActiveRecording(Recording Recording, Observation Observation, nint LocalPlayer, uint Territory);
}
