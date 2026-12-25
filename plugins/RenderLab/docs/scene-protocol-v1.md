# RenderLab 实时场景协议 v1 扩展契约

本文档记录 `RenderLab` 实时同步协议 v1 的三项向后兼容扩展，面向 `ffxiv-ue`（`XivBridge` / `DynamicPier` / `IndoorEnvironment`）Wave 2 零猜测对接。

所有新增字段均为可选且在空值时经 `JsonIgnore(WhenWritingNull)` 省略，不改变既有字段名称、类型或旧版接收端行为。

---

## 1. 多 `EnvLocation` 邻近室内探针列表（`Frame.envProbes`）

### 1.1 运行时数据源（`FFXIVClientStructs` 15.0.4.2，全类型化只读）
- `LayoutWorld` → `LoadedLayouts` / `GlobalLayout` → `LayerManager.Instances`：
  - `InstanceType.EnvSpace`（`EnvSpaceLayoutInstance`）：`Id.InstanceKey`（`spaceId`）、`BoundInstanceId`（`boundId`，即 `EnvLocation` 布局实例 ID）、`IsActive`、`GetTransformImpl()`（`Translation`、`Scale`）、`GraphicsObject`（`EnvSpace*`，含 `EnvSpace->EnvLocation` `+0xB0`）。
  - `InstanceType.EnvLocation`（`EnvLocationLayoutInstance`）：`Id.InstanceKey`（`locationId`）、`IsActive`、`GraphicsObject`（`EnvLocation*`）。
- `EnvManager->EnvSpace`（`+0x38`）：当前相机所在 `EnvSpace*`。
- `EnvManager->EnvScene`（`+0x8`）：`WeatherIds`（32 字节）、`Locations`（`EnvLocation**` `+0x880`）、`LocationCount`（`uint32` `+0x888`）。

所有原生指针仅在框架线程内作为身份比对令牌，绝不序列化或跨线程传递。

### 1.2 JSON 契约（状态通道 `47162`，`Frame` 顶层可选数组）
原有 `envProbe` 字段保持 100% 不变。新增可选顶层字段 `envProbes`：

```json
{
  "envProbe": {
    "status": "current",
    "spaceId": 2215321,
    "boundId": 2464465,
    "weatherIds": [1,2,3,4,7,15,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0],
    "active": [[123,0],[2215321,2464465],[2215322,2464466]]
  },
  "envProbes": [
    {
      "spaceId": 2215321,
      "boundId": 2464465,
      "isCurrent": true,
      "inEnvScene": true,
      "distanceMeters": 1.25,
      "position": [12.5, 4.0, -8.2],
      "scale": [16.0, 6.0, 14.0]
    },
    {
      "spaceId": 2215322,
      "boundId": 2464466,
      "isCurrent": false,
      "inEnvScene": true,
      "distanceMeters": 6.4,
      "position": [18.9, 4.0, -8.2],
      "scale": [8.0, 5.0, 8.0]
    }
  ]
}
```

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `spaceId` | `uint32` | `EnvSpaceLayoutInstance.Id.InstanceKey`，可直接送入 `xiv_indoor_query_multi`。 |
| `boundId` | `uint32` | 非零 `EnvSpaceLayoutInstance.BoundInstanceId`，对应 `XivIndoorBox.Location`。 |
| `isCurrent` | `bool` | 是否等于当前 `EnvManager->EnvSpace`。 |
| `inEnvScene` | `bool` | 该 `EnvSpace` 绑定的 `EnvLocation` 图形对象是否已登记在 `EnvScene->Locations` 渲染活跃列表中。 |
| `distanceMeters` | `float` | 相机眼位到 `EnvSpace` 变换中心的欧氏距离（米，保留 0.01 m 精度）。 |
| `position` | `float[3]?` | `EnvSpace` 世界坐标 `[X, Y, Z]`（FFXIV 坐标系，非有限值时省略）。 |
| `scale` | `float[3]?` | `EnvSpace` 世界缩放 `[SX, SY, SZ]`（非正/非有限时省略）。 |

