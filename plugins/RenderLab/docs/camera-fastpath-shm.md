# RenderLab SHM 相机快车道与锁相节拍协议（`RlCameraFastPath` v1）

本文档定义 `/dev/shm/ffxiv_renderlab.shm` 头部页偏移 **`0x980..0x9FF`**（128 字节 / 2 Cache Lines，64 字节对齐）的无锁 Seqlock 二进制相机快车道与 FF14 Present 锁相时间戳规范，供 `ffxiv-ue`（UE 5.7 `XivBridge`）直接复制接入，实现 `< 0.01 ms` 相机传输、零 TCP/JSON 抖动、真实毫秒级 **Camera-to-Photon** 统计以及跨进程相位锁定（Phase-Locked Pacing）。

---

## 1. `/dev/shm/ffxiv_renderlab.shm` 4096 字节头页布局

| 偏移区间 | 大小 | 所属模块 | 写入者 | 读取者 |
|---|---:|---|---|---|
| `0x000..0x06B` | 108 B | Legacy Game Header (`XRLB` v1) | RenderLab Framework 线程 | `run.py` / wgpu / UE 校验 |
| `0x100..0x137` | 56 B | Legacy wgpu Header (`WGPU`) | wgpu | RenderLab |
| `0x200..0x27F` | 128 B | Legacy Single-Slot GPU Control | Legacy Broker | RenderLab |
| `0x300..0x32F` | 48 B | UE RT Marker（Seqlock 6×`int64`） | UE RenderThread (`BridgeProfile`) | Vulkan Layer (`profile.inc`) / RenderLab |
| `0x400..0x57F` | 384 B | UE Game Profile（Seqlock 48×`int64`） | UE GameThread (`BridgeProfile`) | RenderLab (`ProfilePanel` / `SceneSync`) |
| `0x650..0x657` | 8 B | Offscreen Present Transition Counter | Vulkan Layer (`consumer.inc`) | RenderLab (`ProfilePanel`) |
| `0x700..0x93F` | 576 B | 3-Slot Ring Buffer Header (`RLRG` v2) | Vulkan Layer + RenderLab + `run.py` | 双向无锁状态机 |
| `0x940..0x97F` | 64 B | 预留对齐空隙 | — | — |
| **`0x980..0x9FF`** | **128 B** | **`RlCameraFastPath`（本文档）** | **RenderLab（Framework + Render 线程）** | **UE (`OnSamplingInput` / `SetupViewPoint`)** |
| `0xA00..0xFFF` | 1,536 B | 空闲预留 | — | — |

---

## 2. 精确字节偏移表（`0x980..0x9FF`，Little-Endian，64B 对齐）

| 相对偏移 | SHM 绝对偏移 | 大小 | 类型 | 字段名 | 并发保护与语义 |
|---|---:|---:|---|---|---|
| `+0x00` | `0x980` | 8 B | `uint64_t` | `seqlock` | 原子 Seqlock 版本号：`0`=未发布，奇数=写入中，偶数(`>0`)=稳定态。崩溃残留奇数时写入端自动自愈递增至偶数再写。 |
| `+0x08` | `0x988` | 8 B | `uint64_t` | `camera_seq` | 单调递增相机帧号（每帧 `IFramework.Update` 递增 1）。 |
| `+0x10` | `0x990` | 8 B | `int64_t` | `capture_mono_us` | 采集 `SceneCamera` 瞬间的 `CLOCK_MONOTONIC` 微秒时间戳（见第 3 节时钟同源实证）。 |
| `+0x18` | `0x998` | 4 B | `uint32_t` | `territory_id` | FFXIV `TerritoryType` ID（未登录/切图中为 `0`）。 |
| `+0x1C` | `0x99C` | 4 B | `uint32_t` | `scene_epoch` | 与 `SceneSync` 同步的场景 epoch（切图或重连递增）。 |
| `+0x20` | `0x9A0` | 12 B | `float[3]` | `pos[3]` | FFXIV 世界坐标相机位置（米，右手系 Y-up）。 |
| `+0x2C` | `0x9AC` | 12 B | `float[3]` | `look_at[3]` | FFXIV 世界坐标注视点（米）。 |
| `+0x38` | `0x9B8` | 12 B | `float[3]` | `up[3]` | 归一化上方向向量（跨越 Cache Line 0/1 边界，受 `seqlock` 整体保护）。 |
| `+0x44` | `0x9C4` | 4 B | `float` | `vfov_rad` | 垂直视场角（**弧度**，`renderCam->FoV`）。 |
| `+0x48` | `0x9C8` | 4 B | `float` | `aspect` | 视口宽高比（`W / H`）。 |
| `+0x4C` | `0x9CC` | 4 B | `uint32_t` | `flags` | `bit0 (0x1) = VALID`（相机有效）；`bit1 (0x2) = CAMERA_CUT`（切图/瞬移 `>8m`/转向 `>60°`/FOV 跳变 `>0.15 rad`，UE 应置 `bCameraCut=true` 重置 TSR 历史）。 |
| `+0x50` | `0x9D0` | 8 B | `int64_t` | `ff14_present_us` | **独立原子字段**：最近一次 FF14 `Blit`/BackBuffer Clear 的 `CLOCK_MONOTONIC` 微秒时间戳（由 FF14 渲染线程原子写，不走 `seqlock`）。 |
| `+0x58` | `0x9D8` | 8 B | `int64_t` | `ff14_period_us` | **独立原子字段**：FF14 帧周期 EMA 平滑值（微秒，如 144Hz≈`6944`、120Hz≈`8333`、60Hz≈`16667`，过滤 `2,000..100,000 us` 合法窗口，`alpha=0.1`）。 |
| `+0x60` | `0x9E0` | 32 B | `uint64_t[4]` | `reserved[4]` | 预留置 0。 |

