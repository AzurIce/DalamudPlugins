using Dalamud.Plugin.Services;

namespace EorzeaShot;

internal sealed class ScreenshotWatcher : IDisposable
{
    private readonly GameSnapshotProvider snapshots;
    private readonly MetadataProcessor processor;
    private readonly IPluginLog log;
    private FileSystemWatcher? watcher;

    public ScreenshotWatcher(GameSnapshotProvider snapshots, MetadataProcessor processor, IPluginLog log)
    {
        this.snapshots = snapshots;
        this.processor = processor;
        this.log = log;
    }

    public string? DirectoryPath { get; private set; }

    public void Start(string directory)
    {
        Stop();
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException(directory);

        DirectoryPath = Path.GetFullPath(directory);
        watcher = new FileSystemWatcher(DirectoryPath)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        watcher.Created += OnCreated;
        watcher.Renamed += OnRenamed;
        watcher.Error += OnError;
        log.Information($"[EorzeaShot] Filesystem fallback watching {DirectoryPath}");
    }

    public void Stop()
    {
        if (watcher is null)
            return;
        watcher.EnableRaisingEvents = false;
        watcher.Created -= OnCreated;
        watcher.Renamed -= OnRenamed;
        watcher.Error -= OnError;
        watcher.Dispose();
        watcher = null;
        DirectoryPath = null;
    }

    public void Process(string path, GameSnapshot snapshot) => processor.Queue(path, snapshot);
    public void Dispose() => Stop();

    private void OnCreated(object sender, FileSystemEventArgs args) => OnDetected(args.FullPath);
    private void OnRenamed(object sender, RenamedEventArgs args) => OnDetected(args.FullPath);
    private void OnError(object sender, ErrorEventArgs args) => log.Error(args.GetException(), "[EorzeaShot] Filesystem fallback failed.");

    private void OnDetected(string path)
    {
        if (!MetadataProcessor.IsSupportedImage(path) || processor.IsSuppressed(path))
            return;
        var detectedAt = DateTimeOffset.Now;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            if (processor.IsPending(path) || processor.IsSuppressed(path))
                return;
            var snapshot = snapshots.GetNearest(detectedAt);
            if (snapshot is null)
            {
                log.Warning($"[EorzeaShot] No estimated game state matched {Path.GetFileName(path)}");
                return;
            }
            processor.Queue(path, snapshot);
        });
    }
}
