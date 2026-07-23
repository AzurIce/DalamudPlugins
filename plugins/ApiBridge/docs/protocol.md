# API Bridge WebSocket protocol

本文是 API Bridge 对外 WebSocket 协议的规范性文档。外部客户端应以本文为实现依据。

## 1. 实现状态

当前插件版本为 `0.2.0.0`，协议版本为 `1`。

| 能力 | 状态 |
| --- | --- |
| Token 认证 | 已实现 |
| 服务端事件推送 | 已实现 |
| 客户端请求与服务端响应 | 已实现 |
| 物品容器目录、内容和变化通知 | 已实现 |
| 钓鱼状态、出杆、咬钩与普通鱼获事件 | 已实现；鱼获来自客户端 Catch 界面确认，能力边界见 4.15 |
| 事件订阅和过滤 | 尚未实现；当前连接会收到所有事件 |

本文使用以下状态标记：

- **已实现**：当前版本可供客户端使用。
- **预留**：用于约束未来实现，当前客户端不得依赖。

## 2. 传输与连接

### 2.1 WebSocket 地址

```text
ws://<listen-address>:<port>/v1/events?token=<token>
```

- 默认端口为 `51398`。
- 默认监听 IPv4 loopback 地址 `127.0.0.1`。用户可在插件设置中改为任意 IPv4 或 IPv6 地址，包括局域网地址以及 `0.0.0.0`、`::` 通配地址。
- `<token>` 是插件首次运行时生成的 24 字节随机值，以 48 个小写十六进制字符表示。
- Token 属于敏感凭据。客户端不得记录、上传或向其他进程无必要地暴露它。
- `/apibridge token` 会生成新 Token、保存配置并断开现有客户端。
- 路径或 Token 不正确时，握手返回 HTTP `401 Unauthorized`。

游戏内执行 `/apibridge` 可打开设置并复制完整连接地址；执行 `/apibridge status` 可在 `/xllog` 中查看该地址。`/xivbridge` 保留为兼容别名。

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
- 除非字段定义明确写明可空，否则字段不会为 `null`；已定义的可空字段会显式序列化为 JSON `null`，不会因事件或响应 envelope 不同而省略。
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
| `castId` | integer/null | 当前出杆的插件运行期标识。插件在一次出杆中途加载或尚未观察到 `castingOut` 时为 `null`。 |

该事件暴露较底层的客户端状态。FFXIVClientStructs 更新可能增加新状态，客户端必须允许未知名称。

### 4.7 `fishing.cast.started`

钓鱼状态进入 `FishingState.CastingOut` 时触发。它表示游戏已经接受 Cast 或 Mooch，并开始出杆流程，是外部咬钩计时器推荐采用的起点。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `previousState` | string | 进入 `castingOut` 前的 `FishingState` camelCase 名称。 |
| `state` | string | 当前固定为 `"castingOut"`。 |
| `territoryId` | integer | 触发时的 Territory ID。 |
| `castId` | integer | 本次出杆在当前插件运行期内的单调递增标识；插件重载后重置。 |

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
| `castId` | integer/null | 与本次咬钩关联的出杆标识；插件未观察到对应出杆时为 `null`。 |

当前事件不包含咬钩强度、鱼种或最终是否钓起。

### 4.9 `bridge.client.connected`

一个客户端成功通过认证并加入广播列表后触发。该事件会广播给所有客户端，包括刚连接的客户端。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `clientCount` | integer | 事件发布时的已连接客户端数量。 |

### 4.10 `bridge.test`

用户执行 `/apibridge test` 时触发，用于检查客户端连接和 JSON 解析。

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

### 4.13 `inventory.containers.changed`

当前角色可枚举的逻辑物品容器目录发生变化时发布。新增或移除雇员缓存、容器在 `live`、`cached`、`notLoaded` 之间切换，以及容器容量变化均属于目录变化。事件的 `data` 与 `inventory.containers` 成功结果相同，包含完整的新目录。

登出时，如果插件此前持有非空目录，会发布一次空目录。客户端也必须响应 `session.logout` 并清除角色作用域的内存快照。

### 4.14 `inventory.container.changed`

某个逻辑物品容器的可用性或内容发生变化时发布。登录后的首次扫描也会为每个可枚举容器发布一次。`data` 是 5.7 节定义的完整容器快照，而不是增量补丁。

