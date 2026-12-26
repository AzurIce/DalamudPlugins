using RenderLab.Scene;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace RenderLab.Windows;

internal sealed class DebugWindow : Window, IDisposable
{
    private readonly RenderLabController controller;
    private readonly SceneSync sync;
    private readonly LocalRuntime runtime;
    private readonly Func<string, string> execute;
    private string feedback = "";
    private long feedbackUntil;

    private void Run(string command)
    {
        feedback = execute(command);
        feedbackUntil = Environment.TickCount64 + 5000;
    }
    private string shmPathInput;
    private readonly UeRenderSettings settings = new();
    private readonly ProfilePanel profile;

    public DebugWindow(RenderLabController controller, SceneSync sync, LocalRuntime runtime, Func<string, string> execute) : base("RenderLab — 场景同步与渲染###RenderLabDebug")
    {
        this.controller = controller;
        this.sync = sync;
        this.runtime = runtime;
        this.execute = execute;
        profile = new();
        shmPathInput = controller.Bridge.CurrentPath;
        Size = new Vector2(740, 750);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new() { MinimumSize = new(340, 320), MaximumSize = new(4096, 4096) };
        IsOpen = false;
    }

    private static readonly string[] Sources = ["空", "内置测试图", "wgpu", "UE"];
    private static readonly Vector4 Good = new(.41f, .88f, .73f, 1);
    private static readonly Vector4 Warn = new(1, .74f, .4f, 1);

    public override void Draw()
    {
        var em = ImGui.GetFontSize();
        var width = ImGui.GetContentRegionAvail().X;
        var gap = ImGui.GetStyle().ItemSpacing.X;
        var request = controller.Request;
        var skip = request.Skip;
        if (ImGui.Checkbox("跳过 FF14 原版 3D", ref skip))
            controller.SetRequest(request = request.WithSkip(skip));
        if (width >= 30 * em) ImGui.SameLine();
        var skipVfx = request.SkipWorldVfx;
        if (ImGui.Checkbox("跳过 FF14 原版粒子/VFX", ref skipVfx))
            controller.SetRequest(request = request.WithSkipWorldVfx(skipVfx));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("过滤画向主世界视图 (View 0x1E Layer 0/9) 的原版粒子/天气/雾团及目标线绘制，同时保留 UI-3D (View 0x19/0x55) 与 VFX 生命周期更新。勾选跳过原版 3D 时默认自动开启。");
        if (width >= 36 * em) ImGui.SameLine(width - 5 * em);
        else if (width >= 19 * em && width < 30 * em) ImGui.SameLine(width - 5 * em);
        if (ImGui.Button("恢复原版", new(5 * em, 0)))
            controller.SetRequest(request = new());
        if (request.Skip && !request.SkipWorldVfx)
            ImGui.TextColored(Warn, "提示：跳过原版 3D 时保留原版粒子/VFX 会因缺少原生深度缓冲导致粒子叠加在最顶层（仅建议用于调试对比）。");

        ImGui.TextUnformatted("呈现模式");
        if (request.Source == RenderMode.Gpu)
        {
            ImGui.SameLine();
            var receiveOnly = request.ReceiveOnly;
            if (ImGui.Checkbox("仅后台收帧", ref receiveOnly))
                controller.SetRequest(request = request with { ReceiveOnly = receiveOnly });
        }
        var columns = width >= 25 * em ? 4 : 2;
        var cell = MathF.Floor((width - gap * (columns - 1)) / columns);
        for (int i = 0; i < Sources.Length; i++)
        {
            if (i % columns != 0) ImGui.SameLine();
            var active = (int)request.Source == i;
            if (active) ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(.12f, .44f, .57f, 1));
            if (ImGui.Button(Sources[i], new(cell, 0)))
            {
                if ((RenderMode)i == RenderMode.Gpu && !runtime.Stopping)
                    controller.PauseGpu(false);
                controller.SetRequest(request = request.Select((RenderMode)i));
            }
            if (active) ImGui.PopStyleColor();
        }

