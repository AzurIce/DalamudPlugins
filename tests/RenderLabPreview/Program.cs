using System.Numerics;
using System.Reflection;
using System.IO.Compression;
using Dalamud.Bindings.ImGui;
using RenderLab;
using RenderLab.Scene;
using RenderLab.Windows;

unsafe
{
    ImGui.CreateContext();
    var io = ImGui.GetIO();
    io.IniFilename = null;
    var fonts = io.Fonts;
    fonts.AddFontFromFileTTF(args[0], 17, default, fonts.GetGlyphRangesChineseFull());
    byte* texture;
    int tw, th;
    fonts.GetTexDataAsRGBA32(0, &texture, &tw, &th);
    foreach (var (name,width,height) in new[] { ("normal",740,758), ("lost",740,776), ("small",360,620),
        ("sampling",740,760), ("empty",420,340), ("matrix",740,760), ("no-clear",740,340), ("gaps",740,760), ("scaled",360,740), ("hover",740,760), ("switch",740,760), ("freeze",740,760) })
    {
        io.FontGlobalScale = name == "scaled" ? 1.4f : 1;
        var controller = new RenderLabController();
        var sync = new SceneSync();
        using var window = new DebugWindow(controller,sync,new(),_ => throw new InvalidOperationException());
        var panel = (ProfilePanel)typeof(DebugWindow).GetField("profile",BindingFlags.Instance | BindingFlags.NonPublic).GetValue(window);
        var end = Samples.NowUs;
        for (int i = 0; i <= 120; i++)
        {
            var now = end - (120-i)*250000L;
            if (name == "lost" && i > 103)
            {
                controller.Lost = true;
                controller.Data[1] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()-3400;
                sync.State.Connected = sync.Layout.Connected = 0;
            }
            controller.Advance(sync,i,now);
            panel.Update(controller,sync,now);
        }
        if (name == "empty") controller.SetRequest(new(RenderMode.Off, true));
        if (name == "no-clear")
        {
            controller.SetRequest(new(RenderMode.BuiltInTestPattern));
            controller.MissingClear = true;
        }
        var clicks = new List<(Vector2 pos, RenderRequest expected)>();
        if (name == "matrix")
        {
            var skip = true;
            foreach (var index in new[] { 0, 1, 2, 3, 2, 1, 0, 3 })
            {
                var source = (RenderMode)index;
                clicks.Add((new(90 + index * 182, 87), new(source, skip)));
                skip = !skip;
                clicks.Add((new(12,42), new(source, skip)));
            }
            clicks.Add((new(95,64), new(RenderMode.Gpu, true, true)));
            clicks.Add((new(12,42), new(RenderMode.Gpu, false, true)));
            clicks.Add((new(95,64), new(RenderMode.Gpu, false)));
            clicks.Add((new(12,42), new(RenderMode.Gpu, true)));
            clicks.Add((new(670,42), new()));
        }
        io.DisplaySize = new(width,height);
        for (int f = 0; f < Math.Max(7, 3 + clicks.Count * 3); f++)
        {
            io.MousePos = (name,f) switch
            {
                ("sampling" or "gaps",2 or 3) => new(80,202),
                ("gaps",4 or 5) => new(210,221),
                ("switch",2 or 3) => new(270,87),
                ("switch",4 or 5) => new(12,42),
                ("freeze",2 or 3) => new(15,221),
                ("hover",_) => new(350,360),
                _ => new(-100,-100),
            };
            io.MouseDown[0] = (f == 2 || f == 4) && io.MousePos.X > 0 && name != "hover";
            var step = f / 3 - 1;
            if (step >= 0 && step < clicks.Count && f % 3 != 2)
            {
                io.MousePos = clicks[step].pos;
                io.MouseDown[0] = f % 3 == 0;
            }
            ImGui.NewFrame();
            ImGui.SetNextWindowPos(Vector2.Zero);
            ImGui.SetNextWindowSize(io.DisplaySize);
            ImGui.Begin("RenderLab · 模拟数据###" + name);
            window.Draw();
            ImGui.End();
            ImGui.Render();
            if (step >= 0 && step < clicks.Count && f % 3 == 2)
            {
                var expected = clicks[step].expected;
                if (controller.Request != expected || controller.ActualIs3DRenderingDisabled != expected.Skip ||
                    controller.Submitted != (expected.ReceiveOnly ? RenderMode.Off : expected.Source))
                    throw new InvalidOperationException($"Click {step} expected {expected}, got {controller.Request}");
                Console.WriteLine($"Click {step} {controller.Request} OK");
                if (step < 8) Save($"case-{expected.Source}-{expected.Skip}",ImGui.GetDrawData(),width,height,texture,tw,th);
            }
            if (name == "switch" && f is 3 or 5 && controller.Request != new RenderRequest(RenderMode.BuiltInTestPattern, f == 3))
                throw new InvalidOperationException("Source and skip must switch independently");
        }
        if (name == "freeze")
        {
            var clock = typeof(ProfilePanel).GetField("now",BindingFlags.Instance | BindingFlags.NonPublic);
            var before = (long)clock.GetValue(panel);
            panel.Update(controller,sync,before + 2_000_000);
            if ((long)clock.GetValue(panel) != before) throw new InvalidOperationException("Freeze failed");
        }
        if (name == "gaps" && !(bool)typeof(ProfilePanel).GetField("showGaps",BindingFlags.Instance | BindingFlags.NonPublic).GetValue(panel))
            throw new InvalidOperationException("Sampling control unreachable");
        Save(name,ImGui.GetDrawData(),width,height,texture,tw,th);
    }
}

