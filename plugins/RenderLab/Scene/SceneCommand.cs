namespace RenderLab.Scene;

internal enum SceneAction { Start, Stop, Pose, Sample, Rate, Crowd, Vfx, Wrinkles }

internal readonly record struct SceneCommand(
    SceneAction Action,
    int Port = 0,
    bool Enabled = false,
    int RateHz = 0,
    int CrowdMaxBodies = 0,
    int VfxMaxActive = 0,
    CrowdWrinkleMode WrinkleMode = CrowdWrinkleMode.Disabled)
{
    public const int DefaultPort = 47162;
    public const string Usage = "sync on [端口 1–65534] | sync off | pose on/off | sample on/off | rate auto|60|90|120|144|240 | crowd 1–256 | wrinkles on/off/lr/sym | vfx 16–512";

    public static SceneCommand? Parse(string command) =>
        command.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) switch
        {
            ["sync", "on"] => new(SceneAction.Start, DefaultPort),
            ["sync", "on", var raw] when ushort.TryParse(raw, out var port) && port is > 0 and < 65535
                => new(SceneAction.Start, port),
            ["sync", "off"] => new(SceneAction.Stop),
            ["pose", var value] when value is "on" or "off" => new(SceneAction.Pose, Enabled: value == "on"),
            ["sample", var value] when value is "on" or "off" => new(SceneAction.Sample, Enabled: value == "on"),
            ["rate", "auto"] => new(SceneAction.Rate, RateHz: SceneSyncPolicy.AutoTargetHz),
            ["rate", var raw] when int.TryParse(raw, out var hz) && hz is >= SceneSyncPolicy.MinTargetHz and <= SceneSyncPolicy.MaxTargetHz
                => new(SceneAction.Rate, RateHz: hz),
            ["crowd", var raw] when int.TryParse(raw, out var maxBodies) && maxBodies is >= CrowdScheduler.MinMaxBodies and <= CrowdScheduler.MaxMaxBodies
                => new(SceneAction.Crowd, CrowdMaxBodies: maxBodies),
            ["wrinkles", "on"] or ["wrinkles", "lr"] or ["wrinkles", "on", "lr"]
                or ["crowd", "wrinkles", "on"] or ["crowd", "wrinkles", "lr"]
                => new(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.AsymmetricLR),
            ["wrinkles", "sym"] or ["wrinkles", "on", "sym"] or ["crowd", "wrinkles", "sym"]
                => new(SceneAction.Wrinkles, Enabled: true, WrinkleMode: CrowdWrinkleMode.Symmetric),
            ["wrinkles", "off"] or ["crowd", "wrinkles", "off"]
                => new(SceneAction.Wrinkles, Enabled: false, WrinkleMode: CrowdWrinkleMode.Disabled),
            ["vfx", var raw] when int.TryParse(raw, out var maxVfx) && maxVfx is >= LiveVfxTracker.MinMaxActive and <= LiveVfxTracker.MaxMaxActive
                => new(SceneAction.Vfx, VfxMaxActive: maxVfx),
            _ => null,
        };
}
