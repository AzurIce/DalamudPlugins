using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace ApiBridge;

public sealed class FishingEventSource : IDisposable
{
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly FishingNetworkProbe networkProbe;
    private readonly FishingDiagnosticLog diagnostics;
    private readonly IPluginLog log;
    private readonly EventHub events;
    private readonly ConcurrentQueue<CatchObservation> pendingCatches = new();
    private readonly Queue<CorrelatedServerResult> pendingServerResults = new();
    private Hook<AgentCatch.Delegates.UpdateCatch>? catchHook;
    private FishingState lastState = FishingState.None;
    private long nextCastId;
    private long activeCastId;
    private bool initialized;

    internal unsafe FishingEventSource(
        IFramework framework,
        IClientState clientState,
        IGameInteropProvider interop,
        FishingNetworkProbe networkProbe,
        FishingDiagnosticLog diagnostics,
        IPluginLog log,
        EventHub events)
    {
        this.framework = framework;
        this.clientState = clientState;
        this.networkProbe = networkProbe;
        this.diagnostics = diagnostics;
        this.log = log;
        this.events = events;

        try
        {
            catchHook = interop.HookFromAddress<AgentCatch.Delegates.UpdateCatch>(
                AgentCatch.Addresses.UpdateCatch.Value,
                OnCatchUpdate);
            catchHook.Enable();
        }
        catch (Exception ex)
        {
            catchHook?.Dispose();
            catchHook = null;
            log.Warning(ex, "[FishingEventSource] Catch observation is unavailable; state events will continue.");
        }

        framework.Update += OnFrameworkUpdate;
        clientState.TerritoryChanged += OnTerritoryChanged;
        clientState.Logout += OnLogout;
    }

    private unsafe void OnFrameworkUpdate(IFramework _)
    {
        ObservePendingServerResults();
        PublishPendingCatches();

        var currentState = GetFishingState();
        if (!initialized)
        {
            lastState = currentState;
            initialized = true;
            return;
        }

        if (currentState == lastState)
            return;

        var previousState = lastState;
        lastState = currentState;

        if (currentState == FishingState.CastingOut)
        {
            Interlocked.Exchange(ref activeCastId, Interlocked.Increment(ref nextCastId));
            diagnostics.Write("cast.started", new
            {
                castId = CurrentCastId,
                territoryId = clientState.TerritoryType,
            });
        }

        var castId = CurrentCastId;

        events.Publish("fishing.state.changed", new
        {
            previous = previousState,
            current = currentState,
            territoryId = clientState.TerritoryType,
            castId,
        });

        if (currentState == FishingState.CastingOut)
        {
            events.Publish("fishing.cast.started", new
            {
                previousState,
                state = currentState,
                territoryId = clientState.TerritoryType,
                castId,
            });
            log.Debug($"[FishingEventSource] Fishing cast started: {castId}");
        }

        if (currentState == FishingState.Bite)
            events.Publish("fishing.bite", new
            {
                territoryId = clientState.TerritoryType,
                castId,
            });
    }

    private long? CurrentCastId
    {
        get
        {
            var value = Interlocked.Read(ref activeCastId);
            return value == 0 ? null : value;
        }
    }

    private unsafe void OnCatchUpdate(
        AgentCatch* thisPtr,
        uint itemId,
        bool isLarge,
        ushort size,
        byte amount,
        byte level,
        byte stars,
        byte oceanStars,
        bool isMoochable,
        bool isFirstTimeCatch,
        byte a11,
        byte a12)
    {
        catchHook!.Original(
            thisPtr,
            itemId,
            isLarge,
            size,
            amount,
            level,
            stars,
            oceanStars,
            isMoochable,
            isFirstTimeCatch,
            a11,
            a12);

        try
        {
            const uint collectibleItemOffset = 500_000;
            var collectible = itemId > collectibleItemOffset;
            var baseItemId = collectible ? itemId - collectibleItemOffset : itemId;
            pendingCatches.Enqueue(new CatchObservation(
                CurrentCastId,
                clientState.TerritoryType,
                itemId,
                baseItemId,
                amount,
                size,
                isLarge,
                collectible,
                isMoochable,
                isFirstTimeCatch,
                level,
                stars,
                oceanStars,
                a11,
                a12));
        }
        catch (Exception ex)
        {
            log.Error(ex, "[FishingEventSource] Failed to capture a catch observation.");
        }
    }