### 并发写入不变式（零锁双线程安全）
- **FF14 Framework 线程**（`RenderLabController.OnFrameworkUpdate`）仅通过 `seqlock`（`+0x00`）保护写入 `+0x08..+0x4F`，**绝不触碰** `+0x50` 与 `+0x58`。
- **FF14 Render 线程**（`RenderLabController.RecordFf14PresentTiming`）先写 `ff14_period_us`（`+0x58`），屏障后再原子释放写 `ff14_present_us`（`+0x50`）。
- 两个字段均为自然 8 字节对齐的 `int64_t`，在 x86_64/ARM64 上单次原子读写天然无撕裂，Framework 线程与 Render 线程之间**完全零互斥锁**。

---

## 3. 跨进程时钟同源实证（Wine FF14 ↔ Linux UE / Vulkan Layer）

在实机环境（Wine 运行 `ffxiv_dx11.exe` + .NET 10 Dalamud 插件，宿主机 Linux 原生运行 UE 5.7 + Vulkan Layer）对 `/dev/shm/ffxiv_renderlab.shm` 实测采样验证：

| 时钟来源 | 实测采样值 | 说明 |
|---|---:|---|
| Linux `clock_gettime(CLOCK_MONOTONIC)` | `844,610,212,245 us` | 宿主机单调时钟基准（与 libstdc++ `std::chrono::steady_clock`、`profile.inc:monoNowUs()` 完全一致） |
| Linux `clock_gettime(CLOCK_MONOTONIC_RAW)` | `844,605,152,134 us` | 与 `CLOCK_MONOTONIC` 相差 `5,060,111 us`（`5.06 s`） |
| Linux `CLOCK_REALTIME` (`unix_ms`) | `1,798,081,618,894 ms` | 采样时刻墙钟 |
| Wine FF14 `Samples.NowUs` 经 UE RT Marker 回传 (`0x300[3]`) | `790,878,047,701 us` | 对应 `0x300[5] = 1,798,027,886,857 ms`（距采样时刻 `53,732,037 ms` 前） |
| **差值核验** | `844,610,212,245 - 790,878,047,701 = 53,732,164,544 us` | 与墙钟差 `53,732,037,000 us` 仅差 `127.5 ms`（即该帧真实在途延迟），**零纪元偏移**！若 Wine 使用 `CLOCK_MONOTONIC_RAW` 则会出现 `5.06 s` 偏差。 |

### 工程结论
1. **Wine 下的 .NET `Stopwatch.GetTimestamp()`（底层 `QueryPerformanceCounter`）与 Linux `clock_gettime(CLOCK_MONOTONIC)` 完全同源（零偏移、1:1 微秒对齐）**。
2. RenderLab 侧 `Samples.NowUs` 使用无溢出 128 位整数换算：
   ```csharp
   public static long NowUs => (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
   ```
   彻底消除 `double` 53-bit 尾数在长运行时间下的亚微秒漂移。
