using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using System;

namespace XivLocalBridge;

public sealed class GameEventSource : IDisposable
{
    private readonly IClientState clientState;
    private readonly ICondition condition;
    private readonly EventHub events;

    public GameEventSource(IClientState clientState, ICondition condition, EventHub events)
    {
        this.clientState = clientState;
        this.condition = condition;
        this.events = events;

        clientState.Login += OnLogin;
        clientState.Logout += OnLogout;
        clientState.TerritoryChanged += OnTerritoryChanged;
        condition.ConditionChange += OnConditionChange;
    }

    private void OnLogin() => events.Publish("session.login", new
    {
        territoryId = clientState.TerritoryType,
    });

    private void OnLogout(int type, int code) => events.Publish("session.logout", new
    {
        type,
        code,
    });

    private void OnTerritoryChanged(uint territoryId) => events.Publish("territory.changed", new
    {
        territoryId,
    });

    private void OnConditionChange(ConditionFlag flag, bool value) => events.Publish("condition.changed", new
    {
        flag,
        value,
    });

    public void Dispose()
    {
        clientState.Login -= OnLogin;
        clientState.Logout -= OnLogout;
        clientState.TerritoryChanged -= OnTerritoryChanged;
        condition.ConditionChange -= OnConditionChange;
    }
}
