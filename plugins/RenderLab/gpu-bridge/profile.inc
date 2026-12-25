// Linux x86_64, RenderLab shared memory header + UE RT marker reader. No file I/O in hot path.
#include <chrono>
#include <fcntl.h>
#include <sys/mman.h>
#include <sys/stat.h>
#include "ring_protocol.h"

static uint8_t *shmPage;
static int64_t *profile;
static RlRingHeader *ringHdr;

struct MarkerSnapshot {
    int64_t camera;
    int64_t epoch;
    int64_t captureUs;
    int64_t renderFrame;
    int64_t markerMs;
};

static void openShm() {
    if (shmPage) return;
    const char *path = getenv("RL_SHM");
    if (!path || !*path) path = getenv("RL_PROFILE");
    if (!path || !*path) return;
    int fd = open(path, O_RDWR | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK);
    if (fd < 0) return;
    struct stat info{};
    if (!fstat(fd, &info) && S_ISREG(info.st_mode) && info.st_uid == geteuid() && info.st_size >= 4096) {
        auto page = mmap(nullptr, 4096, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
        if (page != MAP_FAILED) {
            uint64_t hdr0 = *static_cast<uint64_t *>(page);
            auto *candRing = reinterpret_cast<RlRingHeader *>(static_cast<uint8_t *>(page) + RL_RING_SHM_OFFSET);
            if (hdr0 == 0x1424c5258ULL || candRing->magic == RL_RING_MAGIC) {
                shmPage = static_cast<uint8_t *>(page);
                profile = static_cast<int64_t *>(page);
                ringHdr = candRing;
            } else {
                munmap(page, 4096);
            }
        }
    }
    close(fd);
}

static void closeShm() {
    if (shmPage) {
        munmap(shmPage, 4096);
        shmPage = nullptr;
        profile = nullptr;
        ringHdr = nullptr;
    }
}

using Clock = std::chrono::steady_clock;

static int64_t microsSince(Clock::time_point start) {
    return std::chrono::duration_cast<std::chrono::microseconds>(Clock::now() - start).count();
}

static int64_t monoNowUs() {
    return std::chrono::duration_cast<std::chrono::microseconds>(Clock::now().time_since_epoch()).count();
}

static int64_t unixNowMs() {
    return std::chrono::duration_cast<std::chrono::milliseconds>(
               std::chrono::system_clock::now().time_since_epoch())
        .count();
}

static MarkerSnapshot readMarker() {
    MarkerSnapshot snap{};
    if (!profile) return snap;
    auto marker = profile + 0x300 / 8;
    auto before = __atomic_load_n(marker, __ATOMIC_ACQUIRE);
    snap.camera = __atomic_load_n(marker + 1, __ATOMIC_RELAXED);
    snap.epoch = __atomic_load_n(marker + 2, __ATOMIC_RELAXED);
    snap.captureUs = __atomic_load_n(marker + 3, __ATOMIC_RELAXED);
    snap.renderFrame = __atomic_load_n(marker + 4, __ATOMIC_RELAXED);
    snap.markerMs = __atomic_load_n(marker + 5, __ATOMIC_RELAXED);
    __atomic_thread_fence(__ATOMIC_ACQUIRE);
    if (!before || (before & 1) || before != __atomic_load_n(marker, __ATOMIC_RELAXED))
        snap = {};
    return snap;
}