    private void PublishPendingCatches()
    {
        while (pendingCatches.TryDequeue(out var observation))
        {
            var serverResult = TakeMatchingServerResult(observation);
            diagnostics.Write("ui.catch", new
            {
                observation.CastId,
                observation.TerritoryId,
                observation.RawItemId,
                observation.ItemId,
                quantity = observation.Amount,
                observation.Size,
                observation.IsLarge,
                observation.Collectible,
                observation.IsMoochable,
                observation.IsFirstTimeCatch,
                observation.Level,
                observation.Stars,
                observation.OceanStars,
                observation.Unknown11,
                observation.Unknown12,
                serverMatch = serverResult is not null,
                networkObservedIpcPackets = networkProbe.ObservedIpcPacketCount,
                networkMatchedPackets = networkProbe.MatchedPacketCount,
                networkDroppedPackets = networkProbe.DroppedPacketCount,
            });
            if (serverResult is not null)
            {
                var result = serverResult.Observation.Result;
                diagnostics.Write("correlation.matched", new
                {
                    observation.CastId,
                    observation.TerritoryId,
                    observation.ItemId,
                    quantity = observation.Amount,
                    observation.Size,
                    serverCollectible = result.Collectible,
                    uiCollectible = observation.Collectible,
                    result.Hq,
                });
                if (result.Collectible != observation.Collectible)
                {
                    log.Warning(
                        $"[FishingEventSource] Server/UI collectible mismatch for item {observation.ItemId}: " +
                        $"server={result.Collectible}, ui={observation.Collectible}.");
                }

                log.Debug(
                    $"[FishingEventSource] Server result confirmed by Catch UI: cast={observation.CastId}, " +
                    $"item={result.ItemId}, quantity={result.Quantity}, size={result.Size}, hq={result.Hq}.");
            }

            events.Publish("fishing.catch", new
            {
                observation.CastId,
                observation.TerritoryId,
                observation.ItemId,
                quantity = observation.Amount,
                observation.Size,
                large = observation.IsLarge,
                observation.Collectible,
                hq = (bool?)null,
                moochable = observation.IsMoochable,
                firstTime = observation.IsFirstTimeCatch,
                observation = "clientUi",
            });
        }
    }

    private void ObservePendingServerResults()
    {
        while (networkProbe.TryDequeue(out var observation))
        {
            pendingServerResults.Enqueue(new CorrelatedServerResult(
                CurrentCastId,
                clientState.TerritoryType,
                observation));

            var result = observation.Result;
            diagnostics.Write("server.result", new
            {
                castId = CurrentCastId,
                territoryId = clientState.TerritoryType,
                result.ItemId,
                result.Size,
                result.Quantity,
                result.Collectible,
                result.Hq,
                result.RawQuantity,
                result.Unknown1,
                result.Unknown2,
                result.RawFlags,
                observation.Opcode,
                observation.ServerId,
                observation.SourceActorId,
                observation.TargetActorId,
                observation.ServerTimestamp,
            });
            log.Debug(
                $"[FishingEventSource] Observed server fishing result: cast={CurrentCastId}, " +
                $"item={result.ItemId}, quantity={result.Quantity}, size={result.Size}, " +
                $"collectible={result.Collectible}, hq={result.Hq}, opcode={observation.Opcode}.");
        }

        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromSeconds(15);
        while (pendingServerResults.TryPeek(out var pending) && pending.Observation.ObservedAtUtc < cutoff)
            pendingServerResults.Dequeue();
    }

    private CorrelatedServerResult? TakeMatchingServerResult(CatchObservation uiObservation)
    {
        CorrelatedServerResult? match = null;
        var count = pendingServerResults.Count;
        for (var index = 0; index < count; index++)
        {
            var candidate = pendingServerResults.Dequeue();
            var result = candidate.Observation.Result;
            if (match is null &&
                candidate.CastId == uiObservation.CastId &&
                candidate.TerritoryId == uiObservation.TerritoryId &&
                result.ItemId == uiObservation.ItemId &&
                result.Quantity == uiObservation.Amount &&
                result.Size == uiObservation.Size)
            {
                match = candidate;
                continue;
            }

            pendingServerResults.Enqueue(candidate);
        }

        return match;
    }

    private void OnTerritoryChanged(uint _) => Interlocked.Exchange(ref activeCastId, 0);

    private void OnLogout(int _, int __) => Interlocked.Exchange(ref activeCastId, 0);

    private static unsafe FishingState GetFishingState()
    {
        try
        {
            var eventFramework = EventFramework.Instance();
            var handler = eventFramework == null
                ? null
                : eventFramework->EventHandlerModule.FishingEventHandler;
            return handler == null ? FishingState.None : handler->State;
        }
        catch
        {
            return FishingState.None;
        }
    }

    public void Dispose()
    {
        framework.Update -= OnFrameworkUpdate;
        clientState.TerritoryChanged -= OnTerritoryChanged;
        clientState.Logout -= OnLogout;
        catchHook?.Dispose();
    }

    private sealed record CatchObservation(
        long? CastId,
        uint TerritoryId,
        uint RawItemId,
        uint ItemId,
        byte Amount,
        ushort Size,
        bool IsLarge,
        bool Collectible,
        bool IsMoochable,
        bool IsFirstTimeCatch,
        byte Level,
        byte Stars,
        byte OceanStars,
        byte Unknown11,
        byte Unknown12);

    private sealed record CorrelatedServerResult(
        long? CastId,
        uint TerritoryId,
        FishingServerResultObservation Observation);
}
