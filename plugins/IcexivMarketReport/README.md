# icexiv-market-report

Dalamud API 15 的本地市场数据诊断插件。只在客户端正常查询、购买和查看税率时
被动观察事件；不主动搜索市场，不发送 HTTP 请求，不包含 API key，不修改游戏
数据，也不修改 Dalamud 自带的 Universalis 上传设置。

## 日志

在 `/xllog` 中筛选 `IcexivMarketReport`，或在 Dalamud 日志文件中搜索以下前缀。
原始事件和完整待上报数据默认使用 Information 级别，异常配对使用 Warning。

- `[raw]`：收到事件时立即复制的原始字段，包含观察时间、当前服务器与上传者
  标识。挂单/成交为 Dalamud 解码后的数据，不是网卡 TCP 原包；查询开始还记录
  原始 8 字节十六进制头（状态码与预期挂单数）。
- `[report]`：完成组装后原本应交给上传器的 JSON，附种类、POST 路径、观察时间
  和挂单请求 ID。仅输出日志，不执行该请求。路径中的 `{apiKey}` 是字面占位符。
- `[assembly]`：残缺、超时、重复、混杂或无法安全配对的数据为何被舍弃。

日志包含角色 ContentId、雇员/挂单 ID、买家和雇员姓名，**不要未经脱敏公开分享**。
插件开关仅控制本插件的采集；要关闭 Universalis 上报，需单独修改 Dalamud 设置。

## 收集范围

- 挂单：公开 `IMarketBoard.OfferingsReceived` 分包事件。
- 近期成交：`HistoryReceived`，最多 20 条。
- 购买请求与确认：`PurchaseRequested`、`ItemPurchased`；成功匹配后输出删除
  挂单的待上报数据，不凭空新增成交。
- 税率：`TaxRatesReceived`，保留原始 Category、ValidUntil 和 8 城税率，输出
  `marketTaxRates` 待上报对象。
- 查询开始：通过 FFXIVClientStructs 提供的
  `HandleMarketBoardItemRequestStartPacket` 地址安装只读 Hook，只读取已核对的
  前 8 字节，不维护或猜测游戏 opcode；无论采集成功与否都继续游戏原函数。

查询开始后，必须收到预期数量的挂单和同物品的成交历史才能生成市场报告。
支持挂单/成交任一先到，以及 0 挂单、0 成交。还校验服务器/上传者、物品 ID、
挂单分包 RequestId、重复挂单和数量上限。空挂单报告仅在明确的 0 条查询完成后
生成，不能把缺包当作空市场。

无法配对、10 秒未收齐、重叠请求、队列丢包或事件复制失败时，取消相应组装并
冷却 10 秒。对快速重叠查询宁可保留 raw 日志而不生成报告。开始回包本身没有
可与所有响应完全关联的 ID，不能将本插件视作有严格全局序号的市场事件日志。
查询开始 Hook 不可用时仍记录其他原始事件，但不生成完整市场报告。

事件回调只复制数据，JSON 序列化和组装在单独工作线程执行。队列限制为 128 个
事件；最多接受 1000 条预期挂单，不保留长期历史。关闭采集、角色/服务器变化及
卸载时清理待配对状态，卸载时解除事件与 Hook 并停止工作线程。

## 字段说明

上报 JSON 使用 Universalis 的主要字段命名：`worldID`、`itemID`、`uploaderID`、
`listings`、`entries`。大整数标识在待上报对象中转换为字符串；成交时间为 Unix 秒。
`lastReviewTime` 填本次查询观察时间，不声称是真实上架时间。原始数据保留两种染色，
兼容字段 `stainID` 使用 `(Stain2Id << 8) | Stain1Id`。无法取得真实制作人姓名时不
伪造该字段；若运行时不提供雇员所有者 ID，则省略 `sellerID`。

## 命令

使用 `/icexivmarketreport` 或短命令 `/imreport`：

- `status`（默认）：显示采集开关、Hook 状态、事件/报告/丢包计数。
- `on` / `off`：启用或暂停本插件采集，清理待处理观察。
- `raw on` / `raw off`：控制原始事件日志。
- `reports on` / `reports off`：控制待上报 JSON 日志。

开关保存在插件配置中。不需要配置服务器地址或凭据。

## 本地开发与验证

```text
dotnet build plugins/IcexivMarketReport/IcexivMarketReport.csproj --configuration Debug
dotnet run --project tests/IcexivMarketReport.Tests --configuration Release --property:Platform=x64
```

在 Dalamud 开发插件列表添加本机 Debug 产物的完整路径：
`plugins/IcexivMarketReport/bin/Debug/IcexivMarketReport.dll`。
若通过解决方案的 `Debug|x64` 构建，则产物位于 `bin/x64/Debug/`。

游戏内依次验证物品查询、空挂单、连续切换查询、购买成功/失败、税率查询、关闭
采集以及卸载重载。每个收到的事件应有 raw 日志；完整查询应只有一份 market 报告，
失败或残缺观察不应有删除/覆盖报告。编译和纯逻辑回归测试不能替代客户端 Hook 实测。

## 源码参考

上报字段与事件来源对照 Dalamud 上游 `43b34118` 的
[NetworkHandlers](https://github.com/goatcorp/Dalamud/blob/43b34118bcf7213e575ec39517d033191b1acf17/Dalamud/Game/Marketboard/Network/Internal/NetworkHandlers.cs)、
[IMarketBoard](https://github.com/goatcorp/Dalamud/blob/43b34118bcf7213e575ec39517d033191b1acf17/Dalamud/Plugin/Services/IMarketBoard.cs)
和 UniversalisMarketBoardUploader。本插件不复制上游凭据，不依赖内部上传器。
