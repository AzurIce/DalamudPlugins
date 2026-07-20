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
- `/xivbridge`：旧版兼容别名。

所有事件、字段、触发语义、连接认证和请求/响应格式统一定义在
[WebSocket 协议](docs/protocol.md) 中。

## 构建

在 monorepo 根目录执行：

```text
dotnet build plugins/ApiBridge/ApiBridge/ApiBridge.csproj --configuration Release
```
