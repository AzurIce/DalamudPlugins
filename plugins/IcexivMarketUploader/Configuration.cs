using Dalamud.Configuration;

namespace IcexivMarketUploader;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; }
    public bool Enabled { get; set; } = true;
    public bool UploadEnabled { get; set; } = true;
    public string ServerUrl { get; set; } = "http://127.0.0.1:8080";
    public bool LogRawEvents { get; set; }
    public bool LogPreparedReports { get; set; }
}
