using RenderLab.Scene;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using RenderLab.Windows;

namespace RenderLab;

public sealed class Plugin : IDalamudPlugin
{
    private const string CommandName = "/renderlab";

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly ICommandManager commandManager;
    private readonly IChatGui chatGui;
    private readonly WindowSystem windowSystem = new("RenderLab");
    private readonly RenderLabController controller;
    private readonly SceneSync sync;
    private readonly LocalRuntime runtime;
    private readonly IFramework framework;
    private readonly DebugWindow debugWindow;
#if DEBUG
    private readonly LocalCaptureRequest receive;
    private readonly IPluginLog diagnosticLog;
#endif

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        IFramework framework,
        IClientState clientState,
        ICondition condition,
        IObjectTable objects,
        IDataManager data,
        ICommandManager commandManager,
        IChatGui chatGui,
        IGameInteropProvider interop,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface;
        this.commandManager = commandManager;
        this.chatGui = chatGui;

        controller = new RenderLabController(
            framework,
            clientState,
            objects,
            pluginInterface.UiBuilder,
            interop,
            log,
            new EnvironmentCapture(pluginInterface.GetPluginConfigDirectory(), log));

        sync = new(framework, clientState, condition, data, objects, log);
        sync.AttachBridge(controller.Bridge);
        sync.SetSkip3DProvider(() => controller.ActualSkip3D);
        controller.SetSceneEpochProvider(() => sync.SceneEpoch);
        this.framework = framework;
        runtime = new(Path.Combine(pluginInterface.AssemblyLocation.DirectoryName!, "RenderLab.key"));
#if DEBUG
        receive = new(pluginInterface.AssemblyLocation.DirectoryName!, log);
        diagnosticLog = log;
        log.Information($"[RenderLab] Capture directory {pluginInterface.GetPluginConfigDirectory()}");
#endif
        framework.Update += CheckRuntime;
        debugWindow = new DebugWindow(controller, sync, runtime, Execute);
        windowSystem.AddWindow(debugWindow);

        pluginInterface.UiBuilder.Draw += windowSystem.Draw;
        pluginInterface.UiBuilder.OpenMainUi += ToggleWindow;
        pluginInterface.UiBuilder.OpenConfigUi += ToggleWindow;

