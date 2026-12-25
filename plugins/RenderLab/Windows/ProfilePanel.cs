using System.Net.Sockets;
using RenderLab.Scene;

namespace RenderLab.Windows;

internal sealed partial class ProfilePanel
{
    private readonly MetricHistory[] frames = [new("状态采集"), new("UE 渲染线程"), new("桥发布"),
        new("FF14 收帧"), new("复制确认"), new("UI 前新帧"), new("重复提交")];
    private readonly MetricHistory[] extra = [new("Tick"), new("转场"), new("框架"), new("提交")];
    private readonly Channel state = new(false), scene = new(true);
    private readonly Bars costs = new();
    private readonly List<string> details = [];
    private long now, utc;
    private bool frozen, showGaps;
    private string health = "", assembly = "", links = "", age = "";
    private float progress;
    private bool healthy;

    private string Age(long us) => us <= 0 || us > now ? "—" : Duration((now-us)/1000);
    private string WallAge(long ms) => ms <= 0 || ms > utc ? "—" : Duration(utc-ms);
    private static string Duration(long ms) => ms < 1000 ? $"{ms} ms" : $"{ms/1000d:F1} s";
    private static string Id(long value) => value < 0 ? "—" : value.ToString();
    private static Timing Pair(ReadOnlySpan<long> data, int index) => new(data[index], data[index+1]);

