namespace SamplePlugin.Sources;

/// <summary>
/// 金币来源检测器接口。实现类只在确定时返回标签，不确定时返回 null。
/// </summary>
public interface IGilSource : System.IDisposable
{
    /// <summary>
    /// 在金币变化时调用，返回来源标签（如"任务奖励"），不确定时返回 null。
    /// </summary>
    string? GetSource(int delta);
}
