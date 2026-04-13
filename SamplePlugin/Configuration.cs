using Dalamud.Configuration;
using System;
using System.Collections.Generic;

namespace SamplePlugin;

[Serializable]
public class GilRecord
{
    public DateTime Time { get; set; }
    public int Delta { get; set; }
    public uint Total { get; set; }
    public string Note { get; set; } = string.Empty;
}

[Serializable]
public class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 0;
    public bool IsConfigWindowMovable { get; set; } = true;
    public List<GilRecord> Records { get; set; } = new();

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
