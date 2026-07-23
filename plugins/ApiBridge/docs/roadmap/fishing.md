# Fishing event roadmap

本文记录 API Bridge 钓鱼事件扩展的调研结论、可靠性边界和分阶段实现计划。公开协议仍以 [`docs/protocol.md`](../protocol.md) 为准；本文件中的候选字段只有在同步进入协议文档后才属于已实现 API。

## 目标

- 为一次出杆、咬钩和鱼获提供稳定关联标识。
- 提供语言无关的咬钩强度。
- 提供服务器或客户端已确认的基础 Item Row ID、数量和鱼体信息。
- 在数据源足够可靠时提供钓场、HQ、收藏品和失败原因。
- 不使用背包差分、动画耗时或本地化聊天文本猜测结果。

## 数据源结论

### 钓鱼状态

当前实现每帧读取 `FishingEventHandler.State`。它适合发布状态变化和检测 `CastingOut`、`Bite`，但不能单独区分成功、脱钩、无咬钩和主动收杆。特别是 `PullingPoleIn` 会出现在多个不同结果中。

### 咬钩强度

FFXIVClientStructs 的 `FishingEventHandler.PlayAnimation` 可观察以下 callback 参数：

| 原始值 | 协议候选值 |
| --- | --- |
| `292` | `weak` |
| `293` | `strong` |
| `294` | `legendary` |

这些值与服务器 `EventPlay` 的钓鱼动画参数一致。实现应保留原始值，并允许未知值；Hook 失效时继续提供现有 `fishing.bite`，但不猜测强度。

### 鱼获结果

首阶段使用 `AgentCatch.UpdateCatch`。该回调在普通钓鱼成功并显示 Catch 界面时触发，可取得 Item ID、数量、尺寸、是否大尺寸、是否可用于以小钓大和是否首次捕获。它不覆盖叉鱼，也不提供可靠 HQ 位。

7.5 之后的服务器 `FishingResultMsg` 是更完整的候选来源，可取得 Item ID、数量、尺寸、收藏品标志和 HQ 位。当前 Dalamud 公共插件服务没有通用下行包监听接口，因此接入它需要额外的客户端分发 Hook；在完成版本验证和降级设计前不作为首阶段依赖。

当前已实现一个严格版本门控的实验观察器：仅当游戏版本精确等于
`2026.06.18.0000.0000` 时监听 opcode `393`，并只复制已独立验证为 16 字节的 payload。
`PacketDispatcher.OnReceivePacket` 的 `dataPtr` 是 IPC header 指针（opcode 在 `+0x02`、payload 在 `+0x10`）；该阶段不把其前 16 字节当作可靠的 outer segment 长度边界。结果只用于与 `AgentCatch.UpdateCatch` 做日志级交叉确认，不进入公共协议。
未知版本会禁用观察器，现有客户端 UI 事件继续工作。

每次插件加载还会重新创建 `fishing-diagnostic.jsonl`，记录探针状态、出杆、
服务端结果、UI 鱼获和关联结果。诊断文件不保存原始 payload，限制为 1 MiB；
可用 `/apibridge fishing-log` 在 Dalamud 日志中查看路径与探针状态。

### 钓场

服务器数值化钓鱼日志可提供 `PlaceName` Row ID，而不是直接提供 `FishingSpot.RowId`。对最新 `FishingSpot` 数据的静态分析结果：

- 576 行中有 525 行包含实际物品；
- `TerritoryType != 0` 的 333 个有效钓场，其 `PlaceName` 均可唯一映射；
- 特殊内容中有 186 行落在 42 个重复 `PlaceName` 组，需要任务或实例上下文；
- 海钓 Territory 900 的多个钓场共享同一坐标，坐标最近邻不能可靠区分。

未来协议应同时保留原始 `placeNameId`、解析后的 `fishingSpotId` 和解析质量，例如 `exact`、`ambiguous`、`unavailable`。在没有数值化日志来源时，不应把坐标推断发布为权威钓场。

## 网络数据采集方案调研

### Dalamud 与插件内 Hook

当前 Dalamud 没有向插件公开通用 `IGameNetwork` 服务，但 Dalamud 自身仍会 Hook 已解码消息的专用处理函数。例如 `NetworkHandlers` 直接 Hook `PacketDispatcher.HandleMarketBoardPurchasePacket`、`HandleContentsFinderNotificationPacket` 等语义入口，而不是让所有功能共同解析原始网络流。其 detour 会隔离异常、调用 original，并把后续处理移出关键回调。这是 API Bridge 最值得采用的生产模式：如果可以定位钓鱼结果对应的专用处理函数，应优先 Hook 该函数。

ECommons 的 `Legacy.GameNetwork` 展示了另一种可行但风险更高的做法：Hook `PacketDispatcher` 虚表的 `OnReceivePacket`，将参数向前退 `0x10` 后从 `+0x12` 读取 opcode，并从 `+0x20`（原始参数 `+0x10`）传递 payload 指针；上行消息则依赖单独的签名扫描。该实现证明 Dalamud 插件可以重建通用网络观察层，但接口源码本身也保留了“不应直接传递真实数据指针”的 TODO。通用入口缺少天然的目标消息类型约束，热路径、裸指针生命周期和补丁兼容风险都高于专用处理函数 Hook，因此只适合作为受控实验入口，不宜直接成为公共 WebSocket 原始包接口。

