# RenderLab 无头绘制测试

使用与游戏相同的 Dalamud.Bindings.ImGui 和 cimgui.dll，链接插件的窗口、历史和绘图代码。进程、相机、映射、双 TCP 和 GPU 均为模拟数据。测试只向私有 ImGui 上下文输入鼠标事件，校验独立选源、勾选、采样页切换与冻结。软件光栅化首个字体图集的三角形，输出 PNG。颜色、字体和缩放可能与实际 Dalamud 主题不同。

1. 设置 DALAMUD_HOME 指向包含上述两个 DLL 的安装目录。用 `dotnet build tests/RenderLabPreview -o /tmp/renderlab-preview` 构建。
2. 在独立可写目录用 Windows .NET 10 x64 执行 `dotnet RenderLabPreview.dll 字体文件路径`，传入支持简体中文的 TTF 或 TTC（测试使用 Sarasa-Regular.ttc）。Linux 下用独立 WINEPREFIX、清空 DISPLAY 和 WAYLAND_DISPLAY，运行 Wine 下的 Windows dotnet.exe。无需游戏或 UE。
3. 检查 normal、lost、small、scaled、sampling、gaps、hover、freeze、empty、matrix、case-*、no-clear 和 switch 图片。小窗应能滚动查看后续内容。确认丢流右端留白、勾选加空显示跳过且未注入、缺少注入点时提示原因、窄窗四个选项可见和缩放后控件不重叠。

无原生库时运行 `dotnet run --project tests/BridgeMetrics`，覆盖八种组合、缺帧、恢复、历史、桥协议和模拟生命周期。
