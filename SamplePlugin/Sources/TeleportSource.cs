using System;
using System.Collections.Generic;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin.Services;

namespace SamplePlugin.Sources;

/// <summary>
/// 传送费用检测：
/// - 从 Teleport 面板传送：Teleport addon 关闭后短时间内金币减少
/// - 从地图传送：SelectYesno 含"将花费"文本后短时间内金币减少
/// </summary>
public class TeleportSource : IGilSource
{
    private DateTime _triggerTime = DateTime.MinValue;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(15);
    private readonly IAddonLifecycle _addonLifecycle;

    public TeleportSource(IAddonLifecycle addonLifecycle)
    {
        _addonLifecycle = addonLifecycle;
        addonLifecycle.RegisterListener(AddonEvent.PreFinalize, "Teleport", OnTeleportClose);
        addonLifecycle.RegisterListener(AddonEvent.PostSetup, "SelectYesno", OnSelectYesno);
    }

    private void OnTeleportClose(AddonEvent type, AddonArgs args)
    {
        _triggerTime = DateTime.Now;
        Plugin.Log.Debug("[GilTracker] TeleportSource: Teleport panel closed");
    }

    private void OnSelectYesno(AddonEvent type, AddonArgs args)
    {
        if (args.Addon.IsNull || args.Addon.AtkValuesCount == 0) return;
        foreach (var val in args.Addon.AtkValues)
        {
            var text = val.GetValue()?.ToString();
            if (text == null) break;
            if (text.Contains("将花费"))
            {
                _triggerTime = DateTime.Now;
                Plugin.Log.Debug("[GilTracker] TeleportSource: map teleport with gil confirmed");
            }
            break;
        }
    }

    public string? Detect(int delta, IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (delta >= 0) return null;
        if (DateTime.Now - _triggerTime <= Window) return "传送";
        return null;
    }

    public void Dispose()
    {
        _addonLifecycle.UnregisterListener(AddonEvent.PreFinalize, "Teleport", OnTeleportClose);
        _addonLifecycle.UnregisterListener(AddonEvent.PostSetup, "SelectYesno", OnSelectYesno);
    }
}
