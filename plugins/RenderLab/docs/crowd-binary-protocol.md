# RenderLab 紧凑二进制人群姿态协议规范（`RLBD` v1）

本文档定义 `RenderLab`（P2-2）面向 `ffxiv-ue`（P2-1 GPU 蒙皮与主城 50 人级人群渲染）的紧凑二进制角色姿态与外观同步协议。

设计原则：
1. **100% 向后兼容**：当二进制通道（默认 TCP `127.0.0.1:47166`）无消费者连接时，零 CPU / 零 GC 跳过人群采集，原有状态通道（`47162` JSON，4 人兼容模式）照常运行，不破坏既有 `Fiendwater` / Wave 2 实例。
2. **外观与骨骼彻底分离**：低频外观元数据（装备模型、材质、双染 `Stain0`/`Stain1`、眼镜、定制调色板/色彩、头盔 `/visor` 状态、有序骨骼名表）按 `uint64 appearance_hash` 去重，仅首次出现或变更时发送 `AppearanceBatch`；高频 `PoseFrame` 仅传紧凑二进制骨骼 3×4 变换矩阵（**48 字节/骨**，无骨骼名字符串、无 Base64、无 JSON）。
3. **固定对齐、小端字节序（Little-Endian）、零填充**：全部固定头按 8 字节自然对齐，C++ 侧可直接 `static_assert` 与零拷贝解析。
4. **单槽覆写不积压 + 有序外观前置**：TCP 发送线程严格先排空 `AppearanceBatch` 队列，再发最新一帧 `PoseFrame`（容量 1 `DropOldest`，使用 `ArrayPool<byte>` 零泄漏复用）。

---

## 1. 传输通道与端口分配

| 通道 | 默认端口 | 推导规则（自定义基础端口 `P`） | 协议 | 积压策略 |
| --- | --- | --- | --- | --- |
| 状态通道 | `47162` | `P` | NDJSON | 容量 1 `DropOldest`（47166 在线时 `actors: []`） |
| 场景通道 | `47163` | `P + 1` | NDJSON | 全量基线 + `pierDelta` |
| UE 设置 | `47164` | 独立配置 | NDJSON | 请求-响应 |
| 本地宿主 | `47165` | 独立配置 | HMAC TCP | 控制 |
| **人群姿态** | **`47166`** | `P <= 65531 ? P + 4 : 0`（禁用） | **`RLBD` v1 二进制** | `AppearanceBatch` 先行 + `PoseFrame` 容量 1 `DropOldest` |

命令控制：
- `/renderlab crowd <1–256>`：调整人群主实体采集上限（默认 `50`）。
- `/renderlab wrinkles on|off|lr|sym`（亦支持 `/renderlab crowd wrinkles on|off|lr|sym`）：门控开启/关闭 `RLBD v1` 尾部表情皱纹扩展块（**默认 `off`**，确保与未升级的旧版 `XivBridge` `CrowdProtocol.h:266 TrailingBytes` 断言 100% 逐字节兼容；`on`/`lr` = 完整 `6×[R,L]` 24 B/人，`sym` = 紧凑 6 路对称 12 B/人）。
- 断线重连或切图（`scene_epoch` 变更）自动清空已发送 `appearance_hash` 表，首包携带 `EpochReset` 标志并下发全量外观基线。

---

## 2. 实体覆盖范围与 `FFXIVClientStructs 15.0.4.2` 类型化数据源

全部采集运行在框架线程只读路径，仅访问 `FFXIVClientStructs 15.0.4.2` / `Dalamud` 公开类型化字段（无裸偏移、无钩子、不调用原生物理/加载虚函数）：

| 类别 | `CrowdEntityKind` | 来源 | 说明 |
| --- | --- | --- | --- |
| 本地玩家 | `LocalPlayer = 1` | `IObjectTable.LocalPlayer` | 永不丢弃，恒定 `Near`（60Hz+） |
| 其他玩家 | `Player = 2` | `ObjectKind.Pc` | 受距离分频与 `MaxBodies` 调度 |
| 战斗 NPC | `BattleNpc = 3` | `ObjectKind.BattleNpc` | 含怪物、木桩、战斗伙伴 |
| 事件 NPC | `EventNpc = 4` | `ObjectKind.EventNpc` | 主城大量站街/任务/商店 NPC |
| 坐骑 | `Mount = 5` | `ObjectKind.Mount` / `FollowMount` / `Character.Mount.MountObject` | 通过 `DrawObject*` 去重 |
| 宠物 | `Companion = 6` | `ObjectKind.Companion` | 含主人 `owner_entity_id` |
| 武器 | `Weapon = 7` | `Character.DrawData.WeaponData[0..2]`（`!IsHidden`） | 随所属角色挂载，不占用主上限 |
| 时尚配饰 | `Ornament = 8` | `ObjectKind.Ornament` / `Character.OrnamentData.OrnamentObject` | 雨伞/翅膀等，通过 `DrawObject*` 去重 |
| 雇员/人偶 | `Retainer = 9` | `ObjectKind.Retainer` | 住宅区/市场雇员与模特 |

