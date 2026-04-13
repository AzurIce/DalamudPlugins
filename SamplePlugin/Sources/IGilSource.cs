using System.Collections.Generic;
using Dalamud.Game.Inventory.InventoryEventArgTypes;

namespace SamplePlugin.Sources;

/// <summary>
/// 金币来源检测器。只在确定时返回标签，不确定时返回 null（宁漏判不误判）。
/// </summary>
public interface IGilSource : System.IDisposable
{
    /// <summary>
    /// events 是本次批次的所有库存变化，可用于跨容器判断。
    /// </summary>
    string? Detect(int delta, IReadOnlyCollection<InventoryEventArgs> events);
}