同一容器的 `revision` 单调增加。客户端只有在新快照的 `revision` 不小于当前快照时才能覆盖现有内容。事件不提供历史重放；连接后仍应先调用 `inventory.containers`，并按需调用 `inventory.container` 建立基线。

### 4.15 `fishing.catch`

客户端确认普通钓鱼成功并准备显示 Catch 界面时触发。当前实现观察 `AgentCatch.UpdateCatch`，不通过背包差分或本地化聊天文本推断鱼获。该事件当前不覆盖叉鱼。

| `data` 字段 | 类型 | 含义 |
| --- | --- | --- |
| `castId` | integer/null | 与鱼获关联的出杆标识；插件未观察到对应出杆时为 `null`。 |
| `territoryId` | integer | 触发时的 Territory ID。 |
| `itemId` | integer | 规范化后的基础 Item Row ID。收藏品编码偏移不会保留在该值中。 |
| `quantity` | integer | 本次鱼获数量。 |
| `size` | integer | 游戏 Catch 界面使用的十分之一 ilm 尺寸值，例如 `446` 表示 44.6 ilm。 |
| `large` | boolean | 游戏是否把本次鱼获标记为大尺寸。该字段不等同于 HQ。 |
| `collectible` | boolean | 客户端 Item ID 编码是否标记本次鱼获为收藏品。 |
| `hq` | null | 当前客户端 UI 数据源不能可靠提供 HQ；保留为显式 `null`。 |
| `moochable` | boolean | 本次鱼获是否可用于以小钓大或以小钓大 II。 |
| `firstTime` | boolean | 游戏是否将其标记为首次捕获。 |
| `observation` | string | 当前固定为 `"clientUi"`，表示结果来自客户端已确认的 Catch 界面数据。 |

`fishing.catch` 表示游戏已经确认一次普通钓鱼鱼获，不保证该物品在事件发送后仍存在于背包。客户端应使用 `castId` 与 `fishing.cast.started`、`fishing.bite` 关联，并允许 `castId` 为 `null`。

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
| `container_not_found` | `inventory.container` 指定的容器不存在于当前角色目录中。 |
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

### 5.6 `inventory.containers`

返回当前角色可枚举的逻辑物品容器目录，不接受参数。逻辑容器统一覆盖实时 `InventoryManager` 容器和游戏 `ItemFinderModule` 本地缓存；收藏柜和投影台也按逻辑容器表示。

```json
{
  "id": "inventory-directory-1",
  "method": "inventory.containers",
  "params": {}
}
```

成功结果：

```json
{
  "id": "inventory-directory-1",
  "result": {
    "revision": 42,
    "containers": [
      {
        "containerId": "inventory:1",
        "kind": "inventory",
        "category": null,
        "ownerId": null,
        "index": 1,
        "availability": "live",
        "capacity": 35,
        "occupiedSlots": 18,
        "totalQuantity": 74,
        "revision": 42
      }
    ]
  }
}
```

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `revision` | integer | 当前角色本次登录期间的全局库存目录修订号。 |
| `containers` | object[] | 当前可枚举容器的完整列表，按 `containerId` 排序。 |
| `containerId` | string | 本次登录期间稳定的容器标识，用于 `inventory.container`。 |
| `kind` | string | 容器种类，见下表。 |
| `category` | string/null | 同类容器的细分类；当前用于兵装库部位。 |
| `ownerId` | string/null | 所属逻辑实体；当前仅用于雇员，值为本次登录期间有效的匿名 `retainer:N`。 |
| `index` | integer/null | 同类分页编号，例如背包第 1 页或鞍囊第 2 页。 |
| `availability` | string | `live`、`cached` 或 `notLoaded`。 |
| `capacity` | integer/null | 可确认的逻辑槽位容量；未知时为 `null`。 |
| `occupiedSlots` | integer | 当前快照中非空逻辑槽位数。 |
| `totalQuantity` | integer | 当前快照中所有条目的 `quantity` 总和。 |
| `revision` | integer | 该容器内容最后一次变化时的全局修订号。 |

`availability` 语义：

| 值 | 含义 |
| --- | --- |
| `live` | 数据来自当前已加载的客户端容器，随游戏内变化更新。 |
| `cached` | 数据来自游戏自己的 `ItemFinderModule` 角色本地缓存，可能是上次访问时的状态。 |
| `notLoaded` | 知道逻辑容器存在，但当前没有可报告的内容；不得解释为空容器。 |

