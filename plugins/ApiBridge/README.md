# API Bridge

将 FFXIV/Dalamud 中的事件转换成结构化 JSON，并通过可配置监听地址的
WebSocket API 提供给外部程序。同一连接也提供只读的收藏状态、逻辑物品
容器目录、容器内容和变化通知。

## 使用

1. 编译并在 Dalamud 中加载 `ApiBridge.dll`。
2. 在游戏中执行 `/apibridge` 打开设置，复制包含随机 Token 的连接 URL。
3. 外部程序连接该 URL，例如：

   `ws://127.0.0.1:51398/v1/events?token=<token>`

命令：

- `/apibridge status`：显示状态和 URL。
- `/apibridge config`：打开设置界面。
- `/apibridge on`、`/apibridge off`：启停服务。
- `/apibridge token`：更换 Token，并断开现有客户端。
- `/apibridge test`：广播测试事件。
- `/apibridge fishing-log`：在 `/xllog` 中显示钓鱼诊断文件路径和网络探针状态。
- `/xivbridge`：旧版兼容别名。

所有事件、字段、触发语义、连接认证和请求/响应格式统一定义在
[WebSocket 协议](docs/protocol.md) 中。

## 构建

在 monorepo 根目录执行：

```text
dotnet build plugins/ApiBridge/ApiBridge.csproj --configuration Debug
```

## 调研资料与致谢

钓鱼事件扩展的设计与验证计划记录在 [钓鱼事件 roadmap](docs/roadmap/fishing.md)。实现和协议判断参考了以下公开项目与资料，感谢其维护者提供客户端结构、数据表和实测经验：

- [FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs)，用于 `FishingEventHandler`、`AgentCatch` 和相关枚举定义；
- [GatherBuddy](https://github.com/Ottermandias/GatherBuddy)，用于对照成熟钓鱼记录器的数据源与生命周期处理；
- [ffxiv-fishing-float](https://github.com/ffxiv-cyou/ffxiv-fishing-float)，用于对照 7.5+ 钓鱼结果包和事件参数的社区调研；
- [Dalamud NetworkHandlers](https://github.com/goatcorp/Dalamud/blob/master/Dalamud/Game/Network/Internal/NetworkHandlers.cs) 和 [ECommons Legacy GameNetwork](https://github.com/NightmareXIV/ECommons/blob/master/ECommons/DalamudServices/Legacy/GameNetwork.cs)，用于比较专用消息处理函数 Hook 与通用 `PacketDispatcher` Hook；特别感谢 ECommons 对 `dataPtr`、opcode 和 payload 偏移的公开实现参考；
- [Deucalion](https://github.com/ff14wed/deucalion)、[Machina](https://github.com/ravahn/machina) 和 [FFXIV ACT Plugin](https://github.com/ravahn/FFXIV_ACT_Plugin)，用于比较已解码消息注入、raw socket 与 Npcap 抓包方案；特别感谢 Deucalion 对完整 frame、segment 和 IPC header 分层校验的实现参考；
- [OverlayToolkit](https://github.com/Lotlab/ffxiv-overlay-toolkit) 和 [ffxiv-fishing-float-app](https://github.com/ffxiv-cyou/ffxiv-fishing-float-app)，用于对照网络消息过滤、国服 opcode 管理和 PCAP 回放实践；
- [ffxiv-datamining](https://github.com/xivapi/ffxiv-datamining)，用于分析 `FishingSpot`、`TerritoryType` 和 `PlaceName` 数据。

这些外部资料用于互相验证实现方向，不构成 API Bridge 对未实机验证行为的兼容性承诺。
