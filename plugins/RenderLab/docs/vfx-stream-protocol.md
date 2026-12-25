# RenderLab VFX 采集架构与紧凑二进制事件流协议规范（`RLVX` v1 + `pierCommit`/`pierDelta`）

本文档定义 `RenderLab`（P3-1）面向 `ffxiv-ue` 的 **地图常驻环境 VFX** 与 **实时动态 AVFX** 采集架构、实证安全门禁及 wire 协议规范。

设计原则：
1. **100% 只读、零 Hook、零崩溃风险**：不安装任何原生函数 Detour/Hook，不修改游戏内存。地图常驻 VFX 与世界 `VfxObject` 直接通过 `FFXIVClientStructs 15.0.4.2` 公开类型化结构采集；战斗/技能/状态 `VfxData` 与 `ApricotPool` 通过 `LiveVfx.cs` 的模块 SHA-256 + 7 段代码摘要门禁 + `ReadProcessMemory(-1, ...)` 只读遍历，遇到未知客户端版本自动安全降级为 `"unsupported-client"`（零未验证内存读取）。
2. **100% 向后兼容**：
   - 场景布局通道（`47163`）在 `pierCommit` / `pierDelta` 中以独立可选字段 `vfxItems` / `removedVfx` 增量同步地图常驻 `VfxLayoutInstance`（独立 `vfxLayoutIds` 键空间），旧版消费者忽略未知 JSON 字段即可；
   - 实时动态 VFX 走独立本地 TCP 通道（默认 `127.0.0.1:47167`）的紧凑二进制 `RLVX` v1 协议——**无消费者连接时 0 开销跳过**，不干扰原有 `47162`/`47163`/`47166` 通道。
3. **路径字典去重 + 固定对齐事件流 + 断连/背压自愈**：
   - `.avfx` 路径字符串按连接去重为 `uint32 path_id`（首次引用前在同帧头部下发 `PathDef`），高频事件记录固定 **96 字节、8 字节自然对齐、小端字节序（Little-Endian）**；
   - 断线重连、切图（`EpochReset`）或有界通道背压丢包后自动触发 `FullSnapshot`，完整重放当前所有活跃 VFX 的 `PathDef` + `Spawn` 基线，彻底避免孤儿句柄或未定义 `path_id`。

---

## 1. 端口分配与命令控制

| 通道 | 默认端口 | 推导规则（基础端口 `P`） | 协议 | 积压 / 重连策略 |
| --- | --- | --- | --- | --- |
| 状态通道 | `47162` | `P` | NDJSON | 容量 1 `DropOldest` |
| 场景通道 | `47163` | `P + 1` | NDJSON | `pierBegin`/`pierChunk`/`pierCommit` + `pierDelta`（含 `vfxItems`/`removedVfx`） |
| UE 设置 | `47164` | 独立配置 | NDJSON | 请求-响应 |
| 本地宿主 | `47165` | 独立配置 | HMAC TCP | 控制 |
| 人群姿态 | `47166` | `P <= 65531 ? P + 4 : 0` | `RLBD` v1 二进制 | `AppearanceBatch` 先行 + `PoseFrame` 容量 1 |
| **实时 VFX** | **`47167`** | `P <= 65530 ? P + 5 : 0`（超界禁用） | **`RLVX` v1 二进制** | 容量 16 `DropOldest` + 丢包自动置位 `FullSnapshot` 自愈 |

命令控制：
- `/renderlab vfx <16–512>`：运行时调整实时动态 VFX 活跃上限（默认 `256`）。

---

## 2. 实证数据源与版本门禁（`FFXIVClientStructs 15.0.4.2` + `ffxiv_dx11.exe 2026.11.25`）