**合成附属体 `entity_id` 规则**（武器/挂载坐骑/挂载配饰）：
- 真实 `IGameObject.GameObjectId` 最高位（bit 63）恒为 `0`；
- 附属体 ID 确定性派生：`entity_id = (1ULL << 63) | (uint64(slotTag) << 56) | (ownerEntityId & 0x00FFFFFFFFFFFFFFULL)`：
  - `slotTag = 1`：主手武器（`WeaponData[0]`）
  - `slotTag = 2`：副手武器（`WeaponData[1]`）
  - `slotTag = 3`：系统武器槽（`WeaponData[2]`）
  - `slotTag = 4`：挂载坐骑（`Mount.MountObject`）
  - `slotTag = 5`：挂载配饰（`OrnamentData.OrnamentObject`）
- 所属角色离场或收刀/下坐骑时，对应附属体 ID 立即进入 `removed_entity_ids`。

---

## 3. 距离分频调度规则（`CrowdScheduler`）

带迟滞防抖动的 3 档距离分频（均以 `LocalPlayer` 世界坐标为原点，主实体默认上限 `50`）：

| 档位 | `CrowdTier` | 进入距离 | 退出距离（迟滞） | 采样步长 | 60fps 有效频率 | 交错策略 |
| --- | --- | --- | --- | --- | --- | --- |
| 近景 | `Near = 0` | `<= 15 m`（或 `LocalPlayer`） | `> 17 m` | 每帧（`1`） | **60 Hz** | 全量每帧 |
| 中景 | `Mid = 1` | `<= 35 m` | `> 38 m` | 隔帧（`2`） | **30 Hz** | 轮询分配相位 `0/1`，均摊 50%/帧 |
| 远景 | `Far = 2` | `<= 70 m` | `> 74 m`（剔除） | 每 4 帧（`4`） | **15 Hz** | 轮询分配相位 `0..3`，均摊 25%/帧 |

优先级排序：
1. `LocalPlayer` 恒排第 0 组（不可被裁剪）；
2. 其余候选按有效距离得分排序（视野前方 `dot > 0.25` 乘 `0.80`、已追踪实体乘 `0.90` 防边界闪烁、加类型微偏置、最后按 `entity_id` 升序确定性打破平局）；
3. 首次出现的实体立即在当帧发出（无首帧延迟）；离开 `74 m`、不可见、消失或被上限裁剪的实体写入当帧 `removed_entity_ids`。

---

## 4. 线格式规范（Little-Endian）

### 4.1 公共帧头 `CrowdFrameHeader`（固定 40 字节，8 字节对齐）

| 偏移 | 大小 | 类型 | 字段名 | 说明 |
| --- | --- | --- | --- | --- |
| `+0` | 4 | `uint32` | `magic` | 固定 ASCII `"RLBD"`（LE `0x44424C52`） |
| `+4` | 2 | `uint16` | `version` | 协议版本号，当前为 `1` |
| `+6` | 2 | `uint16` | `flags` | 位标志（见下表） |
| `+8` | 8 | `uint64` | `frame_seq` | 严格递增包序号（跨 `AppearanceBatch` 与 `PoseFrame`） |
| `+16` | 8 | `int64` | `timestamp_ms` | 采集时刻 UTC Unix 毫秒 |
| `+24` | 4 | `uint32` | `scene_epoch` | 与 `47162` 同步的地图纪元号 |
| `+28` | 2 | `uint16` | `territory_id` | 当前区域 ID（`0` 表示切图/登出） |
| `+30` | 2 | `uint16` | `body_count` | `PoseFrame` 为角色记录数；`AppearanceBatch` 为外观条目数（上限 `256`） |
| `+32` | 2 | `uint16` | `removed_count` | `PoseFrame` 尾部离场 ID 数（上限 `512`）；`AppearanceBatch` 必为 `0` |
| `+34` | 2 | `uint16` | `reserved` (`wrinkle_count`) | 当 `Flags & 0x0080 (HasWrinkleTail)` 为 `0` 时恒为 `0`；当 `HasWrinkleTail == 1` 时存储本帧尾部皱纹条目数 `wrinkle_count`（严格等于 `BodyFlags & 0x80` 置位的角色数量，`<= body_count`） |
| `+36` | 4 | `uint32` | `payload_bytes` | 紧随 40 字节帧头的载荷字节数（硬上限 `4 MiB`） |

