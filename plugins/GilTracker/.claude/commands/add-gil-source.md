# Add Gil Source from Log

分析用户提供的 GilTracker 日志，实现新的金币来源检测器。

## 日志格式说明

日志包含两类信息：

**库存变化（Debug）：**
```
[GilTracker] raw: event=Changed container=Currency itemId=1 qty=2356560->2356497
[GilTracker] raw: event=Added container=Inventory3 itemId=27298 qty=1
```

**Addon 开关（Debug）：**
```
[GilTracker] addon opened: ItemSearchResult
[GilTracker] addon closed: ItemSearchResult
```

**金币记录（Info）：**
```
[GilTracker] delta=-63 total=2356497 source=未知
```

## 分析步骤

1. 找出金币变化前后出现的 addon opened/closed 事件
2. 找出同批次的其他库存变化（container 不是 Currency 的）
3. 判断来源类型：
   - 同批次有其他 container 变化 → 跨容器来源（如雇员）
   - addon 打开期间金币减少 → 消费类（市场板、传送、修理等）
   - addon 关闭后短时间内金币增加 → 收入类（任务、副本奖励等）
4. **宁漏判不误判**：只在确定时才标记，不确定留空

## 实现规范

参考现有实现：
- `SamplePlugin/Sources/RetainerSource.cs` — 跨容器批次检测
- `SamplePlugin/Sources/MarketBoardSource.cs` — addon 打开期间检测
- `SamplePlugin/Sources/QuestSource.cs` — addon 关闭后时间窗口检测

新来源文件放在 `SamplePlugin/Sources/` 目录，命名为 `XxxSource.cs`。

实现后在 `Plugin.cs` 的构造函数里注册：
```csharp
SourceManager.Register(new XxxSource(AddonLifecycle));
```

然后编译验证：`just build`

## 用户输入

请分析以下日志并实现对应的来源检测器：

$ARGUMENTS
