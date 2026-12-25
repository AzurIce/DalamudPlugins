#define VK_NO_PROTOTYPES
#include <vulkan/vk_layer.h>
#include <sys/socket.h>
#include <sys/un.h>
#include <unistd.h>
#include <fcntl.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <condition_variable>
#include <thread>
#include <deque>
#include <atomic>
#include <unordered_set>
#include <unordered_map>
#include <cstdint>

#define LOG(...)                                                                                           \
    do {                                                                                                   \
        fprintf(stderr, "[RenderLab] " __VA_ARGS__);                                                       \
        fprintf(stderr, "\n");                                                                             \
        fflush(stderr);                                                                                    \
    } while (0)
#define FN(name) ((PFN_vk##name)nextD(device, "vk" #name))
#define S(T, n, tag)                                                                                       \
    Vk##T n { VK_STRUCTURE_TYPE_##tag }

#include "profile.inc"

// Explicit layer scoped to two single-device clients: the DXVK owner and offscreen UE.
// Never installed system-wide or loaded in the FFXIV process.
static PFN_vkGetInstanceProcAddr nextI;
static PFN_vkGetDeviceProcAddr nextD;
static VkInstance instance;
static VkDevice device;
static bool owner;
static uint8_t uuid[16];
static uint32_t defaultQueueFamily = 0;

// Wire metadata for 1..3 shared textures exchanged over AF_UNIX SCM_RIGHTS.
static constexpr uint32_t BATCH_MAGIC = 0x33424C52u; // "RLB3"
static constexpr uint32_t BATCH_VERSION = 2u;

struct SlotInfo {
    uint8_t uuid[16];
    uint32_t width, height, format, flags, usage, types[32], count, memType;
    uint64_t bytes;
};

struct BatchMeta {
    uint32_t magic;
    uint32_t version;
    uint32_t slotCount;
    uint32_t generation;
    SlotInfo slots[RL_RING_MAX_SLOTS];
};

static std::mutex guard;
static std::unordered_set<VkImage> candidates;
static std::unordered_map<VkImage, VkExtent2D> candidateExtents;
static std::unordered_map<VkQueue, uint32_t> queueFamilies;
static std::atomic<VkImage> source{VK_NULL_HANDLE};
static std::atomic<unsigned> width{0}, height{0};
static uint32_t configuredSlots = RL_RING_MAX_SLOTS;

// Owner-side state for batching 3 DXVK shared textures into a single SCM_RIGHTS send.
static std::unordered_map<VkImage, SlotInfo> ownerImages;
static std::unordered_map<VkDeviceMemory, SlotInfo> ownerMemories;
static BatchMeta ownerBatch{};
static int ownerBatchFds[RL_RING_MAX_SLOTS] = {-1, -1, -1};
static uint32_t ownerBatchCount = 0;
static uint32_t ownerGeneration = 0;

template <class T> static T *link(const void *node, VkStructureType tag) {
    auto p = (T *)node;
    while (p && (p->sType != tag || p->function != VK_LAYER_LINK_INFO))
        p = (T *)p->pNext;
    return p;
}

static uint32_t readSlotCountEnv() {
    const char *s = getenv("RL_SLOTS");
    if (!s || !*s) return RL_RING_MAX_SLOTS;
    int v = atoi(s);
    if (v < 1) return 1;
    if (v > (int)RL_RING_MAX_SLOTS) return RL_RING_MAX_SLOTS;
    return (uint32_t)v;
}

static bool consumerModeEnabled() {
    if (getenv("RL_OWNER")) return false;
    return getenv("RL_SHM") || getenv("RL_PROFILE") || getenv("RL_SOCKET") || getenv("RL_ARM");
}