        const string help = "打开 RenderLab 面板，或使用 /renderlab start [1–240] | stop | off | empty | skip on/off | vfx-skip on/off | pattern | wgpu | gpu | gpu-test | probe | " + SceneCommand.Usage;
        commandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = help,
        });
        sync.Start();
    }

    public void Dispose()
    {
        framework.Update -= CheckRuntime;
        commandManager.RemoveHandler(CommandName);
        pluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        pluginInterface.UiBuilder.OpenMainUi -= ToggleWindow;
        pluginInterface.UiBuilder.OpenConfigUi -= ToggleWindow;
        windowSystem.RemoveAllWindows();
        debugWindow.Dispose();
        try { controller.Dispose(); }
        finally
        {
            try { sync.Dispose(); }
            finally { runtime.Dispose(); }
        }
    }

    private void CheckRuntime(IFramework _)
    {
        controller.Capture.Update(controller.FrameworkSequence, sync);
#if DEBUG
        if (receive.Take())
        {
            if (runtime.Busy || controller.Capture.Active || controller.Request != new RenderRequest())
            {
                diagnosticLog.Warning("[RenderLab] Local receive request ignored while busy");
                return;
            }
            var result = Execute("start");
            if (runtime.Busy)
            {
                Execute("gpu-test");
                sync.DiagnosticSamples = true;
            }
            diagnosticLog.Information($"[RenderLab] Local receive request: {result} {controller.Request}");
        }
#endif
        if (runtime.TakeExit() && controller.Request.Source == RenderMode.Gpu)
            controller.PauseGpu(true);
    }

    private void ToggleWindow() => debugWindow.IsOpen = !debugWindow.IsOpen;

    private void OnCommand(string _, string args)
    {
        var command = args.Trim().ToLowerInvariant();
        if (command.StartsWith("probe ", StringComparison.Ordinal))
        {
            var value = command[6..].Trim();
            if (value.StartsWith("0x", StringComparison.Ordinal)) value = value[2..];
            if (uint.TryParse(value, System.Globalization.NumberStyles.HexNumber, null, out var handle)
                && handle != 0 && handle != uint.MaxValue)
            {
                controller.RequestSharedFrameProbe((nint)handle);
                chatGui.Print("[RenderLab] 已请求共享帧校验，请查看 Dalamud 日志中的 [GPU probe]。");
            }
            else chatGui.Print("[RenderLab] 用法: /renderlab probe <十六进制共享句柄>");
            return;
        }
        if (command == "") { ToggleWindow(); return; }
        if (command == "probe")
        {
            controller.RequestSharedTextureProbe();
            chatGui.Print("[RenderLab] 已请求共享纹理检测，请查看 Dalamud 日志中的 [GPU probe]。");
            return;
        }
        chatGui.Print("[RenderLab] " + Execute(command));
    }

    private string Execute(string command)
    {
        if (SceneCommand.Parse(command) is { } scene)
        {
            var status = scene.Enabled ? "开启" : "关闭";
            switch (scene.Action)
            {
                case SceneAction.Start:
                    sync.Start(scene.Port);
                    controller.PauseGpu(false);
                    var crowdSuffix = sync.CrowdPort > 0 ? $"，二进制人群姿态端口 {sync.CrowdPort}" : "";
                    var vfxSuffix = sync.VfxPort > 0 ? $"，二进制 VFX 端口 {sync.VfxPort}" : "";
                    return $"场景同步已开启，本机端口 {scene.Port} 和 {scene.Port + 1}{crowdSuffix}{vfxSuffix}。";
                case SceneAction.Stop:
                    controller.PauseGpu(true);
                    sync.Stop();
                    return "场景同步已停止。";
                case SceneAction.Pose:
                    sync.LivePoseEnabled = scene.Enabled;
                    return $"实时姿态已{status}。";
                case SceneAction.Sample:
                    sync.DiagnosticSamples = scene.Enabled;
                    return $"本地采样日志已{status}。";
                case SceneAction.Rate:
                    sync.TargetHz = scene.RateHz;
                    return scene.RateHz == SceneSyncPolicy.AutoTargetHz
                        ? "状态采样率已设为自适应（60–240 Hz，带低帧率背压）。"
                        : $"状态采样率已设为 {scene.RateHz} Hz（带低帧率背压）。";
                case SceneAction.Crowd:
                    sync.MaxCrowdBodies = scene.CrowdMaxBodies;
                    return $"人群采集上限已设为 {scene.CrowdMaxBodies} 人（近 60Hz / 中 30Hz / 远 15Hz，端口 {sync.CrowdPort}）。";
                case SceneAction.Wrinkles:
                    sync.CrowdWrinkleMode = scene.WrinkleMode;
                    return scene.WrinkleMode switch
                    {
                        CrowdWrinkleMode.AsymmetricLR => "RLBD v1 表情皱纹尾块已开启（完整 6×[R,L] 24 B/人，需支持皱纹扩展的 XivBridge）。",
                        CrowdWrinkleMode.Symmetric => "RLBD v1 表情皱纹尾块已开启（紧凑 6 路对称 12 B/人，需支持皱纹扩展的 XivBridge）。",
                        _ => "RLBD v1 表情皱纹尾块已关闭（100% 兼容旧版 RLBD v1，0 尾字节）。",
                    };
                case SceneAction.Vfx:
                    sync.MaxActiveVfx = scene.VfxMaxActive;
                    return $"实时 VFX 采集上限已设为 {scene.VfxMaxActive} 个（端口 {sync.VfxPort}）。";
            }
        }
        if (command == "start" || command.StartsWith("start ", StringComparison.Ordinal))
        {
            if (runtime.Busy) return "本机进程正在运行或停止中。";
            if (command != "start")
            {
                if (!int.TryParse(command[6..], out var fps) || fps is < 1 or > 240)
                    return "初始帧率范围 1–240。";
                runtime.Fps = fps;
            }
            if (controller.Bridge.LastError != null || controller.Bridge.CurrentPath != SharedFrameBridge.DefaultPath())
                return "请在诊断页重新打开默认映射 " + SharedFrameBridge.DefaultPath();
            if (controller.BackBufferFormat != 28 || controller.BackBufferSampleCount != 1)
                return "请进图并确认 BackBuffer 为 RGBA8 UNORM 单采样。";
            if (controller.Bridge.TryGetGpuFrame(out _, out _, out _, out _, out _, out _))
                return "已有 GPU 桥，请先停止外部实例。";
            sync.Start();
            controller.PauseGpu(false);
            runtime.Start();
            return "已请求启动本机 UE 和 GPU 桥，等待场景及预热。";
        }
        if (command == "stop")
        {
            if (!runtime.Busy) return "无本插件启动的进程。";
            controller.PauseGpu(true);
            sync.Stop();
            runtime.Stop();
            return "已关闭同步，正在停止本机进程。";
        }
        if (controller.Request.Apply(command) is not { } mode)
            return "用法 /renderlab [start [1–240] | stop | off | empty | skip on/off | vfx-skip on/off | pattern | wgpu | gpu | gpu-test | probe | " + SceneCommand.Usage + "]";
        if (command is "gpu" or "gpu-test" && !runtime.Stopping) controller.PauseGpu(false);
        controller.SetRequest(mode);
        return command switch
        {
            "off" => "已请求恢复原版，停止收帧。",
            "skip on" or "skip off" => mode.Skip ? "已请求跳过原版 3D 与原版世界粒子/VFX。" : "已请求恢复原版 3D 与原版世界粒子/VFX。",
            "vfx-skip on" or "skip-vfx on" => "已请求跳过原版世界粒子/VFX（保留 UI-3D 与更新队列）。",
            "vfx-skip off" or "skip-vfx off" => "已请求保留原版世界粒子/VFX。",
            "gpu-test" => "已选择 UE 仅收帧，不注入。",
            "empty" => "来源为空，不注入。",
            _ => "已选择注入来源，实际提交情况见面板。",
        };
    }
}