`flags` 位定义：
- `bits 0..3`（`0x000F`）包类型：
  - `1` = `PoseFrame`（高频骨骼姿态 + 离场 ID 列表 + 可选尾部皱纹扩展块）
  - `2` = `AppearanceBatch`（低频外观元数据 + 有序骨骼名表）
- `bit 4`（`0x0010`）`EpochReset`：新区域或重连首包，接收端应清空所有缓存角色与外观
- `bit 5`（`0x0020`）`HasRemovals`：`PoseFrame` 含非空 `removed_entity_ids`
- `bit 6`（`0x0040`）`LivePoseActive`：`RenderLab` 实时姿态开关已开启
- `bit 7`（`0x0080`）`HasWrinkleTail`：**可选门控扩展** — 指示 `removed_entity_ids` 之后紧跟紧凑 7.x 面部皱纹尾部块（仅当门控开启且本帧 `wrinkle_count > 0` 时置位；门控关闭时恒为 `0`）
- `bit 8`（`0x0100`）`WrinkleAsymmetricLR`：仅当 `HasWrinkleTail == 1` 时有效：`1` = 每角色 **12 × IEEE-754 `fp16` = 24 B**（完整 `[R0,L0 .. R5,L5]` 左右独立，推荐默认）；`0` = 每角色 **6 × IEEE-754 `fp16` = 12 B**（对称均值 `0.5*(R+L)`）

---

### 4.2 `PoseFrame` 载荷（`packet_type == 1`）

布局：`[BodyRecord 0] [BodyRecord 1] ... [BodyRecord body_count-1] [uint64 removed_entity_ids[removed_count]] [可选 WrinkleTail[wrinkle_count]]`

每个 `BodyRecord` 均以 **80 字节固定头** `CrowdBodyRecordHeader` 开头，紧跟 `bone_count × 48` 字节骨骼矩阵（整体 8 字节对齐，零填充）：

| 偏移 | 大小 | 类型 | 字段名 | 说明 |
| --- | --- | --- | --- | --- |
| `+0` | 8 | `uint64` | `entity_id` | 角色或附属体稳定 64 位 ID |
| `+8` | 8 | `uint64` | `appearance_hash` | 64 位 FNV-1a 外观+骨骼表哈希（`0` 表示外观未就绪） |
| `+16` | 8 | `uint64` | `owner_entity_id` | 所属主体 ID（独立角色为 `0`；武器/坐骑/宠物/配饰指向主人） |
| `+24` | 12 | `float[3]` | `world_pos` | FFXIV 世界坐标 `[X, Y, Z]`（来自 `DrawObject->Object.Position`，单位米） |
| `+36` | 16 | `float[4]` | `world_rot` | FFXIV 世界旋转四元数 `[X, Y, Z, W]`（来自 `DrawObject->Object.Rotation`） |
| `+52` | 12 | `float[3]` | `scale` | 渲染缩放 `[SX, SY, SZ]`（限幅 `[0.05, 20.0]`） |
| `+64` | 1 | `uint8` | `kind` | `CrowdEntityKind`（`1..9`） |
| `+65` | 1 | `uint8` | `tier` | `CrowdTier`（`0=Near, 1=Mid, 2=Far`） |
| `+66` | 1 | `uint8` | `partial_skeleton_count` | `CharacterBase->Skeleton->PartialSkeletonCount`（`0..32`） |
| `+67` | 1 | `uint8` | `body_flags` | 位标志（见下） |
| `+68` | 2 | `uint16` | `bone_count` | 紧随其后的骨骼矩阵数量（`0..512`） |
| `+70` | 2 | `uint16` | `visor_flags` | `/visor` 与显隐状态位标志（直接对接 `icexiv-data::gmp`） |
| `+72` | 2 | `uint16` | `emote_id` | `Character->EmoteController.EmoteId`（无则为 `0`） |
| `+74` | 2 | `uint16` | `lips_override` | `Character->Timeline.LipsOverride`（口型覆盖 ID） |
| `+76` | 4 | `float` | `wetness` | `CharacterBase->WeatherWetness`（`0..1`） |

`body_flags`（`uint8`）：
- `bit 0` (`0x01`): `IsVisible`
- `bit 1` (`0x02`): `IsInCombat`
- `bit 2` (`0x04`): `IsWeaponDrawn`
- `bit 3` (`0x08`): `IsOffhandDrawn`
- `bit 4` (`0x10`): `IsMounted`
- `bit 5` (`0x20`): `HasPose`（`bone_count > 0` 且骨骼矩阵有效）
- `bit 6` (`0x40`): `PoseFormatAffine`（恒 `1`，表示 3×4 仿射增量矩阵）
- `bit 7` (`0x80`): `HasWrinkles`（仅当门控开启且该角色有活跃皱纹 `|w| > 1e-4` 或从活跃回落至全 `0` 时置位；怪物/武器/坐骑/静止中性人群均为 `0`，0 字节开销）

