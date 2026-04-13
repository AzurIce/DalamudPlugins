using System;
using System.Collections.Generic;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using Dalamud.Plugin.Services;

namespace SamplePlugin.Sources;

/// <summary>
/// 通过 JournalResult addon 打开时间窗口判断任务奖励金币。
/// 宁漏判不误判：只在 addon 打开后短时间内的金币增加才标记。
/// </summary>
public class QuestSource : IGilSource
{
    private DateTime _questCompleteTime = DateTime.MinValue;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(3);

    public QuestSource(IAddonLifecycle addonLifecycle)
    {
        addonLifecycle.RegisterListener(AddonEvent.PostSetup, "JournalResult", OnJournalResult);
        _addonLifecycle = addonLifecycle;
    }

    private readonly IAddonLifecycle _addonLifecycle;

    private void OnJournalResult(AddonEvent type, AddonArgs args)
    {
        _questCompleteTime = DateTime.Now;
    }

    public string? Detect(int delta, IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (delta <= 0) return null;
        if (DateTime.Now - _questCompleteTime <= Window) return "任务奖励";
        return null;
    }

    public void Dispose()
    {
        _addonLifecycle.UnregisterListener(AddonEvent.PostSetup, "JournalResult", OnJournalResult);
    }
}
