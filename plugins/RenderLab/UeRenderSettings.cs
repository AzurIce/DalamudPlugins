using System;
using System.Linq;
using Dalamud.Bindings.ImGui;

namespace RenderLab;

internal sealed class UeRenderSettings : IDisposable
{
    private sealed record Option(string Id, string Label, int[] Steps, int Divisor = 1)
    {
        public string Format(float value) => Id switch
        {
            "renderPreset" => value switch
            {
                0 => "Balanced（均衡）",
                1 => "Enhanced（增强）",
                2 => "LumenPhoto（Lumen 摄影）",
                _ => $"{value:G5}",
            },
            "localShadows" => value == 0 ? "0（关闭）" : $"{value:0} 盏",
            "colorGrading" or "indoorDiffuse" or "indoorSpecular" => value == 0 ? "0%（关闭）" : $"{value:0}%",
            "grass" or "vfx" or "lowLatency" => value == 0 ? "关闭" : "开启",
            "white" => value == 0 ? "自动" : $"{value / 10000:F4}",
            "aa" => value switch { 0 => "关闭", 1 => "FXAA", 2 => "TAA", 4 => "TSR", _ => $"{value}" },
            "screenPercentage" => $"{value:0}%",
            "scale" => value <= 0 ? $"自动 ({value})" : $"{value:G5}%",
            "distance" => $"{value:G5} 倍",
            "ev" => $"{value:G5} EV",
            "fps" when value <= 0 => "不限",
            "sharp" when value < 0 => $"继承 ({value})",
            _ => $"{value:G5}",
        };
    }

    private static readonly Option[] Options =
    [
        new("renderPreset", "渲染预设", [0, 1, 2]),
        new("fps", "帧率上限", [0, 1, 15, 20, 24, 30, 40, 45, 60, 72, 90, 120, 144, 165, 180, 240]),
        new("screenPercentage", "渲染比例 (%)", [50, 58, 67, 75, 83, 90, 100, 110, 125]),
        new("lowLatency", "低延迟模式", [0, 1]),
        new("scale", "内部渲染比例", [50, 58, 67, 75, 83, 90, 100, 110, 125]),
        new("distance", "视距倍率", [5, 7, 8, 10, 12, 15, 20, 25, 30], 10),
        new("shadow", "阴影质量", [0, 1, 2, 3, 4, 5]),
        new("localShadows", "局部光阴影数", [0, 2, 4, 6, 8, 12, 16]),
        new("grass", "植被草地", [0, 1]),
        new("vfx", "场景特效 VFX", [0, 1]),
        new("aa", "抗锯齿", [0, 1, 2, 4]),
        new("sharp", "锐化强度", Enumerable.Range(0, 21).ToArray(), 10),
        new("bloom", "泛光质量", [0, 1, 2, 3, 4, 5]),
        new("ev", "曝光补偿", Enumerable.Range(-20, 41).Select(i => i * 2).ToArray(), 10),
        new("colorGrading", "FFXIV 调色", [0, 25, 35, 50, 75, 100]),
        new("indoorDiffuse", "室内漫反射", [0, 25, 50, 75, 100]),
        new("indoorSpecular", "室内镜面反射", [0, 25, 50, 75, 100]),
        new("white", "白点", [0, 100, 500, 1000, 1500, 1988, 2500, 3000, 4000, 5000, 7500, 9999]),
    ];

    private UeRenderSettingsClient? client;
    private bool stale;

    private static string Reason(string code) => code switch
    {
        "missing" => "当前 UE 未提供",
        "type" => "变量类型不符",
        "readonly" => "只读，需启动时配置",
        "restricted" => "当前构建受限",
        "priority" => "更高优先级已锁定",
        "viewport" => "等待游戏视口",
        "lighting" => "光照或阴影已关闭",
        "post" => "后处理已关闭",
        "aa" => "抗锯齿已关闭",
        "scale" => "视口禁用比例调整",
        "dynamic" => "动态分辨率接管",
        "range" => "数值超出范围",
        "rejected" => "UE 回读与请求不符",
        "unknown" => "连接中断，请核对回读",
        _ => "UE 请求无效",
    };

    private static string ProbeSummary(Scene.Frame? frame)
    {
        if (frame?.envProbe is not { } probe) return "暂无近期相机采样";
        var current = probe.status switch
        {
            "current" => $"当前盒 {probe.spaceId} · " + (probe.boundId == 0 ? "无绑定" : $"绑定 {probe.boundId}"),
            "none" => "无当前盒",
            "unresolved" => "当前盒未匹配",
            _ => "探针采样不可用",
        };
        if (probe.status == "unavailable") return current;
        var weather = frame.weatherId.GetValueOrDefault();
        var slot = weather > 0 ? Array.IndexOf(probe.weatherIds, weather) : -1;
        var candidate = slot >= 0 && Array.LastIndexOf(probe.weatherIds, weather) == slot
            ? $"候选槽 {slot}" : "无唯一候选槽";
        return $"{current} · 活动 {probe.active.Length} · 天气 {frame.weatherId} · {candidate}";
    }