static VkResult createInstance(const VkInstanceCreateInfo *ci, const VkAllocationCallbacks *a,
                               VkInstance *out) {
    auto p = link<VkLayerInstanceCreateInfo>(ci->pNext, VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO);
    if (!p)
        return VK_ERROR_INITIALIZATION_FAILED;
    nextI = p->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    p->u.pLayerInfo = p->u.pLayerInfo->pNext;
    auto r = ((PFN_vkCreateInstance)nextI(nullptr, "vkCreateInstance"))(ci, a, out);
    if (!r)
        instance = *out;
    return r;
}

static VkResult createDevice(VkPhysicalDevice gpu, const VkDeviceCreateInfo *ci,
                             const VkAllocationCallbacks *a, VkDevice *out) {
    auto p = link<VkLayerDeviceCreateInfo>(ci->pNext, VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO);
    if (!p)
        return VK_ERROR_INITIALIZATION_FAILED;
    auto get = p->u.pLayerInfo->pfnNextGetInstanceProcAddr;
    nextD = p->u.pLayerInfo->pfnNextGetDeviceProcAddr;
    p->u.pLayerInfo = p->u.pLayerInfo->pNext;
    auto r = ((PFN_vkCreateDevice)get(instance, "vkCreateDevice"))(gpu, ci, a, out);
    if (!r) {
        device = *out;
        owner = getenv("RL_OWNER") != nullptr;
        configuredSlots = readSlotCountEnv();
        if (ci->queueCreateInfoCount > 0 && ci->pQueueCreateInfos)
            defaultQueueFamily = ci->pQueueCreateInfos[0].queueFamilyIndex;
        if (!owner) {
            openShm();
            if (getenv("RL_WIDTH") && getenv("RL_HEIGHT")) {
                width.store((unsigned)atoi(getenv("RL_WIDTH")), std::memory_order_relaxed);
                height.store((unsigned)atoi(getenv("RL_HEIGHT")), std::memory_order_relaxed);
            }
        }
        S(PhysicalDeviceIDProperties, id, PHYSICAL_DEVICE_ID_PROPERTIES);
        S(PhysicalDeviceProperties2, props, PHYSICAL_DEVICE_PROPERTIES_2);
        props.pNext = &id;
        auto getProps = (PFN_vkGetPhysicalDeviceProperties2)get(instance, "vkGetPhysicalDeviceProperties2");
        if (getProps)
            getProps(gpu, &props);
        memcpy(uuid, id.deviceUUID, 16);
        LOG("device %s owner=%d slots=%u defaultQueueFamily=%u", props.properties.deviceName, owner,
            configuredSlots, defaultQueueFamily);
    }
    return r;
}

static void getDeviceQueue(VkDevice d, uint32_t queueFamilyIndex, uint32_t queueIndex, VkQueue *pQueue) {
    FN(GetDeviceQueue)(d, queueFamilyIndex, queueIndex, pQueue);
    if (pQueue && *pQueue) {
        std::lock_guard lock(guard);
        queueFamilies[*pQueue] = queueFamilyIndex;
    }
}

static void getDeviceQueue2(VkDevice d, const VkDeviceQueueInfo2 *pQueueInfo, VkQueue *pQueue) {
    FN(GetDeviceQueue2)(d, pQueueInfo, pQueue);
    if (pQueue && *pQueue && pQueueInfo) {
        std::lock_guard lock(guard);
        queueFamilies[*pQueue] = pQueueInfo->queueFamilyIndex;
    }
}

