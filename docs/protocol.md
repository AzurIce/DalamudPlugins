# XIV Local Bridge WebSocket protocol

本文是 XIV Local Bridge 对外 WebSocket 协议的规范性文档。外部客户端应以本文为实现依据。

## 1. 实现状态

当前插件版本为 `0.2.0.0`，协议版本为 `1`。

| 能力 | 状态 |
| --- | --- |
| Token 认证 | 已实现 |
| 服务端事件推送 | 已实现 |
| 客户端请求与服务端响应 | 已实现 |
| 事件订阅和过滤 | 尚未实现；当前连接会收到所有事件 |

本文使用以下状态标记：

- **已实现**：当前版本可供客户端使用。
- **预留**：用于约束未来实现，当前客户端不得依赖。

## 2. 传输与连接

### 2.1 WebSocket 地址

```text
ws://127.0.0.1:<port>/v1/events?token=<token>
```

- 默认端口为 `51398`。
- 服务只监听 IPv4 loopback 地址 `127.0.0.1`，不能从其他主机连接。
- `<token>` 是插件首次运行时生成的 24 字节随机值，以 48 个小写十六进制字符表示。
- Token 属于敏感凭据。客户端不得记录、上传或向其他进程无必要地暴露它。
- `/xivbridge token` 会生成新 Token、保存配置并断开现有客户端。
- 路径或 Token 不正确时，握手返回 HTTP `401 Unauthorized`。

游戏内执行 `/xivbridge` 或 `/xivbridge status`，可在 `/xllog` 中查看完整连接地址。

### 2.2 数据格式

- 应用消息使用 UTF-8 JSON 文本帧。
- 客户端请求使用 UTF-8 JSON 文本消息。单条完整消息最大为 64 KiB；WebSocket 分片会在解析前重组。
- 二进制消息没有协议语义，服务器会以 `InvalidMessageType` 关闭连接。
- 客户端发送 WebSocket Close 帧时，服务器会回复 Close 帧并完成标准关闭握手。
- 当前不提供历史事件重放。客户端只会收到连接建立之后发布的事件。

## 3. 命名与 JSON 规则

- JSON 字段使用 `camelCase`。
- 事件名使用小写的 `<domain>.<name>` 格式，例如 `fishing.bite`。
- C# 枚举序列化为 `camelCase` 字符串，而不是整数，例如 `FishingState.CastingOut` 表示为 `"castingOut"`。
- 时间戳使用 ISO 8601/RFC 3339 格式的 UTC `DateTimeOffset`。
- 除非字段定义明确写明可空，否则字段不会为 `null`。
- 客户端应忽略未知 JSON 字段和未知事件，以便兼容同一协议版本内的扩展。

## 4. 事件消息

### 4.1 通用 envelope

每条服务端事件具有以下结构：

```json
{
  "protocolVersion": 1,
  "sequence": 12,
  "timestamp": "2026-07-11T12:34:56.789+00:00",
  "event": "fishing.cast.started",
  "data": {
    "previousState": "poleReady",
    "state": "castingOut",
    "territoryId": 129
  }
}
```

| 字段 | JSON 类型 | 含义 |
| --- | --- | --- |
| `protocolVersion` | integer | 协议主版本；当前固定为 `1`。 |
| `sequence` | integer | 插件本次运行期间单调递增的事件序号，从 `1` 开始；插件重载后重置。 |
| `timestamp` | string | 插件发布事件时的 UTC 时间，不是服务器权威游戏时间。 |
| `event` | string | 事件名称。 |
| `data` | object | 由具体事件定义的负载。 |

`sequence` 表示发布顺序，可用于发现当前连接期间的漏包，但不能跨插件重载持久化比较。

### 4.2 `session.login`

Dalamud 确认玩家登录完成时触发。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `territoryId` | integer | 触发时的 Lumina `TerritoryType.RowId`。初始化阶段可能为 `0`。 |

### 4.3 `session.logout`

Dalamud 发出登出通知时触发。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `type` | integer | Dalamud 登出回调提供的类型值；按原值透传。 |
| `code` | integer | Dalamud 登出回调提供的代码；按原值透传。 |

客户端不应为尚未由 Dalamud 稳定定义的 `type`、`code` 数值赋予额外语义。

### 4.4 `territory.changed`

玩家所在 Territory 发生变化时触发。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `territoryId` | integer | 新的 Lumina `TerritoryType.RowId`。 |

### 4.5 `condition.changed`

