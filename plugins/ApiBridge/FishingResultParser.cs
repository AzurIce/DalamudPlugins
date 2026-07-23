using System;
using System.Buffers.Binary;

namespace ApiBridge;

internal static class FishingResultParser
{
    internal const int PayloadLength = 16;

    internal static bool TryParse(ReadOnlySpan<byte> payload, out FishingServerResult result)
    {
        result = default;
        if (payload.Length != PayloadLength)
            return false;

        var itemId = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        var size = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..]);
        var rawQuantity = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..]);
        var unknown1 = BinaryPrimitives.ReadUInt16LittleEndian(payload[8..]);
        var unknown2 = BinaryPrimitives.ReadUInt16LittleEndian(payload[10..]);
        var rawFlags = BinaryPrimitives.ReadUInt32LittleEndian(payload[12..]);
        var quantity = (byte)(rawQuantity & 0xFF);

        if (itemId == 0 || quantity == 0)
            return false;

        result = new FishingServerResult(
            itemId,
            size,
            quantity,
            (rawQuantity & 0xFF00) != 0,
            (rawFlags & 0x10) != 0,
            rawQuantity,
            unknown1,
            unknown2,
            rawFlags);
        return true;
    }
}

internal readonly record struct FishingServerResult(
    uint ItemId,
    ushort Size,
    byte Quantity,
    bool Collectible,
    bool Hq,
    ushort RawQuantity,
    ushort Unknown1,
    ushort Unknown2,
    uint RawFlags);
