using System;
using Dalamud.Configuration;

namespace GilTracker;

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;
    public bool IsConfigWindowMovable { get; set; } = true;

    /// <summary>
    /// 上一次已知的金币总量，用于检测插件未运行期间发生的金币变化。
    /// -1 表示未初始化。
    /// </summary>
    public int LastKnownGil { get; set; } = -1;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