### 1.3 筛选、排序、防膨胀与零 GC 策略
- 仅包含 `boundId != 0` 的活跃室内体积；默认半径上限 `80 m`，但 `isCurrent == true` 的当前室内盒不受距离截断。
- 确定性排序：`isCurrent` 降序 → `inEnvScene` 降序 → `distanceMeters` 升序 → `spaceId` 升序。
- 数量上限 `16` 条（满足 `XivBridge` `xiv_indoor_query_multi` 8 盒查询与 Top-3 逐像素混合余量）。
- 滞回缓存：`ProbeIndex` 在成员、顺序、标记不变且距离变动 `<= 0.25 m` 时复用同一数组引用（稳态 0 GC 分配）；`SceneSyncPolicy` 距离去重阈值 `0.5 m`。
- 2304 KiB 状态行预算保护：超限时先裁剪 `envProbes`，若仍超限再裁剪 `envProbe` 与 `weather`，保证相机帧不中断。

---

## 2. 住宅区与建筑 `bgcolorchange` 实例染色（`PierItem.stainId` / `PierItem.tintRgb`）

### 2.1 实证采集链路（`FFXIVClientStructs` 15.0.4.2 + `ffxiv_dx11.exe` `2026.11.25` 验证）
反汇编 `ffxiv_dx11.exe` 确认房屋外墙/屋顶/门窗/围栏、庭具及室内家具的 `bgcolorchange.shpk` 完整染色数据流：
1. `OutdoorPlotLayoutData::SetFixtureStain`（`0x1406f6350`）写入所属 `SharedGroupLayoutInstance->StainInfo`（`+0xF8`）的 `ChosenStainIndex`（`+0x2`），置位 `Flags |= 1` 并调用 `SharedGroupLayoutInstance::ReapplyStain`（`0x1406fd8d0`）。
2. `ReapplyStain` 按 `effective = ChosenStainIndex != 0 ? ChosenStainIndex : DefaultStainIndex`（`+0x1`）查表 `GetObjectStainColorByIndex`（`0x140797710`，201 项 `0xC9` 位于 RVA `0x218CE70`，其中索引 `0` 为 `RGBA=(0,0,0,0)` 表示未染色，其余有效染色含纯黑均为 `A=255`），再经虚表 `ApplyStain`（`+0x1D0`）下发给子级 `BgPartsLayoutInstance`。
3. 仅模型头启用染色标志的 `BgObject`（`BgPartsLayoutInstance->GraphicsObject`）会分配 `BgObject->StainBuffer`（`+0xA8`，`BgObjectStainBuffer*`）；`BgObject::TrySetStainColor` 写入：
   - `StainBuffer->SrgbByteColor`（`+0x0`，`ByteColor` `R,G,B,A`）；
   - `StainBuffer->LinearFloatColor`（`+0x4`，`Vector4` `((R/255)^2, (G/255)^2, (B/255)^2, A/255)`），直接传入 `bgcolorchange.shpk` 常量缓冲。
4. `ReadPier` 递归遍历 `SharedGroupLayoutInstance` 时向下传播有效 `stainId`，对子级 `BgPartsLayoutInstance` 检查 `BgObject->StainBuffer != null && SrgbByteColor.A > 0` 后提取线性 RGB `tintRgb` 与语义 `stainId`。不支持染色的同组零件（`StainBuffer == null`）不会被误染色。

### 2.2 JSON 契约（场景通道 `47163`，`pierChunk` / `pierDelta` / `pierSnapshot` 的 `instances[]` 元素）

```json
{
  "id": 1042,
  "key": "bg/ffxiv/est_e1/hou/e1h0/bgparts/e1h0_s_rof0001.mdl",
  "matrix": [1,0,0,0,1,0,0,0,1,12.0,6.5,-24.0],
  "water": false,
  "stainId": 10,
  "tintRgb": [0.2214533, 0.010396, 0.010396]
}
```

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `stainId` | `int?` | 有效物体染色编号（`1..200`），来自父级 `SharedGroupStainInfo`；未染色、无效或缺失时省略。 |
| `tintRgb` | `float[3]?` | 线性空间乘色 `[R, G, B]`（`0..1`，等于 `(sRGB/255)^2`），直接取自 `BgObjectStainBuffer.LinearFloatColor`；未染色（`StainBuffer == null` 或 `SrgbByteColor.A == 0`）时省略（零额外字节）。 |