3. **UE 侧（Linux）必须直接使用 `clock_gettime(CLOCK_MONOTONIC, &ts)`**（不要用 `CLOCK_MONOTONIC_RAW`，也不要直接假设 `FPlatformTime::Seconds()` 未减启动偏移），并加入防御性边界校验：仅当 `|NowMonoUs() - ff14_present_us| < 2_000_000`（2 秒内）时启用锁相；超出阈值时平滑回退到常规 `t.MaxFPS` 节拍。

---

## 4. C++20 结构体与零拷贝 Seqlock 读取参考实现（可直接复制到 `ffxiv-ue`）

```cpp
#pragma once

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <ctime>

namespace XivCameraFastPath
{
    static constexpr uint32_t kShmOffset      = 0x980u;
    static constexpr uint32_t kFlagValid      = 1u << 0;
    static constexpr uint32_t kFlagCameraCut  = 1u << 1;

    struct alignas(64) RlCameraFastPath
    {
        uint64_t seqlock;          // +0x00 odd = writing, even (>0) = stable
        uint64_t camera_seq;       // +0x08 monotonic camera frame sequence
        int64_t  capture_mono_us;  // +0x10 CLOCK_MONOTONIC us at FF14 camera capture
        uint32_t territory_id;     // +0x18 FFXIV TerritoryType ID
        uint32_t scene_epoch;      // +0x1C SceneSync epoch
        float    pos[3];           // +0x20 FFXIV world coordinates (m)
        float    look_at[3];       // +0x2C FFXIV look-at point (m)
        float    up[3];            // +0x38 normalized up vector
        float    vfov_rad;         // +0x44 vertical FOV (radians)
        float    aspect;           // +0x48 viewport aspect ratio (W/H)
        uint32_t flags;            // +0x4C bit0=VALID, bit1=CAMERA_CUT
        int64_t  ff14_present_us;  // +0x50 latest FF14 Blit/Present CLOCK_MONOTONIC us (atomic)
        int64_t  ff14_period_us;   // +0x58 EMA-smoothed FF14 frame period us (atomic)
        uint64_t reserved[4];      // +0x60..+0x7F
    };

    static_assert(sizeof(RlCameraFastPath) == 128, "RlCameraFastPath must be 128 bytes");
    static_assert(offsetof(RlCameraFastPath, seqlock)         == 0x00);
    static_assert(offsetof(RlCameraFastPath, camera_seq)      == 0x08);
    static_assert(offsetof(RlCameraFastPath, capture_mono_us) == 0x10);
    static_assert(offsetof(RlCameraFastPath, territory_id)    == 0x18);
    static_assert(offsetof(RlCameraFastPath, scene_epoch)     == 0x1C);
    static_assert(offsetof(RlCameraFastPath, pos)             == 0x20);
    static_assert(offsetof(RlCameraFastPath, look_at)         == 0x2C);
    static_assert(offsetof(RlCameraFastPath, up)              == 0x38);
    static_assert(offsetof(RlCameraFastPath, vfov_rad)        == 0x44);
    static_assert(offsetof(RlCameraFastPath, aspect)          == 0x48);
    static_assert(offsetof(RlCameraFastPath, flags)           == 0x4C);
    static_assert(offsetof(RlCameraFastPath, ff14_present_us) == 0x50);
    static_assert(offsetof(RlCameraFastPath, ff14_period_us)  == 0x58);
    static_assert(offsetof(RlCameraFastPath, reserved)        == 0x60);

    inline int64_t NowMonoUs() noexcept
    {
        struct timespec ts{};
        clock_gettime(CLOCK_MONOTONIC, &ts);
        return static_cast<int64_t>(ts.tv_sec) * 1'000'000LL + static_cast<int64_t>(ts.tv_nsec) / 1'000LL;
    }

    inline const RlCameraFastPath* MapFromShmPage(const void* ShmHeaderPage4K) noexcept
    {
        if (!ShmHeaderPage4K) return nullptr;
        return reinterpret_cast<const RlCameraFastPath*>(
            static_cast<const uint8_t*>(ShmHeaderPage4K) + kShmOffset);
    }

    // Zero-copy, lock-free Seqlock snapshot read of camera state (+0x00..+0x4F)
    // plus atomic read of FF14 present timing (+0x50..+0x58).
    inline bool TryReadCameraFastPath(const RlCameraFastPath* Src, RlCameraFastPath& Out) noexcept
    {
        if (!Src) return false;
        for (int Attempt = 0; Attempt < 8; ++Attempt)
        {
            const uint64_t Seq0 = __atomic_load_n(&Src->seqlock, __ATOMIC_ACQUIRE);
            if (Seq0 == 0 || (Seq0 & 1ULL) != 0ULL) continue;

            RlCameraFastPath Tmp{};
            Tmp.seqlock         = Seq0;
            Tmp.camera_seq      = __atomic_load_n(&Src->camera_seq, __ATOMIC_RELAXED);
            Tmp.capture_mono_us = __atomic_load_n(&Src->capture_mono_us, __ATOMIC_RELAXED);
            Tmp.territory_id    = __atomic_load_n(&Src->territory_id, __ATOMIC_RELAXED);
            Tmp.scene_epoch     = __atomic_load_n(&Src->scene_epoch, __ATOMIC_RELAXED);
            std::memcpy(Tmp.pos,     Src->pos,     sizeof(Tmp.pos));
            std::memcpy(Tmp.look_at, Src->look_at, sizeof(Tmp.look_at));
            std::memcpy(Tmp.up,      Src->up,      sizeof(Tmp.up));
            Tmp.vfov_rad        = Src->vfov_rad;
            Tmp.aspect          = Src->aspect;
            Tmp.flags           = __atomic_load_n(&Src->flags, __ATOMIC_RELAXED);

            std::atomic_thread_fence(std::memory_order_acquire);
            const uint64_t Seq1 = __atomic_load_n(&Src->seqlock, __ATOMIC_RELAXED);
            if (Seq0 == Seq1)
            {
                Tmp.ff14_present_us = __atomic_load_n(&Src->ff14_present_us, __ATOMIC_ACQUIRE);
                Tmp.ff14_period_us  = __atomic_load_n(&Src->ff14_period_us,  __ATOMIC_ACQUIRE);
                Out = Tmp;
                return true;
            }
        }
        return false;
    }

    inline bool TryReadPresentTiming(const RlCameraFastPath* Src, int64_t& OutPresentUs, int64_t& OutPeriodUs) noexcept
    {
        if (!Src) return false;
        OutPresentUs = __atomic_load_n(&Src->ff14_present_us, __ATOMIC_ACQUIRE);
        OutPeriodUs  = __atomic_load_n(&Src->ff14_period_us,  __ATOMIC_ACQUIRE);
        return OutPresentUs > 0 && OutPeriodUs >= 2'000 && OutPeriodUs <= 100'000;
    }
}
```