static VkResult createImage(VkDevice d, const VkImageCreateInfo *ci, const VkAllocationCallbacks *a,
                            VkImage *out) {
    auto r = FN(CreateImage)(d, ci, a, out);
    if (!r && !owner && ci->format == VK_FORMAT_R8G8B8A8_UNORM &&
        (ci->usage & VK_IMAGE_USAGE_TRANSFER_SRC_BIT) &&
        ci->samples == VK_SAMPLE_COUNT_1_BIT && ci->arrayLayers == 1) {
        uint32_t curW = width.load(std::memory_order_relaxed);
        uint32_t curH = height.load(std::memory_order_relaxed);
        uint32_t matchW = curW;
        uint32_t matchH = curH;
        if (ringHdr && __atomic_load_n(&ringHdr->magic, __ATOMIC_ACQUIRE) == RL_RING_MAGIC) {
            uint32_t rw = __atomic_load_n(&ringHdr->width, __ATOMIC_RELAXED);
            uint32_t rh = __atomic_load_n(&ringHdr->height, __ATOMIC_RELAXED);
            if (rw > 0 && rh > 0) {
                matchW = rw;
                matchH = rh;
            }
        }
        if ((ci->extent.width == matchW && ci->extent.height == matchH) ||
            (curW > 0 && curH > 0 && ci->extent.width == curW && ci->extent.height == curH)) {
            std::lock_guard lock(guard);
            candidates.insert(*out);
            candidateExtents[*out] = {ci->extent.width, ci->extent.height};
        }
    }
    if (!r && owner && ci->format == VK_FORMAT_R8G8B8A8_UNORM) {
        SlotInfo desc{};
        bool shared = false;
        for (auto p = (const VkBaseInStructure *)ci->pNext; p; p = p->pNext) {
            if (p->sType == VK_STRUCTURE_TYPE_EXTERNAL_MEMORY_IMAGE_CREATE_INFO)
                shared = (((const VkExternalMemoryImageCreateInfo *)p)->handleTypes &
                          VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT) != 0;
            if (p->sType == VK_STRUCTURE_TYPE_IMAGE_FORMAT_LIST_CREATE_INFO) {
                auto list = (const VkImageFormatListCreateInfo *)p;
                if (list->viewFormatCount > 32)
                    return r;
                desc.count = list->viewFormatCount;
                if (desc.count)
                    memcpy(desc.types, list->pViewFormats, 4 * desc.count);
            }
        }
        if (shared) {
            std::lock_guard lock(guard);
            desc.width = ci->extent.width;
            desc.height = ci->extent.height;
            desc.usage = ci->usage;
            desc.flags = ci->flags;
            desc.format = ci->format;
            memcpy(desc.uuid, uuid, 16);
            ownerImages[*out] = desc;
            LOG("shared image %p %ux%u flags=%x usage=%x formats=%u", *out, desc.width, desc.height,
                desc.flags, desc.usage, desc.count);
        }
    }
    return r;
}

static VkResult allocateMemory(VkDevice d, const VkMemoryAllocateInfo *ci, const VkAllocationCallbacks *a,
                               VkDeviceMemory *out) {
    auto r = FN(AllocateMemory)(d, ci, a, out);
    if (!r && owner) {
        for (auto p = (const VkBaseInStructure *)ci->pNext; p; p = p->pNext) {
            if (p->sType != VK_STRUCTURE_TYPE_MEMORY_DEDICATED_ALLOCATE_INFO)
                continue;
            VkImage img = ((const VkMemoryDedicatedAllocateInfo *)p)->image;
            std::lock_guard lock(guard);
            auto it = ownerImages.find(img);
            if (it != ownerImages.end()) {
                SlotInfo info = it->second;
                info.bytes = ci->allocationSize;
                info.memType = ci->memoryTypeIndex;
                ownerMemories[*out] = info;
                LOG("dedicated mem %p bytes=%lu type=%u", *out, (unsigned long)info.bytes, info.memType);
            }
        }
    }
    return r;
}

static void freeMemory(VkDevice d, VkDeviceMemory memory, const VkAllocationCallbacks *a) {
    if (owner) {
        std::lock_guard lock(guard);
        ownerMemories.erase(memory);
    }
    FN(FreeMemory)(d, memory, a);
}