`visor_flags`（`uint16`，直接来自 `CharacterBase.StateFlags` + `DrawDataContainer`）：
- `bit 0` (`0x0001`): `VisorToggled`（`/visor` 开启状态，直接驱动 `gmp` 铰链旋转）
- `bit 1` (`0x0002`): `VisorChanging`（`/visor` 过渡动画进行中）
- `bit 2` (`0x0004`): `HatHidden`（头盔隐藏）
- `bit 3` (`0x0008`): `WeaponHidden`（收刀时隐藏武器）
- `bit 4` (`0x0010`): `VieraEarsHidden`（维埃拉耳隐藏）
- `bit 5` (`0x0020`): `VieraEarsChanging`
- `bit 6` (`0x0040`): `HasUmbrella`（撑伞状态）
- `bit 7` (`0x0080`): `ReaperEyes`
- `bit 8` (`0x0100`): `Stealth`（潜行半透）
- `bit 9` (`0x0200`): `CoveredFromRain`（屋檐/室内避雨）
- `bit 10` (`0x0400`): `FacingCamera`（`LookAt.IsFacingCamera`）

#### 骨骼矩阵 `CrowdBoneMatrix`（每骨 48 字节 = 12 × `float32` LE）

顺序严格对应同一 `appearance_hash` 在 `AppearanceBatch` 中下发的 `bone_names[0 .. bone_count-1]`：

```text
float[12] = [ Tx, Ty, Tz,  Bx.x, Bx.y, Bx.z,  By.x, By.y, By.z,  Bz.x, Bz.y, Bz.z ]
```

数学语义（与既有 `LiveBodyPose` / `XivBridge` `poseFormat: "affine"` 100% 一致，保留 FFXIV 模型空间原生轴）：
- `T = livePos - restPos`
- `Bx = liveRot * ((restRot^-1 * (1,0,0)) * (liveScale / restScale))`
- `By = liveRot * ((restRot^-1 * (0,1,0)) * (liveScale / restScale))`
- `Bz = liveRot * ((restRot^-1 * (0,0,1)) * (liveScale / restScale))`
- **GPU 蒙皮换算**：对于绑定姿势局部坐标 `v` 与骨骼参考位置 `restPos`：
  - `v_skinned = (restPos + T) + Basis * (v - restPos) = Basis * v + (restPos + T - Basis * restPos)`；
  - UE 端可在初始化骨骼时缓存 `restPos[b]`，每帧仅用 1 次 `3×3` 乘加即得到直接送入 Vertex Shader / Compute Shader 的 `float4[3]` 蒙皮矩阵 `M_skin = [Basis | restPos + T - Basis * restPos]`！
- 注：面部骨骼（眼睑 `j_f_mabup_l/r`、`j_f_mabdn_l/r`、眼球 `j_f_eye_l/r`、嘴唇、眉毛）已由 `PartialSkeletons[1]` 合并并重锚定到基础骨骼空间，随同这 48 字节/骨实时同步，无需额外面部姿态通道。

#### 可选尾部扩展块：7.x 6 路表情皱纹权重 `WrinkleTail`（Wave V4-1 门控扩展）

- **向后兼容门控规则**：
  - `RenderLab` 侧 `CrowdStreamOptions.WrinkleMode` 默认 `Disabled`（关闭），此时 `HasWrinkleTail = 0`、`WrinkleAsymmetricLR = 0`、`FrameHeader.reserved = 0`、`BodyRecordHeader.body_flags & 0x80 = 0`，线上传输字节与原版 `RLBD v1` **逐字节 100% 一致**，绝不触发旧版 `XivBridge` `CrowdProtocol.h:266` 的 `EDecodeError::TrailingBytes` 断连断言。
  - 当通过 `/renderlab wrinkles on|lr|sym`（或 `/renderlab crowd wrinkles on|lr|sym` / 面板勾选）显式开启后，仅对存在虚拟驱动骨 `j_f_wrinkle_a_r` / `j_f_wrinkle_a_l` 且有活跃权重（`|w| > 1e-4`）或刚回落至全 `0` 的角色置 `BodyFlags.HasWrinkles (0x80)` 并追加尾部块；若本帧没有任何角色置位，仍省略尾部块（`HasWrinkleTail = 0`，`reserved = 0`，0 字节开销）。
