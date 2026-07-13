using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using System;

namespace XivLocalBridge;

public sealed class FishingEventSource : IDisposable
{
    private readonly IFramework framework;
    private readonly IClientState clientState;
    private readonly IPluginLog log;
    private readonly EventHub events;
    private FishingState lastState = FishingState.None;
    private bool initialized;

    public FishingEventSource(IFramework framework, IClientState clientState, IPluginLog log, EventHub events)
    {
        this.framework = framework;
        this.clientState = clientState;
        this.log = log;
        this.events = events;
        framework.Update += OnFrameworkUpdate;
    }

    private unsafe void OnFrameworkUpdate(IFramework _)
    {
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

        events.Publish("fishing.state.changed", new
        {
            previous = previousState,
            current = currentState,
            territoryId = clientState.TerritoryType,
        });

        if (currentState == FishingState.CastingOut)
        {
            events.Publish("fishing.cast.started", new
            {
                previousState,
                state = currentState,
                territoryId = clientState.TerritoryType,
            });
            log.Debug("[FishingEventSource] Fishing cast started");
        }

        if (currentState == FishingState.Bite)
            events.Publish("fishing.bite", new { territoryId = clientState.TerritoryType });
    }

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

    public void Dispose() => framework.Update -= OnFrameworkUpdate;
}
