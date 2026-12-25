using System.Numerics;
using Dalamud.Bindings.ImGui;
using RenderLab.Scene;

namespace RenderLab.Windows;

internal sealed partial class ProfilePanel
{
    private static readonly Vector4 Mint = new(.38f, .88f, .73f, 1);
    private static readonly Vector4 Gold = new(1, .74f, .4f, 1);

    public void Draw(bool sampling)
    {
        ImGui.Checkbox("冻结", ref frozen);
        ImGui.SameLine();
        ImGui.TextWrapped(frozen ? "已冻结 · 30 s" : "近 30 s · 1 s 速率");
        if (!sampling)
        {
            ImGui.TextColored(healthy ? Mint : Gold, health);
            if (ImGui.GetContentRegionAvail().X > 35 * ImGui.GetFontSize()) ImGui.SameLine();
            ImGui.TextWrapped(links);
            ImGui.TextWrapped(age);
            Plot(frames, "次数/s");
            costs.Draw();
            ImGui.TextWrapped("CPU 与事件间隔，可重叠。确认指复制完成，未测 GPU 用时和最终显示。");
            Raw(details);
            return;
        }
        if (ImGui.GetContentRegionAvail().X > 29 * ImGui.GetFontSize()) ImGui.SameLine();
        ImGui.Checkbox("帧龄与缺口", ref showGaps);
        ImGui.TextWrapped(assembly);
        if (progress >= 0) ImGui.ProgressBar(progress, new(-1, ImGui.GetFontSize() * .48f), "");
        else ImGui.Dummy(new(1, ImGui.GetFontSize() * .48f));
        DrawChannel(state);
        DrawChannel(scene);
        if (ImGui.CollapsingHeader("采集与传输耗时"))
        {
            ImGui.TextUnformatted("状态");
            state.Costs.Draw();
            ImGui.TextUnformatted("场景");
            scene.Costs.Draw();
        }
        if (ImGui.CollapsingHeader("原始计数与序号"))
        {
            ChannelDetails(state);
            ChannelDetails(scene);
        }
    }

    private static void ChannelDetails(Channel channel)
    {
        ImGui.TextWrapped(channel.Title);
        foreach (var line in channel.Details) ImGui.TextWrapped(line);
    }

    private static void Raw(List<string> lines)
    {
        if (ImGui.CollapsingHeader("原始计数与帧关联"))
            foreach (var line in lines) ImGui.TextWrapped(line);
    }

    private void DrawChannel(Channel c)
    {
        ImGui.Separator();
        ImGui.PushStyleColor(ImGuiCol.Text, c.Status is "在线" or "静态" ? Mint : Gold);
        ImGui.TextWrapped(c.Title);
        ImGui.PopStyleColor();
        if (ImGui.GetContentRegionAvail().X > 36 * ImGui.GetFontSize()) ImGui.SameLine();
        ImGui.TextWrapped(c.Ages);
        Plot(showGaps ? c.AgeSeries : c.Lines, showGaps ? "ms" : "次数/s");
        Plot(showGaps ? c.Loss : c.Bytes, showGaps ? "次数/s" : "B/s");
        ImGui.TextWrapped(c.Gaps);
    }