Deucalion 在更早的解压后 frame 阶段读取 40 字节 frame header，并按其中的 segment count 和 segment size 校验每个 16 字节 segment header；对于 IPC segment，再从紧随其后的 16 字节 IPC header 读取 opcode。这个外层长度校验依赖完整 frame，不能直接迁移到已经只接收 IPC header 指针的 `PacketDispatcher.OnReceivePacket` 阶段。

### ACT、Machina、Npcap 与 Deucalion

FFXIV ACT Plugin 提供三种网络采集后端：Windows raw socket、Npcap/WinPcap，以及 Deucalion 注入。raw socket 需要管理员权限和防火墙配置；Npcap 避免管理员运行，但需要额外内核驱动。两者都需要完成 IP 分片、TCP 重组、FFXIV 帧解压和消息拆分。Machina 提供了这些重组和解析能力，但其文档也说明按远端 IP 动态建立监听可能丢失连接初期数据。

Deucalion 注入 DLL 后 Hook 客户端已经解码、解压的收包函数，再通过 named pipe 广播 Lobby、Zone 和 Chat 消息。它绕过了 libpcap 在 TCP 重组、VPN 和连接恢复方面的部分限制，并实现了帧大小、segment 大小、压缩状态和 opcode 一致性检查；代价是额外 DLL 注入、签名和版本矩阵，以及新的部署和卸载生命周期。API Bridge 不应自行下载或注入 Deucalion，但可以在调研工具中把已有 Deucalion/ACT 环境作为独立验证源。

`ffxiv-fishing-float` 是与本 issue 最接近的实际案例。其悬浮窗通过 OverlayToolkit 订阅 ACT 的 `NetworkReceived`/`NetworkSent`；OverlayToolkit 支持按方向、长度和 opcode 过滤，该项目实际为目标消息生成方向与 opcode 过滤器，并额外检查 source actor 与 target actor。桌面版则使用 Machina 的 WinPcap 后端、Oodle 解压和版本化 opcode 表。项目文档明确指出 Npcap 方式在网络波动后可能无法于游戏中途恢复，而 ACT 注入方式不受该限制。它还提供 PCAP 导入和回放代码，说明离线回放非常适合验证解析器，但不能替代游戏内最终验证。

### Opcode 与版本风险

`ffxiv-fishing-float` 的国服版本数据直观显示 `FishingResultMsg` opcode 会频繁变化：

| 游戏版本 | opcode |
| --- | ---: |
| `2026.04.21.0000.0000` | `803` |
| `2026.05.01.0000.0000` | `178` |
| `2026.05.25.0000.0000` | `464` |
| `2026.06.10.0000.0000` | `953` |
| `2026.06.18.0000.0000` | `393` |

因此不能把单个 opcode 当作长期稳定常量。若实验阶段必须从通用 `PacketDispatcher` 入口观察消息，应按完整游戏版本选择 opcode 表；未知版本、未知长度或不符合字段约束的消息必须拒绝解析，而不是尝试猜测。

### 对 API Bridge 的建议

推荐采用三层方案：

1. **生产数据源：专用语义 Hook。** 从 `FishingResultMsg` 的分发表或处理函数交叉引用定位最终客户端处理入口，Hook 已解码且参数边界明确的函数。这与 Dalamud 自身的市场板和副本确认实现最接近。
2. **实验观察器：通用 PacketDispatcher。** 仅在开发配置下启用，只读、只复制目标消息的固定长度数据到队列，不暴露原始指针或完整包，不把未知版本结果发布到公共协议。
3. **外部验证：ACT/Deucalion 与 Npcap。** 使用独立抓包环境确认 opcode、方向、消息长度和字段布局，并保存去标识化 PCAP/二进制样本用于解析器回归测试；它们不作为普通用户运行 API Bridge 的依赖。

不推荐让插件自行注入 Deucalion，也不推荐把 Npcap/Machina 打包进插件。前者扩大原生注入和供应链边界，后者引入驱动、管理员权限、TCP 重组和 Oodle 解压问题。两者作为研发验证工具很有价值，但不适合作为 API Bridge 的默认运行架构。

## 分阶段实现

### Phase 1: 客户端确认结果

- [x] 每次进入 `FishingState.CastingOut` 时生成插件运行期单调递增的 `castId`。
- [x] 将 `castId` 加入 `fishing.state.changed`、`fishing.cast.started` 和 `fishing.bite`。
- [x] Hook `AgentCatch.UpdateCatch` 并发布 `fishing.catch`。
- [x] 在 Hook 中只记录结果，在 framework update 中发布 WebSocket 事件。
- [ ] 完成普通鱼获、收藏品、多钩数量和以小钓大的游戏内验证。

Phase 1 的 `fishing.catch` 使用 `observation = "clientUi"`，并将无法由该来源确认的 `hq` 显式设为 `null`。

