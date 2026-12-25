using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Dalamud.Plugin.Services;
using IcexivMarketUploader.Models;

namespace IcexivMarketUploader.Services;

public sealed class ObservationUploader : IDisposable
{
    private const int QueueCapacity = 64;

    private readonly IPluginLog log;
    private readonly Configuration configuration;
    private readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly Channel<UploadItem> queue = Channel.CreateBounded<UploadItem>(
        new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task worker;
    private long uploadedCount;
    private long failedCount;
    private long droppedCount;
    private long lastStatus;
    private int disposed;

    public ObservationUploader(Configuration configuration, IPluginLog log)
    {
        this.configuration = configuration;
        this.log = log;
        worker = Task.Run(ProcessQueue);
    }

    public long UploadedCount => Interlocked.Read(ref uploadedCount);
    public long FailedCount => Interlocked.Read(ref failedCount);
    public long DroppedCount => Interlocked.Read(ref droppedCount);
    public long LastStatus => Interlocked.Read(ref lastStatus);

    public void Enqueue(PreparedReport report)
    {
        if (!configuration.UploadEnabled || Volatile.Read(ref disposed) != 0)
            return;
        if (report.Kind != "market" || report.Payload is not MarketUpload market)
            return;
        if (!Uri.TryCreate(configuration.ServerUrl, UriKind.Absolute, out var baseUri))
        {
            log.Warning("[upload] Invalid server URL: {Url}", configuration.ServerUrl);
            return;
        }

        var payload = ObservationPayloads.FromMarketUpload(market);
        var json = JsonSerializer.Serialize(payload);
        var item = new UploadItem(baseUri, market.WorldId, market.ItemId, report.ObservedAt, json);
        if (!queue.Writer.TryWrite(item))
            Interlocked.Increment(ref droppedCount);
    }

    private async Task ProcessQueue()
    {
        try
        {
            await foreach (var item in queue.Reader.ReadAllAsync(cancellation.Token))
            {
                var url = new Uri(item.BaseUri, "/v1/observations/item");
                try
                {
                    using var content = new StringContent(item.Json, Encoding.UTF8, "application/json");
                    using var response = await http.PostAsync(url, content, cancellation.Token);
                    var body = await response.Content.ReadAsStringAsync(cancellation.Token);
                    Interlocked.Exchange(ref lastStatus, (long)response.StatusCode);
                    if (response.IsSuccessStatusCode)
                    {
                        Interlocked.Increment(ref uploadedCount);
                        log.Debug("[upload] ok world={WorldId} item={ItemId} status={Status} body={Body}",
                            item.WorldId, item.ItemId, (int)response.StatusCode, body);
                    }
                    else
                    {
                        Interlocked.Increment(ref failedCount);
                        log.Warning("[upload] failed world={WorldId} item={ItemId} status={Status} body={Body}",
                            item.WorldId, item.ItemId, (int)response.StatusCode, Truncate(body, 300));
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException ex)
                {
                    // HttpClient.Timeout throws TaskCanceledException (an
                    // OperationCanceledException) without cancelling our token.
                    // Treat it as a failed upload and keep the queue worker alive.
                    Interlocked.Increment(ref failedCount);
                    log.Warning(ex, "[upload] timeout world={WorldId} item={ItemId} url={Url}", item.WorldId, item.ItemId, url);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref failedCount);
                    log.Warning(ex, "[upload] error world={WorldId} item={ItemId} url={Url}", item.WorldId, item.ItemId, url);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        queue.Writer.TryComplete();
        cancellation.Cancel();
        try { worker.Wait(TimeSpan.FromSeconds(2)); } catch { }
        http.Dispose();
        cancellation.Dispose();
    }

    private sealed record UploadItem(Uri BaseUri, uint WorldId, uint ItemId, DateTimeOffset ObservedAt, string Json);
}