---

## 5. UE 5.7 临门注入与 Camera-to-Photon 端到端遥测打通

1. **主循环更新（`FCoreDelegates::OnSamplingInput`）**：
   - 在 `t.MaxFPS` 限帧睡眠结束后、`GEngine->Tick()` 之前调用 `TryReadCameraFastPath`。
   - 若 `(Cam.flags & kFlagValid) != 0` 且 `Cam.territory_id == ActiveTerritory`，直接直通设置相机（`Alpha = 1.0`，禁止指数低通滤波），若 `(Cam.flags & kFlagCameraCut) != 0` 触发 `bCameraCut = true` 重置 TSR 历史。
2. **临构建 `FSceneView` 前最后一微秒注入（`FXivSceneViewExtension::SetupViewPoint`）**：
   - 在 `SetupViewPoint(APlayerController*, FMinimalViewInfo& OutViewInfo)` 中再次调用 `TryReadCameraFastPath`，用最新 SHM 相机覆写 `OutViewInfo.Location` / `Rotation` / `FOV` / `AspectRatio`（`SetupViewPoint` 位于 `CalcSceneViewInitOptions` 之前，TSR `PrevViewInfo` Motion Vector、VSM Clipmap 与视锥裁剪均由此统一派生，零鬼影、零错位）。
   - 记录实际注入渲染的 `(Cam.camera_seq, Cam.scene_epoch, Cam.capture_mono_us)`，通过 `ENQUEUE_RENDER_COMMAND` 写入 SHM `0x300` RT Marker（`Marker[1] = camera_seq`, `Marker[2] = scene_epoch`, `Marker[3] = capture_mono_us`）。
3. **自动透传至 RenderLab `ProfilePanel`**：
   - Vulkan Layer `consumer.inc` 在 `PRESENT_SRC_KHR` 捕获时读取 `0x300` Marker，并写入 `RlRingSlot.marker_camera_seq` / `RlRingSlot.marker_capture_us`。
   - FF14 `GpuFrameBridge` / `GpuStats` 读取后计算 `BlitUs - Frame.CaptureUs`，在 `ProfilePanel` 实时显示真实的 **Camera-to-Photon (ms)**（均值 / P95）。

