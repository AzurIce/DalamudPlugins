namespace RenderLab;

internal enum RenderMode { Off, BuiltInTestPattern, ExternalSharedMemory, Gpu }

internal sealed record RenderRequest(
    RenderMode Source = RenderMode.Off,
    bool Skip = false,
    bool ReceiveOnly = false,
    bool SkipWorldVfx = false)
{
    public RenderRequest Select(RenderMode source) => new(source, Skip, false, SkipWorldVfx);

    /// <summary>
    /// Toggling native 3D world skip enables/disables native world particle/VFX skip by default
    /// so world particles never render over the UE frame without native depth occlusion.
    /// Users can still override <see cref="SkipWorldVfx"/> independently for A/B debugging.
    /// </summary>
    public RenderRequest WithSkip(bool skip) => this with { Skip = skip, SkipWorldVfx = skip };

    public RenderRequest WithSkipWorldVfx(bool skipWorldVfx) => this with { SkipWorldVfx = skipWorldVfx };

    public RenderRequest? Apply(string command) => command switch
    {
        "off" => new(),
        "empty" => Select(RenderMode.Off),
        "skip on" => WithSkip(true),
        "skip off" => WithSkip(false),
        "vfx-skip on" or "skip-vfx on" => WithSkipWorldVfx(true),
        "vfx-skip off" or "skip-vfx off" => WithSkipWorldVfx(false),
        "gpu-test" => new(RenderMode.Gpu, Skip, true, SkipWorldVfx),
        "gpu" => Select(RenderMode.Gpu),
        "pattern" => Select(RenderMode.BuiltInTestPattern),
        "on" or "wgpu" => Select(RenderMode.ExternalSharedMemory),
        _ => null,
    };

    public RenderMode Resolve(bool compatible, bool available) =>
        !compatible || ReceiveOnly || (!available && Source is RenderMode.ExternalSharedMemory or RenderMode.Gpu)
            ? RenderMode.Off : Source;
}
