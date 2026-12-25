# RenderLab 的 UE 渲染设置

首次打开设置页时，RenderLab 连接本机 127.0.0.1 的 TCP 47164。UE 需要启用 `-XivBridge`，并成功启动主桥。控制连接独立于相机、场景、共享纹理和性能统计。仅限可信本机使用，任何本机进程都能访问该端口。一次只接受一个客户端。

选择数值会提交一次修改。界面显示 UE 游戏线程读取的当前设置值，每次响应后约 350 ms 再查询。原值取自该项首次修改前。切换页签、关闭设置页、断线和重新连接都会保留调整。用“恢复”或“全部恢复原值”撤销，XivBridge 模块停止时也尝试恢复。没有写入配置文件。连接中断时客户端会丢弃待处理的写入，约一秒后重连。若回执丢失，请核对最新回读。

- `-XivInitialFPS=60` 设置初始帧率上限，接受 1 至 240 的整数（默认 60）。通过 `ExecCmds` 设置的同名变量具有更高优先级，界面会提示锁定。
- `-XivSettingsPort=55384` 仅用于独立 UE 实例和测试客户端。端口须为 1 至 65535 的十进制整数，无前导零。重复、空或非法参数会停用监听。RenderLab 正常使用固定的 47164。
- 内部比例只设置 `r.ScreenPercentage`，不修改视口尺寸和共享纹理。动态分辨率开启时禁用调整。变量回读不能证明最终像素比例或实际帧率，场景、相机、抗锯齿、帧同步和 GPU 负载都会影响结果。
- 检查模式可能关闭光照或后处理。视距只影响支持最大绘制距离的对象。当前延迟渲染路径不提供 MSAA。切换渲染路径或着色器配置需要修改 UE 工程并重启，可能还需重新烘焙。

## 协议

每次发送一个以 LF 结尾的 ASCII 请求，正文最多 63 字节，收到完整响应后再发送下一条。空闲约 4 秒关闭连接。

```text
RL1 get
RL1 set ev -6
RL1 reset ev
RL1 reset all
```

响应为 `RL1 结果 id,当前值,可用状态,有原值 ...`，以 LF 结束。结果为 `ok`、`invalid` 或 `id:原因`。每次都返回全量状态。可用状态为 `ok` 或限制原因。最后一列为 1 表示已保存原值。全部恢复逐项执行，失败项保留恢复入口。请求只接受下表中的整数步数，回读使用 UE 实际单位。

| ID | UE 变量 | 写入步数 | UE 单位 |
| --- | --- | --- | --- |
| fps | t.MaxFPS | 0 或 1 至 240 | 帧/秒，0 不限 |
| screenPercentage | r.ScreenPercentage | 50 至 125 | 渲染比例整数百分比（默认 75，旧服务端缺省回退 75） |
| lowLatency | r.OneFrameThreadLag (反相) | 0 或 1 | 极致低延迟开关（1 对应 r.OneFrameThreadLag=0，默认 0，旧服务端缺省回退 false） |
| scale | r.ScreenPercentage | 50 至 125 | 百分比（兼容字段） |
| distance | r.ViewDistanceScale | 5 至 30 | 每步 0.1 倍 |
| shadow | r.ShadowQuality | 0 至 5 | 质量等级 |
| aa | r.AntiAliasingMethod | 0、1、2、4 | 关闭、FXAA、TAA、TSR |
| sharp | r.Tonemapper.Sharpen | 0 至 20 | 每步 0.1 |
| bloom | r.BloomQuality | 0 至 5 | 质量等级 |
| ev | r.ExposureOffset | -40 至 40 | 每步 0.1 EV |
| indoorDiffuse | 室内漫反射 | 0 至 100 | 整数百分比 |
| indoorSpecular | 室内镜面反射 | 0 至 100 | 整数百分比 |
| localShadows | xiv.LocalLightShadowBudget | 0 至 16 | 局部光阴影预算（盏） |
| colorGrading | xiv.ColorGrading | 0 至 100 | FFXIV 调色混合百分比 |
| grass | xiv.Grass | 0 或 1 | 植被草地开关 |
| vfx | xiv.Vfx | 0 或 1 | 场景特效 VFX 开关 |
| renderPreset | xiv.RenderPreset | 0、1、2 | 0=Balanced，1=Enhanced，2=LumenPhoto |
| white | 诊断白点 | 0 至 9999 | 整数回读，0 自动，其他值除以 10000 |

`screenPercentage`（50–125，默认 75）与 `lowLatency`（0/1，默认 0，对应 UE `r.OneFrameThreadLag=0`）为完全向后兼容的可选字段。连接旧版 16 项 UE 服务端未返回这两项时，客户端平滑回退默认值（75% / 关闭）且仅在参数合法时发送写入请求。

“UE 设置”中的室内漫反射和镜面反射比例可以分别调整、恢复，不影响跳过和呈现选项。两者以 1% 为步长，0% 关闭该路，100% 完全使用该路室内光照，测试默认值为 50%。下拉菜单提供 0%、25%、50%、75%、100% 五档，当前值按 UE 回读显示，包括其他整数百分比。旧 UE 缺少对应项时显示“当前 UE 未提供”。回读异常或失联时隐藏设置值，重连后重新读取。探针行仅显示最近 200 ms 内同一状态连接的本地采样，不能据此认定 UE 已应用。

展开“曝光诊断”可选自动或常用固定白点。协议支持 0.0001 至 0.9999，例 `RL1 set white 1988` 对应 0.1988。`RL1 set white 0` 切回自动，`RL1 reset white` 恢复首次修改前的值。

## 隔离验证

在 DalamudPlugins 根目录运行客户端测试。测试使用临时项目和系统分配的回环端口，无需运行游戏。

```sh
work=$(mktemp -d)
dotnet new console -o "$work" --no-restore
cp scripts/tests/UeRenderSettingsClientTest.cs "$work/Program.cs"
cp plugins/RenderLab/UeRenderSettingsClient.cs "$work/"
dotnet run --project "$work"
```

使用上述临时项目测试已启动的隔离 UE 时，显式传入该实例的设置端口。先断开其他控制客户端。以下命令仅连接回环地址，拒绝端口 47162 至 47165。无参数仍使用自建模拟服务器。

```sh
dotnet run --project "$work" -- --isolated-port 55384 get
dotnet run --project "$work" -- --isolated-port 55384 verify-indoor
```

`get` 只读 11 项。`verify-indoor` 要求新三项初始值分别为 50、50、0，均可写且未调整。分别测试两路的 0%、非预设值和 100%，以及白点 1988，每次比对全部回读并只恢复当前项，不发送 reset all。若连接中断，重新读取并核对，丢失的写入不会重发。

UE 联调使用全新离屏实例，独立日志、性能文件与空闲端口。示例参数为 `-XivBridge -XivBridgePort=55382 -XivSettingsPort=55384 -XivInitialFPS=30 -NullRHI -Unattended -NoSound`。不要连接正在使用的实例。测试会修改并恢复变量，要求初始没有未恢复的修改。

```sh
python ../ffxiv-ue/scripts/test_render_settings.py --port 55384
```

NullRHI 可验证协议、拒绝原因、变量值、重连和恢复。验证画面需另用离屏 Vulkan 渲染，并对照调整前后的输出尺寸和帧内容。