- **类型化采集与通道语义（对齐 `g_WrinklessWeightRate` `float4[3]`）**：
  - 通过 `FFXIVClientStructs 15.0.4.2` 类型化接口读取 `CharacterBase->Skeleton->PartialSkeletons[p].GetHavokPose(0)`（优先面部 `PartialSkeletons[1]`，按角色/骨架句柄缓存索引，0 每帧字符串查找）：
    - 未置 `F_BONE_LOCAL_DIRTY`（`BoneFlags[i] & 1 == 0`）时直读 `LocalPose[i]`；否则只读反算 `inv(ModelPose[parent]) * ModelPose[i]`。
    - `w[0..2] = LocalPose.Translation.xyz - 1.0f` → 对应 `wrinkle_mask.rgb`（`g_SamplerWrinklesMask`）。
    - `w[3..5] = LocalPose.Scale.xyz - 1.0f` → 对应 `wrinkle_mask.a`（通道 3）、`wrinkle_normal.b`（通道 4）、`wrinkle_normal.a`（通道 5，`g_SamplerNormal2`）。
    - 非有限数归 `0`，限幅 `[-2.0f, 4.0f]`，编码为小端 IEEE-754 `binary16`（`fp16`）。

**尾部块精确字节布局**（紧跟 `removed_entity_ids[removed_count]`，按 `BodyRecord` 中 `BodyFlags & 0x80 != 0` 的出现顺序依次排列，共 `wrinkle_count = FrameHeader.reserved` 条）：

| 模式 | `FrameHeader.flags` | 单条字节数 | 条目内偏移与字段（Little-Endian IEEE-754 `binary16`） | UE `M_RuntimeCharaSkin` 参数映射 |
| --- | --- | --- | --- | --- |
| **完整左右独立**（推荐默认） | `0x0080 \| 0x0100` (`HasWrinkleTail \| WrinkleAsymmetricLR`) | **24 B** | `+0`: `R0, L0` (`uint16[2]`)<br>`+4`: `R1, L1` (`uint16[2]`)<br>`+8`: `R2, L2` (`uint16[2]`)<br>`+12`: `R3, L3` (`uint16[2]`)<br>`+16`: `R4, L4` (`uint16[2]`)<br>`+20`: `R5, L5` (`uint16[2]`) | `WrinkleRates0 = (R0, L0, R1, L1)`<br>`WrinkleRates1 = (R2, L2, R3, L3)`<br>`WrinkleRates2 = (R4, L4, R5, L5)` |
| **紧凑对称** | `0x0080` (`HasWrinkleTail`) | **12 B** | `+0`: `W0` (`uint16`, `0.5*(R0+L0)`)<br>`+2`: `W1` (`uint16`)<br>`+4`: `W2` (`uint16`)<br>`+6`: `W3` (`uint16`)<br>`+8`: `W4` (`uint16`)<br>`+10`: `W5` (`uint16`) | `WrinkleRates0 = (W0, W0, W1, W1)`<br>`WrinkleRates1 = (W2, W2, W3, W3)`<br>`WrinkleRates2 = (W4, W4, W5, W5)` |

- **校验规则**：
  - 当 `HasWrinkleTail == 0` 时：`BodyFlags & 0x80` 置位总数必须为 `0`，且 `Size - Offset == RemovedBytes`。
  - 当 `HasWrinkleTail == 1` 时：`wrinkle_count = Header.Reserved` 必须 `<= Header.BodyCount` 且严格等于 `BodyFlags & 0x80` 置位总数；尾部精确字节数 `WrinkleBytes = wrinkle_count * ((Flags & 0x0100) ? 24 : 12)`，必须满足 `Size - Offset == RemovedBytes + WrinkleBytes`，且所有解码后的 `fp16` 必须为有限数（`std::isfinite`）。
- **带宽预算**：50 人全满载且全活跃近景仅增加 `1,200 B/帧`（24 B 模式，60 Hz = `72 KB/s`）或 `600 B/帧`（12 B 模式，60 Hz = `36 KB/s`），占骨骼矩阵载荷 `< 0.8%`。

---

### 4.3 `AppearanceBatch` 载荷（`packet_type == 2`）

布局：`[AppearanceEntry 0] [AppearanceEntry 1] ... [AppearanceEntry body_count-1]`

每个 `AppearanceEntry` 以 **40 字节固定头** `CrowdAppearanceEntryHeader` 开头：