static unsafe void Save(string name, ImDrawDataPtr data, int width, int height, byte* tex, int tw, int th)
{
    if (data.TotalVtxCount < 100) throw new InvalidDataException("Missing draw list");
    Console.WriteLine($"{name} {data.TotalVtxCount} vertices");
    byte[] pixels = new byte[(width*3+1)*height];
    for (int i = 0; i < data.CmdListsCount; i++)
    {
        ImDrawListPtr list = data.CmdLists[i];
        for (int j = 0; j < list.CmdBuffer.Size; j++)
        {
            var cmd = list.CmdBuffer[j];
            var clip = cmd.ClipRect;
            for (int k = 0; k < cmd.ElemCount; k += 3)
            {
                ImDrawVert Vertex(int delta) => list.VtxBuffer[(int)cmd.VtxOffset + list.IdxBuffer[(int)cmd.IdxOffset+k+delta]];
                var a = Vertex(0);
                var b = Vertex(1);
                var c = Vertex(2);
                var min = Vector2.Min(a.Pos,Vector2.Min(b.Pos,c.Pos));
                var max = Vector2.Max(a.Pos,Vector2.Max(b.Pos,c.Pos));
                var ab = b.Pos-a.Pos;
                var ac = c.Pos-a.Pos;
                var area = Cross(ab,ac);
                if (area == 0) continue;
                for (int y = Math.Max(0,(int)Math.Max(min.Y,clip.Y)); y < Math.Min(height,Math.Min(max.Y,clip.W)); y++)
                for (int x = Math.Max(0,(int)Math.Max(min.X,clip.X)); x < Math.Min(width,Math.Min(max.X,clip.Z)); x++)
                {
                    var p = new Vector2(x+.5f,y+.5f)-a.Pos;
                    var v = Cross(p,ac)/area;
                    var w = Cross(ab,p)/area;
                    var u = 1-v-w;
                    if (u < 0 || v < 0 || w < 0) continue;
                    var uv = a.Uv*u+b.Uv*v+c.Uv*w;
                    int offset = (Math.Clamp((int)(uv.Y*th),0,th-1)*tw + Math.Clamp((int)(uv.X*tw),0,tw-1))*4;
                    float Color(int bit) => ((a.Col>>bit)&255)*u+((b.Col>>bit)&255)*v+((c.Col>>bit)&255)*w;
                    var alpha = tex[offset+3]*Color(24)/65025;
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int index = y*(width*3+1)+1+x*3+channel;
                        pixels[index] = (byte)Math.Clamp(pixels[index]*(1-alpha)+alpha*Color(channel*8)*tex[offset+channel]/255,0,255);
                    }
                }
            }
        }
    }
    using var file = File.Create(name+".png");
    file.Write(new byte[]{137,80,78,71,13,10,26,10});
    void Int(int n) => file.Write(BitConverter.GetBytes(System.Net.IPAddress.HostToNetworkOrder(n)));
    void Chunk(string kind, byte[] bytes)
    {
        Int(bytes.Length);
        var body = System.Text.Encoding.ASCII.GetBytes(kind).Concat(bytes).ToArray();
        file.Write(body);
        uint crc = uint.MaxValue;
        foreach (var octet in body)
        {
            crc ^= octet;
            for (int b=0;b<8;b++) crc = (crc>>1) ^ ((crc&1)*0xedb88320u);
        }
        Int((int)~crc);
    }
    Chunk("IHDR",[0,0,(byte)(width>>8),(byte)width,0,0,(byte)(height>>8),(byte)height,8,2,0,0,0]);
    using var output = new MemoryStream();
    using (var zip = new ZLibStream(output,CompressionLevel.Fastest,true)) zip.Write(pixels);
    Chunk("IDAT",output.ToArray());
    Chunk("IEND",[]);
    static float Cross(Vector2 a,Vector2 b) => a.X*b.Y-a.Y*b.X;
}