    public void Draw(Scene.Frame? frame)
    {
        client ??= new UeRenderSettingsClient();
        var state = client.Read(out var busy);
        if (state.Offline != null)
        {
            stale = false;
            ImGui.TextWrapped("UE 设置离线 · 127.0.0.1:47164 · 自动重连中");
            ImGui.TextWrapped(state.Offline);
            return;
        }

        void Submit(string request) => stale = !client.Submit(state, request);
        ImGui.TextUnformatted(busy ? "等待 UE 回读…" : "UE 在线 · 当前变量值");
        var compact = ImGui.GetContentRegionAvail().X < 22 * ImGui.GetFontSize();
        if (!compact) ImGui.SameLine();
        ImGui.BeginDisabled(busy || !state.Values.Values.Any(v => v.Changed));
        if (ImGui.SmallButton("全部恢复原值")) Submit("reset all");
        ImGui.EndDisabled();
        if (stale) ImGui.TextUnformatted("回读已更新，请重新选择。");
        else if (!busy && state.Result is not ("" or "ok"))
        {
            var parts = state.Result.Split(':');
            var label = Options.FirstOrDefault(o => o.Id == parts[0])?.Label ?? "设置";
            ImGui.TextUnformatted($"{label} · {Reason(parts[^1])}");
        }

        foreach (var option in Options)
        {
            if (option.Id is "renderPreset" or "aa")
            {
                ImGui.Separator();
                ImGui.TextUnformatted(option.Id == "renderPreset" ? "性能与画质" : "抗锯齿与后处理");
            }
            if (option.Id == "indoorDiffuse")
            {
                ImGui.Separator();
                ImGui.TextUnformatted("室内光照");
                ImGui.TextWrapped("本地采样 · " + ProbeSummary(frame));
                ImGui.TextWrapped("比例为 UE 回读值。100% 使用该路全部室内光照。");
            }
            if (option.Id == "white")
            {
                if (!ImGui.CollapsingHeader("曝光诊断")) continue;
                ImGui.TextWrapped("自动随场景调整。固定白点范围 0.0001–0.9999，以下提供常用值。");
            }
            ImGui.PushID(option.Id);
            ImGui.TextUnformatted(option.Label);
            if (!compact) ImGui.SameLine(ImGui.GetFontSize() * 8);
            if (!state.Values.TryGetValue(option.Id, out var value))
            {
                if (option.Id == "screenPercentage")
                    ImGui.TextUnformatted($"{UeRenderSettingsClient.DefaultScreenPercentage}%（默认 · 当前 UE 未提供）");
                else if (option.Id == "lowLatency")
                {
                    var fallbackLowLatency = UeRenderSettingsClient.DefaultLowLatency;
                    ImGui.BeginDisabled(true);
                    ImGui.Checkbox("r.OneFrameThreadLag=0（默认关闭 · 当前 UE 未提供）##lowLatencyFallback", ref fallbackLowLatency);
                    ImGui.EndDisabled();
                }
                else
                    ImGui.TextUnformatted("当前 UE 未提供");
            }
            else
            {
                var current = option.Format(value.Value);
                if (value.Reason == "ok")
                {
                    ImGui.BeginDisabled(busy);
                    if (option.Id == "lowLatency")
                    {
                        var enabled = value.Value >= 0.5f;
                        if (ImGui.Checkbox("极致低延迟 (r.OneFrameThreadLag=0)##value", ref enabled))
                            Submit($"set lowLatency {(enabled ? 1 : 0)}");
                        if (ImGui.IsItemHovered())
                            ImGui.SetTooltip("关闭 GT 领先 RT 1 帧排队（r.OneFrameThreadLag=0），显著降低操作延迟；重负载场景可能略降峰值 FPS。");
                    }
                    else
                    {
                        ImGui.SetNextItemWidth(ImGui.GetFontSize() * (option.Id == "renderPreset" ? 13 : 8));
                        if (ImGui.BeginCombo("##value", current))
                        {
                            foreach (var step in option.Steps)
                            {
                                float target = (float)step / option.Divisor;
                                if (ImGui.Selectable(option.Format(target), target == value.Value))
                                    Submit(FormattableString.Invariant($"set {option.Id} {step}"));
                            }
                            ImGui.EndCombo();
                        }
                    }
                    ImGui.EndDisabled();
                }
                else ImGui.TextWrapped(value.Reason == "missing" ? Reason(value.Reason)
                    : $"{current} · {Reason(value.Reason)}");

                if (value.Changed)
                {
                    if (value.Reason == "ok" && ImGui.GetContentRegionAvail().X > 13 * ImGui.GetFontSize())
                        ImGui.SameLine();
                    ImGui.BeginDisabled(busy);
                    if (ImGui.SmallButton("恢复")) Submit($"reset {option.Id}");
                    ImGui.EndDisabled();
                }
            }
            ImGui.PopID();
        }
        ImGui.TextWrapped("原值取自首次修改前，断线保留。内部比例不改变输出纹理尺寸。实际画面受视口、相机和场景覆盖影响。");
        ImGui.TextWrapped("延迟渲染不支持 MSAA。渲染路径与着色器配置需在 UE 工程修改并重启。");
    }

    public void Dispose() => client?.Dispose();
}
