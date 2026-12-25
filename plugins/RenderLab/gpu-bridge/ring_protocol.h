#ifndef RENDERLAB_RING_PROTOCOL_H
#define RENDERLAB_RING_PROTOCOL_H

/*
 * Backend-agnostic 3-slot Ring Buffer control header stored inside the 4096-byte
 * RenderLab shared memory header page (/dev/shm/ffxiv_renderlab.shm) at offset 0x700.
 *
 * Design invariants:
 * - Zero Linux FD or Vulkan-specific fields: shared_handle is an opaque 64-bit GPU
 *   handle (e.g. DXGI shared HANDLE on Wine/DXVK or native Windows).
 * - Fixed little-endian 64-bit aligned layout; each slot occupies 128 bytes (2 cache lines)
 *   to eliminate false sharing across producer, watcher, and consumer threads.
 * - Strictly lock-free atomic slot state machine:
 *       FREE (0) -> WRITING (1) -> READY (2) -> READING (3) -> FREE (0)
 *   with drop-oldest reclaim:
 *       READY (2) -> WRITING (1)  (producer reclaims oldest unread READY slot when no FREE slot)
 *       READY (2) -> READING (3) -> FREE (0) (consumer skips older READY slots in favor of newest)
 */

#include <stdbool.h>
#include <stddef.h>
#include <stdint.h>

