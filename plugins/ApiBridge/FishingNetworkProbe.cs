using AzurIce.Dalamud.Networking;
using Dalamud.Plugin.Services;
using System;
using System.Collections.Generic;
using System.IO;

namespace ApiBridge;

internal sealed class FishingNetworkProbe : IDisposable
{
    private const string SupportedGameVersion = "2026.06.18.0000.0000";
    private const ushort SupportedFishingResultOpcode = 393;

    private readonly IPluginLog log;
    private readonly FishingDiagnosticLog diagnostics;
    private readonly ZonePacketSource? packets;
    private bool invalidPayloadLogged;

    internal FishingNetworkProbe(
        IGameInteropProvider interop,
        IPluginLog log,
        FishingDiagnosticLog diagnostics)
    {
        this.log = log;
        this.diagnostics = diagnostics;
        GameVersion = TryReadGameVersion();
        if (!string.Equals(GameVersion, SupportedGameVersion, StringComparison.Ordinal))
        {
            diagnostics.Write("probe.status", new
            {
                gameVersion = GameVersion,
                supportedGameVersion = SupportedGameVersion,
                available = false,
                reason = "unsupportedGameVersion",
            });
            log.Information(
                $"[FishingNetworkProbe] Server result observation is disabled for game version '{GameVersion ?? "unknown"}'.");
            return;
        }

        Opcode = SupportedFishingResultOpcode;
        packets = new ZonePacketSource(
            interop,
            log,
            new[]
            {
                new ZonePacketFilter(
                    SupportedFishingResultOpcode,
                    FishingResultParser.PayloadLength),
            });

        if (packets.IsAvailable)
        {
            log.Information(
                $"[FishingNetworkProbe] Observing FishingResultMsg opcode {Opcode} for game version {GameVersion}.");
        }

        diagnostics.Write("probe.status", new
        {
            gameVersion = GameVersion,
            supportedGameVersion = SupportedGameVersion,
            opcode = Opcode,
            payloadLength = FishingResultParser.PayloadLength,
            available = packets.IsAvailable,
            unavailableReason = packets.UnavailableReason,
        });
    }

    internal string? GameVersion { get; }

    internal ushort? Opcode { get; }

    internal bool IsAvailable => packets?.IsAvailable == true;

    internal long ObservedIpcPacketCount => packets?.ObservedIpcPacketCount ?? 0;

    internal long MatchedPacketCount => packets?.MatchedPacketCount ?? 0;

    internal long DroppedPacketCount => packets?.DroppedPacketCount ?? 0;

    internal bool TryDequeue(out FishingServerResultObservation observation)
    {
        while (packets?.TryDequeue(out var packet) == true)
        {
            if (packet is not null && FishingResultParser.TryParse(packet.Payload.Span, out var result))
            {
                observation = new FishingServerResultObservation(
                    result,
                    packet.Opcode,
                    packet.ServerId,
                    packet.SourceActorId,
                    packet.TargetActorId,
                    packet.ServerTimestamp,
                    DateTimeOffset.UtcNow);
                return true;
            }

            if (!invalidPayloadLogged)
            {
                invalidPayloadLogged = true;
                diagnostics.Write("server.invalidPayload", new
                {
                    packet?.Opcode,
                    payloadLength = packet?.Payload.Length,
                    packet?.ServerId,
                    packet?.SourceActorId,
                    packet?.TargetActorId,
                });
                log.Warning("[FishingNetworkProbe] Ignored an invalid FishingResultMsg payload; further warnings will be suppressed.");
            }
        }

        observation = default;
        return false;
    }

    public void Dispose() => packets?.Dispose();

    private static string? TryReadGameVersion()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            var gameDirectory = processPath is null ? null : Path.GetDirectoryName(processPath);
            if (gameDirectory is null)
                return null;

            var versionPath = Path.Combine(gameDirectory, "ffxivgame.ver");
            return File.Exists(versionPath) ? File.ReadAllText(versionPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }
}

internal readonly record struct FishingServerResultObservation(
    FishingServerResult Result,
    ushort Opcode,
    ushort ServerId,
    uint SourceActorId,
    uint TargetActorId,
    uint ServerTimestamp,
    DateTimeOffset ObservedAtUtc);