| 偏移 | 大小 | 类型 | 字段名 | 说明 |
| --- | --- | --- | --- | --- |
| `+0` | 8 | `uint64` | `entity_id` | 角色或附属体 ID |
| `+8` | 8 | `uint64` | `appearance_hash` | 64 位 FNV-1a(`appearanceJsonUtf8` + `0xFF` + `packedBoneNames`)，非零 |
| `+16` | 8 | `uint64` | `owner_entity_id` | 所属主体 ID（独立角色为 `0`） |
| `+24` | 1 | `uint8` | `kind` | `CrowdEntityKind` |
| `+25` | 1 | `uint8` | `model_type` | `CharacterBase.ModelType`（`1=Human, 2=DemiHuman, 3=Monster, 4=Weapon`） |
| `+26` | 2 | `uint16` | `race_sex_id` | `Human->RaceSexId`（非 Human 为 `0`） |
| `+28` | 2 | `uint16` | `bone_count` | 骨骼名表条目数（与后续 `PoseFrame` 同 `appearance_hash` 一一对应） |
| `+30` | 2 | `uint16` | `reserved` | 保留，固定为 `0` |
| `+32` | 4 | `uint32` | `bone_names_bytes` | 紧随头部的紧凑骨骼名表字节数 |
| `+36` | 4 | `uint32` | `appearance_json_bytes` | 紧随骨骼名表的 UTF-8 外观 JSON 字节数 |

紧随 40 字节头部的两段变长数据：
1. **`packed_bone_names`（`bone_names_bytes` 字节）**：重复 `bone_count` 次 `[uint8 len (1..40)][len 字节 ASCII 骨骼名]`；
2. **`appearance_json`（`appearance_json_bytes` 字节）**：UTF-8 JSON，完全兼容并超集扩展既有 `LiveAppearance` 字段：
   - `models[]`：`slot, key (.mdl), mask, materials (.mtrl[]), stains ([Stain0, Stain1]), shapes[], attributes[]`
   - `rootRig` / `rigs[]`：主/子 `.sklb` 与挂点父子骨骼索引
   - `modelType`：`"Human" | "DemiHuman" | "Monster" | "Weapon"`
   - `visor`：`{ flags, toggled, changing, hatHidden, weaponHidden, vieraEarsHidden, hasUmbrella }`
   - `glasses[]`（可选）：`Glasses0` / `Glasses1` 的 `{ slot, id, variant, stains: [Stain0, Stain1] }`
   - `palette`（Human）：完整 `CustomizeData`（`race, tribe, sex, bodyType, height, face, hairstyle, skin, hair, highlights, useHighlights, leftEye, rightEye, option, eyebrows, eyeShape, smallIris, nose, jaw, mouth, lipstick, lipColor, muscleMass, tailShape, bustSize, facePaint, facePaintColor, facePaintReversed, legacyTattoo, raceSexId, hairId, faceId, tailEarId`）
   - `colors`（Human）：`CustomizeParameter` + `DecalColor` 线性颜色（`skin, lip[4], option, hair, highlights, leftEye, rightEye, decal[4]`）

---

## 5. `ffxiv-ue` P2-1 / Wave V4 对接 C++20 结构体与解码器示例

以下代码可直接粘贴进 `XivBridge` `CrowdProtocol.h`（C++20，Little-Endian x86_64/ARM64，零第三方依赖），同时兼容传统无皱纹帧与 Wave V4 门控皱纹尾块：