### 2.3 增量感知（`pierDelta`）
`SceneTransport.SameItem` 参与比对 `stainId` 与 `tintRgb`（容差 `1e-5`）。玩家实时给房屋屋顶/外墙/围栏或家具换色或还原原色时，下一次 500 ms 布局扫描即自动通过 `pierDelta` 推送变更实例。

---

## 3. 实时天气、湿身与风场状态（`Frame.weather`）

### 3.1 数据源分层与版本安全降级
1. **标准 `FFXIVClientStructs` 类型化只读字段（跨版本安全，始终可用）**：
   - `EnvManager`：`ActiveWeather`、`TransitionProgress`、`ActiveTransitionTime`、`CurrentTransitionTime`、`TransitionTime`、`EnvState.Rain`；
   - `WeatherManager`：`WeatherIndex`、`WeatherOverride`、`Weathers[WeatherIndex]`（`NextWeatherId`、`DaytimeFadeTimeLeft`、`DaytimeFadeLength`）；
   - 本地玩家 `CharacterBase`：`WeatherWetness`（`+0x2E0`）、`SwimmingWetness`（`+0x2E4`）、`IsCoveredFromRain`。
2. **限定版本只读补全（`LiveEnvState`，沿用 `LiveSky` 模块 SHA-256 + 4 段机器码摘要校验）**：
   - `2026.11.25.0000.0000`（`ffxiv_dx11.exe` SHA-256 `15A24E8E...`）实证确认：
     - `EnvManager + 0x26`（`byte`）：过渡前源天气 ID `prevWeatherId`（`0x140074735`）；
     - `EnvManager + 0x1C8`（`EnvState + 0x170`，`float`）：ENVB Track 3 实时降雨密度 `rain`（由 `IsRaining` `0x1408b3179`、雨滴涟漪 `0x1402b5876` 与角色积湿 `0x14043e7c5` 直接读取；注：7.x 中 SDK `EnvState.Rain` 偏移 `+0x12C` 已对应 Track 7）；
     - `EnvManager + 0x1FC`（`EnvState + 0x1A4`，`float`）：ENVB Track 4（降雪）/ Track 5（浮尘）实时粒子密度 `precipIntensity`（`0x14006e1b9`）；
     - `EnvManager + 0x230..+0x24C`（`EnvState + 0x1D8..+0x1F4`）：ENVB Track 6 主/次风场角、仰角与风速，按客户端 `0x140075422..0x140075636` 精确公式 `v = (cos(el)*sin(az), sin(el), -cos(el)*cos(az)) * speed` 合成世界风向与风速。
   - **安全降级**：未识别客户端版本、代码校验失败或双读不稳定时，`LiveEnvState` 不读取任何裸偏移，返回对应状态码（如 `unsupported-client` / `code-mismatch` / `unstable`），`prevWeatherId` / `precipIntensity` / `wind` 降级为 `null`，而 `weatherId` / `nextWeatherId` / `transitionProgress` / `wetness` / `rain`（回退 SDK `EnvState.Rain`）仍正常输出，并在 Debug 日志按变化限频记录 `envStatus`。

### 3.2 JSON 契约（状态通道 `47162`，`Frame` 顶层可选对象）
既有顶层 `weatherId`、`rain`、`environmentTransitionProgress` 保持不变（版本校验通过时顶层 `rain` 优先采用夹限 `[0,1]` 的 Track 3 真实降雨密度）。

