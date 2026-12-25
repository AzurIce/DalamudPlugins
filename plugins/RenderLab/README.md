# RenderLab

单个实验性 Dalamud 插件，配合独立 UE 或 `wgpu` 渲染器，专门用于验证 **Path B（跳过 FF14 原版 3D 渲染，并把外部原生渲染器的画面塞回 FF14 窗口且保留原生 UI）**。

## 游戏内使用

输入 `/renderlab`。所有页签共用「跳过 FF14 原版 3D」，它直接设置游戏的 3D 禁用标志。呈现模式只选择注入来源。「恢复原版」清空来源、取消跳过并退出收帧，保留场景同步和本机进程。

| 来源 | 未勾选跳过 | 勾选跳过 |
| --- | --- | --- |
| 空 | 正常原版 | 仅清屏背景和原生 UI |
| 内置测试图 | 绘制原版 3D，尝试注入测试图 | 跳过 3D，尝试注入测试图 |
| wgpu | 绘制原版 3D，尝试注入有效共享帧 | 跳过 3D，尝试注入有效共享帧 |
| UE | 绘制原版 3D，尝试注入已确认的 GPU 帧 | 跳过 3D，尝试注入已确认的 GPU 帧 |

插件在检测到游戏交换链后缓冲整面颜色清屏后尝试提交画面。原版 3D 开启时可能没有这个注入点，也可能在之后覆盖画面。「已提交」仅表示最近向后缓冲提交过复制命令，无法确认最终屏幕显示。缺少注入点、wgpu 心跳超过 1.5 秒、UE 帧超过 2 秒或会话失效时显示「未注入」。切区、过场、断流和启停服务均保留跳过设置。勾选时可能只看到清屏背景与原生 UI。注入异常后可重选来源重试。

1. 进图后选 UE。要先验证收帧，请勾选「仅后台收帧」。选择初始帧率（1–60，默认 30），点击「启动 UE + GPU 桥」。启动会开启默认端口同步。单独选 UE 不会启动进程。
2. 看「采样」中的两路 TCP 和「性能」中的发布、收帧、复制确认。取消「仅后台收帧」或重新点击 UE 即可请求注入。关闭窗口不会停止同步或进程。关闭场景同步会暂停 UE 收帧和注入，保留选择。
3. 「UE 设置」调整帧率、内部比例、视距、阴影、抗锯齿、锐化、泛光和曝光。切离 UE 后仍可点「停止本机 UE」，它停止同步并结束本机启动的 UE 和桥，不改变其他来源。外部启动的实例由启动者管理。改变分辨率后需重启桥。
4. `/renderlab empty`、`pattern`、`wgpu`（或 `on`）、`gpu` 只切换来源。`gpu-test` 选择 UE 仅后台收帧。`skip on` 和 `skip off` 单独控制跳过。`off` 恢复原版。`start [帧率]` 和 `stop` 管理本机进程。

### 快速确认 UE 接管

在原版画面下依次输入 `/renderlab start` 和 `/renderlab gpu-test`。等场景装好，确认发布、收帧和复制确认持续前进。再输入 `/renderlab gpu`，最后用 `/renderlab skip on` 跳过原版 3D。要恢复原版就输入 `/renderlab off`。若要一并释放 UE 和桥，再输入 `/renderlab stop`。常规使用时跳过开关不会定时复位。

排查黑底时，先看日志中 `Commands` 行的计数增量。仅收帧时不能有提交。请求呈现后，`matches` 表示找到与交换链后缓冲相符的清屏，`attempts` 表示进入提交，`uploads` 表示成功提交复制。同一张 UE 纹理可能被多次提交。若收帧正常但画面滞后，分别检查相机发送到 UE 应用的延迟和 GPU 发布到收帧的延迟。

## 场景同步

加载后自动连接本机 UE；UE 未启动时等待连接，不扫描场景。游戏内可用 `/renderlab sync off` 暂停本次加载的同步，或用 `/renderlab sync on` 恢复。仅通过本机回环 TCP 向 UE 发送状态，不修改游戏视角，不传账号、角色身份、模型或贴图。

默认 `47162` 发送当前地图的镜头、人物、地区布局资源键、阴影方向、经校验的天空选择、天气和时刻；`47163` 单独发送背景模型键、摆放变换、局部灯光及可选地形路径。切区重新发送全量场景；加载过场或退出游戏时暂停。镜头采样约 30 Hz，发送在后台进行。协议、覆盖范围和 UE 启动方式见同级 `ffxiv-ue` 项目 README。