### 2.1 地图常驻环境 VFX（`LayoutWorld` -> `InstanceType.Vfx`）
100% `FFXIVClientStructs 15.0.4.2` 类型化只读访问（任意 Dalamud 15.x 客户端均可用）：
- 结构体：`FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer.VfxLayoutInstance`（`Size = 0xB0`）
  - `+0x18` `ILayoutInstance.Identifier Id`（`Id.Type == InstanceType.Vfx` = `4`）
  - `+0x30` `Client.Graphics.Scene.VfxObject* GraphicsObject`
  - `+0x40` `Transform Transform`（`Translation` / `Rotation` / `Scale`，经 `GetTransformImpl()` 读取）
  - `+0x74..+0x8C` `FadeNearStart`、`FadeNearEnd`、`FadeFarStart`、`FadeFarEnd`、`ZCorrect`、`SoftParticleFadeRange`
  - `+0x90` `ByteColor Color`（`R/G/B/A`）；当 `GraphicsObject != null` 时优先取实时线性 `GraphicsObject->Color`（`+0x260` `Vector4`）
  - `+0x9E` `short TriggerIndex`
  - 路径：`GetPrimaryPath()`（回退至 `GraphicsObject->VfxResourceInstance->VfxResourceObject->ApricotResourceHandle->FileName`），严格校验 `.avfx` 后缀
  - 显隐：`item->IsActive && (GraphicsObject == null || GraphicsObject->IsVisible)`
- 同时记录所有 `VfxLayoutInstance->GraphicsObject` 指针至 `layoutVfxObjects` 集合，使实时 `RLVX` 通道自动跳过常驻布局 VFX，防止 UE 端重复生成。

### 2.2 实时世界 `VfxObject`（`World::Instance()` 场景图）
100% `FFXIVClientStructs 15.0.4.2` 类型化只读遍历（未知客户端版本仍可用）：
- 实证依据：`VfxObject::Create`（`0x140798380`）分配 `0x390` 字节并调用 `World::AddChild(World::Instance(), vfxObj)`（`0x14041D8A0`）。
- 结构体：`FFXIVClientStructs.FFXIV.Client.Graphics.Scene.VfxObject`（`Size = 0x390`，继承 `DrawObject` -> `Object`）：
  - `+0x50` `Position`、`+0x60` `Rotation`、`+0x70` `Scale`、`+0x88` `Flags`（`IsVisible`）
  - `+0x128`/`+0x130` `ActorCaster`/`ActorTarget`，`+0x1B8`/`+0x1C0` `StaticCaster`/`StaticTarget`
  - `+0x248` `SomeFlags`（`bit 6 = 0x40` 由 `VfxObject::FadeOut` `0x14045CA20` 置位）
  - `+0x250` `Speed`、`+0x258` `FadeOutFrames`、`+0x260` `Vector4 Color`
  - `+0x2A0` `VfxResourceInstance*` -> `+0x08` `VfxResourceObject*` -> `+0x18` `ApricotResourceHandle*` -> `+0x48` `StdString FileName`

### 2.3 实时角色/战斗/技能/状态 `VfxData` + `ApricotPool`（`LiveVfx.cs` 版本验证只读遍历）
针对 `ffxiv_dx11.exe` `2026.11.25.0000.0000`（PE SHA-256 `15A24E8E26491B0CD0CB210897B8CC3540B786CF9D982E4102F6681FEFDB3FB4`）：
- 全局符号（全部经 7 段 `.text` 指令块 SHA-256 + RIP 目标核验）：
  - `RVA 0x2A97740`：`std::set<VfxData*>::_Myhead`（由 `VfxData::Ctor` `0x140390880` 插入、`VfxData::Dtor` `0x14040B520` 删除）
  - `RVA 0x2A97748`：`std::set<VfxData*>::_Mysize`（遍历前后双读比对，若变更按 `"unstable"` 整帧丢弃，防止并发撕裂）
  - `RVA 0x2A98C98`：`ApricotPool*`（槽位表起点 `base + 0x2000`，最多 `2048` 槽，步长 `0x88` 字节）