        var native = controller.LastRenderManagerPtr == 0 ? "未知" :
            controller.ActualSkip3D ? "跳过" : "启用";
        var nativeVfx = controller.LastRenderManagerPtr == 0 ? "未知" :
            controller.ActualSkipWorldVfx ? "跳过" : "启用";
        var actual = controller.Submitted;
        var status = actual == RenderMode.Off ? "未注入" : $"已提交 {Sources[(int)actual]}";
        var reason = Reason(request);
        ImGui.PushStyleColor(ImGuiCol.Text, reason == null ? Good : Warn);
        ImGui.TextWrapped($"原版 3D {native}  |  原版粒子 {nativeVfx}    /    {status}");
        ImGui.PopStyleColor();
        if (reason != null) ImGui.TextWrapped(reason);
        ImGui.Separator();

        var ue = request.Source == RenderMode.Gpu;
        if (!ue && runtime.Busy) DrawStop();
        if (ImGui.BeginChild(ue ? "UE 详情" : "详情", Vector2.Zero))
        {
            if (ue)
            {
                DrawRuntime(em);
                profile.Update(controller, sync, Samples.NowUs);
            }
            if (Environment.TickCount64 < feedbackUntil) ImGui.TextWrapped(feedback);
            if (controller.LastInjectError is { Length: > 0 } error)
                ImGui.TextWrapped($"注入错误 · {error}。检查分辨率及 DXVK，重新选择模式可重试。");
            if (ue) DrawTabs();
            else DrawControls();
        }
        ImGui.EndChild();
    }

    private string? Reason(RenderRequest request)
    {
        if (controller.LastRenderManagerPtr == 0) return "渲染管理器不可用，无法设置跳过标志。";
        if (request.Source == RenderMode.Off) return null;
        if (controller.LastInjectError != null) return "注入失败，已暂停。";
        if (request.Source == RenderMode.Gpu && controller.GpuPaused)
            return "收帧已暂停，重新启动或点 UE 重试。";
        if (controller.ClearUnavailable && !request.ReceiveOnly) return "无法监听 D3D11 清屏，画面替换已停用。请恢复原版并查看日志。";
        if (!controller.Compatible && !request.ReceiveOnly) return "等待可用的单采样 8 位缓冲和渲染管线。";
        if (request.Source == RenderMode.Gpu && !controller.GpuFresh)
            return controller.GpuSequence == 0 ? "等待首个有效复制确认。" : "缓存过期或会话、尺寸不匹配。";
        if (request.Source == RenderMode.ExternalSharedMemory && !controller.ExternalReady)
            return "wgpu 无有效帧或心跳超过 1.5 秒。";
        if (request.ReceiveOnly) return null;
        if (controller.Submitted == request.Source)
            return request.Skip ? null : "原版后续绘制可能覆盖提交的画面。";
        return controller.TotalProcessCalls > 0 && controller.HitsPerSec == 0
            ? "未检测到后缓冲清屏注入点。原版渲染可能没有此步骤。"
            : "等待后缓冲提交。";
    }

    private void DrawStop()
    {
        ImGui.BeginDisabled(runtime.Stopping);
        if (ImGui.Button("停止本机 UE")) Run("stop");
        ImGui.EndDisabled();
        if (ImGui.GetContentRegionAvail().X > 16 * ImGui.GetFontSize()) ImGui.SameLine();
        ImGui.TextWrapped(runtime.Status == "GPU ready" ? "本机 UE 已启动" : runtime.Status);
    }

    private void DrawRuntime(float em)
    {
        if (runtime.Busy) DrawStop();
        else
        {
            var fps = runtime.Fps;
            ImGui.SetNextItemWidth(Math.Min(8 * em, ImGui.GetContentRegionAvail().X * .35f));
            if (ImGui.SliderInt("初始帧率", ref fps, 1, 240)) runtime.Fps = Math.Clamp(fps, 1, 240);
            if (ImGui.GetContentRegionAvail().X >= 24 * em) ImGui.SameLine();
            if (ImGui.Button("启动 UE + GPU 桥")) Run("start");
            if (runtime.Status != "未启动") ImGui.TextWrapped(runtime.Status);
        }
        var enabled = sync.Port != 0;
        if (ImGui.Checkbox("场景同步", ref enabled)) Run(enabled ? "sync on" : "sync off");
        if (ImGui.GetContentRegionAvail().X > 14 * em) ImGui.SameLine();
        var pose = sync.LivePoseEnabled;
        if (ImGui.Checkbox("实时姿态", ref pose)) Run(pose ? "pose on" : "pose off");
        if (ImGui.GetContentRegionAvail().X > 21 * em) ImGui.SameLine();
        var sample = sync.DiagnosticSamples;
        if (ImGui.Checkbox("采样日志", ref sample)) Run(sample ? "sample on" : "sample off");
        if (ImGui.GetContentRegionAvail().X > 28 * em) ImGui.SameLine();
        var wrinkles = sync.CrowdWrinklesEnabled;
        if (ImGui.Checkbox("皱纹扩展", ref wrinkles)) Run(wrinkles ? "wrinkles on" : "wrinkles off");
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip("门控 RLBD v1 尾部表情皱纹扩展（默认关闭以 100% 兼容旧版 XivBridge；开启后输出 6×[R,L] fp16 权重）。");
        var crowdMax = sync.MaxCrowdBodies;
        ImGui.SetNextItemWidth(Math.Min(10 * em, ImGui.GetContentRegionAvail().X * .4f));
        if (ImGui.SliderInt("人群上限", ref crowdMax, CrowdScheduler.MinMaxBodies, CrowdScheduler.MaxMaxBodies))
            sync.MaxCrowdBodies = crowdMax;
        if (ImGui.GetContentRegionAvail().X > 18 * em) ImGui.SameLine();
        var crowdSnap = sync.CrowdSnapshot();
        var tiers = sync.CrowdCounts;
        ImGui.TextUnformatted(crowdSnap.Connected != 0
            ? $"二进制姿态 :{sync.CrowdPort} 在线 · {tiers.ActiveTotal}人 (近{tiers.Near}/中{tiers.Mid}/远{tiers.Far})"
            : $"二进制姿态 :{(sync.CrowdPort > 0 ? sync.CrowdPort : CrowdBinaryProtocol.DefaultPort)} 待连接 (4人 JSON 兼容)");
        var vfxMax = sync.MaxActiveVfx;
        ImGui.SetNextItemWidth(Math.Min(10 * em, ImGui.GetContentRegionAvail().X * .4f));
        if (ImGui.SliderInt("VFX 上限", ref vfxMax, LiveVfxTracker.MinMaxActive, LiveVfxTracker.MaxMaxActive))
            sync.MaxActiveVfx = vfxMax;
        if (ImGui.GetContentRegionAvail().X > 18 * em) ImGui.SameLine();
        var vfxSnap = sync.VfxSnapshot();
        var vfxStats = sync.VfxStats;
        ImGui.TextUnformatted(vfxSnap.Connected != 0
            ? $"二进制 VFX :{sync.VfxPort} 在线 · 活跃{vfxStats.ActiveCount} / 场景常驻{sync.LayoutVfxCount} ({sync.VfxRuntimeStatus})"
            : $"二进制 VFX :{(sync.VfxPort > 0 ? sync.VfxPort : VfxStreamProtocol.DefaultPort)} 待连接 (0 开销 · 常驻{sync.LayoutVfxCount})");
        ImGui.TextDisabled($"skip3D={(sync.LastSkip3D ? "on" : "off")} · 姿态回退={sync.PoseFallbackCount} · 动态BgPart={sync.MovingBgPartsCount} · 哈希消歧={sync.LayoutHashCollisions}");
        if (!enabled) ImGui.TextWrapped("开启同步并进入地图后，UE 才能收到场景。");
    }

    private void DrawTabs()
    {
        if (!ImGui.BeginTabBar("RenderLabTabs")) return;
        if (ImGui.BeginTabItem("性能"))
        {
            profile.Draw(false);
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("采样"))
        {
            profile.Draw(true);
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("UE 设置"))
        {
            settings.Draw(sync.RecentCamera);
            ImGui.EndTabItem();
        }
        if (ImGui.BeginTabItem("诊断"))
        {
            DrawControls();
            ImGui.EndTabItem();
        }
        ImGui.EndTabBar();
    }

    public void Dispose() => settings.Dispose();

    private void DrawControls()
    {
        if (!ImGui.CollapsingHeader("管线、共享内存与相机诊断")) return;

        // --- 3. Engine & Hook Telemetry ---
        ImGui.TextWrapped("FF14 渲染管线与 Hook 诊断");
        ImGui.TextWrapped($"RenderManager: 0x{controller.LastRenderManagerPtr:X} | Skip3D = {controller.ActualSkip3D} | SkipWorldVfx = {controller.ActualSkipWorldVfx} | NativeIs3DRenderingDisabled = {controller.ActualIs3DRenderingDisabled}");
        ImGui.TextWrapped($"WorldSkip: {controller.SkipBackendStatus} | 跳过批次={controller.SkippedViewBatches} | 拦截主视图={controller.InterceptedMainViews} | 延迟队列={controller.DrainedDeferredTasks} | 过滤世界粒子={controller.SkippedWorldParticles} | 扭曲拷贝={controller.SkippedDistortionCopies} | 目标线={controller.SkippedTargetLineRenders} | 帧初清屏={controller.SkippedFrameTargetClears}");
        ImGui.TextWrapped($"渲染回调: {(controller.HookEnabled ? "Enabled" : "Disabled")} | 批次: {controller.TotalProcessCalls} | D3D11 清屏: {controller.ClearDispatches} | 观察批次内: {controller.BatchClears}");
        ImGui.TextWrapped($"BackBuffer Clear 命中: {controller.BackBufferClearHits} ({controller.HitsPerSec:F1}/s) | 提交尝试: {controller.SubmissionAttempts} | 复制提交: {controller.InjectedFrames} ({controller.InjectedPerSec:F1}/s)");
        ImGui.TextWrapped($"BackBuffer: {controller.BackBufferWidth}x{controller.BackBufferHeight} | {D3D11Interop.FormatName(controller.BackBufferFormat)} | MSAA={controller.BackBufferSampleCount}");
        ImGui.TextWrapped($"单帧上传 + Blit 耗时: {controller.LastUploadMs:F2} ms | D3D11Tex=0x{controller.BackBufferD3D11Ptr:X}");

        if (!string.IsNullOrEmpty(controller.LastInjectError))
            ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), $"最近注入错误: {controller.LastInjectError}");

        ImGui.Spacing();
        ImGui.Separator();

        // --- 4. External wgpu Shared Memory Bridge ---
        ImGui.TextWrapped("共享内存桥接 (Wine Z:\\dev\\shm <-> Linux /dev/shm)");
        ImGui.BeginDisabled(runtime.Busy);
        ImGui.SetNextItemWidth(-6 * ImGui.GetFontSize());
        ImGui.InputText("##ShmPath", ref shmPathInput, 260);
        ImGui.SameLine();
        if (ImGui.Button("重新打开", new Vector2(-1, 0)))
            controller.Bridge.Open(shmPathInput);
        ImGui.EndDisabled();

        if (!string.IsNullOrEmpty(controller.Bridge.LastError))
            ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), $"共享内存错误: {controller.Bridge.LastError}");

        controller.Bridge.ReadDiagnostics(
            out var rendererAlive,
            out var rSeq,
            out var rW,
            out var rH,
            out var rFmt,
            out var echoSeq,
            out var hbAgeMs);

        var statusColor = rendererAlive ? new Vector4(0.3f, 0.95f, 0.45f, 1f) : new Vector4(0.85f, 0.55f, 0.3f, 1f);
        ImGui.TextColored(statusColor, rendererAlive
            ? $"外部 wgpu 状态: 在线 (心跳 {hbAgeMs} ms 前)"
            : "外部 wgpu 状态: 未连接 / 已暂停");
        ImGui.TextWrapped($"外部帧: {rW}x{rH} | {D3D11Interop.FormatName(rFmt)} | Seq={rSeq} | 已上传={controller.ExternalFramesUploaded}");
        ImGui.TextWrapped($"回环帧差: {controller.LastEchoLagFrames} 帧 (EchoGameSeq={echoSeq})");

        ImGui.Spacing();
        ImGui.Separator();

        // --- 5. Camera Telemetry sent to wgpu ---
        ImGui.TextUnformatted("同步给外部渲染器的相机状态");
        if (controller.LastCameraValid)
        {
            var p = controller.LastCamPos;
            var l = controller.LastCamLook;
            ImGui.TextWrapped($"Territory: {controller.LastTerritory} | FOV: {controller.LastVerticalFovDeg:F1}° | Aspect: {controller.LastAspect:F3}");
            ImGui.TextWrapped($"CamPos:  ({p.X:F2}, {p.Y:F2}, {p.Z:F2})");
            ImGui.TextWrapped($"LookAt:  ({l.X:F2}, {l.Y:F2}, {l.Z:F2})");
        }
        else
        {
            ImGui.TextDisabled("当前未获取到有效游戏相机。");
        }
    }
}
