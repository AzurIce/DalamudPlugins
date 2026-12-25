# Dazed Recorder

本地开发插件，用于采集本人角色的晕头转向和声援表情。目标为国服客户端 `2026.11.25.0000.0000`，构建使用 Dalamud `15.0.4.2`（API 15）和随附的 FFXIVClientStructs `7.58.1.9614`。开始录制时读取游戏进程旁的 `ffxivgame.ver`，仅在匹配目标版本时采样。插件只读游戏状态，日志写入本机。

## 构建与加载

在仓库根目录用 `DALAMUD_HOME` 指向目标客户端的 Dalamud DLL 目录，然后构建 Debug。本机可用 `nix develop` 进入已配置的环境。

```sh
dotnet restore plugins/DazedRecorder/DazedRecorder.csproj --locked-mode
dotnet build plugins/DazedRecorder/DazedRecorder.csproj --configuration Debug --no-restore
```

在 Dalamud 设置的「实验性 → 开发插件位置」添加并启用 `plugins/DazedRecorder/bin/Debug/DazedRecorder.dll` 的绝对路径。保持同目录的生成清单 `DazedRecorder.json`。本机 Wine 可使用下面的路径。 [Dalamud 开发插件加载说明](https://dalamud.dev/faq/getting-started/)

```text
Z:\home\azurice\Files\_ffxiv\DalamudPlugins\plugins\DazedRecorder\bin\Debug\DazedRecorder.dll
```

## 录制

先选择角色已解锁的表情，每次只录一个目标。当前实机对照用「摇摆声援小绿」，输入 `/dazedrec start 324`。具备「节拍声援小白」时用 `/dazedrec start 322`，它是另一个网页对照。直接输入 `/dazedrec start` 选择原有的晕头转向目标。

| 国服表情 | 录制命令 | Emote / TextCommand / EmoteMode | 起始 / 循环 ActionTimeline | 循环资源键 |
| --- | --- | --- | --- | --- |
| 摇摆声援小绿 | `/dazedrec start 324` | 324 / 725 / 97 | 13359 / 13360 | `emote_sp/sp89_loop` |
| 节拍声援小白 | `/dazedrec start 322` | 322 / 723 / 95 | 13355 / 13356 | `emote_sp/sp87_loop` |
| 前后声援小白 | `/dazedrec start 264` | 264 / 665 / 67 | 8086 / 8087 | `emote_sp/sp47_loop` |
| 摇摆声援小黄 | `/dazedrec start 311` | 311 / 712 / 89 | 8182 / 8183 | `emote_sp/sp74_loop` |
| 摇摆声援小蓝 | `/dazedrec start 323` | 323 / 724 / 96 | 13357 / 13358 | `emote_sp/sp88_loop` |
| 晕头转向 | `/dazedrec start` | 293 / 694 / 79 | 8141 / 8142 | `emote_sp/sp64_loop` |

1. 选一个能看清本人角色全身和特效的镜头。输入表中的录制命令，站一秒留出基线，再从表情菜单播放所选表情。晕头转向也可以用游戏命令 `/dazed`。
2. 声援动作原地播放约 20 秒，留出观测多次回绕的时间。需要时用 `/dazedrec mark 粒子仍可见` 记录目视结果。
3. 可先输入 `/dazedrec mark 准备移动`，随后按移动键取消。留两秒观察收尾，见到粒子消失可用 `/dazedrec mark 粒子消失`。
4. 重新站好，播放同一表情。等约 3 秒，输入 `/wave` 或另一条已解锁的表情命令，观察动作切换和粒子收尾。再等约 2 秒。
5. 输入 `/dazedrec stop`。聊天窗口会显示保存路径。本机通常在 `~/.eorzea/dalamud/pluginConfigs/DazedRecorder/recordings/`，小绿日志名为 `emote-324-*.json`，晕头转向日志名为 `dazed-*.json`。

自动采样以 Framework 更新为单位，按每秒 60 个时间区间采样，错过的区间不补采样。每次录制最长 60 秒，最多 3,600 个样本和 64 条手动标记，每条最多 80 个字符。达到时间上限、当前角色对象或区域变化、或卸载插件时会结束并尝试保存。若写入失败，可在卸载前用 `/dazedrec stop` 重试。

可用 `/dazedrec mark 过了一圈仍可见` 等标记记录目视结果。标记时间是聊天命令收到的时间，受输入和反应时间影响。移动开始也可参照日志中的 `horizontalDelta`。

## 日志字段

| 字段 | 含义 |
| --- | --- |
| `schemaVersion`、`gameVersion`、`dalamudVersion`、`clientStructsVersion`、`pluginVersion` | 日志格式和运行环境版本。0.2.0.0 输出格式版本 2。 |
| `target` | 手动选择的目标，记录国服名称、Emote 和 TextCommand 行号、预期模式及参数、起始和循环时间轴行号及资源键、人体 PAP 路径后缀。 |
| `startedAtUtc` | 便于识别本次录制的 UTC 时间。 |
| `samples[].atMs`、`marks[].atMs`、`stoppedAtMs` | 从同一单调时钟原点算起的毫秒数。状态变化发生在相邻两次样本之间，事件时间取第一次读到新状态的样本。 |
| `player.emoteId`、`player.mode`、`player.modeParam` | 本人角色的实际状态。表中的 EmoteMode 行号是预期 `modeParam`，预期循环 `mode` 为 `3`。录制中播放其它表情时，实际读数也会保留。 |
| `player.activeSlots[]` | 当前所有非零动作槽及其 `timelineId`。用表中起始和循环行号识别选定目标。 |
| `activeSlots[].controllerGeneration`、`schedulerTimestamp` | 仅对目标槽读取。前者是在本次录制中观察到的槽控制器编号，后者是 `CurrentTimestamp` 原值。目标时间轴留在同一槽时，观察到控制器变化记为 `scheduler_controller_changed`，同一控制器的时间后退记为 `scheduler_timestamp_decreased`。 |
| `player.pap` | 在观察到目标 Emote 或循环槽时，查询本人身体根骨架。仅当资源为 `chara/human/` 下以 `target.bodyPapSuffix` 结尾的 PAP，且唯一候选控制器使用该 PAP 的唯一 Havok 绑定时输出。`localTimeSeconds` 是局部时间，`durationSeconds` 是绑定动画时长，`overflowCount` 是循环溢出计数，`weight` 是采样时控制权重。`controlGeneration` 区分相邻样本是否来自同一个连续观察到的控制器、资源及绑定组合。 |
| `player.horizontalDelta` | 与上个样本相比的水平位移量，使用游戏坐标单位。日志只保存位移长度。 |
| `samples[].events` | `emote_enter/exit` 追踪表情 ID，`mode_enter/exit` 追踪模式与参数组合，`action_start/end` 追踪目标时间轴进入或离开指定槽。相邻 PAP 样本来自同一控制器时，`pap_overflow` 表示溢出计数增加，`pap_overflow_counter_decreased` 表示计数下降，`pap_local_time_decreased` 表示计数未变时局部时间后退。首个样本只作为状态基线。 |
| `marks[]`、`stopReason` | 带时间的手动标记和结束原因。手动停止在 `stopReason` 中写作 `command`。 |

可选字段缺席表示本次采样未读到满足条件的值。若实际 Emote 和起始／循环槽与所选目标不符，须按实际表情重录才能取得它的调度器和 PAP 数据。调度器时间是槽控制器的原值，人体 PAP 相位须看骨架控制器的 `localTimeSeconds` 和 `overflowCount`。这两套读数也各自独立于声援道具及粒子。目标 Emote 和循环槽都退出后，插件停止查询其 PAP。移动键按下和聊天输入需要手动标记。

`observations.particleLifecycle` 为 `unavailable`。此版 ClientStructs 的角色 `VfxContainer` 可见部分包含 VFX 槽和监听器，场景 `VfxObject` 也有施放者和资源字段。现有资料无法建立该 PAP 内 C012 外部 AVFX 控制器与这些对象的稳定映射，尤其是退出动作后移交给管理器的尾部。头顶粒子的创建、持续可见和最终消失目前只能通过目视标记补充，`mode_exit` 或 `action_end` 单独无法确定消失时点。 [角色 VFX 容器](https://github.com/aers/FFXIVClientStructs/blob/main/FFXIVClientStructs/FFXIV/Client/Game/Character/VfxContainer.cs) · [场景 VFX 对象](https://ffxiv.wildwolf.dev/api/FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject.html)

已在目标客户端上用 `/dazedrec start 324` 录到实机小绿。动作槽 13360 的同一个调度器到 256 后保持在 256，人体 `sp89_loop.pap` 的同一个控制器在约 8.533 秒溢出并继续播放。首个横向位移样本同时记录目标表情、模式和动作槽退出。这次日志没有粒子目视标记。

## 与 icexiv-db #1 对照

从国服 SqPack 解包了节拍小白和摇摆小绿的 TMB、人体 PAP 和两条条件 C012 引用的 AVFX。节拍小白的外层动作窗口和人体 PAP 都是 155 个 30 Hz 间隔（约 5.167 秒），摇摆小绿都是 256 个间隔（约 8.533 秒）。摇摆小黄则是 155 个间隔的外层窗口引用 256 个间隔的人体 PAP，网页在约 5.167 秒重置到首帧，截到人体动作中段。网页精确跳转到外层终点时，三种动作都能观察到与紧邻终点的前一取样时刻不同的姿势。 [icexiv-db #1](https://github.com/icexiv/icexiv-db/issues/1)

三个声援预览的 C012 窗口都是从第 7 个间隔起、持续 30 个间隔。关闭粒子轨进行同刻截图对照时，三种动作在 1.20 秒有粒子，约 1.233 和 1.25 秒与关闭粒子轨的画面逐像素相同，1.40 秒再次出现粒子。小绿在约 2.233 和 2.25 秒再次出现同样的空档。资源中的两条 C012 分属不同条件轨，AVFX 有持续发射项及独立的 KILL 收尾触发。网页可复现粒子的断点与外层回绕，关闭预览会移除整个场景。游戏内移动取消或切换表情时何时触发收尾，以及粒子是否跨人体动作回绕继续存活，需要实机目视确认。 [节拍声援小白](https://db.icexiv.top/items/50461.html) · [摇摆声援小绿](https://db.icexiv.top/items/50463.html) · [摇摆声援小黄](https://db.icexiv.top/items/50336.html)
