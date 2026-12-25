using Dalamud.Configuration;

namespace IcexivMarketReport;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public bool Enabled { get; set; } = true;
    public bool LogRawEvents { get; set; } = true;
    public bool LogPreparedReports { get; set; } = true;
}