    public void Update(RenderLabController controller, SceneSync sync, long time)
    {
        if (frozen || time - now < 250_000) return;
        now = time;
        utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Span<long> ue = stackalloc long[48];
        Span<long> marker = stackalloc long[6];
        var mapped = controller.Bridge.ReadProfile(ue, marker, out var transitions);
        if (!mapped) { ue.Clear(); marker.Clear(); }
        var live = mapped && utc - ue[1] is >= 0 and < 2000;
        var rt = live && marker[4] > 0 && utc - marker[5] is >= 0 and < 2000;
        var channels = sync.Snapshot();
        var scanning = channels.State.Connected != 0;
        state.Update(this, channels.State, scanning, ue, live);
        scene.Update(this, channels.Layout, scanning, ue, live);
        var ueStatus = !mapped ? "无统计" : !live ? "心跳过期" : rt ? "在线" : "无新 RT";
        links = $"状态 {state.Status}   /   场景 {scene.Status}   /   UE {ueStatus}";
        progress = -1;
        assembly = mapped && !live ? "装配 · UE 心跳过期" : "装配 · 等待场景数据";
        if (scene.Receiving)
        {
            var chunk = ue[30] >= 0;
            var done = chunk ? ue[30] : ue[22];
            var total = chunk ? ue[31] : ue[21];
            if (total > 0) progress = Math.Clamp((float)done / total, 0, 1);
            assembly = $"{(chunk ? "分块" : "放置")} {Id(done)} / {Id(total)}    排队 {Id(ue[23])}    异步 {Id(ue[24])}    失败 {Id(ue[25])}";
        }

        var gpu = controller.Bridge.TryGetGpuFrame(out var session, out _, out var seq, out var ack, out var stamp, out var heartbeat);
        var g = controller.GpuStats;
        var receiving = gpu && g.Session == session && !controller.GpuPaused && controller.LastInjectError == null;
        var id = (long)session;
        var blitting = receiving && controller.Submitted == RenderMode.Gpu;
        frames[0].Add(now, channels.State.Captures, state.Connection, scanning);
        frames[1].Add(now, marker[4], ue[2], rt);
        frames[2].Add(now, (long)seq, id, gpu);
        frames[3].Add(now, g.Copies, id, receiving);
        frames[4].Add(now, g.Acks, id, receiving);
        frames[5].Add(now, g.Unique, id, blitting);
        frames[6].Add(now, g.Blits - g.Unique, id, blitting);
        extra[0].Add(now, ue[3], ue[2], live);
        extra[1].Add(now, transitions, id, gpu && transitions > 0);
        extra[2].Add(now, (long)controller.FrameworkSequence, 0, true);
        extra[3].Add(now, g.Blits, id, blitting);

        var valid = gpu && seq > 0 && stamp.Session == session;
        var stale = valid && utc - stamp.PublishedMs >= 2000;
        healthy = receiving && valid && controller.GpuFresh && !stale;
        health = controller.GpuPaused ? "收帧暂停" : !gpu ? heartbeat >= 2000 ? "桥心跳过期" : "等待 GPU 桥"
            : seq == 0 ? "等待发布" : !valid ? "发布戳不可用"
            : stale ? seq > ack ? "发布过期 · 等确认" : "发布过期"
            : seq > ack ? "等待复制确认" : healthy ? "复制已确认" : "等待有效缓存";
        var c2p = g.CameraToPhoton;
        var c2pAvailable = blitting && g.HasCameraToPhoton && c2p.MeanUs >= 0;
        var c2pText = c2pAvailable ? $"{c2p.MeanUs / 1000d:F1}/{c2p.P95Us / 1000d:F1} ms" : "n/a";
        age = $"发布龄 {(valid ? WallAge(stamp.PublishedMs) : "—")}    末收 {(receiving ? Age(g.CopyUs) : "—")}    末确认 {(receiving ? Age(g.AckUs) : "—")}    Camera-to-Photon {c2pText}";
        details.Clear();
        details.Add($"框架 {extra[2].Display}/s · Tick {extra[0].Display}/s · 离屏转场 {extra[1].Display}/s · UI 前提交 {extra[3].Display}/s");
        details.Add(live ? $"UE 心跳 {WallAge(ue[1])} · Tick 间隔 {Pair(ue,32)} ms · 本 Tick {ue[45]} 人"
            : mapped ? "UE 心跳过期" : "无 UE 统计页，检查 -XivProfile");
        if (rt) details.Add($"RT {marker[4]} · 标记 seq {Id(marker[1])} · {WallAge(marker[5])} 前");
        if (gpu) details.Add($"桥心跳 {heartbeat} ms · 发布 / ACK {seq} / {ack} · 缓存 {controller.GpuSequence}");
        if (gpu && seq > ack) details.Add($"在途 {seq-ack} 帧 · 等确认 {(valid ? WallAge(stamp.PublishedMs) : "—")}");
        if (valid && stamp.WaitUs >= 0 && stamp.SubmitUs >= 0 && stamp.RequestUs >= 0) details.Add($"本帧总耗时 {stamp.RequestUs/1000d:F2} · Vk 提交 {stamp.SubmitUs/1000d:F2} · Fence {stamp.WaitUs/1000d:F2} ms");
        if (g.RingProduced > 0 || g.RingSlotHits > 0)
            details.Add($"3 槽 Ring gen={g.Generation} · 命中率 {g.RingSlotHitRate:F1}% · 覆写丢帧 {g.RingDroppedOverwrite} · 忙丢帧 {g.RingDroppedBusy} · 跳旧帧 {g.RingSkippedOlder}");
        if (receiving) details.Add($"重复提交 {g.Blits-g.Unique} · 末次提交 {Age(g.BlitUs)}");

        costs.Clear();
        costs.Add("角色与相机", Pair(ue,40), state.Receiving);
        costs.Add("其中蒙皮", Pair(ue,46), state.Receiving);
        costs.Add("采集至就绪", g.Request.Read(), receiving);
        costs.Add("Vk 提交", g.Submit.Read(), receiving);
        costs.Add("Fence 等待", g.Wait.Read(), receiving);
        costs.Add("发布至收帧", g.PublishToCopy.Read(), receiving);
        costs.Add("复制提交", g.Copy.Read(), receiving);
        costs.Add("等 EVENT", g.Query.Read(), receiving);
        costs.Add("UI 前提交", g.Blit.Read(), blitting);
        costs.Add("相机至呈现", c2p, c2pAvailable);
        var frame = g.Frame;
        if (receiving && frame.Camera > 0 && frame.CaptureUs > 0 && frame.Sequence == controller.GpuSequence)
            details.Add($"Camera-to-Photon {c2pText} · epoch/seq {frame.Epoch}/{frame.Camera} → RT {frame.RenderFrame} → GPU {frame.Sequence} · 采集至收 {g.Return.Read()} · 至首次 UI 前 {c2p} ms");
        else details.Add("Camera-to-Photon n/a · 采集至返回无关联标记");
    }

    private sealed class Channel(bool layout)
    {
        public readonly MetricHistory[] Lines = [new(layout ? "扫描" : "采集"), new("发送行"), new("UE 收行")];
        public readonly MetricHistory[] Bytes = [new("发 B/s"), new("收 B/s")];
        public readonly MetricHistory[] AgeSeries = [new("末采"), new("末发"), new("末收")];
        public readonly MetricHistory[] Loss = [new("队列覆盖"), new("UE 拒绝")];
        public readonly Bars Costs = new();
        public string Status = "", Title = "", Ages = "", Gaps = "";
        public bool Receiving;
        public long Connection;
        public readonly List<string> Details = [];

