using System;

namespace AzurIce.Dalamud.Networking;

public sealed record ZonePacketFilter
{
    public ZonePacketFilter(ushort opcode, int payloadLength)
    {
        if (payloadLength < 0 || payloadLength > ZonePacketSource.MaximumPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payloadLength));

        Opcode = opcode;
        PayloadLength = payloadLength;
    }

    public ushort Opcode { get; }

    /// <summary>
    /// Number of bytes copied from the start of the IPC payload after an opcode match.
    /// At the PacketDispatcher boundary the original segment length is no longer a
    /// reliable validation source, so consumers must use a fixed, independently
    /// verified layout for their selected game version.
    /// </summary>
    public int PayloadLength { get; }
}