---

## 6. UE 跨进程相位锁定节拍器（Phase-Locked Pacing）公式

设：
- $t_{\text{now}}$ = `XivCameraFastPath::NowMonoUs()`
- $T_p$ = `ff14_present_us`（FF14 最近一次 `Blit` 的单调微秒时间）
- $P_{\text{ff14}}$ = `ff14_period_us`（FF14 EMA 帧周期，如 `6944 us` @ 144Hz 或 `16667 us` @ 60Hz）
- $\hat{T}_{\text{ue}}$ = UE 最近 32 帧端到端渲染耗时（从 `OnSamplingInput` 采相机到 `RlRingSlot` 发布 `READY`）的 **P90 估计值**
- $M_{\text{safety}}$ = 提前落地安全余量，建议 **`1,500 us`（1.5 ms）**
- $F_{\text{cap}}$ = 用户设定的 `t.MaxFPS`（若为 `0` 则不限）

### 6.1 自动整数分频选择（消灭 `2-3-2-3` 拍频抖动）
选择最小正整数分频比 $k \in \{1, 2, 3, 4\}$，使目标周期 $P_{\text{target}} = k \cdot P_{\text{ff14}}$ 同时满足：
$$
P_{\text{target}} \ge \hat{T}_{\text{ue}} + M_{\text{safety}} \quad \text{且} \quad P_{\text{target}} \ge \begin{cases} \frac{10^6}{F_{\text{cap}}} & F_{\text{cap}} > 0 \\ 0 & F_{\text{cap}} = 0 \end{cases}
$$
典型例子：
- **144 Hz FF14**（$P_{\text{ff14}} = 6944\text{ us}$），UE $\hat{T}_{\text{ue}} = 8.0\text{ ms}$：自动选 $k = 2 \Rightarrow P_{\text{target}} = 13888\text{ us}$（**稳态 72 Hz，1:2 完美锁相**，彻底消除 60Hz 对 144Hz 的 `2-3-2-3` 拍频）。
- **120 Hz FF14**（$P_{\text{ff14}} = 8333\text{ us}$），UE $\hat{T}_{\text{ue}} = 6.5\text{ ms}$：自动选 $k = 1 \Rightarrow P_{\text{target}} = 8333\text{ us}$（**1:1 120 Hz 锁相**）。

### 6.2 目标唤醒时刻 $T_{\text{start}}$ 计算
将 $T_p$ 按周期 $P_{\text{target}}$ 向前推算至严格大于 $t_{\text{now}} + \hat{T}_{\text{ue}} + M_{\text{safety}}$ 的最近一次 FF14 `PollGpu`/`Blit` 锚点 $T_{\text{poll}}$：
$$
n = \left\lceil \frac{(t_{\text{now}} + \hat{T}_{\text{ue}} + M_{\text{safety}}) - T_p}{P_{\text{target}}} \right\rceil, \qquad
T_{\text{poll}} = T_p + \max(1, n) \cdot P_{\text{target}}
$$
$$
T_{\text{start}} = T_{\text{poll}} - \hat{T}_{\text{ue}} - M_{\text{safety}}
$$

### 6.3 混合睡眠 + 精调唤醒
- 仅在 `TryReadPresentTiming` 成功且 `0 <= t_now - T_p < 2_000_000` 时启用锁相；否则回退常规 `t.MaxFPS`。
- 令 $\Delta = T_{\text{start}} - t_{\text{now}}$，截断至 `[0, P_target]`：
  - 若 $\Delta > 1,000\text{ us}$：调用 `clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, ...)` 睡至 $T_{\text{start}} - 500\text{ us}$；
  - 剩余 `<= 500 us`：轻量 `pause` / `_mm_pause()` 忙等至 $t_{\text{now}} \ge T_{\text{start}}$，随后立刻读取 SHM `0x980` 相机开跑！
- **预期效果**：UE 渲染结果恰好在 FF14 `PollGpu()` 前 **`1.5–2.0 ms`** 置 `READY`，`PublishToCopy` 从 `0–16.7 ms`（均值 `8.3 ms`）稳定收敛至 **`~1.5–2.0 ms`**，且 `dropped_overwrite ≈ 0`。