任一 Dalamud `ConditionFlag` 的布尔值发生变化时触发。区域切换或登录期间可能在短时间内产生多条该事件。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `flag` | string | `ConditionFlag` 的 camelCase 名称，例如 `inCombat`。 |
| `value` | boolean | 该 flag 变化后的值。 |

新增的 Dalamud 版本可能引入新的 flag 名称，客户端必须允许未知值。

### 4.6 `fishing.state.changed`

检测到 `FishingEventHandler.State` 与上一帧不同后触发。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `previous` | string | 变化前的 `FishingState` camelCase 名称。 |
| `current` | string | 变化后的 `FishingState` camelCase 名称。 |
| `territoryId` | integer | 触发时的 Territory ID。 |

该事件暴露较底层的客户端状态。FFXIVClientStructs 更新可能增加新状态，客户端必须允许未知名称。

### 4.7 `fishing.cast.started`

钓鱼状态进入 `FishingState.CastingOut` 时触发。它表示游戏已经接受 Cast 或 Mooch，并开始出杆流程，是外部咬钩计时器推荐采用的起点。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `previousState` | string | 进入 `castingOut` 前的 `FishingState` camelCase 名称。 |
| `state` | string | 当前固定为 `"castingOut"`。 |
| `territoryId` | integer | 触发时的 Territory ID。 |

实现读取：

```text
EventFramework.Instance()
  -> EventHandlerModule.FishingEventHandler
  -> State
```

本事件不 Hook `ActionManager.UseAction`。因此，被游戏拒绝或未实际开始动画的技能请求不会被当作有效出杆。检测发生在 Dalamud framework update，时间戳相对实际状态变化最多存在正常的帧级延迟。

### 4.8 `fishing.bite`

钓鱼状态进入 `FishingState.Bite` 时触发。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `territoryId` | integer | 触发时的 Territory ID。 |

当前事件不包含咬钩强度、鱼种或最终是否钓起。

### 4.9 `bridge.client.connected`

一个客户端成功通过认证并加入广播列表后触发。该事件会广播给所有客户端，包括刚连接的客户端。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `clientCount` | integer | 事件发布时的已连接客户端数量。 |

### 4.10 `bridge.test`

用户执行 `/xivbridge test` 时触发，用于检查客户端连接和 JSON 解析。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `message` | string | 当前固定为 `"hello"`。 |
| `source` | string | 当前固定为 `"command"`。 |

### 4.11 `collection.source.changed`

物品来源的可用性或内容发生变化时触发。插件登录后每秒检查一次；首次取得当前状态时也会发布。该事件用于及时捕捉只在相关界面打开后才由服务器下发的数据。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `source` | string | 来源名称，见下表。 |
| `availability` | string | `available`、`partial` 或 `notLoaded`。 |
| `itemIds` | integer[] | 当前已加载容器中去重、升序排列的基础 Item Row ID。未加载不等于空。 |
| `loadedContainers` | string[] | 本次快照中实际已加载的底层容器名称；升序排列。 |
| `observedItemIds` | integer[] | 当前角色本次登录期间，插件曾从该来源观察到的 Item ID 并集；登出时清空。 |

| `source` | 数据来源 | 加载语义 |
| --- | --- | --- |
| `inventory` | 四页背包和当前装备 | 通常在登录后可用。 |
| `armoury` | 各兵装库分类 | 通常在登录后可用。 |
| `saddlebag` | 普通及高级陆行鸟鞍囊 | 可能仅部分容器可用。 |
| `retainer` | 当前加载的雇员背包、装备和出售栏 | 通常只有访问雇员时可用。 |
| `cabinet` | `UIState.Cabinet` 与 `Cabinet` EXD 表 | 只有游戏向服务器请求并收到收藏柜数据后可用。 |
| `glamourDresser` | `MirageManager.PrismBoxItemIds` | 只有投影台数据加载后可用，且游戏会在切换区域时清空。 |

客户端必须把 `itemIds` 作为“该来源当前可见的物品”，不能把 `notLoaded` 或 `partial` 中缺失的物品解释为未拥有。`observedItemIds` 用于消费网页连接前已经捕捉、但随后因换区或关闭上下文而不可见的数据。投影台中的成套服装可能以 `MirageStoreSetItem` ID 存储；当前版本按游戏缓存中的基础 ID 原样报告，不自动展开为套装部件。

### 4.12 `collection.item.unlocked`

客户端通过 `collection.item-status` 查询到一个尚未解锁但可解锁的 Item 后，插件会将其加入有界轮询队列。当状态随后变为已解锁时发布本事件。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `itemId` | integer | 已变为解锁状态的 Item Row ID。 |