```cpp
#pragma once
#include <array>
#include <cstdint>
#include <cstring>
#include <cmath>
#include <vector>
#include <string>

namespace XivCrowd
{
constexpr uint32_t kMagicRLBD = 0x44424C52u; // "RLBD" LE
constexpr uint16_t kProtocolVersion = 1;
constexpr uint16_t kPacketTypeMask = 0x000Fu;
constexpr uint16_t kPacketPoseFrame = 1;
constexpr uint16_t kPacketAppearanceBatch = 2;
constexpr uint16_t kFlagEpochReset = 0x0010u;
constexpr uint16_t kFlagHasRemovals = 0x0020u;
constexpr uint16_t kFlagLivePoseActive = 0x0040u;
constexpr uint16_t kFlagHasWrinkleTail = 0x0080u;
constexpr uint16_t kFlagWrinkleAsymmetricLR = 0x0100u;
constexpr uint8_t  kBodyFlagHasWrinkles = 0x80u;
constexpr uint32_t kMaxPayloadBytes = 4u * 1024u * 1024u;
constexpr uint16_t kMaxBonesPerBody = 512;
constexpr uint16_t kMaxBodiesPerFrame = 256;
constexpr size_t   kWrinkleSymmetricBytes = 12;  // 6 x fp16
constexpr size_t   kWrinkleAsymmetricBytes = 24; // 12 x fp16

#pragma pack(push, 1)
struct FrameHeader
{
    uint32_t Magic;
    uint16_t Version;
    uint16_t Flags;
    uint64_t FrameSeq;
    int64_t  TimestampMs;
    uint32_t SceneEpoch;
    uint16_t TerritoryId;
    uint16_t BodyCount;
    uint16_t RemovedCount;
    uint16_t Reserved; // wrinkle_count when (Flags & kFlagHasWrinkleTail) != 0, else 0
    uint32_t PayloadBytes;
};

struct BodyRecordHeader
{
    uint64_t EntityId;
    uint64_t AppearanceHash;
    uint64_t OwnerEntityId;
    float    WorldPos[3];
    float    WorldRot[4]; // x, y, z, w
    float    Scale[3];
    uint8_t  Kind;
    uint8_t  Tier;
    uint8_t  PartialSkeletonCount;
    uint8_t  BodyFlags;
    uint16_t BoneCount;
    uint16_t VisorFlags;
    uint16_t EmoteId;
    uint16_t LipsOverride;
    float    Wetness;
};

struct BoneMatrix3x4
{
    float Translation[3]; // livePos - restPos (FFXIV model space)
    float BasisX[3];      // column 0
    float BasisY[3];      // column 1
    float BasisZ[3];      // column 2
};

struct AppearanceEntryHeader
{
    uint64_t EntityId;
    uint64_t AppearanceHash;
    uint64_t OwnerEntityId;
    uint8_t  Kind;
    uint8_t  ModelType;
    uint16_t RaceSexId;
    uint16_t BoneCount;
    uint16_t Reserved;
    uint32_t BoneNamesBytes;
    uint32_t AppearanceJsonBytes;
};
#pragma pack(pop)

static_assert(sizeof(FrameHeader) == 40, "FrameHeader must be 40 bytes");
static_assert(sizeof(BodyRecordHeader) == 80, "BodyRecordHeader must be 80 bytes");
static_assert(sizeof(BoneMatrix3x4) == 48, "BoneMatrix3x4 must be 48 bytes");
static_assert(sizeof(AppearanceEntryHeader) == 40, "AppearanceEntryHeader must be 40 bytes");

struct DecodedBodyView
{
    BodyRecordHeader Header;
    const BoneMatrix3x4* Bones = nullptr; // valid while packet buffer lives
    bool HasWrinkles = false;
    // Interleaved [R0, L0, R1, L1, R2, L2, R3, L3, R4, L4, R5, L5] -> maps directly to WrinkleRates0/1/2
    std::array<float, 12> WrinkleRates{};
};

inline bool Fp16ToFiniteFloat(uint16_t Bits, float& OutValue)
{
    const uint32_t Sign = uint32_t(Bits & 0x8000u) << 16;
    const uint32_t Exp  = (Bits >> 10) & 0x1Fu;
    const uint32_t Mant = Bits & 0x03FFu;
    if (Exp == 31u)
        return false; // NaN or Inf rejected

    uint32_t F32Bits = 0;
    if (Exp == 0u)
    {
        if (Mant == 0u)
        {
            F32Bits = Sign;
        }
        else
        {
            // Subnormal binary16 -> normal binary32
            uint32_t M = Mant;
            int32_t E = -14;
            while ((M & 0x0400u) == 0u) { M <<= 1; --E; }
            M &= 0x03FFu;
            F32Bits = Sign | (uint32_t(E + 127) << 23) | (M << 13);
        }
    }
    else
    {
        F32Bits = Sign | ((Exp + (127u - 15u)) << 23) | (Mant << 13);
    }
    std::memcpy(&OutValue, &F32Bits, sizeof(float));
    return std::isfinite(OutValue);
}

inline bool DecodeWrinkleEntry(const uint8_t* Src, bool bAsymmetricLR, std::array<float, 12>& OutRates)
{
    if (bAsymmetricLR)
    {
        for (size_t k = 0; k < 12; ++k)
        {
            uint16_t Bits = 0;
            std::memcpy(&Bits, Src + k * 2, sizeof(uint16_t));
            if (!Fp16ToFiniteFloat(Bits, OutRates[k]))
                return false;
        }
        return true;
    }

    for (size_t ch = 0; ch < 6; ++ch)
    {
        uint16_t Bits = 0;
        std::memcpy(&Bits, Src + ch * 2, sizeof(uint16_t));
        float W = 0.0f;
        if (!Fp16ToFiniteFloat(Bits, W))
            return false;
        OutRates[ch * 2 + 0] = W;
        OutRates[ch * 2 + 1] = W;
    }
    return true;
}

inline bool DecodePoseFrame(
    const uint8_t* Data,
    size_t Size,
    FrameHeader& OutHeader,
    std::vector<DecodedBodyView>& OutBodies,
    std::vector<uint64_t>& OutRemoved)
{
    OutBodies.clear();
    OutRemoved.clear();
    if (Size < sizeof(FrameHeader)) return false;
    std::memcpy(&OutHeader, Data, sizeof(FrameHeader));
    if (OutHeader.Magic != kMagicRLBD || OutHeader.Version != kProtocolVersion) return false;
    if ((OutHeader.Flags & kPacketTypeMask) != kPacketPoseFrame) return false;
    if (OutHeader.PayloadBytes > kMaxPayloadBytes || Size != sizeof(FrameHeader) + OutHeader.PayloadBytes) return false;
    if (OutHeader.BodyCount > kMaxBodiesPerFrame) return false;

    size_t Offset = sizeof(FrameHeader);
    size_t FlaggedWrinkleBodies = 0;
    OutBodies.reserve(OutHeader.BodyCount);
    for (uint16_t i = 0; i < OutHeader.BodyCount; ++i)
    {
        if (Size - Offset < sizeof(BodyRecordHeader)) return false;
        BodyRecordHeader Rec;
        std::memcpy(&Rec, Data + Offset, sizeof(BodyRecordHeader));
        Offset += sizeof(BodyRecordHeader);
        if (Rec.BoneCount > kMaxBonesPerBody) return false;
        if ((Rec.BodyFlags & kBodyFlagHasWrinkles) != 0) ++FlaggedWrinkleBodies;

        const size_t BoneBytes = size_t(Rec.BoneCount) * sizeof(BoneMatrix3x4);
        if (Size - Offset < BoneBytes) return false;
        const auto* BonesPtr = Rec.BoneCount > 0
            ? reinterpret_cast<const BoneMatrix3x4*>(Data + Offset)
            : nullptr;
        Offset += BoneBytes;
        OutBodies.push_back(DecodedBodyView{ Rec, BonesPtr, false, {} });
    }

    const size_t RemovedBytes = size_t(OutHeader.RemovedCount) * sizeof(uint64_t);
    if (Size - Offset < RemovedBytes) return false;
    OutRemoved.resize(OutHeader.RemovedCount);
    if (RemovedBytes > 0)
        std::memcpy(OutRemoved.data(), Data + Offset, RemovedBytes);
    Offset += RemovedBytes;

    const bool bHasWrinkleTail = (OutHeader.Flags & kFlagHasWrinkleTail) != 0;
    if (!bHasWrinkleTail)
    {
        if (FlaggedWrinkleBodies != 0) return false;
        return Offset == Size;
    }

    const uint16_t WrinkleCount = OutHeader.Reserved;
    if (WrinkleCount > OutHeader.BodyCount || size_t(WrinkleCount) != FlaggedWrinkleBodies)
        return false;

    const bool bAsymmetric = (OutHeader.Flags & kFlagWrinkleAsymmetricLR) != 0;
    const size_t EntryBytes = bAsymmetric ? kWrinkleAsymmetricBytes : kWrinkleSymmetricBytes;
    const size_t WrinkleBytes = size_t(WrinkleCount) * EntryBytes;
    if (Size - Offset != WrinkleBytes)
        return false;

    for (auto& Body : OutBodies)
    {
        if ((Body.Header.BodyFlags & kBodyFlagHasWrinkles) == 0)
            continue;
        if (!DecodeWrinkleEntry(Data + Offset, bAsymmetric, Body.WrinkleRates))
            return false;
        Body.HasWrinkles = true;
        Offset += EntryBytes;
    }
    return Offset == Size;
}

inline bool UnpackBoneNames(
    const uint8_t* Data,
    size_t Size,
    uint16_t ExpectedCount,
    std::vector<std::string>& OutNames)
{
    OutNames.clear();
    OutNames.reserve(ExpectedCount);
    size_t Offset = 0;
    for (uint16_t i = 0; i < ExpectedCount; ++i)
    {
        if (Offset >= Size) return false;
        const uint8_t Len = Data[Offset++];
        if (Len < 1 || Len > 40 || Size - Offset < Len) return false;
        OutNames.emplace_back(reinterpret_cast<const char*>(Data + Offset), Len);
        Offset += Len;
    }
    return Offset == Size;
}
} // namespace XivCrowd
```

TCP 帧读取只需两步：
1. `ReadExact(40)` → 校验 `Magic == 0x44424C52`、`Version == 1`、`PayloadBytes <= 4 MiB`；
2. `ReadExact(PayloadBytes)` → 按 `Flags & 0x000F` 分发至 `DecodeAppearanceBatch` 或 `DecodePoseFrame`；
3. 当 `PoseFrame` 中 `BoneMatrix3x4` 直接按索引写入该实体的 `TArray<FMatrix3x4f>` GPU 蒙皮缓冲时，即可实现 **50 人主城人群零字符串查表、零 Base64、零 JSON 解析** 的 GPU 蒙皮更新！