- 实证字段布局（全部经 `ReadProcessMemory(-1, ...)` 只读访问，附规范指针与对齐校验）：
  - `VfxData`（`0x1E0` 字节）：
    - `+0x10..+0x4F`：`VfxParams` 初始 4×4 矩阵
    - `+0x58`：`int CasterObjectIndex`；`+0x128`：`ulong CasterGameObjectId`（由 `0x14038B540` 写入）
    - `+0xE0`：`ushort TargetCount`；`+0x60`：`int TargetObjectIndex[0]`；`+0x130`：`ulong TargetGameObjectId[0]`（由 `0x14038B5A0` 写入）
    - `+0x1B8`：`VfxResourceInstance*`
  - `VfxResourceInstance`（`0xD0` 字节，由 `0x14038E290` 初始化、`0x14038F940` 写色）：
    - `+0x08`：`VfxResourceObject*` -> `+0x18` `ApricotResourceHandle*` -> `+0x48` `StdString FileName`（支持 MSVC SSO `< 16` 内联与 `>= 16` 堆指针）
    - `+0x20..+0x5F`：4×4 矩阵（回退变换）
    - `+0x60`：`uint64 ApricotHandle`（高 32 位为槽位索引 `0..2047`，低 32 位为单调代数 `generation`，消除指针复用 ABA 冲突）
    - `+0x70`：`float Speed`；`+0x90..+0x98`：`Vector3 Scale`；`+0xA0..+0xAC`：`Vector4 Color`（RGBA）；`+0xC4`：`byte Flags`
  - `ApricotPool` 活跃槽位（`base + 0x2000 + slot * 0x88`）：
    - `+0x00..+0x2C`：实时世界空间 **3×4 行主序变换矩阵**（12 个 `float32`：Row0/Row1/Row2 为带缩放基底，Row3 为世界坐标 XYZ，由 `Apricot::SetTransform` `0x140379610` 写入）
    - `+0x30`：`Apricot::Instance*`
    - `+0x56`：`ushort Flags`（`bit 1 = 0x2` 淡出/触发停止）
    - `+0x58`：`ushort State`（`3` = 已结束死亡，`4` = 淡出/收尾）
    - `+0x60`：`uint32 Generation`（必须与 `low32(ApricotHandle)` 严格匹配）
- 当某个角色挂点 `VfxData` 的局部矩阵尚未显式平移（仍为单位矩阵）且 `casterEntityId != 0` 时，自动从 `IObjectTable` 回填施法者实时世界坐标并置位 `UsesCasterFallbackPos` 标志，供 UE 侧直接挂接到对应骨骼/Actor。

---

## 3. 场景通道布局 VFX JSON 扩展（`47163`）

在既有 `pierCommit`（全量基线）与 `pierDelta`（增量 diff）消息中新增独立可选字段：
- `pierCommit` 新增：`vfxItems: VfxLayoutItem[]`（上限 `512`，按 `id` 升序）
- `pierDelta` 新增：`vfxItems: VfxLayoutItem[]`（仅新增或属性变更项，64 项/片）、`removedVfx: int[]`（已移除 ID，128 项/片）

单条 `VfxLayoutItem` 结构：
```json
{
  "id": 1,
  "path": "bg/ffxiv/sea_s1/twn/s1t1/vfx/eff/s1t1_torch_a.avfx",
  "position": [12.5, 4.2, -31.0],
  "rotation": [0.0, 0.7071068, 0.0, 0.7071068],
  "scale": [1.0, 1.0, 1.0],
  "color": [1.0, 0.85, 0.6, 1.0],
  "visible": true,
  "fadeNearStart": 0.5,
  "fadeNearEnd": 2.0,
  "fadeFarStart": 60.0,
  "fadeFarEnd": 80.0,
  "softParticleFadeRange": 0.25,
  "triggerIndex": 1
}
```
注：`fadeNearStart`/`fadeNearEnd`/`fadeFarStart`/`fadeFarEnd`/`softParticleFadeRange`/`triggerIndex` 在值为 `0`/未设置时省略（`WhenWritingNull`）；`visible` 变化（如昼夜灯笼开关）或 `color` 变化会立即触发 `pierDelta` 更新。

---

## 4. `RLVX` v1 二进制协议规范（默认 `127.0.0.1:47167`，Little-Endian）

每帧结构：`[VfxFrameHeader (40B)] [PathDef 0 .. P-1 (8B 对齐)] [VfxEventRecord 0 .. E-1 (96B × E)]`

### 4.1 公共帧头 `VfxFrameHeader`（固定 40 字节，8 字节对齐）