插件每秒最多复查 64 项，因此大量监视项的事件可能延迟。客户端连接或重连后仍应主动调用 `collection.item-status` 获取权威快照，不应只依赖事件历史。

## 5. 请求与响应协议

只读查询复用同一个 WebSocket 连接。请求可以并发发送，响应通过 `id` 与请求关联；事件可能穿插在响应之间。

### 5.1 请求

```json
{
  "id": "collection-1",
  "method": "collection.sources",
  "params": {}
}
```

| 字段 | 类型 | 规则 |
| --- | --- | --- |
| `id` | string | 由客户端生成；在同一连接的未完成请求中必须唯一。 |
| `method` | string | 小写的 `<domain>.<operation>` 方法名。 |
| `params` | object | 方法参数；无参数时发送空对象。 |

### 5.2 成功响应

```json
{
  "id": "collection-1",
  "result": {}
}
```

### 5.3 错误响应

```json
{
  "id": "inventory-1",
  "error": {
    "code": "method_not_found",
    "message": "Unknown method: inventory.snapshot",
    "data": null
  }
}
```

如果请求 JSON 无法解析或没有可用的字符串 `id`，错误响应的 `id` 为 `null`。

错误码：

| `code` | 含义 |
| --- | --- |
| `invalid_request` | JSON 或请求 envelope 不合法。 |
| `method_not_found` | 方法不存在或当前版本未实现。 |
| `invalid_params` | 参数缺失、类型错误或超出允许范围。 |
| `not_logged_in` | 查询需要有效的登录角色。 |
| `not_ready` | 游戏数据结构暂时不可读取，例如区域切换期间。 |
| `internal_error` | 插件处理请求时发生未预期错误。 |

### 5.4 `collection.item-status`

按 Item Row ID 查询物品关联的永久解锁动作状态。实现从当前游戏 `ExdModule` 的 Item sheet 读取行，并调用 `UIState.IsItemActionUnlocked`，不会修改游戏状态。

请求：

```json
{
  "id": "unlock-1",
  "method": "collection.item-status",
  "params": { "itemIds": [21072, 22482] }
}
```

`itemIds` 必须包含 1 至 256 个非零 `uint32`；重复 ID 会去重。

成功结果：

```json
{
  "id": "unlock-1",
  "result": {
    "statuses": [
      { "itemId": 21072, "status": "unlocked" },
      { "itemId": 22482, "status": "locked" }
    ]
  }
}
```

| `status` | 含义 |
| --- | --- |
| `unlocked` | 已登记或解锁。 |
| `locked` | 尚未解锁，但该物品具有可登记的永久解锁动作；插件会开始监视其后续变化。 |
| `notReady` | 该项所需的游戏数据暂未加载。 |
| `unsupported` | 物品没有游戏可查询的永久解锁状态，例如普通装备。 |
| `notFound` | 当前客户端 EXD 中不存在该 Item Row。 |

未登录返回 `not_logged_in`；角色状态未加载完成返回 `not_ready`。

### 5.5 `collection.sources`

返回 4.11 节定义的所有物品来源当前快照，不接受参数。

```json
{
  "id": "sources-1",
  "method": "collection.sources",
  "params": {}
}
```

成功结果的 `result.sources` 是 `collection.source.changed` 数据对象的数组。未登录返回 `not_logged_in`；角色状态未加载完成返回 `not_ready`。

## 6. 安全与只读边界

- 当前及计划中的 API 面向只读数据获取和事件通知。
- 默认且当前强制只监听 `127.0.0.1`。
- Token 用于阻止本机其他网页或进程在不知道凭据时直接连接，但它不是用户身份系统。
- 未来若允许非 loopback 监听，必须先单独设计传输加密、来源限制和更严格的认证，不能只复用当前明文 Token。
- 对角色名、聊天内容、好友、队伍成员等隐私数据的新增暴露，必须显式记录字段和隐私影响，不得作为无关事件的附带字段。

## 7. 版本与兼容性

- `protocolVersion` 是协议主版本。
- 同一主版本内可以增加新事件、新方法、可选字段或枚举值；客户端必须忽略未知字段、事件和枚举值。
- 删除或重命名事件/字段、改变字段类型或既有语义属于破坏性变更，需要提升协议主版本。
- 插件自身版本与协议版本相互独立。
- 每次修改协议可见行为时，必须在同一变更中同步本文。