当前 `kind`：

| `kind` | 含义 |
| --- | --- |
| `inventory` | 四页角色背包。 |
| `equipped` | 当前装备。 |
| `armoury` | 兵装库；`category` 为 `mainHand`、`offHand`、`head`、`body`、`hands`、`waist`、`legs`、`feet`、`earrings`、`necklace`、`bracelets`、`rings` 或 `soulCrystal`。 |
| `currency` | 客户端物品型货币容器。 |
| `crystals` | 水晶容器。 |
| `keyItems` | 任务关键道具容器。 |
| `saddlebag` | 普通陆行鸟鞍囊页。 |
| `premiumSaddlebag` | 高级陆行鸟鞍囊页。 |
| `retainerInventory` | 某名雇员的背包；缓存中合并为一个逻辑容器。 |
| `retainerEquipped` | 某名雇员的装备。 |
| `retainerMarket` | 当前访问雇员的出售栏；仅在实时加载时出现。 |
| `retainerCrystals` | 当前访问雇员的水晶；仅在实时加载时出现。 |
| `cabinet` | 收藏柜。 |
| `glamourDresser` | 投影台。 |

雇员 `ownerId` 和包含它的 `containerId` 是角色本次登录期间的匿名标识，登出后失效，不能持久化为跨登录身份。容器目录不暴露角色名、雇员名或底层服务器 Content ID。

未登录返回 `not_logged_in`；角色状态未加载完成返回 `not_ready`。

### 5.7 `inventory.container`

按 `containerId` 返回完整容器快照。

```json
{
  "id": "inventory-container-1",
  "method": "inventory.container",
  "params": { "containerId": "inventory:1" }
}
```

成功结果：

```json
{
  "id": "inventory-container-1",
  "result": {
    "container": {
      "containerId": "inventory:1",
      "kind": "inventory",
      "category": null,
      "ownerId": null,
      "index": 1,
      "availability": "live",
      "capacity": 35,
      "occupiedSlots": 2,
      "totalQuantity": 15,
      "revision": 42,
      "items": [
        { "slot": 0, "itemId": 41524, "quantity": 1, "hq": false },
        { "slot": 7, "itemId": 2, "quantity": 14, "hq": false }
      ]
    }
  }
}
```

容器对象包含 5.6 节描述符的全部字段，另有 `items`：

| 字段 | 类型 | 含义 |
| --- | --- | --- |
| `slot` | integer | 容器内逻辑槽位。实时容器对应游戏槽位；合并雇员缓存、收藏柜等特殊容器使用稳定的容器内逻辑编号。 |
| `itemId` | integer | 规范化后的基础 Item Row ID；HQ 编码不保留在 ID 中。 |
| `quantity` | integer | 该逻辑槽位中的数量，至少为 `1`。 |
| `hq` | boolean | 是否为 HQ 条目；不适用的特殊容器固定为 `false`。 |

`items` 按 `slot` 升序排列。`notLoaded` 快照的空 `items` 仅表示没有可报告数据，不表示玩家没有物品。请求不存在或已经失效的 `containerId` 返回 `container_not_found`。

## 6. 安全与只读边界

- 当前及计划中的 API 面向只读数据获取和事件通知。
- 默认监听 `127.0.0.1`；用户可显式配置局域网、公网或通配监听地址。
- Token 用于阻止本机其他网页或进程在不知道凭据时直接连接，但它不是用户身份系统。
- 非 loopback 监听仍使用明文 WebSocket 和相同的 Token 认证；部署者负责网络边界、防火墙和 Token 保密。
- 对角色名、聊天内容、好友、队伍成员等隐私数据的新增暴露，必须显式记录字段和隐私影响，不得作为无关事件的附带字段。

## 7. 版本与兼容性

- `protocolVersion` 是协议主版本。
- 同一主版本内可以增加新事件、新方法、可选字段或枚举值；客户端必须忽略未知字段、事件和枚举值。
- 删除或重命名事件/字段、改变字段类型或既有语义属于破坏性变更，需要提升协议主版本。
- 插件自身版本与协议版本相互独立。
- 每次修改协议可见行为时，必须在同一变更中同步本文。
