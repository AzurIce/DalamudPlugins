# icexiv-market-uploader

Dalamud API 15 的市场观测上报插件：被动观察游戏市场板事件，把一次完整查询的
**挂单快照 + 最近成交窗口**上报到自建 `icexiv-market` 服务器。

## 行为

- 只观察玩家正常点开物品时的挂单分页、近期成交以及查询开始包；不主动搜索市场，
  不修改游戏数据，不影响 Dalamud 自带的 Universalis 上传。
- 收齐并校验完整观测后，组装成 `POST /v1/observations/item` 的 JSON 并发送：
  - `world_id`（当前服务器 ID）、`item_id`；
  - `listings`（挂单 ID 字符串、单价、数量、HQ、人偶标记、雇员信息、染色、5 槽
    `materia_raw`）；
  - `history`（成交时间、单价、数量、HQ、人偶标记、买家名）。
- 服务端负责丢弃人偶单、幂等追加成交和刷新统计；客户端不改写这些规则。
- 上报在独立的有界队列/后台任务中进行，不阻塞游戏事件回调；网络失败只记日志和
  计数。默认服务器地址 `http://127.0.0.1:8080`。

## 命令

`/icexivmarketuploader` 或短命令 `/imupl`：

- `status`（默认）：显示采集/上报开关、服务器地址、计数器与 Hook 状态。
- `on` / `off`：启用或暂停采集（清理待处理观测）。
- `upload on` / `upload off`：只控制 HTTP 上报（仍可保留本地日志）。
- `url <地址>`：设置服务器地址，例如 `url http://127.0.0.1:8080`。
- `raw on/off`、`reports on/off`：控制原始事件与组装后 JSON 的日志输出。

配置保存在插件配置中。日志可能包含角色/雇员/买家姓名等，请不要未经脱敏分享。

## 构建

```text
dotnet build plugins/IcexivMarketUploader/IcexivMarketUploader.csproj --configuration Debug
```

在 Dalamud 开发插件列表添加入口 DLL：`plugins/IcexivMarketUploader/bin/Debug/IcexivMarketUploader.dll`
（或通过解决方案的 `Debug|x64` 构建）。
