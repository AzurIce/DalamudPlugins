using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace XivLocalBridge;

public sealed class RequestRouter
{
    public const int MaxItemIdsPerRequest = 256;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly CollectionService collections;

    public RequestRouter(IFramework framework, IPluginLog log, CollectionService collections)
    {
        this.framework = framework;
        this.log = log;
        this.collections = collections;
    }

    public async Task<string> HandleAsync(string message)
    {
        string? id = null;
        try
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("method", out var methodElement) || methodElement.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("params", out var paramsElement) || paramsElement.ValueKind != JsonValueKind.Object)
                return Error(id, "invalid_request", "Request must contain string id, string method, and object params.");

            id = idElement.GetString();
            if (string.IsNullOrWhiteSpace(id))
                return Error(null, "invalid_request", "Request id must not be empty.");

            return methodElement.GetString() switch
            {
                "collection.item-status" => await HandleItemStatusAsync(id, paramsElement).ConfigureAwait(false),
                "collection.sources" => await HandleSourcesAsync(id, paramsElement).ConfigureAwait(false),
                var method => Error(id, "method_not_found", $"Unknown method: {method}"),
            };
        }
        catch (JsonException ex)
        {
            return Error(id, "invalid_request", ex.Message);
        }
        catch (CollectionNotReadyException)
        {
            return Error(id, "not_ready", "The current character collection state is not ready.");
        }
        catch (CollectionNotLoggedInException)
        {
            return Error(id, "not_logged_in", "No character is currently logged in.");
        }
        catch (Exception ex)
        {
            log.Error(ex, "[RequestRouter] Request failed");
            return Error(id, "internal_error", "The request failed inside the plugin.");
        }
    }

    private async Task<string> HandleItemStatusAsync(string id, JsonElement parameters)
    {
        if (!parameters.TryGetProperty("itemIds", out var itemIdsElement) || itemIdsElement.ValueKind != JsonValueKind.Array)
            return Error(id, "invalid_params", "itemIds must be an array.");

        var itemIds = new List<uint>();
        foreach (var element in itemIdsElement.EnumerateArray())
        {
            if (!element.TryGetUInt32(out var itemId) || itemId == 0)
                return Error(id, "invalid_params", "itemIds must contain positive uint32 values.");
            itemIds.Add(itemId);
        }
        itemIds = itemIds.Distinct().ToList();
        if (itemIds.Count == 0 || itemIds.Count > MaxItemIdsPerRequest)
            return Error(id, "invalid_params", $"itemIds must contain between 1 and {MaxItemIdsPerRequest} unique values.");

        var statuses = await framework.RunOnFrameworkThread(() => collections.GetItemUnlockStatuses(itemIds)).ConfigureAwait(false);
        log.Information(
            $"[CollectionRequest] id={id} method=collection.item-status requested={itemIds.Count} " +
            $"unlocked={statuses.Count(status => status.Status == ItemUnlockState.Unlocked)} " +
            $"locked={statuses.Count(status => status.Status == ItemUnlockState.Locked)} " +
            $"notReady={statuses.Count(status => status.Status == ItemUnlockState.NotReady)} " +
            $"unsupported={statuses.Count(status => status.Status == ItemUnlockState.Unsupported)} " +
            $"notFound={statuses.Count(status => status.Status == ItemUnlockState.NotFound)}");
        return Success(id, new { statuses });
    }

    private async Task<string> HandleSourcesAsync(string id, JsonElement parameters)
    {
        if (parameters.EnumerateObject().Any())
            return Error(id, "invalid_params", "collection.sources does not accept parameters.");
        var sources = await framework.RunOnFrameworkThread(collections.GetSourceSnapshots).ConfigureAwait(false);
        log.Information($"[CollectionRequest] id={id} method=collection.sources sources={sources.Count}");
        foreach (var source in sources)
        {
            log.Information(
                $"[CollectionSource] source={source.Source} availability={source.Availability} " +
                $"items={source.ItemIds.Length} observed={source.ObservedItemIds?.Length ?? 0} " +
                $"loaded=[{string.Join(',', source.LoadedContainers)}]");
        }
        return Success(id, new { sources });
    }

    private static string Success(string id, object result)
        => JsonSerializer.Serialize(new { id, result }, JsonOptions);

    private static string Error(string? id, string code, string message)
        => JsonSerializer.Serialize(new { id, error = new { code, message, data = (object?)null } }, JsonOptions);
}