| 偏移 | 大小 | 类型 | 字段名 | 说明 |
| --- | --- | --- | --- | --- |
| `+0` | 4 | `uint32` | `magic` | 固定 ASCII `"RLVX"`（LE `0x58564C52`） |
| `+4` | 2 | `uint16` | `version` | 协议版本号，当前为 `1` |
| `+6` | 2 | `uint16` | `flags` | `VfxFrameFlags` 位标志（见下） |
| `+8` | 8 | `uint64` | `frame_seq` | 严格递增包序号 |
| `+16` | 8 | `int64` | `timestamp_ms` | 采集时刻 UTC Unix 毫秒 |
| `+24` | 4 | `uint32` | `scene_epoch` | 与 `47162`/`47163` 同步的地图纪元号 |
| `+28` | 2 | `uint16` | `territory_id` | 当前区域 ID（`0` 表示切图/登出） |
| `+30` | 2 | `uint16` | `path_def_count` | 紧随帧头的路径字典条目数（`0..512`） |
| `+32` | 2 | `uint16` | `event_count` | 紧随路径字典的事件记录数（`0..1024`） |
| `+34` | 2 | `uint16` | `active_count` | 发送端当前追踪的活跃 VFX 总数（诊断用） |
| `+36` | 4 | `uint32` | `payload_bytes` | 帧头之后的载荷总字节数（硬上限 `2 MiB`） |

`VfxFrameFlags` 位定义：
- `bit 0`（`0x0001`）`FullSnapshot`：全量基线帧（重连/背压自愈），接收端应先清空旧的活跃实例表与路径表，再按本帧 `PathDef` + `Spawn` 重建。
- `bit 1`（`0x0002`）`EpochReset`：切图或新区域首包，接收端清空所有状态。
- `bit 2`（`0x0004`）`HasPathDefs`：`path_def_count > 0`。
- `bit 3`（`0x0008`）`HasEvents`：`event_count > 0`。

### 4.2 路径字典条目 `VfxPathDef`（8 字节对齐）

| 偏移 | 大小 | 类型 | 字段名 | 说明 |
| --- | --- | --- | --- | --- |
| `+0` | 4 | `uint32` | `path_id` | 非零递增路径 ID（同连接内唯一） |
| `+4` | 2 | `uint16` | `utf8_len` | UTF-8 路径字节长度（`1..256`） |
| `+6` | 2 | `uint16` | `reserved` | 固定为 `0` |
| `+8` | `Align8(utf8_len)` | `uint8[]` | `path_utf8` + 零填充 | UTF-8 `.avfx` 路径，尾部补 `0..7` 字节 `0x00` 对齐到 8 字节边界 |

### 4.3 事件记录 `VfxEventRecord`（固定 96 字节，8 字节对齐）

| 偏移 | 大小 | 类型 | 字段名 | 说明 |
| --- | --- | --- | --- | --- |
| `+0` | 8 | `uint64` | `vfx_id` | 全局唯一句柄（高 2 位源域标签 + `ApricotHandle` 槽位与代数，防 ABA 碰撞） |
| `+8` | 8 | `uint64` | `caster_entity_id` | 施法者/挂载主体 `GameObjectId`（无则为 `0`） |
| `+16` | 8 | `uint64` | `target_entity_id` | 目标 `GameObjectId`（无则为 `0`） |
| `+24` | 4 | `uint32` | `path_id` | 引用 `VfxPathDef.path_id`（`Remove` 允许非零或 `0`，其余事件必非 `0`） |
| `+28` | 1 | `uint8` | `event_kind` | `1=Spawn`, `2=Update`, `3=FadeOut`, `4=Remove` |
| `+29` | 1 | `uint8` | `source_kind` | `0=Unknown`, `1=WorldStatic`, `2=ActorData`, `3=Layout` |
| `+30` | 2 | `uint16` | `flags` | `VfxInstanceFlags`（见下） |
| `+32` | 12 | `float[3]` | `world_pos` | FFXIV 世界坐标 `[X, Y, Z]`（米） |
| `+44` | 16 | `float[4]` | `world_rot` | 单位四元数 `[X, Y, Z, W]` |
| `+60` | 12 | `float[3]` | `scale` | 缩放 `[SX, SY, SZ]`（限幅 `[0.001, 1000]`） |
| `+72` | 16 | `float[4]` | `color_tint` | RGBA 染色与透明度（默认 `[1, 1, 1, 1]`） |
| `+88` | 4 | `float32` | `speed` | 播放倍率（默认 `1.0`） |
| `+92` | 4 | `float32` | `elapsed_sec` | 自首次发现以来的单调已播放秒数 |

