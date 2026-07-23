using Dalamud.Configuration;

namespace EorzeaShot;

[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool Enabled { get; set; } = true;
    public bool EnableFilesystemFallback { get; set; } = false;
    public string ScreenshotDirectory { get; set; } = string.Empty;

    public void Save() => Plugin.PluginInterface.SavePluginConfig(this);
}