// Exchange 1..3 OPAQUE_FDs + BatchMeta in a single atomic SCM_RIGHTS message.
static bool exchangeBatchFds(BatchMeta &batch, int *fds, uint32_t &fdCount, bool send) {
    const char *path = getenv("RL_SOCKET");
    sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    if (!path || strlen(path) >= sizeof addr.sun_path)
        return false;
    strcpy(addr.sun_path, path);
    int s = socket(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0);
    if (s < 0)
        return false;
    if (connect(s, (sockaddr *)&addr, sizeof addr)) {
        perror("connect");
        close(s);
        return false;
    }
    timeval timeout{5, 0};
    setsockopt(s, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof timeout);
    setsockopt(s, SOL_SOCKET, SO_SNDTIMEO, &timeout, sizeof timeout);

    iovec io{&batch, sizeof batch};
    alignas(cmsghdr) char control[CMSG_SPACE(sizeof(int) * RL_RING_MAX_SLOTS)]{};
    msghdr msg{};
    msg.msg_iov = &io;
    msg.msg_iovlen = 1;
    msg.msg_control = control;
    msg.msg_controllen = send ? CMSG_SPACE(sizeof(int) * fdCount) : sizeof control;

    bool ok = false;
    if (send) {
        if (fdCount == 0 || fdCount > RL_RING_MAX_SLOTS) {
            close(s);
            return false;
        }
        auto c = CMSG_FIRSTHDR(&msg);
        c->cmsg_level = SOL_SOCKET;
        c->cmsg_type = SCM_RIGHTS;
        c->cmsg_len = CMSG_LEN(sizeof(int) * fdCount);
        memcpy(CMSG_DATA(c), fds, sizeof(int) * fdCount);
        ok = sendmsg(s, &msg, MSG_NOSIGNAL) == (ssize_t)sizeof batch;
    } else {
        ssize_t n = recvmsg(s, &msg, MSG_CMSG_CLOEXEC);
        if (n == (ssize_t)sizeof batch && !(msg.msg_flags & MSG_CTRUNC)) {
            for (auto c = CMSG_FIRSTHDR(&msg); c; c = CMSG_NXTHDR(&msg, c)) {
                if (c->cmsg_level == SOL_SOCKET && c->cmsg_type == SCM_RIGHTS) {
                    size_t dataLen = c->cmsg_len - CMSG_LEN(0);
                    uint32_t count = (uint32_t)(dataLen / sizeof(int));
                    if (count >= 1 && count <= RL_RING_MAX_SLOTS && count == batch.slotCount &&
                        batch.magic == BATCH_MAGIC && batch.version == BATCH_VERSION) {
                        memcpy(fds, CMSG_DATA(c), sizeof(int) * count);
                        fdCount = count;
                        ok = true;
                        break;
                    } else {
                        // Close any unexpected FDs to avoid leaking descriptors.
                        int tmp[RL_RING_MAX_SLOTS];
                        uint32_t toClose = count > RL_RING_MAX_SLOTS ? RL_RING_MAX_SLOTS : count;
                        memcpy(tmp, CMSG_DATA(c), sizeof(int) * toClose);
                        for (uint32_t i = 0; i < toClose; i++) close(tmp[i]);
                    }
                }
            }
        }
    }
    close(s);
    return ok;
}

static void resetOwnerBatchLocked() {
    for (uint32_t i = 0; i < ownerBatchCount; i++) {
        if (ownerBatchFds[i] >= 0) {
            close(ownerBatchFds[i]);
            ownerBatchFds[i] = -1;
        }
    }
    ownerBatchCount = 0;
    memset(&ownerBatch, 0, sizeof ownerBatch);
}

