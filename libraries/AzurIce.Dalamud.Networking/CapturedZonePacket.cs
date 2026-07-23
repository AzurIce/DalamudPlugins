using System;

namespace AzurIce.Dalamud.Networking;

public sealed record CapturedZonePacket(
    ushort Opcode,
    ushort ServerId,
    uint SourceActorId,
    uint TargetActorId,
    uint ServerTimestamp,
    ReadOnlyMemory<byte> Payload);