点灯与聚光灯的 `nativeLightAlpha` 保留布局字段；活动且可见的渲染灯发送 `renderLightIntensity` 和 HDR `rgb`，并附渲染半径及聚光角。插件不估算流明、不夹限颜色；UE 用实际渲染状态开关对应的局部灯。

### 相机环境与室内探针

相机协议 v1 和独立采集的 `Camera` 增加可选的 `envProbe`。这是合成示例，天气表的顺序还需实机验证。

```json
{"weatherId":2,"daySeconds":21673,"environmentTransitionProgress":0,"envProbe":{"status":"current","spaceId":2215321,"boundId":2464465,"weatherIds":[1,2,3,4,7,15,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],"active":[[123,0],[2215321,2464465]]}}
```

- 每帧完整替换。首次、切图和状态重连时先扫描布局，随后约每 500 ms 更新活动表，独立采集可复用同区、同轮次、同连接且不足 200 ms 的相机。布局消息和 revision 不携带探针。相机正文超过 2304 KiB 时先省去该扩展。
- `active` 按 ID 排序，每项为活动 EnvSpace 的 `[InstanceKey, BoundInstanceId]`，均为 uint32，绑定 0 表示无绑定。每帧用 SDK 的 `EnvManager.EnvSpace` 与扫描时的 `EnvSpaceLayoutInstance.GraphicsObject` 做相等比较。仅唯一匹配给出 `current` 与实际 ID。指针不离开框架线程。扫描间可能发生资源重建或地址复用。
- `none` 表示没有当前盒，`unresolved` 表示当前盒未匹配。管理器或布局不可用、读数变化、活动 ID 为零或重复、非空图形对象重复或超过 256 项时发送 `unavailable` 和空表。非 current 的两个 ID 都为 0。旧采集缺字段、异常、失联、超时、过场及非 current 均应清除局部选择，保留全局光照和正常相机。
- 当前盒、活动表和同一地图 LGB 的非零绑定应一致，眼位还需通过几何检查。`weatherIds` 按 SDK 的 `EnvScene.WeatherIds` 原序保留 32 个字节值，缺表时为 `[]`。非零 `weatherId` 的唯一匹配位置可作 AMB 候选槽。无有效槽不推算，不把天空编号或环境过渡进度当作槽或盒权重。绑定不保证资源已加载。
- “UE 设置”显示本地当前盒、绑定、活动数量和天气候选槽。[室内漫反射和镜面反射比例](UeRenderSettings.md)各自独立。设置回读和相机采样均不能证明实际像素贡献。
- 多 `EnvLocation` 邻近列表（`Frame.envProbes`）、住宅区 `bgcolorchange` 实例染色（`PierItem.stainId` / `tintRgb`）以及完整实时天气/湿身/风场状态（`Frame.weather`）的完整 JSON 契约见 [场景协议 v1 扩展契约](docs/scene-protocol-v1.md)。

### 线灯协议

场景协议 v1 在 `pierCommit`、独立快照的 `Scene` 和每条 `pierDelta` 顶层发送 `lineLights`。回放器构造 `pierSnapshot` 时也要保留该数组。每次以完整数组替换上一次线灯，空数组清空。若字段缺失，全量消息按空数组处理，增量消息保持旧值。仅线灯变化也会推进 revision，此时增量的 `instances` 和 `removed` 均可为空。线灯不进入 `instances`、`pierBegin.count` 或网格队列，旧接收端可以忽略该字段。

```json
{"lineLights":[{"id":1,"position":[168,21.80698,-96],"axis":[0.00034529,0,-0.99999994],"lengthMeters":8,"rgb":[80.788376,51.840004,19.986158],"renderLightIntensity":1,"rangeMeters":16.03146}]}
```

- 仅采集活动、可见、有渲染对象的 Line。独立正整数 ID 在场景轮次内稳定，按 ID 升序取前 128 条。ID 可能与网格或点灯的编号相同，接收端分开存储。Plane 不参与同步。
- `position` 为游戏 XYZ 米制中心，各分量绝对值最多 10000。`axis` 为局部 +X 旋转至游戏世界的单位方向。以布局尺度 X 的绝对值作为全长 `lengthMeters`，该约定来自灯具端点对照。端点为中心沿轴正负各半长。UE 交换 Y、Z 并将米转换成厘米一次。
- 全长和渲染范围 `rangeMeters` 均大于 0 且不超过 10000。线性 HDR `rgb` 各项非负且至少一项为正，尚未乘 `renderLightIntensity`。强度大于 0 且不超过 100000。所有值必须有限。协议不推定物理光度、线积分或阴影。
- 离线运行 `python scripts/renderlab_line_lights.py layout.log > lines.json` 提取最后一次布局诊断，输出只包含上述顶层数组。诊断最多记录 24 个非点聚灯，离线 ID 使用唯一正实例键，不能与实时会话 ID 对接。重复键或截断记录会报错。将该字段放入回放的提交或快照消息中，保留原实例计数。

