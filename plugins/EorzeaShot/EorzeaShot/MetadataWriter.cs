using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace EorzeaShot;

internal static class MetadataWriter
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly byte[] ExifSignature = "Exif\0\0"u8.ToArray();
    private static readonly byte[] XmpJpegSignature = "http://ns.adobe.com/xap/1.0/\0"u8.ToArray();
    private const string XmpKeyword = "XML:com.adobe.xmp";

    public static void Write(string path, GameSnapshot snapshot)
    {
        var original = File.ReadAllBytes(path);
        var exif = BuildExif(snapshot);
        var xmp = Encoding.UTF8.GetBytes(BuildXmp(snapshot));
        byte[] updated;

        if (original.AsSpan().StartsWith(PngSignature))
            updated = WritePng(original, exif, xmp);
        else if (original.Length >= 2 && original[0] == 0xff && original[1] == 0xd8)
            updated = WriteJpeg(original, exif, xmp);
        else
            throw new NotSupportedException("Only PNG and JPEG screenshots are supported.");

        var creationTime = File.GetCreationTimeUtc(path);
        var lastWriteTime = File.GetLastWriteTimeUtc(path);
        var tempPath = path + ".eorzeashot.tmp";
        try
        {
            File.WriteAllBytes(tempPath, updated);
            File.Move(tempPath, path, true);
            File.SetCreationTimeUtc(path, creationTime);
            File.SetLastWriteTimeUtc(path, lastWriteTime);
        }
        finally
        {
            if (File.Exists(tempPath))
                File.Delete(tempPath);
        }
    }

    private static byte[] WritePng(byte[] source, byte[] exif, byte[] xmp)
    {
        using var output = new MemoryStream(source.Length + exif.Length + xmp.Length + 128);
        output.Write(PngSignature);
        var hasExif = HasPngChunk(source, "eXIf");
        var offset = PngSignature.Length;
        while (offset + 12 <= source.Length)
        {
            var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(offset, 4)));
            var totalLength = checked(length + 12);
            if (offset + totalLength > source.Length)
                throw new InvalidDataException("Invalid PNG chunk length.");

            var type = Encoding.ASCII.GetString(source, offset + 4, 4);
            var data = source.AsSpan(offset + 8, length);
            var isOurXmp = type == "iTXt" && data.StartsWith(Encoding.ASCII.GetBytes(XmpKeyword + "\0"));
            if (type == "IEND")
            {
                if (!hasExif)
                    WritePngChunk(output, "eXIf", exif);
                WritePngChunk(output, "iTXt", BuildPngXmpData(xmp));
            }

            if (!isOurXmp)
                output.Write(source, offset, totalLength);

            offset += totalLength;
            if (type == "IEND")
                break;
        }

        return output.ToArray();
    }

    private static byte[] WriteJpeg(byte[] source, byte[] exif, byte[] xmp)
    {
        using var output = new MemoryStream(source.Length + exif.Length + xmp.Length + 128);
        output.Write(source, 0, 2);
        if (!HasJpegApp1(source, ExifSignature))
            WriteJpegApp1(output, ExifSignature, exif);
        WriteJpegApp1(output, XmpJpegSignature, xmp);

        var offset = 2;
        while (offset < source.Length)
        {
            if (source[offset] != 0xff || offset + 1 >= source.Length)
                throw new InvalidDataException("Invalid JPEG marker stream.");

            var marker = source[offset + 1];
            if (marker is 0xda or 0xd9)
            {
                output.Write(source, offset, source.Length - offset);
                break;
            }

            if (marker is 0x01 or >= 0xd0 and <= 0xd7)
            {
                output.Write(source, offset, 2);
                offset += 2;
                continue;
            }

            if (offset + 4 > source.Length)
                throw new InvalidDataException("Truncated JPEG segment.");
            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(source.AsSpan(offset + 2, 2));
            var totalLength = checked(segmentLength + 2);
            if (segmentLength < 2 || offset + totalLength > source.Length)
                throw new InvalidDataException("Invalid JPEG segment length.");

            var payload = source.AsSpan(offset + 4, segmentLength - 2);
            var replace = marker == 0xe1 && payload.StartsWith(XmpJpegSignature);
            if (!replace)
                output.Write(source, offset, totalLength);
            offset += totalLength;
        }

        return output.ToArray();
    }

    private static bool HasPngChunk(byte[] source, string wantedType)
    {
        var offset = PngSignature.Length;
        while (offset + 12 <= source.Length)
        {
            var length = checked((int)BinaryPrimitives.ReadUInt32BigEndian(source.AsSpan(offset, 4)));
            var totalLength = checked(length + 12);
            if (offset + totalLength > source.Length)
                return false;
            var type = Encoding.ASCII.GetString(source, offset + 4, 4);
            if (type == wantedType)
                return true;
            offset += totalLength;
            if (type == "IEND")
                break;
        }
        return false;
    }

    private static bool HasJpegApp1(byte[] source, byte[] signature)
    {
        var offset = 2;
        while (offset + 4 <= source.Length && source[offset] == 0xff)
        {
            var marker = source[offset + 1];
            if (marker is 0xda or 0xd9)
                break;
            if (marker is 0x01 or >= 0xd0 and <= 0xd7)
            {
                offset += 2;
                continue;
            }
            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(source.AsSpan(offset + 2, 2));
            var totalLength = segmentLength + 2;
            if (segmentLength < 2 || offset + totalLength > source.Length)
                break;
            if (marker == 0xe1 && source.AsSpan(offset + 4, segmentLength - 2).StartsWith(signature))
                return true;
            offset += totalLength;
        }
        return false;
    }

    private static byte[] BuildExif(GameSnapshot snapshot)
    {
        var local = snapshot.CapturedAt;
        var dateTime = local.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture) + "\0";
        var offsetTime = local.ToString("zzz", CultureInfo.InvariantCulture) + "\0";
        var subSeconds = local.ToString("fff", CultureInfo.InvariantCulture) + "\0";
        var description = $"FFXIV territory {snapshot.TerritoryId}, map {snapshot.MapId}\0";
        const string software = "FINAL FANTASY XIV / Dalamud / EorzeaShot 0.1.0.0\0";

        var ifd0 = new[]
        {
            new ExifEntry(270, 2, Encoding.UTF8.GetBytes(description)),
            new ExifEntry(305, 2, Encoding.ASCII.GetBytes(software)),
            new ExifEntry(306, 2, Encoding.ASCII.GetBytes(dateTime)),
            new ExifEntry(34665, 4, []),
        };
        var exifIfd = new List<ExifEntry>
        {
            new ExifEntry(36867, 2, Encoding.ASCII.GetBytes(dateTime)),
            new ExifEntry(36868, 2, Encoding.ASCII.GetBytes(dateTime)),
            new ExifEntry(36881, 2, Encoding.ASCII.GetBytes(offsetTime)),
            new ExifEntry(37521, 2, Encoding.ASCII.GetBytes(subSeconds)),
        };
        if (snapshot.IsGpose && snapshot.Gpose is { DepthOfFieldEnabled: true, Aperture: { } aperture })
            exifIfd.Add(new ExifEntry(33437, 5, BuildUnsignedRational(aperture), 1));
        var exifEntries = exifIfd.OrderBy(entry => entry.Tag).ToArray();

        var ifd0Size = 2 + ifd0.Length * 12 + 4;
        var exifIfdOffset = 8 + ifd0Size;
        var dataOffset = exifIfdOffset + 2 + exifEntries.Length * 12 + 4;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, true);
        writer.Write((byte)'I');
        writer.Write((byte)'I');
        writer.Write((ushort)42);
        writer.Write(8u);
        var deferred = new List<(int Offset, byte[] Data)>();
        WriteIfd(writer, ifd0, ref dataOffset, exifIfdOffset, deferred);
        WriteIfd(writer, exifEntries, ref dataOffset, null, deferred);
        foreach (var item in deferred)
        {
            if (writer.BaseStream.Position != item.Offset)
                throw new InvalidDataException("Invalid EXIF data offset.");
            writer.Write(item.Data);
        }
        return stream.ToArray();
    }

    private static void WriteIfd(
        BinaryWriter writer,
        ExifEntry[] entries,
        ref int dataOffset,
        int? exifIfdOffset,
        List<(int Offset, byte[] Data)> deferred)
    {
        writer.Write((ushort)entries.Length);
        foreach (var entry in entries)
        {
            writer.Write(entry.Tag);
            writer.Write(entry.Type);
            if (entry.Tag == 34665 && exifIfdOffset.HasValue)
            {
                writer.Write(1u);
                writer.Write((uint)exifIfdOffset.Value);
                continue;
            }

            writer.Write(entry.Count ?? (uint)entry.Data.Length);
            if (entry.Data.Length <= 4)
            {
                writer.Write(entry.Data);
                writer.Write(new byte[4 - entry.Data.Length]);
            }
            else
            {
                writer.Write((uint)dataOffset);
                deferred.Add((dataOffset, entry.Data));
                dataOffset += entry.Data.Length;
            }
        }
        writer.Write(0u);
    }

    private static string BuildXmp(GameSnapshot snapshot)
    {
        XNamespace x = "adobe:ns:meta/";
        XNamespace rdf = "http://www.w3.org/1999/02/22-rdf-syntax-ns#";
        XNamespace xmp = "http://ns.adobe.com/xap/1.0/";
        XNamespace eorzea = "urn:eorzea-shot:metadata:1.0";
        var description = new XElement(rdf + "Description",
            new XAttribute(rdf + "about", string.Empty),
            new XAttribute(XNamespace.Xmlns + "xmp", xmp),
            new XAttribute(XNamespace.Xmlns + "eorzea", eorzea),
            new XElement(xmp + "CreatorTool", "EorzeaShot 0.1.0.0"),
            new XElement(xmp + "CreateDate", snapshot.CapturedAt.ToString("o", CultureInfo.InvariantCulture)),
            new XElement(eorzea + "SchemaVersion", "1.0"),
            new XElement(eorzea + "Correlation", snapshot.Correlation.ToString()),
            new XElement(eorzea + "CaptureMode", snapshot.IsGpose ? "GroupPose" : "Normal"),
            snapshot.NativeTimestamp.HasValue ? new XElement(eorzea + "NativeTimestamp", snapshot.NativeTimestamp.Value) : null,
            new XElement(eorzea + "CoordinateSystem", "FFXIV-World-v1"),
            new XElement(eorzea + "TerritoryId", snapshot.TerritoryId),
            new XElement(eorzea + "TerritoryName", snapshot.TerritoryName),
            new XElement(eorzea + "MapId", snapshot.MapId),
            new XElement(eorzea + "MapName", snapshot.MapName),
            new XElement(eorzea + "WorldX", Format(snapshot.WorldX)),
            new XElement(eorzea + "WorldY", Format(snapshot.WorldY)),
            new XElement(eorzea + "WorldZ", Format(snapshot.WorldZ)),
            snapshot.MapX.HasValue ? new XElement(eorzea + "MapX", Format(snapshot.MapX.Value)) : null,
            snapshot.MapY.HasValue ? new XElement(eorzea + "MapY", Format(snapshot.MapY.Value)) : null,
            new XElement(eorzea + "EorzeaTime", snapshot.EorzeaTime));

        if (snapshot.Camera is { } camera)
        {
            description.Add(
                Value(eorzea, "CameraPositionX", camera.PositionX),
                Value(eorzea, "CameraPositionY", camera.PositionY),
                Value(eorzea, "CameraPositionZ", camera.PositionZ),
                Value(eorzea, "CameraLookAtX", camera.LookAtX),
                Value(eorzea, "CameraLookAtY", camera.LookAtY),
                Value(eorzea, "CameraLookAtZ", camera.LookAtZ),
                Value(eorzea, "CameraDistance", camera.Distance),
                Value(eorzea, "CameraBaseFov", camera.BaseFov),
                Value(eorzea, "CameraAddedFov", camera.AddedFov),
                Value(eorzea, "CameraRenderFov", camera.RenderFov),
                Value(eorzea, "CameraYaw", camera.Yaw),
                Value(eorzea, "CameraPitch", camera.Pitch),
                Value(eorzea, "CameraPanX", camera.PanX),
                Value(eorzea, "CameraPanY", camera.PanY),
                Value(eorzea, "CameraRoll", camera.Roll),
                Value(eorzea, "AspectRatio", camera.AspectRatio),
                Value(eorzea, "NearPlane", camera.NearPlane),
                Value(eorzea, "FarPlane", camera.FarPlane));
        }

        if (snapshot.Gpose is { } gpose)
        {
            description.Add(
                new XElement(eorzea + "DepthOfFieldEnabled", gpose.DepthOfFieldEnabled),
                gpose.Aperture.HasValue ? Value(eorzea, "Aperture", gpose.Aperture.Value) : null,
                gpose.ApertureIndex.HasValue ? new XElement(eorzea + "ApertureIndex", gpose.ApertureIndex.Value) : null,
                gpose.ManualFocusEnabled.HasValue ? new XElement(eorzea + "ManualFocusEnabled", gpose.ManualFocusEnabled.Value) : null,
                gpose.ManualFocusDistanceNative.HasValue
                    ? new XElement(eorzea + "ManualFocusDistanceNative", gpose.ManualFocusDistanceNative.Value)
                    : null,
                gpose.ManualFocusDistanceNative.HasValue
                    ? new XElement(eorzea + "ManualFocusDistanceUnit", "FFXIVNative")
                    : null,
                gpose.ChromaticAberrationIntensityNative.HasValue
                    ? new XElement(eorzea + "ChromaticAberrationEnabled", gpose.ChromaticAberrationIntensityNative.Value > 0)
                    : null,
                gpose.ChromaticAberrationIntensityNative.HasValue
                    ? new XElement(eorzea + "ChromaticAberrationIntensityNative", gpose.ChromaticAberrationIntensityNative.Value)
                    : null,
                new XElement(eorzea + "PortraitPreview", gpose.PortraitPreview),
                new XElement(eorzea + "PortraitMode", gpose.PortraitMode),
                new XElement(eorzea + "ManualBrightnessEnabled", gpose.ManualBrightnessEnabled),
                gpose.ManualBrightnessNative.HasValue
                    ? new XElement(eorzea + "ManualBrightnessNative", gpose.ManualBrightnessNative.Value)
                    : null,
                gpose.ManualBrightnessNative.HasValue
                    ? new XElement(eorzea + "ManualBrightnessUnit", "FFXIVNative")
                    : null,
                Value(eorzea, "ManualBrightnessModuleRaw", gpose.ManualBrightnessModuleRaw),
                new XElement(eorzea + "CharacterLighting", gpose.CharacterLighting),
                new XElement(eorzea + "GroupPoseRawFlag48", gpose.RawFlag48),
                new XElement(eorzea + "GroupPoseRawFlag49", gpose.RawFlag49),
                Value(eorzea, "GroupPoseRawFloat4C", gpose.RawFloat4C),
                Value(eorzea, "GroupPoseRawFloat50", gpose.RawFloat50),
                new XElement(eorzea + "CameraSettingsRawFormat", "EorzeaShot.CameraSetting.v1+json"),
                new XElement(eorzea + "CameraSettingsRawJson", JsonSerializer.Serialize(gpose.CameraSettingsRaw)),
                new XElement(eorzea + "GroupPoseModuleRawFormat", "offset-0x48-length-0xF8+base64"),
                new XElement(eorzea + "GroupPoseModuleRawBase64", gpose.GroupPoseModuleRawBase64));

            for (var index = 0; index < gpose.Lights.Count; index++)
            {
                var light = gpose.Lights[index];
                var prefix = $"Light{index + 1}";
                description.Add(
                    new XElement(eorzea + prefix + "Enabled", light.Enabled),
                    new XElement(eorzea + prefix + "Type", light.Type),
                    Value(eorzea, prefix + "Red", light.Red),
                    Value(eorzea, prefix + "Green", light.Green),
                    Value(eorzea, prefix + "Blue", light.Blue),
                    Value(eorzea, prefix + "PositionX", light.PositionX),
                    Value(eorzea, prefix + "PositionY", light.PositionY),
                    Value(eorzea, prefix + "PositionZ", light.PositionZ));
            }
        }

        var document = new XDocument(
            new XElement(x + "xmpmeta",
                new XAttribute(XNamespace.Xmlns + "x", x),
                new XElement(rdf + "RDF", description)));
        return "<?xpacket begin='﻿' id='W5M0MpCehiHzreSzNTczkc9d'?>\n" +
               document.ToString(SaveOptions.DisableFormatting) +
               "\n<?xpacket end='w'?>";
    }

    private static string Format(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static XElement Value(XNamespace ns, string name, float value) => new(ns + name, Format(value));

    private static byte[] BuildUnsignedRational(float value)
    {
        var denominator = Math.Abs(value - MathF.Round(value)) < 0.0001f ? 1u : 100u;
        var numerator = checked((uint)MathF.Round(value * denominator));
        var data = new byte[8];
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0, 4), numerator);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), denominator);
        return data;
    }

    private static byte[] BuildPngXmpData(byte[] xmp)
    {
        using var stream = new MemoryStream();
        stream.Write(Encoding.ASCII.GetBytes(XmpKeyword));
        stream.WriteByte(0);
        stream.WriteByte(0);
        stream.WriteByte(0);
        stream.WriteByte(0);
        stream.WriteByte(0);
        stream.Write(xmp);
        return stream.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, Crc32(typeBytes, data));
        output.Write(crcBytes);
    }

    private static void WriteJpegApp1(Stream output, byte[] signature, byte[] data)
    {
        var length = checked(signature.Length + data.Length + 2);
        if (length > ushort.MaxValue)
            throw new InvalidDataException("JPEG APP1 metadata is too large.");
        output.WriteByte(0xff);
        output.WriteByte(0xe1);
        Span<byte> lengthBytes = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(lengthBytes, (ushort)length);
        output.Write(lengthBytes);
        output.Write(signature);
        output.Write(data);
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        uint crc = 0xffffffff;
        foreach (var value in type.Concat(data))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }

    private sealed record ExifEntry(ushort Tag, ushort Type, byte[] Data, uint? Count = null);
}
