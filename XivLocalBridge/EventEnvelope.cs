using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace XivLocalBridge;

public sealed record EventEnvelope(
    int ProtocolVersion,
    long Sequence,
    DateTimeOffset Timestamp,
    string Event,
    JsonElement Data);

public sealed class EventHub
{
    public const int ProtocolVersion = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    private long sequence;

    public event Action<string>? EventPublished;

    public void Publish(string eventName, object data)
    {
        var envelope = new EventEnvelope(
            ProtocolVersion,
            System.Threading.Interlocked.Increment(ref sequence),
            DateTimeOffset.UtcNow,
            eventName,
            JsonSerializer.SerializeToElement(data, JsonOptions));

        EventPublished?.Invoke(JsonSerializer.Serialize(envelope, JsonOptions));
    }
}