`VfxInstanceFlags` 位定义：
- `bit 0`（`0x0001`）`IsVisible`
- `bit 1`（`0x0002`）`IsFadingOut`
- `bit 2`（`0x0004`）`HasCaster`
- `bit 3`（`0x0008`）`HasTarget`
- `bit 4`（`0x0010`）`HasColorTint`（RGBA 偏离 `[1, 1, 1, 1]`）
- `bit 5`（`0x0020`）`UsesCasterFallbackPos`（坐标来自施法者实时位置回退）

---

## 5. `LiveVfxTracker` 调度与淘汰策略

1. **单帧去重**：同 `vfx_id` 多源命中时，优先保留 `ActorData` 与含施法者/目标/显式变换的记录。
2. **距离优先裁剪（默认上限 `256`）**：
   - 进入距离 `<= 80 m`，退出迟滞 `> 85 m`；
   - 本地玩家作为施法者或目标时距离得分乘 `0.50`（最高优先，免受远景裁剪）；
   - 已追踪活跃实例得分乘 `0.90` 防止边界抖动；正在淡出实例加 `2.0 m` 偏置。
3. **增量更新与孤儿回收**：
   - 位置变化 `> 5 mm`、旋转 `|dot| < 0.9999`、缩放/颜色/倍率变化 `> 0.005`、标志/归属变更或心跳间隔（`0.25 s`）到达时发 `Update`；
   - `IsFadingOut` 首次由 `false -> true` 时发 `FadeOut`；
   - 权威扫描缺失或被上限裁剪时立即发 `Remove`；若某源单帧发生撕裂读（`unstable`），保留该源实例最长 `OrphanTimeoutSec`（默认 `0.75 s`），超时自动作为孤儿淘汰并发 `Remove`。

---

## 6. C++20 / UE（`ffxiv-ue` P3-1）零拷贝解码参考

