using System.Collections.Generic;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin.Services;

namespace SamplePlugin.Sources;

/// <summary>
/// ItemSearchResult 打开期间发生的金币减少标记为市场板购买。
/// </summary>
public class MarketBoardSource : IGilSource
{
    private bool _isOpen = false;
    private readonly IAddonLifecycle _addonLifecycle;

    public MarketBoardSource(IAddonLifecycle addonLifecycle)
    {
        _addonLifecycle = addonLifecycle;
        addonLifecycle.RegisterListener(AddonEvent.PostSetup, "ItemSearchResult", OnOpen);
        addonLifecycle.RegisterListener(AddonEvent.PreFinalize, "ItemSearchResult", OnClose);
    }

    private void OnOpen(AddonEvent type, AddonArgs args) => _isOpen = true;
    private void OnClose(AddonEvent type, AddonArgs args) => _isOpen = false;

    public string? Detect(int delta, IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (delta >= 0) return null;
        if (_isOpen) return "市场板";
        return null;
    }

    public void Dispose()
    {
        _addonLifecycle.UnregisterListener(AddonEvent.PostSetup, "ItemSearchResult", OnOpen);
        _addonLifecycle.UnregisterListener(AddonEvent.PreFinalize, "ItemSearchResult", OnClose);
    }
}
