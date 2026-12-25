# RenderLab 天空采集与验收

SceneSync 在框架线程读取相机和 EnvManager。当前本机 Dalamud 15.0.4.2 的 version.json 指定 2026.11.25.0000.0000。检查其 FFXIVClientStructs.dll 的字段元数据，EnvManager 有 DayTimeSeconds、ActiveWeather、TransitionProgress 和 EnvState.Rain，未找到最终天空纹理、混合和投影参数的完整公开结构。因此只有这部分沿用游戏自身渲染状态，经限定版本的同进程只读复制获取。采集不挂钩、不发送地址或资源内容。

## Frame v1

保留 sky 的形状。以下为旧 gridania-night-live-recipe.json 相机的真实片段，不能代替新版本现场结果。

```json
{"territoryId":133,"daySeconds":14987,"weatherId":2,"sky":{"phase":0.17346065,"horizon":0,"axis":[0.886574,-0.4468247,-0.11972631],"primary":{"id":274,"phases":24,"weight":1},"secondary":null}}
```

新增顶层可选字段 skyClient（已识别的客户端日期或 null）、skyStatus、environmentTransitionProgress（SDK 环境过渡进度，有限且在 0..1 内，否则 null）。旧帧可缺失这些字段。sky 为 null 时，已有的天气、时间、雨量和 shadow-camera 方向仍可分别读取。没有天气目标 ID、太阳或月亮实际绑定的直接证据。禁止由环境进度推导天空权重，也不要从 daySeconds 重建实测相位。

| skyStatus | 解释 |
| --- | --- |
| single / promoted / dual | 主槽、第二槽提升为主槽、双槽。sky 非空。保留渲染器相位计数和未归一化权重。 |
| between-areas / logged-out | territoryId=0，清空旧场景。相同地图重连也更新 sceneEpoch，禁止重用旧相机。 |
| no-environment / verifying | 环境不可用或首次异步校验尚未完成。 |
| wrong-module / unsupported-client / verification-error / code-mismatch | 进程名不符、磁盘摘要无匹配、校验异常、运行时代码读取失败或与审核版本不同。该加载周期内停止采样天空。 |
| global-read / no-renderer / invalid-renderer / context-read / renderer-read | 指针读取失败、渲染器未就绪、地址异常、上下文或渲染块读取失败。 |
| unstable / empty / texture-mismatch / ambiguous-id | 复读失败或变化、无槽、纹理对应关系不成立、同纹理对应不同编号。 |
| invalid-phase / invalid-horizon / invalid-axis / invalid-primary / invalid-secondary / weight-mismatch | 相位、地平线、轴、槽值或空次槽权重异常。 |

只有前三个有效状态有 sky。其余状态不沿用上一帧。已有可选 UE sample 日志记录整帧，Debug 日志在新场景首帧记录一次，同一场景每 500 ms 最多记录一次天气、槽或状态变化，短暂抖动可能合并。每帧仍传输实际状态。地平线 horizon 必须是有限值且满足 -1 < horizon ≤ 8，与 UE 接收范围一致，越界时发送 invalid-horizon 和空天空。读取两次只能检测部分撕裂，不能保证 GPU 与游戏帧同步。

## 当前版本依据

SHA-256 为 15a24e8e26491b0cd0cb210897b8cc3540b786cf9d982e4102f6681fefdb3fb4。静态核对本机游戏 PE，地址均为 RVA。运行时额外比对下列三段加载代码的 SHA-256。未识别版本不读全局数据。旧 2026.11.03 使用原独立摘要、代码保护和旧地址，本次没有旧客户端复测。

- 7534d..75365 将 28fdbc0 上下文传给 7ff50。上下文 +8/+20 为两个 ID，+10/+28 为对应纹理指针（偏移均十六进制）。
- 7ff7e..800d0 将 +38 的混合系数与 +18 相乘，互补系数与 +30 相乘。空纹理或零权重被清空，第一槽缺失可将第二槽纹理和权重提升。80013 加载 28fdf18 所指渲染器，权重写入 +44c4/+44c8，纹理写入 +42b8/+42c0。8001a 引用 2117270 的 600 项表，每项 16 字节，+8 相位数按原 ID 顺序写入 +44bc/+44be。提升时不交换计数。采集只比较纹理指针，不解引用纹理。
- 76daa..76fb2 读取同一渲染器，76f0d、76f41、76f97 起分别写地平线 +44c0、相位 +44b8、投影轴 +44dc..+44e4。沿用原协议的有限数、单位轴与槽范围保护。权重上限 8 和相位数上限 128 是防御性限制。

## 离线复测

在仓库根目录用 global.json 选定的 .NET 10 SDK。以下测试不连接游戏或 UE。最后三个参数依次为当前 PE、去角色历史样本及历史配方，可从尾部省略。无参数只跑独立单元测试。

```sh
out=$(mktemp -d)
dotnet build tests/RenderLabSky/RenderLabSky.csproj --artifacts-path "$out" -c Debug
dotnet "$out/bin/RenderLabSky/debug/RenderLabSky.dll" "$HOME/LinuxGames/ffxiv/game/ffxiv_dx11.exe" /mnt/data/RenderLab-Environment/samples.json ../ffxiv-ue/out/gridania-night-live-recipe.json
```

后续现场应在允许部署时记录新客户端的 skyClient、skyStatus、天气、过渡进度、双槽权重和方向，并按 seq、sceneEpoch 与 UE 天空、AMB、主光、雾日志对齐。覆盖稳定场景、天气切换、切区、同区重连。代码校验通过只代表版本可读，不能确认当前槽、过渡行为或最终光照。