```cpp
#pragma once
#include <cstdint>
#include <cstring>
#include <cmath>
#include <string>
#include <unordered_map>
#include <vector>

namespace RenderLabVfx
{
    static constexpr uint32_t kMagic = 0x58564C52u; // "RLVX"
    static constexpr uint16_t kVersion = 1;
    static constexpr uint16_t kDefaultPort = 47167;
    static constexpr uint32_t kMaxPayloadBytes = 2u * 1024u * 1024u;

    enum class EventKind : uint8_t { Spawn = 1, Update = 2, FadeOut = 3, Remove = 4 };
    enum class SourceKind : uint8_t { Unknown = 0, WorldStatic = 1, ActorData = 2, Layout = 3 };

    enum FrameFlags : uint16_t
    {
        FlagFullSnapshot = 1u << 0,
        FlagEpochReset   = 1u << 1,
        FlagHasPathDefs  = 1u << 2,
        FlagHasEvents    = 1u << 3,
    };

    enum InstanceFlags : uint16_t
    {
        InstVisible               = 1u << 0,
        InstFadingOut             = 1u << 1,
        InstHasCaster             = 1u << 2,
        InstHasTarget             = 1u << 3,
        InstHasColorTint          = 1u << 4,
        InstUsesCasterFallbackPos = 1u << 5,
    };

    struct FrameHeader
    {
        uint32_t magic;
        uint16_t version;
        uint16_t flags;
        uint64_t frame_seq;
        int64_t  timestamp_ms;
        uint32_t scene_epoch;
        uint16_t territory_id;
        uint16_t path_def_count;
        uint16_t event_count;
        uint16_t active_count;
        uint32_t payload_bytes;
    };
    static_assert(sizeof(FrameHeader) == 40, "VfxFrameHeader must be 40 bytes");

    struct PathDefHeader
    {
        uint32_t path_id;
        uint16_t utf8_len;
        uint16_t reserved;
    };
    static_assert(sizeof(PathDefHeader) == 8, "PathDefHeader must be 8 bytes");

    struct EventRecord
    {
        uint64_t vfx_id;
        uint64_t caster_entity_id;
        uint64_t target_entity_id;
        uint32_t path_id;
        uint8_t  event_kind;
        uint8_t  source_kind;
        uint16_t flags;
        float    world_pos[3];
        float    world_rot[4];
        float    scale[3];
        float    color_tint[4];
        float    speed;
        float    elapsed_sec;
    };
    static_assert(sizeof(EventRecord) == 96, "VfxEventRecord must be 96 bytes");

    inline size_t Align8(size_t n) { return (n + 7u) & ~7u; }

    inline bool DecodeFrame(
        const uint8_t* data,
        size_t size,
        FrameHeader& outHeader,
        std::unordered_map<uint32_t, std::string>& pathTable,
        std::vector<EventRecord>& outEvents)
    {
        outEvents.clear();
        if (size < sizeof(FrameHeader)) return false;
        std::memcpy(&outHeader, data, sizeof(FrameHeader));
        if (outHeader.magic != kMagic || outHeader.version != kVersion) return false;
        if (outHeader.payload_bytes > kMaxPayloadBytes) return false;
        if (size != sizeof(FrameHeader) + outHeader.payload_bytes) return false;

        if ((outHeader.flags & (FlagFullSnapshot | FlagEpochReset)) != 0)
            pathTable.clear();

        size_t cursor = sizeof(FrameHeader);
        const size_t end = size;
        for (uint16_t i = 0; i < outHeader.path_def_count; ++i)
        {
            if (end - cursor < sizeof(PathDefHeader)) return false;
            PathDefHeader ph{};
            std::memcpy(&ph, data + cursor, sizeof(PathDefHeader));
            if (ph.path_id == 0 || ph.utf8_len == 0 || ph.utf8_len > 256 || ph.reserved != 0)
                return false;
            const size_t entryBytes = sizeof(PathDefHeader) + Align8(ph.utf8_len);
            if (end - cursor < entryBytes) return false;
            pathTable[ph.path_id].assign(
                reinterpret_cast<const char*>(data + cursor + sizeof(PathDefHeader)),
                ph.utf8_len);
            cursor += entryBytes;
        }

        const size_t evBytes = static_cast<size_t>(outHeader.event_count) * sizeof(EventRecord);
        if (end - cursor != evBytes) return false;

        outEvents.resize(outHeader.event_count);
        if (evBytes > 0)
            std::memcpy(outEvents.data(), data + cursor, evBytes);
        return true;
    }
}
```

### 下游 `ffxiv-ue` P3-1 对接指引
1. **常驻环境 VFX（`47163`）**：在 `XivBridge` 场景通道解析 `pierCommit.vfxItems` 及 `pierDelta.vfxItems` / `pierDelta.removedVfx`，按 `id` 管理常驻 AVFX 实例（坐标转换沿用 `PierItem` 既有 FFXIV->UE 规则：`X_ue = X_ff * 100`, `Y_ue = Z_ff * 100`, `Z_ue = Y_ff * 100`）；`visible == false` 时暂停发射并自然淡出，收到 `removedVfx` 时销毁。
2. **实时动态 AVFX（`47167`）**：在 `XivBridge` 监听 `127.0.0.1:47167`，按 `FrameHeader.payload_bytes` 读满完整帧，调用 `DecodeFrame`：
   - 遇到 `FlagFullSnapshot` 或 `FlagEpochReset` 时先回收本地 `TMap<uint64, ActiveVfx>`，再用本帧 `Spawn` 重建；
   - `Spawn`：用 `pathTable[ev.path_id]` 经 `icexiv-data` AVFX 解码器/Niagara 资产池实例化，设置世界变换、`color_tint`、`speed` 并快进至 `elapsed_sec`；
   - `Update`：平滑更新位置/旋转/缩放/颜色/速度（若置位 `InstUsesCasterFallbackPos` 且 `caster_entity_id != 0`，可直接跟随已同步的 Crowd/Actor 对应位置或挂点）；
   - `FadeOut`：触发 AVFX/Niagara 停止发射器（保留存量粒子自然消散）；
   - `Remove`：回收实例归还对象池。