#ifdef __cplusplus
extern "C" {
#endif

#define RL_RING_SHM_OFFSET 0x700u
#define RL_RING_MAGIC 0x47524C52u /* "RLRG" */
#define RL_RING_VERSION 2u
#define RL_RING_MAX_SLOTS 3u
#define RL_RING_INVALID_SLOT 0xFFFFFFFFu

#define RL_RING_FLAG_ACTIVE (1u << 0)
#define RL_RING_FLAG_SHUTTING_DOWN (1u << 1)

#define RL_SLOT_FREE 0u
#define RL_SLOT_WRITING 1u
#define RL_SLOT_READY 2u
#define RL_SLOT_READING 3u

typedef struct RlRingSlot {
    uint32_t state;              /* +0x00 atomic: RL_SLOT_* */
    uint32_t slot_generation;    /* +0x04 generation that owns this slot */
    uint64_t shared_handle;      /* +0x08 backend-agnostic opaque shared texture handle */
    uint64_t frame_seq;          /* +0x10 monotonic frame sequence within generation */
    int64_t submit_mono_us;      /* +0x18 monotonic capture/submit timestamp (us) */
    int64_t ready_unix_ms;       /* +0x20 wall-clock unix ms when GPU write finished */
    int64_t submit_duration_us;  /* +0x28 CPU submit duration (us) */
    int64_t fence_wait_us;       /* +0x30 GPU completion / fence wait duration (us) */
    int64_t producer_total_us;   /* +0x38 capture-to-READY total duration (us) */
    int64_t marker_camera_seq;   /* +0x40 UE RT marker camera seq */
    int64_t marker_epoch;        /* +0x48 UE RT marker scene epoch */
    int64_t marker_capture_us;   /* +0x50 UE RT marker captureUs */
    int64_t marker_render_frame; /* +0x58 UE RT marker render frame */
    int64_t marker_unix_ms;      /* +0x60 UE RT marker wall-clock unix ms */
    int64_t reserved[3];         /* +0x68..+0x7F pad to 128 bytes */
} RlRingSlot;

typedef struct RlRingHeader {
    /* Cache line 0 (+0x00..+0x3F): session & format metadata */
    uint32_t magic;                /* +0x00 RL_RING_MAGIC */
    uint32_t protocol_version;     /* +0x04 RL_RING_VERSION (2) */
    uint32_t slot_count;           /* +0x08 1..RL_RING_MAX_SLOTS (default 3) */
    uint32_t flags;                /* +0x0C RL_RING_FLAG_* */
    uint32_t width;                /* +0x10 frame width in pixels */
    uint32_t height;               /* +0x14 frame height in pixels */
    uint32_t dxgi_format;          /* +0x18 DXGI_FORMAT (28 = RGBA8_UNORM) */
    uint32_t generation;           /* +0x1C monotonic generation (increments on open/resize/reconnect) */
    uint64_t session_id;           /* +0x20 non-zero random session ID; 0 = inactive */
    int64_t producer_heartbeat_ms; /* +0x28 producer/supervisor wall-clock unix ms */
    int64_t consumer_heartbeat_ms; /* +0x30 consumer wall-clock unix ms */
    uint64_t reserved0;            /* +0x38 */

    /* Cache line 1 (+0x40..+0x7F): hot producer publication & telemetry */
    uint64_t latest_ready_seq;                 /* +0x40 highest frame_seq published READY */
    uint32_t latest_ready_slot;                /* +0x48 slot index for latest_ready_seq */
    uint32_t pad1;                             /* +0x4C */
    uint64_t producer_produced_count;          /* +0x50 total frames published READY */
    uint64_t producer_dropped_overwrite_count; /* +0x58 READY slots reclaimed (drop-oldest) */
    uint64_t producer_dropped_busy_count;      /* +0x60 presents skipped because all slots busy */
    uint64_t producer_slot_hits;               /* +0x68 presents that acquired a FREE slot */
    uint64_t producer_present_count;           /* +0x70 total offscreen presents observed */
    int64_t producer_last_fence_wait_us;       /* +0x78 last fence wait latency (us) */

    /* Cache line 2 (+0x80..+0xBF): hot consumer telemetry */
    uint64_t consumer_ack_seq;             /* +0x80 highest frame_seq released back to FREE */
    uint64_t consumer_consumed_count;      /* +0x88 total unique frames completed by consumer */
    uint64_t consumer_skipped_older_count; /* +0x90 older READY slots skipped by consumer */
    int64_t consumer_last_query_wait_us;   /* +0x98 last D3D11 event query wait latency (us) */
    uint64_t reserved1[4];                 /* +0xA0..+0xBF */

    /* Per-slot descriptors (+0xC0..+0x23F): 3 * 128 = 384 bytes */
    RlRingSlot slots[RL_RING_MAX_SLOTS];
} RlRingHeader;

#if defined(__cplusplus)
static_assert(sizeof(RlRingSlot) == 128, "RlRingSlot must be 128 bytes");
static_assert(offsetof(RlRingHeader, latest_ready_seq) == 0x40, "cache line 1 offset");
static_assert(offsetof(RlRingHeader, consumer_ack_seq) == 0x80, "cache line 2 offset");
static_assert(offsetof(RlRingHeader, slots) == 0xC0, "slots offset");
static_assert(sizeof(RlRingHeader) == 0x240, "RlRingHeader must be 576 bytes");
static_assert(RL_RING_SHM_OFFSET + sizeof(RlRingHeader) <= 4096, "must fit in 4096-byte header page");
#elif defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(RlRingSlot) == 128, "RlRingSlot must be 128 bytes");
_Static_assert(offsetof(RlRingHeader, latest_ready_seq) == 0x40, "cache line 1 offset");
_Static_assert(offsetof(RlRingHeader, consumer_ack_seq) == 0x80, "cache line 2 offset");
_Static_assert(offsetof(RlRingHeader, slots) == 0xC0, "slots offset");
_Static_assert(sizeof(RlRingHeader) == 0x240, "RlRingHeader must be 576 bytes");
_Static_assert(RL_RING_SHM_OFFSET + sizeof(RlRingHeader) <= 4096, "must fit in 4096-byte header page");
#endif

static inline int rl_ring_producer_acquire(RlRingHeader *hdr, uint32_t *cursor, bool *was_overwrite) {
    uint32_t n = __atomic_load_n(&hdr->slot_count, __ATOMIC_RELAXED);
    if (n == 0 || n > RL_RING_MAX_SLOTS) return -1;
    uint32_t start = cursor ? (*cursor % n) : 0;

    for (int attempt = 0; attempt < 2; attempt++) {
        /* Pass 1: prefer a FREE slot in round-robin order */
        for (uint32_t i = 0; i < n; i++) {
            uint32_t idx = (start + i) % n;
            uint32_t expected = RL_SLOT_FREE;
            if (__atomic_compare_exchange_n(&hdr->slots[idx].state, &expected, RL_SLOT_WRITING,
                                            false, __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
                if (cursor) *cursor = (idx + 1) % n;
                if (was_overwrite) *was_overwrite = false;
                __atomic_add_fetch(&hdr->producer_slot_hits, 1, __ATOMIC_RELAXED);
                return (int)idx;
            }
        }

        /* Pass 2: drop-oldest unread READY slot (never touch WRITING or READING) */
        int best = -1;
        uint64_t oldest_seq = UINT64_MAX;
        for (uint32_t idx = 0; idx < n; idx++) {
            uint32_t st = __atomic_load_n(&hdr->slots[idx].state, __ATOMIC_ACQUIRE);
            if (st == RL_SLOT_READY) {
                uint64_t seq = __atomic_load_n(&hdr->slots[idx].frame_seq, __ATOMIC_RELAXED);
                if (best < 0 || seq < oldest_seq) {
                    best = (int)idx;
                    oldest_seq = seq;
                }
            }
        }
        if (best < 0) break;

        uint32_t expected = RL_SLOT_READY;
        if (__atomic_compare_exchange_n(&hdr->slots[best].state, &expected, RL_SLOT_WRITING,
                                        false, __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
            if (cursor) *cursor = ((uint32_t)best + 1) % n;
            if (was_overwrite) *was_overwrite = true;
            __atomic_add_fetch(&hdr->producer_dropped_overwrite_count, 1, __ATOMIC_RELAXED);
            return best;
        }
    }

    __atomic_add_fetch(&hdr->producer_dropped_busy_count, 1, __ATOMIC_RELAXED);
    return -1;
}

static inline void rl_ring_producer_publish(RlRingHeader *hdr, uint32_t slot_idx,
                                            uint32_t expected_gen, uint64_t frame_seq,
                                            int64_t ready_unix_ms, int64_t fence_wait_us,
                                            int64_t total_us) {
    if (slot_idx >= RL_RING_MAX_SLOTS) return;
    RlRingSlot *slot = &hdr->slots[slot_idx];
    uint32_t cur_gen = __atomic_load_n(&hdr->generation, __ATOMIC_ACQUIRE);
    uint64_t cur_sess = __atomic_load_n(&hdr->session_id, __ATOMIC_ACQUIRE);
    if (cur_gen != expected_gen || cur_sess == 0) {
        uint32_t expected = RL_SLOT_WRITING;
        __atomic_compare_exchange_n(&slot->state, &expected, RL_SLOT_FREE,
                                    false, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
        return;
    }

    __atomic_store_n(&slot->ready_unix_ms, ready_unix_ms, __ATOMIC_RELAXED);
    __atomic_store_n(&slot->fence_wait_us, fence_wait_us, __ATOMIC_RELAXED);
    __atomic_store_n(&slot->producer_total_us, total_us, __ATOMIC_RELAXED);
    __atomic_store_n(&slot->slot_generation, expected_gen, __ATOMIC_RELAXED);
    __atomic_store_n(&slot->frame_seq, frame_seq, __ATOMIC_RELAXED);

    uint32_t expected = RL_SLOT_WRITING;
    if (__atomic_compare_exchange_n(&slot->state, &expected, RL_SLOT_READY,
                                    false, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) {
        __atomic_store_n(&hdr->latest_ready_slot, slot_idx, __ATOMIC_RELAXED);
        __atomic_store_n(&hdr->latest_ready_seq, frame_seq, __ATOMIC_RELEASE);
        __atomic_add_fetch(&hdr->producer_produced_count, 1, __ATOMIC_RELAXED);
        __atomic_store_n(&hdr->producer_last_fence_wait_us, fence_wait_us, __ATOMIC_RELAXED);
        __atomic_store_n(&hdr->producer_heartbeat_ms, ready_unix_ms, __ATOMIC_RELAXED);
    }
}

static inline void rl_ring_producer_abort(RlRingHeader *hdr, uint32_t slot_idx) {
    if (slot_idx >= RL_RING_MAX_SLOTS) return;
    uint32_t expected = RL_SLOT_WRITING;
    __atomic_compare_exchange_n(&hdr->slots[slot_idx].state, &expected, RL_SLOT_FREE,
                                false, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
}

static inline int rl_ring_consumer_claim_latest(RlRingHeader *hdr, uint32_t expected_gen,
                                                uint64_t min_seq_exclusive, uint64_t *out_seq) {
    uint32_t n = __atomic_load_n(&hdr->slot_count, __ATOMIC_RELAXED);
    if (n == 0 || n > RL_RING_MAX_SLOTS) return -1;

    uint64_t latest = __atomic_load_n(&hdr->latest_ready_seq, __ATOMIC_ACQUIRE);
    if (latest <= min_seq_exclusive) return -1;

    for (int attempt = 0; attempt < 4; attempt++) {
        int best = -1;
        uint64_t best_seq = min_seq_exclusive;
        for (uint32_t i = 0; i < n; i++) {
            uint32_t st = __atomic_load_n(&hdr->slots[i].state, __ATOMIC_ACQUIRE);
            if (st != RL_SLOT_READY) continue;
            uint32_t sgen = __atomic_load_n(&hdr->slots[i].slot_generation, __ATOMIC_RELAXED);
            uint64_t seq = __atomic_load_n(&hdr->slots[i].frame_seq, __ATOMIC_RELAXED);
            if (sgen == expected_gen && seq > best_seq) {
                best = (int)i;
                best_seq = seq;
            }
        }
        if (best < 0) return -1;

        uint32_t expected = RL_SLOT_READY;
        if (__atomic_compare_exchange_n(&hdr->slots[best].state, &expected, RL_SLOT_READING,
                                        false, __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
            uint32_t sgen = __atomic_load_n(&hdr->slots[best].slot_generation, __ATOMIC_RELAXED);
            uint64_t seq = __atomic_load_n(&hdr->slots[best].frame_seq, __ATOMIC_RELAXED);
            if (sgen != expected_gen || seq <= min_seq_exclusive) {
                uint32_t cur = RL_SLOT_READING;
                __atomic_compare_exchange_n(&hdr->slots[best].state, &cur, RL_SLOT_FREE,
                                            false, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
                continue;
            }

            /* ABA-safe reclaim of strictly older READY slots */
            for (uint32_t i = 0; i < n; i++) {
                if ((int)i == best) continue;
                uint32_t st = __atomic_load_n(&hdr->slots[i].state, __ATOMIC_ACQUIRE);
                if (st != RL_SLOT_READY) continue;
                uint32_t exp_ready = RL_SLOT_READY;
                if (__atomic_compare_exchange_n(&hdr->slots[i].state, &exp_ready, RL_SLOT_READING,
                                                false, __ATOMIC_ACQ_REL, __ATOMIC_RELAXED)) {
                    uint64_t oseq = __atomic_load_n(&hdr->slots[i].frame_seq, __ATOMIC_RELAXED);
                    uint32_t ogen = __atomic_load_n(&hdr->slots[i].slot_generation, __ATOMIC_RELAXED);
                    uint32_t cur = RL_SLOT_READING;
                    if (ogen != expected_gen || oseq < seq) {
                        __atomic_compare_exchange_n(&hdr->slots[i].state, &cur, RL_SLOT_FREE,
                                                    false, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
                        __atomic_add_fetch(&hdr->consumer_skipped_older_count, 1, __ATOMIC_RELAXED);
                    } else {
                        /* Producer already published a newer frame here; restore READY */
                        __atomic_compare_exchange_n(&hdr->slots[i].state, &cur, RL_SLOT_READY,
                                                    false, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
                    }
                }
            }

            if (out_seq) *out_seq = seq;
            return best;
        }
    }
    return -1;
}

static inline bool rl_ring_consumer_release(RlRingHeader *hdr, uint32_t expected_gen,
                                            uint32_t slot_idx, uint64_t frame_seq,
                                            int64_t query_wait_us, int64_t now_unix_ms) {
    if (slot_idx >= RL_RING_MAX_SLOTS) return false;
    uint32_t expected = RL_SLOT_READING;
    bool released = __atomic_compare_exchange_n(&hdr->slots[slot_idx].state, &expected, RL_SLOT_FREE,
                                                false, __ATOMIC_RELEASE, __ATOMIC_RELAXED);
    if (!released) return false;

    if (__atomic_load_n(&hdr->generation, __ATOMIC_ACQUIRE) == expected_gen) {
        uint64_t prev_ack = __atomic_load_n(&hdr->consumer_ack_seq, __ATOMIC_RELAXED);
        while (frame_seq > prev_ack &&
               !__atomic_compare_exchange_n(&hdr->consumer_ack_seq, &prev_ack, frame_seq,
                                            true, __ATOMIC_RELEASE, __ATOMIC_RELAXED)) {
        }
        __atomic_add_fetch(&hdr->consumer_consumed_count, 1, __ATOMIC_RELAXED);
        if (query_wait_us >= 0)
            __atomic_store_n(&hdr->consumer_last_query_wait_us, query_wait_us, __ATOMIC_RELAXED);
        __atomic_store_n(&hdr->consumer_heartbeat_ms, now_unix_ms, __ATOMIC_RELAXED);
    }
    return true;
}

/*
 * Lock-free 128-byte (2 cache lines, 64B aligned) Seqlock Camera Fast-Path &
 * FF14 Present Phase-Lock block stored at SHM offset 0x980..0x9FF.
 *
 * Concurrency invariant:
 * - FF14 Framework thread writes camera fields (+0x08..+0x4F) bracketed by seqlock (+0x00).
 *   It NEVER touches +0x50 (ff14_present_us) or +0x58 (ff14_period_us).
 * - FF14 Render thread atomically updates ff14_period_us (+0x58) and ff14_present_us (+0x50)
 *   independently without acquiring the camera seqlock.
 * - Clock domain: capture_mono_us and ff14_present_us use CLOCK_MONOTONIC microseconds
 *   (empirically identical across Wine QueryPerformanceCounter and Linux CLOCK_MONOTONIC).
 */
#define RL_CAMERA_SHM_OFFSET 0x980u
#define RL_CAMERA_FLAG_VALID (1u << 0)
#define RL_CAMERA_FLAG_CUT   (1u << 1)

typedef struct RlCameraFastPath {
    /* Cache line 0 (+0x00..+0x3F) */
    uint64_t seqlock;         /* +0x00 odd=write in progress, even(>0)=stable */
    uint64_t camera_seq;      /* +0x08 monotonic camera frame sequence */
    int64_t  capture_mono_us; /* +0x10 CLOCK_MONOTONIC microseconds at FF14 camera capture */
    uint32_t territory_id;    /* +0x18 FFXIV TerritoryType ID */
    uint32_t scene_epoch;     /* +0x1C SceneSync epoch counter */
    float    pos[3];          /* +0x20 FFXIV world coordinates (m) */
    float    look_at[3];      /* +0x2C FFXIV look-at world point (m) */
    float    up[3];           /* +0x38 normalized up vector (+0x38..+0x43) */

    /* Cache line 1 (+0x40..+0x7F): up[2] at +0x40, then scalar camera & present timing */
    float    vfov_rad;        /* +0x44 vertical FOV in radians */
    float    aspect;          /* +0x48 viewport aspect ratio (W/H) */
    uint32_t flags;           /* +0x4C bit0=VALID, bit1=CAMERA_CUT */
    int64_t  ff14_present_us; /* +0x50 latest FF14 Blit/Present CLOCK_MONOTONIC us (atomic) */
    int64_t  ff14_period_us;  /* +0x58 EMA-smoothed FF14 frame period in us (atomic) */
    uint64_t reserved[4];     /* +0x60..+0x7F reserved for future extensions */
} RlCameraFastPath;

#if defined(__cplusplus)
static_assert(sizeof(RlCameraFastPath) == 128, "RlCameraFastPath must be 128 bytes");
static_assert(offsetof(RlCameraFastPath, seqlock) == 0x00, "seqlock offset");
static_assert(offsetof(RlCameraFastPath, camera_seq) == 0x08, "camera_seq offset");
static_assert(offsetof(RlCameraFastPath, capture_mono_us) == 0x10, "capture_mono_us offset");
static_assert(offsetof(RlCameraFastPath, territory_id) == 0x18, "territory_id offset");
static_assert(offsetof(RlCameraFastPath, scene_epoch) == 0x1C, "scene_epoch offset");
static_assert(offsetof(RlCameraFastPath, pos) == 0x20, "pos offset");
static_assert(offsetof(RlCameraFastPath, look_at) == 0x2C, "look_at offset");
static_assert(offsetof(RlCameraFastPath, up) == 0x38, "up offset");
static_assert(offsetof(RlCameraFastPath, vfov_rad) == 0x44, "vfov_rad offset");
static_assert(offsetof(RlCameraFastPath, aspect) == 0x48, "aspect offset");
static_assert(offsetof(RlCameraFastPath, flags) == 0x4C, "flags offset");
static_assert(offsetof(RlCameraFastPath, ff14_present_us) == 0x50, "ff14_present_us offset");
static_assert(offsetof(RlCameraFastPath, ff14_period_us) == 0x58, "ff14_period_us offset");
static_assert(offsetof(RlCameraFastPath, reserved) == 0x60, "reserved offset");
static_assert(RL_CAMERA_SHM_OFFSET >= RL_RING_SHM_OFFSET + sizeof(RlRingHeader), "must not overlap ring header");
static_assert((RL_CAMERA_SHM_OFFSET % 64u) == 0u, "must be 64-byte cache-line aligned");
static_assert(RL_CAMERA_SHM_OFFSET + sizeof(RlCameraFastPath) <= 4096u, "must fit in 4096-byte header page");
#elif defined(__STDC_VERSION__) && __STDC_VERSION__ >= 201112L
_Static_assert(sizeof(RlCameraFastPath) == 128, "RlCameraFastPath must be 128 bytes");
_Static_assert(offsetof(RlCameraFastPath, seqlock) == 0x00, "seqlock offset");
_Static_assert(offsetof(RlCameraFastPath, capture_mono_us) == 0x10, "capture_mono_us offset");
_Static_assert(offsetof(RlCameraFastPath, pos) == 0x20, "pos offset");
_Static_assert(offsetof(RlCameraFastPath, flags) == 0x4C, "flags offset");
_Static_assert(offsetof(RlCameraFastPath, ff14_present_us) == 0x50, "ff14_present_us offset");
_Static_assert(offsetof(RlCameraFastPath, ff14_period_us) == 0x58, "ff14_period_us offset");
_Static_assert(offsetof(RlCameraFastPath, reserved) == 0x60, "reserved offset");
_Static_assert(RL_CAMERA_SHM_OFFSET >= RL_RING_SHM_OFFSET + sizeof(RlRingHeader), "must not overlap ring header");
_Static_assert((RL_CAMERA_SHM_OFFSET % 64u) == 0u, "must be 64-byte cache-line aligned");
_Static_assert(RL_CAMERA_SHM_OFFSET + sizeof(RlCameraFastPath) <= 4096u, "must fit in 4096-byte header page");
#endif

static inline bool rl_camera_fastpath_try_read(const RlCameraFastPath *src, RlCameraFastPath *out) {
    if (!src || !out) return false;
    for (int attempt = 0; attempt < 8; attempt++) {
        uint64_t seq0 = __atomic_load_n(&src->seqlock, __ATOMIC_ACQUIRE);
        if (seq0 == 0 || (seq0 & 1u) != 0u) continue;

        RlCameraFastPath tmp;
        tmp.seqlock = seq0;
        tmp.camera_seq = __atomic_load_n(&src->camera_seq, __ATOMIC_RELAXED);
        tmp.capture_mono_us = __atomic_load_n(&src->capture_mono_us, __ATOMIC_RELAXED);
        tmp.territory_id = __atomic_load_n(&src->territory_id, __ATOMIC_RELAXED);
        tmp.scene_epoch = __atomic_load_n(&src->scene_epoch, __ATOMIC_RELAXED);
        for (int i = 0; i < 3; i++) tmp.pos[i] = src->pos[i];
        for (int i = 0; i < 3; i++) tmp.look_at[i] = src->look_at[i];
        for (int i = 0; i < 3; i++) tmp.up[i] = src->up[i];
        tmp.vfov_rad = src->vfov_rad;
        tmp.aspect = src->aspect;
        tmp.flags = __atomic_load_n(&src->flags, __ATOMIC_RELAXED);

        __atomic_thread_fence(__ATOMIC_ACQUIRE);
        uint64_t seq1 = __atomic_load_n(&src->seqlock, __ATOMIC_RELAXED);
        if (seq0 == seq1) {
            tmp.ff14_present_us = __atomic_load_n(&src->ff14_present_us, __ATOMIC_ACQUIRE);
            tmp.ff14_period_us = __atomic_load_n(&src->ff14_period_us, __ATOMIC_ACQUIRE);
            for (int i = 0; i < 4; i++) tmp.reserved[i] = 0;
            *out = tmp;
            return true;
        }
    }
    return false;
}

#ifdef __cplusplus
}
#endif

#endif /* RENDERLAB_RING_PROTOCOL_H */