### Phase 2: 咬钩强度

- [ ] Hook `FishingEventHandler.PlayAnimation` 或等价 action timeline callback。
- [ ] 验证普通钓鱼、坐钓、以小钓大、海钓和特殊任务的参数与调用次数。
- [ ] 向 `fishing.bite` 增加 `strength` 和 `strengthRaw`。
- [ ] Hook 不可用时记录一次能力降级，不中断现有状态事件。

### Phase 3: 服务器结果和结束原因

- [x] 建立独立的 `AzurIce.Dalamud.Networking` 多 DLL 库，封装只读 Hook、IPC header 读取、固定长度立即复制、目标过滤与有界队列。
- [x] 为 `2026.06.18.0000.0000` 建立 opcode `393`、16 字节 payload 的严格版本门控实验探针。
- [x] 解析 `FishingResultMsg` 的 Item ID、尺寸、数量、收藏品与 HQ 候选位，并与 UI 结果按 cast、区域和鱼获字段进行内部关联。
- [ ] 使用 ACT/Deucalion 或 Npcap 独立捕获当前国服版本的 `FishingResultMsg`，记录完整游戏版本、方向、opcode 和消息长度。
- [ ] 保存去标识化样本并建立离线解析回放测试。
- [ ] 从客户端分发表定位 `FishingResultMsg` 的专用语义处理函数；仅在无法定位时使用受配置保护的通用 `PacketDispatcher` 观察器。
- [ ] 在游戏内验证当前客户端 `FishingResultMsg` 布局、字段含义、到达顺序与 opcode 生命周期。
- [ ] 服务器结果优先、UI 回调降级，并按 `castId` 去重。
- [ ] 提供 HQ、收藏品和可靠结果来源标记。
- [ ] 研究数值化失败日志，只有在可区分时增加 `fishing.cast.ended`。

### Phase 4: 钓场解析

- [ ] 取得语言无关的服务器 `PlaceName` 参数。
- [ ] 以 `(territoryId, placeNameId)` 唯一映射普通钓场和海钓钓场。
- [ ] 对宇宙探索等特殊内容结合 `WKSManager` 当前任务。
- [ ] 无法唯一解析时发布 `null` 和 `ambiguous`，不使用名称或坐标猜测。

## 关联与生命周期

- `castId` 只在当前插件运行期有效，插件重载后重置。
- 插件在一次出杆中途加载时，相关事件可以使用 `castId: null`。
- 每次以小钓大属于新的 cast；未来可增加 `parentCastId` 和 `moochItemId`。
- `fishing.catch` 表示已经确认获得鱼获，不等同于背包最终持有状态。
- 仅凭 `FishingState` 不发布 `caught`、`escaped` 或 `cancelled` 结论。

## 游戏内验证矩阵

实现合并前至少记录以下场景的状态、Hook 参数、事件顺序和最终 JSON：

- 普通成功、未提钩、主动收杆、脱钩和鱼线断裂；
- HQ、大尺寸、收藏品确认、双重提钩和三重提钩；
- 以小钓大和连续以小钓大；
- 海钓、坐钓、宇宙探索和未知钓场；
- 切图、登出、插件中途加载和插件重载；
- Hook 初始化失败时旧事件是否继续工作。

## 参考资料

- [FFXIVClientStructs: FishingEventHandler](https://github.com/aers/FFXIVClientStructs/blob/main/FFXIVClientStructs/FFXIV/Client/Game/Event/FishingEventHandler.cs)
- [FFXIVClientStructs: AgentCatch](https://github.com/aers/FFXIVClientStructs/blob/main/FFXIVClientStructs/FFXIV/Client/UI/Agent/AgentCatch.cs)
- [GatherBuddy fishing recorder and parser](https://github.com/Ottermandias/GatherBuddy/tree/main/GatherBuddy/FishTimer)
- [ffxiv-fishing-float packet notes](https://github.com/ffxiv-cyou/ffxiv-fishing-float/blob/main/PACKET.md)
- [ffxiv-fishing-float packet parser and replay tooling](https://github.com/ffxiv-cyou/ffxiv-fishing-float)
- [ffxiv-fishing-float desktop Npcap application](https://github.com/ffxiv-cyou/ffxiv-fishing-float-app)
- [Dalamud internal NetworkHandlers](https://github.com/goatcorp/Dalamud/blob/master/Dalamud/Game/Network/Internal/NetworkHandlers.cs)
- [ECommons legacy GameNetwork](https://github.com/NightmareXIV/ECommons/blob/master/ECommons/DalamudServices/Legacy/GameNetwork.cs)
- [Deucalion decoded packet capture](https://github.com/ff14wed/deucalion)
- [Machina network capture and FFXIV decoding](https://github.com/ravahn/machina)
- [FFXIV ACT Plugin capture modes](https://github.com/ravahn/FFXIV_ACT_Plugin)
- [OverlayToolkit packet subscriptions](https://github.com/Lotlab/ffxiv-overlay-toolkit)
- [FFXIV data mining: FishingSpot.csv](https://github.com/xivapi/ffxiv-datamining/blob/master/csv/en/FishingSpot.csv)