默认读取本地玩家、最多一位附近玩家和两位附近的可见战斗 NPC，以及各自可见的武器和坐骑。模型、材质、主／附加骨架通过已加载的资源键发送；姿态保留求值后的逐骨缩放。UE 从本机 SqPack 装配资源，不发送模型、贴图或动画文件。`/renderlab pose off` 可只暂停姿态，`/renderlab pose on` 恢复；外观和场景同步不受影响。

装备染色直接读取 `Human` 各装备槽的 `Stain0` / `Stain1` 字段；采集回调不调用原生 `GetDyeForSlot`。

`/renderlab` 主窗可切换场景同步、实时姿态和采样日志。设置仅本次加载生效。同步和姿态默认开启，`/renderlab sample on` 每约 3 秒把含坐标和外观的状态样本写入本地日志，`/renderlab sample off` 关闭。自定义端口用 `/renderlab sync on 55000`，场景使用下一端口，须与 UE 的 `-XivBridgePort=55000` 匹配。基础端口允许 1–65534，避免占用设置端口 47164。无参数的 `sync on` 恢复默认端口。

同步独立于画面替换。启动 UE 前保持同步开启、显示原版画面，收到场景后启动器才会报告 `GPU ready`。`/renderlab off` 仅退出替换和收帧，本机整套退出用 `/renderlab stop`。状态包的 `captureUs` 是本进程 Stopwatch 微秒值，UE 原样回传给本进程估算延迟。

## 工作原理