        public void Update(ProfilePanel panel, ChannelSample s, bool scanning, ReadOnlySpan<long> ue, bool live)
        {
            var index = layout ? 14 : 8;
            var tx = s.Connected != 0;
            var matched = live && s.Port != 0 && s.Port == ue[2] + (layout ? 1 : 0);
            Receiving = tx && matched && ue[index] == 1;
            var last = ue[index+5];
            Connection = s.Started + s.Connections;
            var now = panel.now;
            Lines[0].Add(now, s.Captures, Connection, scanning);
            Lines[1].Add(now, s.Lines, Connection, tx);
            var remote = Connection + ue[index+4];
            Lines[2].Add(now, ue[index+2], remote, Receiving);
            Bytes[0].Add(now, s.Bytes, Connection, tx);
            Bytes[1].Add(now, ue[index+1], remote, Receiving);
            AgeSeries[0].Gauge(now, (now-s.LastCapture)/1000, Connection, scanning && s.LastCapture > 0);
            AgeSeries[1].Gauge(now, (now-s.LastSend)/1000, Connection, tx && s.LastSend > 0);
            AgeSeries[2].Gauge(now, panel.utc-last, remote, Receiving && last > 0);
            Loss[0].Add(now, s.Drops, Connection, tx);
            Loss[1].Add(now, ue[index+3], remote, Receiving);
            Status = s.Port == 0 ? "已停" : !tx ? s.Connections > 0 || s.Errors > 0 ? "断开" : "待连接"
                : !matched ? "收端未知" : !Receiving ? "UE 断开"
                : s.InFlight > 0 && now-s.InFlight > 1_000_000 ? "写入等待"
                : !scanning || s.LastCapture == 0 || now-s.LastCapture > 2_000_000 ? "采集暂停"
                : !layout && last > 0 && panel.utc-last >= 2000 ? "收流过期"
                : last <= 0 ? "待首包"
                : layout && Lines[1].Current == 0 && s.Depth == 0 && s.InFlight == 0 ? "静态" : "在线";
            Title = $"{(layout ? "场景" : "状态")} TCP {(s.Port == 0 ? "—" : Id(s.Port))}    {Status}";
            Ages = $"末采 {panel.Age(s.LastCapture)}    末发 {(tx ? panel.Age(s.LastSend) : "—")}    末收 {(Receiving ? panel.WallAge(last) : "—")}";
            Gaps = $"排队 {s.Depth}/1    覆盖 {s.Drops}    拒绝 {(matched ? Id(ue[index+3]) : "—")}";
            if (!layout && Receiving) Gaps += $"    UE 覆盖 {Id(ue[7])}";
            Costs.Clear();
            Costs.Add(layout ? "扫描" : "采集", s.Capture, scanning && s.LastCapture > 0);
            Costs.Add("编码与写入", s.Send, tx && s.LastSend > 0);
            Costs.Add("收包处理", Pair(ue,layout ? 36 : 34), Receiving && last > 0);
            Costs.Add(layout ? "装配 Tick" : "发送至应用", Pair(ue,layout ? 38 : 42), Receiving && last > 0);
            Details.Clear();
            Details.Add($"累计发 {s.Bytes} B · 收 {(matched ? Id(ue[index+1]) : "—")} B · 重连 {Math.Max(0,s.Connections-1)} · 错误 {s.Errors} {(s.Errors > 0 ? ((SocketError)s.ErrorCode).ToString() : "")}");
            Details.Add($"epoch / {(layout ? "rev" : "seq")} {s.Epoch}/{s.Sequence} · 写入中 {panel.Age(s.InFlight)}");
            if (Receiving) Details.Add(layout
                ? $"rev {Id(ue[20])} · 放置 {ue[22]}/{ue[21]} · 传输 {ue[26]/1000d:F1} · 累积解码/构建/批次 {ue[27]/1000d:F1}/{ue[28]/1000d:F1}/{ue[29]/1000d:F1} ms"
                : $"epoch {ue[5]} · 收 / 应用 seq {Id(ue[4])}/{Id(ue[6])}");
        }
    }
}