    // Synchronized small multiples avoid hiding coincident receive and ACK curves.
    private void Plot(MetricHistory[] rows, string unit)
    {
        var em = ImGui.GetFontSize();
        var origin = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var step = MathF.Round(1.43f * em);
        var height = step * rows.Length;
        var left = origin.X + 6.2f * em;
        var right = origin.X + width - 4.2f * em;
        if (right <= left)
        {
            foreach (var row in rows)
            {
                ImGui.TextWrapped(row.Label);
                ImGui.SameLine();
                ImGui.TextUnformatted(row.Display);
            }
            return;
        }
        ImGui.Dummy(new(width, height + em));
        if (!ImGui.IsItemVisible()) return;
        var draw = ImGui.GetWindowDrawList();
        var mouse = ImGui.GetMousePos().X;
        var hover = ImGui.IsItemHovered() && mouse >= left && mouse <= right;
        var scale = 1d;
        foreach (var row in rows) scale = Math.Max(scale, row.Peak);
        // Round the common ceiling up in quarter-powers of two.
        scale = Math.Pow(2, Math.Ceiling(Math.Log2(scale)*4)/4);
        var text = ImGui.GetColorU32(ImGuiCol.Text);
        var muted = ImGui.GetColorU32(ImGuiCol.Text);
        draw.AddText(new(origin.X, origin.Y + height), muted, unit);
        draw.AddText(new(left, origin.Y + height), muted, "-30 s");
        if (right-left > 5*em) draw.AddText(new(right - 2*em, origin.Y + height), muted, frozen ? "冻结" : "现在");
        var target = now - (long)((right-mouse)/(right-left) * MetricHistory.Window);
        if (hover)
        {
            ImGui.BeginTooltip();
            ImGui.TextUnformatted($"-{(now-target)/1e6:F1} s · {unit} · 纵轴 0–{scale:F1}");
        }
        for (int r = 0; r < rows.Length; r++)
        {
            var row = rows[r];
            var y = origin.Y + r*step;
            var top = y + .08f*em;
            var bottom = y + step - .17f*em;
            draw.AddText(new(origin.X,y), text, row.Label);
            draw.AddText(new(right+.45f*em,y), text, row.Display);
            draw.AddRectFilled(new(left,top), new(right,bottom), ImGui.GetColorU32(ImGuiCol.FrameBg));
            for (int k = 1; k < 6; k++)
            {
                var x = left + (right-left)*k/6;
                draw.AddLine(new(x,top), new(x,bottom), ImGui.GetColorU32(ImGuiCol.Border));
            }
            var ink = ImGui.GetColorU32(rows == frames && r == 6 ? Gold : Mint);
            Vector2? previous = null;
            var nearest = double.NaN;
            long distance = 400_000;
            for (int i = 0; i < row.Count; i++)
            {
                var (time, rate) = row[i];
                if (hover && Math.Abs(time-target) < distance)
                {
                    nearest = rate;
                    distance = Math.Abs(time-target);
                }
                if (!double.IsFinite(rate)) { previous = null; continue; }
                var point = new Vector2(right - (right-left)*(now-time)/MetricHistory.Window,
                    bottom - (bottom-top)*(float)(rate/scale));
                if (previous.HasValue) draw.AddLine(previous.Value, point, ink, Math.Max(1.5f,em*.095f));
                else draw.AddCircleFilled(point, em*.12f, ink);
                previous = point;
            }
            if (hover) ImGui.TextUnformatted($"{row.Label}  {(double.IsFinite(nearest) ? nearest.ToString("F2") : "—")}");
        }
        if (hover)
        {
            ImGui.EndTooltip();
            draw.AddLine(new(mouse,origin.Y),new(mouse,origin.Y+height),text);
        }
    }

    private sealed class Bars
    {
        private readonly List<(string Label, Timing Value, string Legend)> rows = [];
        private long maximum;
        public void Clear() { rows.Clear(); maximum = 1000; }
        public void Add(string label, Timing timing, bool available)
        {
            if (!available) timing = new(-1,-1);
            maximum = Math.Max(maximum, Math.Max(timing.P95Us,timing.MeanUs));
            rows.Add((label, timing, timing.MeanUs < 0 ? "—" : timing.ToString()));
        }

        public void Draw()
        {
            ImGui.Separator();
            ImGui.TextWrapped("耗时 ms · 条为均值，竖线为 P95 · 近 128 次");
            var em = ImGui.GetFontSize();
            var width = ImGui.GetContentRegionAvail().X;
            var step = ImGui.GetTextLineHeightWithSpacing();
            var draw = ImGui.GetWindowDrawList();
            var ink = ImGui.GetColorU32(Mint);
            var mark = ImGui.GetColorU32(Gold);
            var bg = ImGui.GetColorU32(ImGuiCol.FrameBg);
            foreach (var (label, value, legend) in rows)
            {
                var p = ImGui.GetCursorScreenPos();
                var left = p.X + 6.2f*em;
                var right = p.X + width - 8*em;
                var compact = right-left < 3*em;
                var y = p.Y + (compact ? step : 0);
                if (compact) (left, right) = (p.X,p.X+width);
                ImGui.Dummy(new(width, compact ? step + em : em));
                if (!ImGui.IsItemVisible()) continue;
                var color = ImGui.GetColorU32(ImGuiCol.Text);
                draw.AddText(p,color,label);
                draw.AddText(new(p.X+width-ImGui.CalcTextSize(legend).X,p.Y),color,legend);
                draw.AddRectFilled(new(left,y+.32f*em),new(right,y+.73f*em),bg);
                if (value.MeanUs < 0) continue;
                var ratio = (right-left)/maximum;
                var x = left + value.P95Us*ratio;
                draw.AddRectFilled(new(left,y+.32f*em),new(left+value.MeanUs*ratio,y+.73f*em),ink);
                draw.AddLine(new(x,y+.12f*em),new(x,y+.94f*em),mark,2);
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip($"{label} · 均值 {value.MeanUs} µs · P95 {value.P95Us} µs");
            }
        }
    }
}