1. **跳过原版 3D** 只控制 `Client.Graphics.Render.Manager.Instance()->Is3DRenderingDisabled`。空来源、仅后台收帧和外部帧丢失时，跳过开关仍独立生效。需要立即恢复时输入 `/renderlab off`。
2. **向游戏后缓冲提交画面**
   - 使用 SDK 生成的 `ImmediateContext.Delegates.ProcessCommands` 标识正在执行命令的线程、设备和批次。游戏按原顺序执行整批命令一次，插件不拆批、不重放，也不从数组下标猜测渲染顺序。
   - 在 Dalamud 提供的设备上，通过 TerraFX 的具名接口取得 `ID3D11DeviceContext.ClearRenderTargetView`。该方法会清除整个目标视图，详见 [Microsoft 的接口说明](https://learn.microsoft.com/windows/win32/api/d3d11/nf-d3d11-id3d11devicecontext-clearrendertargetview)。原调用返回后，仅处理当前批次、同一即时上下文的清屏。通过视图的 `GetResource` 核对纹理身份，排除离屏纹理、其他子资源、多采样和分辨率切换。只接受完整覆盖当前交换链后缓冲的视图。
   - 依次复查登录、来源、仅收帧、采集和错误状态，每个框架帧至多尝试一次。UE 使用本地 GPU 纹理，测试图和共享内存使用动态上传纹理。用 `CopySubresourceRegion` 复制底图，后续原生界面继续绘制。未观察到合格清屏时不会在整帧结束后补写，以免覆盖界面。
   - 游戏可能内联 `DoClearCommand`，或改用 `DoClearCommandViaDraw` 绘制清屏。后者无法证明目标是交换链后缓冲。仅走绘制、没有实际后缓冲视图清屏的场景无法通过这条路径提交。
   - 每 15 秒记录累计计数。`rtv` 是 D3D11 清屏总数，`inBatch` 是观察批次内的清屏次数，`immediate` 表示即时上下文匹配，`matches` 表示整幅后缓冲匹配，`attempts` 和 `uploads` 分别表示尝试和成功提交。没有有效呈现请求时只在登录后的前 120 个有效批次统计目标，采样期间不会代选来源。提交数无法证明窗口最终显示。
   - 设置 `DALAMUD_HOME` 后运行 `dotnet run --project tests/RenderLabCommands` 验证批次归属、转发、资源身份和 COM 引用生命周期。Windows 或带 D3D11 的 Wine 环境可加 `-- --d3d11`，逐像素回读 32 帧离屏纹理和后写入的模拟 UI 标记。该测试无需 FF14，也不创建游戏窗口。
3. **跨进程共享内存桥接（原型传输层）**：
   - Linux/Wine 默认通过 `Z:\dev\shm\ffxiv_renderlab.shm`（对应宿主机 `/dev/shm/ffxiv_renderlab.shm`）建立三缓冲共享内存文件。
   - Header `0x000..0x0FF` 由 `RenderLab` 每帧写入目标分辨率、`DXGI_FORMAT` 和实时游戏相机；
   - Header `0x100..0x1FF` + 3 个 34 MiB 帧槽由外部 `wgpu-demo` 无锁发布渲染结果。

## 本地构建与实机测试

### 1. 本机开发部署

在本仓库根目录执行。首行用于日常开发构建，第二行只需在部署或修复本机配置时执行。Dalamud 启用自动重载后，更新 Debug DLL 即可触发热加载。

```bash
nix develop -c dotnet build plugins/RenderLab/RenderLab.csproj --configuration Debug
python3 scripts/deploy_renderlab.py
```

部署脚本针对已有 RenderLab 开发记录的本机环境。保留当前 ID，备份并迁移 `~/.eorzea/dalamud/dalamudConfig.json` 到唯一的 `plugins/RenderLab/bin/Debug/RenderLab.dll`。脚本会清理旧的 UnrealSceneBridge 开发条目。若需修改加载路径，请在游戏关闭时运行部署脚本，避免 Dalamud 保存配置时覆盖改动。

用户级 `renderlab.socket` 仅监听 127.0.0.1:47165。Wine 客户端用 DLL 旁的私有 `RenderLab.key` 对随机挑战及帧率做 HMAC-SHA256。宿主只调用 `~/XivUE-RenderLab-20261217/start --fps N`，由试用包校验启动清单，使用默认 Wine prefix 和 47162–47164。停止、卸载或断线会结束这次启动的进程组，systemd 清理该服务的剩余子进程。手动启动的外部桥不受管理。日志见 `~/.cache/rl-vulkan/run-*/` 和 `journalctl --user -u renderlab.service`。

### 2. 先单独验证「跳过 3D + 夹层注入」（无需外部进程）

选择「内置测试图」，勾选「跳过 FF14 原版 3D」。
预期结果：游戏 3D 场景变成带移动光条的动态网格测试图，而 FF14 的热键栏、聊天框、小地图、名牌与 Dalamud 窗口全部完整浮在测试图上方；点击「恢复原版」退出测试图。

### 3. 启动外部最小 `wgpu` 渲染器

```bash
cd plugins/RenderLab/wgpu-demo
cargo run --release
```

选择「wgpu」，勾选「跳过 FF14 原版 3D」。
外部 `wgpu` 进程会自动匹配 FF14 BackBuffer 分辨率和像素格式，并读取实时游戏相机，在角色脚下渲染 3D 无限网格与旋转立方体，随鼠标旋转 FF14 视角实时转动。

### 4. 用 UE 离屏截图验证单帧呈现

在 Linux 上加载 RenderLab 后，先停止 wgpu-demo。使用带 Pillow 的 Python 3 运行以下命令，将 UE 的 SDR PNG 发布到现有共享内存。

```bash
python3 plugins/RenderLab/ue_frame.py /path/to/frame.png
```

游戏内输入 `/renderlab wgpu` 和 `/renderlab skip on` 查看，输入 `/renderlab off` 恢复原版画面，再按 Ctrl+C 停止发布器。若插件使用自定义映射，传入 `--shm /path/to/file`。请勿同时启动其他发布器。

本次使用 Fiendwater 的 DynamicPier 离屏场景和 `-XivPierScreenshot=<绝对路径>.png`，由场景回放提供相机和布局。启动参数包含 `-vulkan -RenderOffscreen -windowed -ForceRes -ResX=3365 -ResY=1318`。按实际游戏尺寸调整宽高和回放相机宽高比。

发布器按启动时的 BackBuffer 尺寸等比缩放并补黑边，只写一次像素，每 250 ms 更新心跳。游戏心跳停止超过 10 秒时自动退出。改变分辨率后需重启发布器。静态画面不会跟随实时镜头移动。

### 5. 用 RenderLab 抓取当前游戏场景

只加载 RenderLab，登录后保持默认场景同步。关闭其他监听 47162、47163 的 UE 实例和共享内存发布器。使用包含 Pillow 的 Python 3，NixOS 还需让 `ue-runtime` 位于 PATH 中。在仓库根目录执行

```bash
python3 plugins/RenderLab/ue_frame.py --bridge ../ffxiv-ue --game ~/LinuxGames/ffxiv/game
```

脚本启动 `ffxiv-ue/out/bridge-package/Linux/Fiendwater/Binaries/Linux/Fiendwater`。它直接接收插件发来的相机、角色、光照和场景布局，使用本机 SqPack 离屏装配 DynamicPier。首次装配可能需要约一分钟。等待终端显示 `Published` 后，在游戏输入 `/renderlab wgpu` 和 `/renderlab skip on`。测试结束先输入 `/renderlab off` 再按 Ctrl+C。

UE 抓到一帧后退出，发布器保留这一帧。移动相机或换图后需要重新运行。截图与日志保留在 `ffxiv-ue/out/renderlab-live-*/`。此原型关闭了距离场生成和独立 RHI 线程，夜景照明与原生游戏可能差异明显。

### 6. 通过 UE 连续刷新（Linux 原型）

使用包含 `RenderLabOutput.cpp` 的 XivBridge 重新构建并部署 Fiendwater。沿用上面的单插件和 Python 环境，先停止其他共享内存发布器，再启动

```bash
python3 plugins/RenderLab/ue_frame.py --bridge ../ffxiv-ue --stream 15
```

`--stream` 指定每秒抓帧上限（1–30）。等终端出现递增的 `RenderLab seq` 后输入 `/renderlab wgpu` 和 `/renderlab skip on`。镜头、人物和场景仍由 RenderLab 的两个本机 TCP 连接提供。UE 常驻，按 RenderLab 启动时的分辨率渲染。每次抓取 SDR 视口后，UE 将 BGRA 像素直接写入共享内存，不生成逐帧 PNG。终端统计共享内存发布速率，不能据此推断游戏呈现速率或端到端延迟。

结束时先输入 `/renderlab off`，再按 Ctrl+C 退出发布器。改变游戏分辨率需重新启动。加载和切区时若心跳过期，插件将停止注入。

### 7. 检测 D3D11 共享纹理

保持原版画面，在游戏内输入 `/renderlab probe`，查看 Dalamud 日志中的 `[GPU probe]`。插件记录已加载的 D3D11 和 DXGI 模块路径、对应文件的 SHA-256 和 BackBuffer 描述，然后在游戏设备上创建并重新打开一张同格式 64×64 共享纹理。

跨进程测试时，发送进程在同一个 Wine server、同一显卡上创建与游戏目标大小和格式一致的单层、单 mip、单采样 `D3D11_RESOURCE_MISC_SHARED` 纹理。等待 GPU 写入完成，保持纹理存活且不再写入。将 `IDXGIResource::GetSharedHandle` 返回的十六进制值传给 `/renderlab probe <句柄>`。只使用已知来源、仍然有效的 legacy 句柄。RenderLab 在下一次游戏即时上下文处理有效批次时打开它，复制到 staging 纹理并按行计算 SHA-256，忽略行尾填充。一次性读回会短暂等待 GPU，不用于逐帧传输。

Wine 11.23 staging + GPLAsync 3.0-1 已在 FF14 进程验证 3365×1318 RGBA8 共享帧。本节的独立检测不会覆盖游戏画面。下面的 GPU 桥可直接从原生 UE 的 Vulkan 设备写入这类纹理。

### 8. 手动诊断 UE Vulkan → DXVK 共享纹理（Linux x86-64 实验）

已验证的环境为 NVIDIA RTX 4070 Ti SUPER、Wine staging 11.23、GPLAsync 3.0-1、FF14 3365×1318 RGBA8。完整指标和设置需要用当前 XivBridge 与 xiv-ue-assets 重新链接、部署 Fiendwater。DXVK 无需修改。

1. 只加载 Debug 版 RenderLab，登录后保持默认场景同步，停止旧的 CPU 发布器并关闭占用 47162、47163、47164 端口的其他 UE 实例。
2. 需要和游戏相同的 Wine、wineserver、prefix 和显卡，另需 winegcc、g++、Python 3.10+、ue-runtime 和 Vulkan 头文件。脚本默认使用相邻 ffxiv-ue 工程里的 UE Vulkan 头文件，可用 `VKINC` 指定包含 `vulkan/vk_layer.h` 的目录。NixOS 上在本仓库根目录执行

   ```bash
   nix shell ../ffxiv-ue#ue-runtime -c python3 plugins/RenderLab/gpu-bridge/run.py
   ```

   如果当前目录是同时包含 `ffxiv-ue/` 和 `DalamudPlugins/` 的父目录（例如 `_ffxiv/`），用下面的命令。保留 `./` 让 Nix 从本地目录加载 flake。

   ```bash
   nix shell ./ffxiv-ue#ue-runtime -c python3 DalamudPlugins/plugins/RenderLab/gpu-bridge/run.py
   ```

   已有 ue-runtime 时可在 DalamudPlugins 仓库根目录直接运行 `python3 plugins/RenderLab/gpu-bridge/run.py`。默认 prefix 为 `~/.eorzea/prefix`，自定义配置用 `--prefix`。可用 `--fps 30` 限制 UE 渲染速率，默认 60。可选 `--verify` 在发布首帧前由独立 Wine 进程做一次诊断读回并打印 SHA-256。
3. 看到 `GPU ready` 后输入 `/renderlab gpu-test` 测试收帧，保留原版 3D。输入 `/renderlab gpu` 请求注入，按需输入 `/renderlab skip on` 跳过原版 3D。超过两秒缺帧将停止注入，跳过设置保持不变。输入 `/renderlab off` 停止收帧和替换，再用 Ctrl+C 结束脚本。改变分辨率需重新启动。
4. 日志在 `~/.cache/rl-vulkan/run-*/`。每五秒输出一次生产序号 seq、已确认序号 ack、接收完成速率 received 和游戏框架心跳 game。游戏等待输入命令时会停在首帧。不要在连续写入期间对同一纹理执行手工 probe。

#### 传输与同步

- 辅助进程 `owner.c` 创建单层 RGBA8 D3D11 共享纹理并持有 legacy handle。显式 Vulkan layer 只对辅助进程和 UE 启用。它在 Wine 导出外部显存时通过私有 Unix socket 用 SCM_RIGHTS 复制一份 OPAQUE_FD 给 UE。RenderLab 使用 D3D11 handle 打开同一块显存。
- UE 端识别当前离屏 Vulkan 后端转入 PRESENT_SRC_KHR 的同尺寸 RGBA8 图像。在同一条命令缓冲中切换布局，执行一次 vkCmdCopyImage，再恢复布局。没有启用截图或 CPU 像素上传。原型只支持当前的单设备、图形队列族 0、单采样、同尺寸同格式和专用显存分配路径。
- 每次只允许一帧在途。UE 在 vkQueueWaitIdle 成功后删除 tmpfs 请求文件。脚本通过旧映射中保留的 0x200–0x227 发布五个 64 位控制字段（会话、句柄、序号、确认号、心跳毫秒）。游戏端复制到私有 GPU 纹理，用 D3D11 EVENT 查询确认完成才允许重写。替换开启时在 UI 绘制前再把私有纹理复制到 BackBuffer。
- 该策略会等待整个 UE 图形队列，并且游戏至少需要两个有效命令批次回调才能完成一次接收。性能受两端帧率影响。没有外部 GPU 信号量或多缓冲流水线，跨驱动的可见性和队列所有权仍需验证。实测覆盖了单帧哈希和连续后台收帧，尚未验证最终屏幕呈现。

## 链路性能与 UE 渲染设置

选 UE 后，「性能」按同一时间轴对齐采集、UE 渲染线程、发布、收帧、复制确认和 UI 前新帧及重复提交。「采样」按通道显示采集或扫描、收发行数、字节速率及场景装配。切换「帧龄与缺口」查看末采、末发、末收距今时间和队列覆盖、解析拒绝速率。静态表示扫描仍在推进、已连接且近期未发送变化。接收端未知时检查 UE 统计映射、端口和心跳。

曲线向右推进，近 30 秒，每格 5 秒。同组共用纵轴，右侧为最新值。悬停查看同一时刻的读数和量程，冻结只暂停图表与统计快照。断线、计数回退、连接变化或长时间未观察会断开曲线。破折号代表没有有效读数或正在积累基线。耗时条共用零点和量程，青色条是均值，金色竖线是 P95，右侧为均值/P95。悬停可读微秒。耗时可重叠，不能相加。

「UE 设置」通过独立的 47164 连接操作八个参数，详见 [设置与限制](UeRenderSettings.md)。GPU 启动脚本把 `--fps` 传给 `-XivInitialFPS`，避免高优先级的控制台命令锁住帧率。

- **状态与场景**。直接读取插件内两路发送统计快照。两行 TCP 各自按实际端口显示。发送计数按成功写入的 LF 分隔 JSON 行，含换行字节。UE 统计 socket 收到的字节、完整行和解析拒绝，尚未成行的字节也计入。发送完成不能保证 UE 已应用。连接次数扣除首连为重连，错误含断流和写超时。队列深度只覆盖容量 1 的待发队列，覆盖数取 DropOldest 回调，另列写入中年龄。场景约每 500 ms 扫描，仅在内容变化时发快照或增量。静止时末发年龄增长正常。rev 在 commit 或单条 delta 写完时更新，重连重新编号。
- **UE**。Linux 通过 `-XivProfile=/dev/shm/ffxiv_renderlab.shm` 复用已有映射，GPU 脚本自动传入；CPU 截图通路也可用 `-XivRenderLab=` 的映射。先打开映射，再启动 UE。每 Tick 只统计有数据的收包处理，包含解码和场景消息应用。状态覆盖指尚未应用就被下一有效样本替代。装配 Tick 包含 DynamicPier 的工作，异步解码准备、游戏线程网格构建、批次时间为累计量，可并行且不可相加推断墙钟。传输为最近全量 begin 到 commit。角色和相机项含角色更新，蒙皮子项只统计成功更新的 Tick，含 Rust 姿态计算、顶点解包和 ProceduralMesh 更新。Tick 间隔为 UE 提供的 Dt，RT 为渲染线程帧号。
- **GPU**。离屏转场只数所选图像到 PRESENT_SRC_KHR 的有效转场。请求到发布含等待下一帧、脚本轮询和首次导入或校验。Vk 提交为携带复制的队列提交调用附近 CPU 耗时，等空为原有 vkQueueWaitIdle 的 CPU 等待，包含整条队列。仪表不加 GPU 同步或读回。接收在 D3D11 私有复制命令提交时计数，ACK 在后续 DONOTFLUSH 查询完成后写入。UI 前提交单独统计复制到 BackBuffer 的次数及重复帧。心跳、缓存龄和提交各有独立时钟。没有测量单独的 GPU 执行时间、最终 Present 或显示器输出。
- **时间与关联**。同进程从采集开始到收帧、首次 UI 前提交用 Stopwatch 单调微秒。UE 把已应用 epoch、seq、captureUs 排进渲染线程，Vulkan layer 录制复制时读取最近的稳定标记。脚本仅把匹配该次完成序号的标记随 GPU 帧发回。渲染排队、插值和异步装配会影响对应关系，这是估算，不能证明某像素属于该样本。发送戳到应用、发布到收帧以及跨进程年龄使用同机 UTC 毫秒，受校时影响，发送戳在状态构造时生成。UE 计时用 FPlatformTime，脚本及 layer 用单调钟，跨时钟域不直接相减。
- **显示范围**。面板每 250 ms 拉取一次，UE 每约 200 ms 发布，速率取相邻约一秒的计数差。耗时为各项最近最多 128 个有效事件的均值与最邻秩 P95，以 ms 表示。计数按插件启用期、UE 模块寿命或 GPU 会话累计，稀疏事件的历史样本可跨重连保留。空窗、断线、无标记或 UE／发布者心跳过期（2 秒）时标明状态或省略明细。共享页游戏线程与渲染线程分别用奇偶序号保护，冲突则跳过本次读取。进程内统计是近似快照，跨线程计数边界允许相差一个事件。

### 无头复现

在仓库根目录，使用独立 stage 的 Fiendwater。下面的 Vulkan 测试使用检查模式与独立的截图映射，只观测 layer 转场，不请求共享纹理，也不连接 FF14。需要相邻工程的 zone.json、本机 SqPack 和未占用的连续三个端口。测试打印临时目录，保留日志及 640×360 BGRA 样本。

```bash
nix develop -c dotnet run --project tests/BridgeMetrics
python3 -B plugins/RenderLab/gpu-bridge/test_profile.py
EXE=/path/to/private/Linux/Fiendwater/Binaries/Linux/Fiendwater
nix shell ../ffxiv-ue#ue-runtime -c python3 plugins/RenderLab/gpu-bridge/check_profile.py "$EXE" --port 55401
export RUN=$(mktemp -d "$HOME/rl-layer-XXXXXX")
export VKINC="$PWD/../ffxiv-ue/.local/UnrealEngine/Engine/Source/ThirdParty/Vulkan/Include"
(cd plugins/RenderLab/gpu-bridge && sh build.sh)
nix shell ../ffxiv-ue#ue-runtime -c python3 plugins/RenderLab/gpu-bridge/check_profile.py "$EXE" \
  --port 55431 --layer "$RUN" --zone ../ffxiv-ue/out/harbor/source/zone.json
```

可追加 `--fixtures /path/to/recipes.json`，由 xiv-ue-assets 的 generate_playable_fixtures 生成。用例比较内部比例调整前、75% 和恢复后的帧，最后验证两名角色的合成骨骼变化和 CPU 计时。截图使用诊断通路，耗时不代表游戏内 GPU 桥性能。

## 制作本机单插件试用包

在仓库根目录使用已验证的本机 UE 试用包和独立 Debug 输出。目标必须是新目录。脚本仅从旧包复制 UE 运行目录及 Vulkan 头文件，优先采用写时复制，重新生成启动清单并运行检查。旧包保持可回退。新包的启动步骤见包根 README。

```bash
nix shell ../ffxiv-ue#ue-runtime -c bash scripts/package_renderlab_trial.sh \
  "$HOME/XivUE-Trial-20261217" /path/to/isolated/bin/Debug "$HOME/XivUE-RenderLab-20261217"
```

### 按需抓取环境诊断数据

仅在授权的本机使用。等新版 Debug 插件正常加载，不覆盖运行中的 DLL。确认相机静止、场景日志出现 `Scene ready`、原生可见且没有跳过 3D。若 UE 正在运行，先确认只收帧（`Source=Gpu, ReceiveOnly=true, Skip=false`）。`GameFlags` 无法识别 GPU 注入。怀疑已注入、看见画面切换或不确定当前模式时，不发请求，不改用户选择。

在仓库根目录执行一次，按实际安装位置替换配置目录。预览需要 NumPy、Pillow。

```sh
umask 077
shot=$(python3 plugins/RenderLab/gpu-bridge/environment.py --request ~/.eorzea/dalamud/pluginConfigs/RenderLab) &&
  python3 plugins/RenderLab/gpu-bridge/environment.py --preview "$shot"
```

客户端用硬链接原子发布带 32 位十六进制 UUID 的 `environment.request`。空文件不会触发。请求保鲜 5 秒。插件临时恢复 3D 并暂停注入，不改保存的选择。预热约 5 个框架帧后刷新相机，在同一框架帧已有命令批次正常返回后，通过同一渲染线程的 Dalamud UI 绘制回调同步读回，可能短暂停顿，最多等 30 个框架帧。结果为 `environment-<UUID>/capture.json` 和可用的纹理。客户端最多等待 15 秒，按 requestId 识别结果。UI 绘制回调被隐藏、跨线程或缺少同帧批次时可能超时。超时或没有有效纹理时检查日志，不连续触发。

- `ToneAdjustSource.raw` 是独立色调调整输入，不回退到 UI 后缓冲。只有全部字节为零才标为 `nativeStatus=unavailable`、`nativeReason=all-zero`，省略该 raw。带非零 Alpha 的黑色仍保留。DXGI 87 只说明 BGRA8 UNORM 布局，不能证明纹理内容有效或色域等同于窗口。HDR 预览仅裁至 0–1 后取 1/2.2 次幂，无类型资源按常见视图解释，不作最终 SDR 真值。
- 有效 `ue.raw` 可独立保存。需同会话、同场景 epoch、已确认私有纹理与标记序号相符，且发布和输入采样距读回均不超过 250 毫秒。检查 `pairing` 字段。只有 UE 时为 `ue-only`，只有原生时为 `native-only`，都无效时为 `unavailable`，两份都在也只标 `nearby-unverified`。比较 `stamp.Camera` 和 `Camera.seq`，不要假定同帧。无 UE 时独立相机的 seq、epoch 都为 0。元数据省略角色记录，但原始纹理和预览仍可能包含人物，仅在本机检查。
- 2026-12-17 实测曾在 3034×1318 的 DXGI 87 上读到包括 Alpha 在内全零的原生纹理，同时原生窗口可见。该帧不能推断色彩或光照。可在明确授权后用相邻 ffxiv-ue 的 `scripts/capture_environment_window.py` 同时读 FF14 唯一指定的 Wayland 顶层和既有 `read.exe` 共享纹理。仅保留预先核对的环境矩形，不读桌面、不写 ACK。用法见该项目 `scripts/environment_regression.md`。窗口与共享纹理在多处细节高度吻合、只有 UI 不同时，疑似注入，按回传一致性记录，不当作原生对照。

#### 分开核对排队和回传时间

核对读前、读后相机、场景、GPU 会话、发布和相机序号。排除切图、相机移动、冻结或过期发布。以邻近日志的 `sentUnixMs + (stamp.CaptureUs - 日志 captureUs) / 1000` 估计相机采样墙钟毫秒。限制在同一客户端时钟、同场景和稳定机位内。相邻日志存在采样与发送时间差，RT 标记为渲染线程已应用相机，并非逐像素同步保证。

|耗时|估算方式|
|---|---|
|采样到渲染线程|MarkerMs 减估计采样时间|
|渲染线程到发布|PublishedMs 减 MarkerMs|
|发布到抓取|读回时间减 PublishedMs|

三段之和为估计的输入年龄。一次慢速样本中分别为 4986、236、132 毫秒。即使发布很新，画面也可能使用五秒前的相机。只读并行取样不锁生产者，记录前后范围和时间误差。