static VkResult getFd(VkDevice d, const VkMemoryGetFdInfoKHR *ci, int *out) {
    auto r = FN(GetMemoryFdKHR)(d, ci, out);
    if (!r && owner) {
        BatchMeta toSend{};
        int fdsToSend[RL_RING_MAX_SLOTS] = {-1, -1, -1};
        uint32_t countToSend = 0;
        {
            std::lock_guard lock(guard);
            auto it = ownerMemories.find(ci->memory);
            if (it != ownerMemories.end()) {
                // If texture dimensions changed mid-batch, start a fresh batch.
                if (ownerBatchCount > 0 &&
                    (ownerBatch.slots[0].width != it->second.width ||
                     ownerBatch.slots[0].height != it->second.height)) {
                    resetOwnerBatchLocked();
                }
                int dupFd = fcntl(*out, F_DUPFD_CLOEXEC, 0);
                if (dupFd < 0) {
                    LOG("fcntl F_DUPFD_CLOEXEC failed");
                } else {
                    ownerBatch.slots[ownerBatchCount] = it->second;
                    ownerBatchFds[ownerBatchCount] = dupFd;
                    ownerBatchCount++;
                    ownerMemories.erase(it);
                    LOG("queued export fd slot=%u/%u", ownerBatchCount, configuredSlots);
                    if (ownerBatchCount == configuredSlots) {
                        ownerBatch.magic = BATCH_MAGIC;
                        ownerBatch.version = BATCH_VERSION;
                        ownerBatch.slotCount = ownerBatchCount;
                        ownerBatch.generation = ++ownerGeneration;
                        toSend = ownerBatch;
                        countToSend = ownerBatchCount;
                        for (uint32_t i = 0; i < countToSend; i++) {
                            fdsToSend[i] = ownerBatchFds[i];
                            ownerBatchFds[i] = -1;
                        }
                        ownerBatchCount = 0;
                        memset(&ownerBatch, 0, sizeof ownerBatch);
                    }
                }
            }
        }
        if (countToSend > 0) {
            bool ok = exchangeBatchFds(toSend, fdsToSend, countToSend, true);
            for (uint32_t i = 0; i < countToSend; i++) close(fdsToSend[i]);
            LOG("batch sent=%d slots=%u gen=%u", ok, countToSend, toSend.generation);
        }
    }
    return r;
}

#include "consumer.inc"

#define ENTRY(name, func)                                                                                  \
    if (!strcmp(n, "vk" #name))                                                                            \
    return (PFN_vkVoidFunction)func

static PFN_vkVoidFunction gdpa(VkDevice d, const char *n);

static PFN_vkVoidFunction intercept(const char *n) {
    ENTRY(GetDeviceProcAddr, gdpa);
    ENTRY(CreateImage, createImage);
    ENTRY(DestroyImage, destroyImage);
    ENTRY(DestroyDevice, destroyDevice);
    if (getenv("RL_OWNER")) {
        ENTRY(AllocateMemory, allocateMemory);
        ENTRY(FreeMemory, freeMemory);
        ENTRY(GetMemoryFdKHR, getFd);
    }
    if (consumerModeEnabled()) {
        ENTRY(GetDeviceQueue, getDeviceQueue);
        ENTRY(GetDeviceQueue2, getDeviceQueue2);
        ENTRY(CmdPipelineBarrier, barrier1);
        ENTRY(CmdPipelineBarrier2, barrier2);
        ENTRY(CmdPipelineBarrier2KHR, barrier2);
        ENTRY(QueueSubmit, submit);
        ENTRY(QueueSubmit2, submit2);
        ENTRY(QueueSubmit2KHR, submit2);
    }
    return nullptr;
}

static PFN_vkVoidFunction gdpa(VkDevice d, const char *n) {
    if (auto fn = intercept(n))
        return fn;
    return nextD ? nextD(d, n) : nullptr;
}

static PFN_vkVoidFunction gipa(VkInstance i, const char *n) {
    ENTRY(GetInstanceProcAddr, gipa);
    ENTRY(CreateInstance, createInstance);
    ENTRY(CreateDevice, createDevice);
    if (auto fn = intercept(n))
        return fn;
    return nextI ? nextI(i, n) : nullptr;
}

extern "C" VKAPI_ATTR VkResult VKAPI_CALL
vkNegotiateLoaderLayerInterfaceVersion(VkNegotiateLayerInterface *v) {
    v->loaderLayerInterfaceVersion = 2;
    v->pfnGetInstanceProcAddr = gipa;
    v->pfnGetDeviceProcAddr = gdpa;
    v->pfnGetPhysicalDeviceProcAddr = nullptr;
    return VK_SUCCESS;
}
