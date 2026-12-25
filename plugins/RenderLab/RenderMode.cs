namespace RenderLab;

internal enum RenderMode { Off, BuiltInTestPattern, ExternalSharedMemory, Gpu }

internal sealed record RenderRequest(RenderMode Source = RenderMode.Off, bool Skip = false, bool ReceiveOnly = false)
{
    public RenderRequest Select(RenderMode source) => new(source, Skip);

    public RenderRequest? Apply(string command) => command switch
    {
        "off" => new(),
        "empty" => Select(RenderMode.Off),
        "skip on" => this with { Skip = true },
        "skip off" => this with { Skip = false },
        "gpu-test" => new(RenderMode.Gpu, Skip, true),
        "gpu" => Select(RenderMode.Gpu),
        "pattern" => Select(RenderMode.BuiltInTestPattern),
        "on" or "wgpu" => Select(RenderMode.ExternalSharedMemory),
        _ => null,
    };

    public RenderMode Resolve(bool compatible, bool available) =>
        !compatible || ReceiveOnly || (!available && Source is RenderMode.ExternalSharedMemory or RenderMode.Gpu)
            ? RenderMode.Off : Source;
}
