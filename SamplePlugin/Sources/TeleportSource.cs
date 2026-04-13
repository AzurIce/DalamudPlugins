using System.Collections.Generic;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin.Services;

namespace SamplePlugin.Sources;

/// <summary>
/// 传送期间发生的金币减少标记为传送费用。
/// </summary>
public class TeleportSource : IGilSource
{
    private bool _isOpen = false;
    private readonly IAddonLifecycle _addonLifecycle;

    public TeleportSource(IAddonLifecycle addonLifecycle)
    {
        _addonLifecycle = addonLifecycle;
        addonLifecycle.RegisterListener(AddonEvent.PostSetup, "Teleport", OnOpen);
        addonLifecycle.RegisterListener(AddonEvent.PreFinalize, "Teleport", OnClose);
    }

    private void OnOpen(AddonEvent type, AddonArgs args) => _isOpen = true;
    private void OnClose(AddonEvent type, AddonArgs args) => _isOpen = false;

    public string? Detect(int delta, IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (delta >= 0) return null;
        if (_isOpen) return "传送";
        return null;
    }

    public void Dispose()
    {
        _addonLifecycle.UnregisterListener(AddonEvent.PostSetup, "Teleport", OnOpen);
        _addonLifecycle.UnregisterListener(AddonEvent.PreFinalize, "Teleport", OnClose);
    }
}