```json
{
  "weatherId": 7,
  "rain": 0.6,
  "environmentTransitionProgress": 0.42,
  "weather": {
    "status": "verified",
    "weatherId": 7,
    "prevWeatherId": 3,
    "nextWeatherId": 2,
    "transitionProgress": 0.42,
    "transitionTime": 10.0,
    "currentTransitionTime": 4.2,
    "fadeTimeLeft": 18.5,
    "fadeLength": 60.0,
    "rain": 0.6,
    "precipIntensity": 0.0,
    "wetness": 0.78,
    "swimmingWetness": 0.0,
    "isCoveredFromRain": false,
    "wind": {
      "direction": [0.70710677, 0.0, -0.70710677],
      "speed": 15.0,
      "primaryAngleRad": 2.3561945,
      "primaryPitchRad": 0.0,
      "primarySpeed": 15.0
    },
    "client": "2026.11.25"
  }
}
```

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `status` | `string` | `verified`、`verifying`、`unsupported-client`、`code-mismatch`、`unstable`、`no-environment` 等。 |
| `weatherId` | `int` | 当前 `EnvManager.ActiveWeather`（`0..255`）。 |
| `prevWeatherId` | `int?` | 天气过渡源天气 ID（版本校验通过且非零时提供）。 |
| `nextWeatherId` | `int?` | `WeatherManager` 下一目标天气 ID（非零时提供）。 |
| `weatherOverride` | `int?` | `WeatherManager.WeatherOverride`（非零时提供）。 |
| `transitionProgress` | `float?` | `EnvManager.TransitionProgress`（`0..1`）。 |
| `transitionTime` / `currentTransitionTime` | `float?` | 当前环境过渡总时长与已过时长（秒）。 |
| `fadeTimeLeft` / `fadeLength` | `float?` | `WeatherManager` 服务器天气切换剩余/总淡入时长（秒）。 |
| `rain` | `float?` | 实时降雨密度（校验通过时取 Track 3，否则回退 `EnvState.Rain`）。 |
| `precipIntensity` | `float?` | 实时降雪（Track 4）或浮尘（Track 5）粒子密度。 |
| `wetness` / `swimmingWetness` | `float?` | 本地玩家 `CharacterBase.WeatherWetness` / `SwimmingWetness`（`0..1`）。 |
| `isCoveredFromRain` | `bool?` | 本地玩家是否处于避雨遮蔽区（室内/屋檐下）。 |
| `wind` | `WindState?` | 合成世界风向单位向量 `direction`（FFXIV XYZ，UE 侧需交换 Y/Z）、标量 `speed` 及主/次原始弧度与速度。 |
| `client` | `string?` | 已识别的客户端版本号（如 `"2026.11.25"`）。 |

---

## 4. `ffxiv-ue` Wave 2 对接指引
1. **多 `EnvLocation` Top-3 混合（`IndoorEnvironment.cpp`）**：
   - 若帧含非空 `envProbes`，直接按序收集 `envProbes[i].spaceId`（优先 `isCurrent`/`inEnvScene`）传入 `xiv_indoor_query_multi`；即使玩家站在门廊外（`envProbe.status == "none"`）仍可传入附近 `envProbes` 并设 `require_primary = 0` 做跨门廊渐变过渡。缺 `envProbes` 时无缝回退旧 `envProbe.active`。
2. **住宅区 `bgcolorchange` 染色（`DynamicPier.cpp`）**：
   - 在 `ReadItems` 读取可选 `tintRgb`（线性 `[R, G, B]`）与 `stainId`，纳入 `FInstance` 变更检测与 ISMC `PerInstanceCustomData`（或按染色分批/MID），驱动 `bgcolorchange.shpk` 材质的基础漫反射乘色；缺失字段保持 `(1, 1, 1)` 默认无染色。
3. **实时天气、湿身与风场（`XivBridge.cpp`）**：
   - 读取可选 `weather` 对象：`weather.rain` / `weather.precipIntensity` 驱动 Niagara 雨/雪/浮尘粒子密度；`weather.wetness`（结合 `isCoveredFromRain`）驱动表面积湿粗糙度/高光响应；`weather.wind.direction`（交换 Y/Z）与 `weather.wind.speed` 写入 `MPC_XivWind`；`prevWeatherId` / `nextWeatherId` / `transitionProgress` 驱动双天气 ENVB 平滑插值。
