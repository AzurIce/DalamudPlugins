# XIV Local Bridge

将 FFXIV/Dalamud 中的事件转换成结构化 JSON，并通过仅监听本机的 WebSocket 接口提供给外部程序。未来也会通过同一连接提供只读数据查询。

## 使用

1. 编译并在 Dalamud 中加载 `XivLocalBridge.dll`。
2. 在游戏中执行 `/xivbridge`，从 `/xllog` 取得包含随机 token 的连接 URL。
3. 外部程序连接该 URL，例如：

   `ws://127.0.0.1:51398/v1/events?token=<token>`

命令：

- `/xivbridge status`: 显示状态和 URL。
- `/xivbridge on`、`/xivbridge off`: 启停服务。
- `/xivbridge token`: 更换 token，并断开现有客户端。
- `/xivbridge test`: 广播测试事件。

## 协议文档

所有事件、字段、触发语义、连接认证以及未来请求/响应格式，统一定义在
[WebSocket 协议](docs/protocol.md) 中。当前只实现了事件推送；请求 API 的消息格式已经预留，但尚未实现。
