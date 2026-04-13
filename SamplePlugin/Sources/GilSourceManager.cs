using System.Collections.Generic;

namespace SamplePlugin.Sources;

/// <summary>
/// 管理所有金币来源检测器，按注册顺序询问，返回第一个确定的来源。
/// </summary>
public class GilSourceManager : System.IDisposable
{
    private readonly List<IGilSource> _sources = new();

    public void Register(IGilSource source) => _sources.Add(source);

    /// <summary>
    /// 询问所有来源，返回第一个确定的标签，否则返回 null。
    /// </summary>
    public string? Detect(int delta)
    {
        foreach (var source in _sources)
        {
            var label = source.GetSource(delta);
            if (label != null) return label;
        }
        return null;
    }

    public void Dispose()
    {
        foreach (var source in _sources)
            source.Dispose();
        _sources.Clear();
    }
}
