#pragma once
#include "protocol.h"
#include <vulkan/vulkan.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <unistd.h>
#include <sys/socket.h>
#include <sys/un.h>

#define CHECK(x)                                                                                        \
    do {                                                                                                \
        if (!(x)) {                                                                                     \
            fprintf(stderr, "%s:%d failed: %s\n", __FILE__, __LINE__, #x);                              \
            std::exit(2);                                                                               \
        }                                                                                               \
    } while (0)
#define OK(expr)                                                                                        \
    do {                                                                                                \
        VkResult result = (expr);                                                                       \
        if (result != VK_SUCCESS) {                                                                     \
            fprintf(stderr, "%s: VkResult %d\n", #expr, result);                                        \
            std::exit(3);                                                                               \
        }                                                                                               \
    } while (0)
#define VK_INIT(type, name, tag)                                                                        \
    Vk##type name { VK_STRUCTURE_TYPE_##tag }
constexpr auto MemoryFD = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
constexpr auto SemaphoreFD = VK_EXTERNAL_SEMAPHORE_HANDLE_TYPE_OPAQUE_FD_BIT;
constexpr auto Format = VK_FORMAT_R8G8B8A8_UNORM;
constexpr auto Usage = VK_IMAGE_USAGE_TRANSFER_SRC_BIT | VK_IMAGE_USAGE_TRANSFER_DST_BIT |
                       VK_IMAGE_USAGE_COLOR_ATTACHMENT_BIT | VK_IMAGE_USAGE_SAMPLED_BIT;
constexpr VkImageSubresourceRange Range{VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};
constexpr auto External = VK_QUEUE_FAMILY_EXTERNAL;
constexpr const char *Extensions[] = {"VK_KHR_external_memory_fd", "VK_KHR_external_semaphore_fd"};

struct Description {
    uint8_t uuid[VK_UUID_SIZE];
    uint8_t driver[VK_UUID_SIZE];
    uint32_t memoryType;
    VkDeviceSize bytes;
};

inline int connectPeer(bool producer) {
    sockaddr_un addr{};
    addr.sun_family = AF_UNIX;
    const char *path = getenv("RENDERLAB_SOCKET");
    CHECK(path && strlen(path) < sizeof(addr.sun_path));
    strcpy(addr.sun_path, path);
    int sock = socket(AF_UNIX, SOCK_SEQPACKET | SOCK_CLOEXEC, 0);
    CHECK(sock >= 0);
    if (!producer) {
        CHECK(connect(sock, (sockaddr *)&addr, sizeof(addr)) == 0);
        return sock;
    }
    CHECK(bind(sock, (sockaddr *)&addr, sizeof(addr)) == 0);
    CHECK(listen(sock, 1) == 0);
    int peer = accept(sock, nullptr, nullptr);
    CHECK(peer >= 0);
    close(sock);
    unlink(path);
    return peer;
}

// One message at startup. No pixel data passes through the socket.
inline void exchange(int socket, Description &desc, int (&fds)[3], bool sending) {
    iovec io{&desc, sizeof(desc)};
    alignas(cmsghdr) char buffer[CMSG_SPACE(sizeof(fds))]{};
    msghdr msg{};
    msg.msg_iov = &io;
    msg.msg_iovlen = 1;
    msg.msg_control = buffer;
    msg.msg_controllen = sizeof(buffer);
    auto c = CMSG_FIRSTHDR(&msg);
    if (sending) {
        c->cmsg_level = SOL_SOCKET;
        c->cmsg_type = SCM_RIGHTS;
        c->cmsg_len = CMSG_LEN(sizeof(fds));
        memcpy(CMSG_DATA(c), fds, sizeof(fds));
        CHECK(sendmsg(socket, &msg, 0) == sizeof(desc));
        for (int fd : fds)
            close(fd);
    } else {
        CHECK(recvmsg(socket, &msg, MSG_CMSG_CLOEXEC) == sizeof(desc));
        CHECK(!(msg.msg_flags & (MSG_TRUNC | MSG_CTRUNC)) && CMSG_FIRSTHDR(&msg) &&
              c->cmsg_level == SOL_SOCKET && c->cmsg_type == SCM_RIGHTS &&
              c->cmsg_len == CMSG_LEN(sizeof(fds)));
        memcpy(fds, CMSG_DATA(c), sizeof(fds));
    }
}

struct SharedImage {
    VkDevice d{};
    VkQueue queue{};
    uint32_t family{};
    VkImage image{};
    VkDeviceMemory memory{};
    VkSemaphore ready{}, done{};
    VkCommandPool pool{};
    VkCommandBuffer commands[2]{};
    VkFence fence{};
    template <typename T> T proc(const char *name) {
        auto fn = vkGetDeviceProcAddr(d, name);
        CHECK(fn);
        return reinterpret_cast<T>(fn);
    }
    void open(VkDevice device, const VkPhysicalDeviceIDProperties &ids,
              const VkPhysicalDeviceMemoryProperties &mp, uint32_t qfamily, uint32_t index, int sock,
              bool writer) {
        d = device;
        family = qfamily;
        vkGetDeviceQueue(d, family, index, &queue);
        VK_INIT(ExternalMemoryImageCreateInfo, external, EXTERNAL_MEMORY_IMAGE_CREATE_INFO);
        external.handleTypes = MemoryFD;
        VK_INIT(ImageCreateInfo, img, IMAGE_CREATE_INFO);
        img.pNext = &external;
        img.imageType = VK_IMAGE_TYPE_2D;
        img.format = Format;
        img.extent = {WIDTH, HEIGHT, 1};
        img.arrayLayers = img.mipLevels = 1;
        img.samples = VK_SAMPLE_COUNT_1_BIT;
        img.usage = Usage;
        OK(vkCreateImage(d, &img, nullptr, &image));
        VkMemoryRequirements req;
        vkGetImageMemoryRequirements(d, image, &req);
        Description desc{};
        int fds[3]{};
        if (writer) {
            memcpy(desc.uuid, ids.deviceUUID, VK_UUID_SIZE);
            memcpy(desc.driver, ids.driverUUID, VK_UUID_SIZE);
            desc.bytes = req.size;
            for (; desc.memoryType < mp.memoryTypeCount; desc.memoryType++)
                if ((req.memoryTypeBits & (1u << desc.memoryType)) &&
                    (mp.memoryTypes[desc.memoryType].propertyFlags &
                     VK_MEMORY_PROPERTY_DEVICE_LOCAL_BIT))
                    break;
            CHECK(desc.memoryType < mp.memoryTypeCount);
        } else {
            exchange(sock, desc, fds, false);
            CHECK(!memcmp(desc.uuid, ids.deviceUUID, VK_UUID_SIZE) &&
                  !memcmp(desc.driver, ids.driverUUID, VK_UUID_SIZE));
            CHECK(desc.bytes == req.size && desc.memoryType < mp.memoryTypeCount &&
                  (req.memoryTypeBits & (1u << desc.memoryType)));
        }
        VK_INIT(ExportMemoryAllocateInfo, out, EXPORT_MEMORY_ALLOCATE_INFO);
        out.handleTypes = MemoryFD;
        VK_INIT(ImportMemoryFdInfoKHR, in, IMPORT_MEMORY_FD_INFO_KHR);
        in.handleType = MemoryFD;
        in.fd = fds[0];
        VK_INIT(MemoryDedicatedAllocateInfo, ded, MEMORY_DEDICATED_ALLOCATE_INFO);
        ded.image = image;
        ded.pNext = writer ? (void *)&out : (void *)&in;
        VK_INIT(MemoryAllocateInfo, alloc, MEMORY_ALLOCATE_INFO);
        alloc.pNext = &ded;
        alloc.allocationSize = req.size;
        alloc.memoryTypeIndex = desc.memoryType;
        OK(vkAllocateMemory(d, &alloc, nullptr, &memory));
        OK(vkBindImageMemory(d, image, memory, 0));
        if (writer) {
            VK_INIT(MemoryGetFdInfoKHR, mi, MEMORY_GET_FD_INFO_KHR);
            mi.memory = memory;
            mi.handleType = MemoryFD;
            OK(proc<PFN_vkGetMemoryFdKHR>("vkGetMemoryFdKHR")(d, &mi, &fds[0]));
        }
        VkSemaphore *sems[] = {&ready, &done};
        for (int i = 0; i < 2; i++) {
            VK_INIT(ExportSemaphoreCreateInfo, es, EXPORT_SEMAPHORE_CREATE_INFO);
            es.handleTypes = SemaphoreFD;
            VK_INIT(SemaphoreCreateInfo, sc, SEMAPHORE_CREATE_INFO);
            if (writer)
                sc.pNext = &es;
            OK(vkCreateSemaphore(d, &sc, nullptr, sems[i]));
            if (writer) {
                VK_INIT(SemaphoreGetFdInfoKHR, sg, SEMAPHORE_GET_FD_INFO_KHR);
                sg.semaphore = *sems[i];
                sg.handleType = SemaphoreFD;
                OK(proc<PFN_vkGetSemaphoreFdKHR>("vkGetSemaphoreFdKHR")(d, &sg, &fds[i + 1]));
            } else {
                VK_INIT(ImportSemaphoreFdInfoKHR, is, IMPORT_SEMAPHORE_FD_INFO_KHR);
                is.semaphore = *sems[i];
                is.handleType = SemaphoreFD;
                is.fd = fds[i + 1];
                OK(proc<PFN_vkImportSemaphoreFdKHR>("vkImportSemaphoreFdKHR")(d, &is));
            }
        }
        if (writer)
            exchange(sock, desc, fds, true);
        VK_INIT(CommandPoolCreateInfo, pc, COMMAND_POOL_CREATE_INFO);
        pc.queueFamilyIndex = family;
        pc.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
        OK(vkCreateCommandPool(d, &pc, nullptr, &pool));
        VK_INIT(CommandBufferAllocateInfo, ca, COMMAND_BUFFER_ALLOCATE_INFO);
        ca.commandPool = pool;
        ca.commandBufferCount = 2;
        OK(vkAllocateCommandBuffers(d, &ca, commands));
        VK_INIT(FenceCreateInfo, fc, FENCE_CREATE_INFO);
        OK(vkCreateFence(d, &fc, nullptr, &fence));
    }
    VkCommandBuffer begin(int i) {
        auto cmd = commands[i];
        VK_INIT(CommandBufferBeginInfo, info, COMMAND_BUFFER_BEGIN_INFO);
        OK(vkBeginCommandBuffer(cmd, &info));
        return cmd;
    }
    void barrier(VkCommandBuffer cmd, uint32_t from, uint32_t to, VkImageLayout oldLayout,
                 VkImageLayout newLayout) {
        VK_INIT(ImageMemoryBarrier, b, IMAGE_MEMORY_BARRIER);
        b.image = image;
        b.subresourceRange = Range;
        b.srcQueueFamilyIndex = from;
        b.dstQueueFamilyIndex = to;
        b.oldLayout = oldLayout;
        b.newLayout = newLayout;
        if (from != External && oldLayout != VK_IMAGE_LAYOUT_UNDEFINED)
            b.srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT | VK_ACCESS_MEMORY_READ_BIT;
        if (to != External)
            b.dstAccessMask = VK_ACCESS_MEMORY_WRITE_BIT | VK_ACCESS_MEMORY_READ_BIT;
        vkCmdPipelineBarrier(cmd, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT, VK_PIPELINE_STAGE_ALL_COMMANDS_BIT,
                             0, 0, nullptr, 0, nullptr, 1, &b);
    }
    void submit(VkCommandBuffer cmd, VkSemaphore wait, VkSemaphore signal, bool last) {
        VK_INIT(SubmitInfo, sub, SUBMIT_INFO);
        sub.commandBufferCount = 1;
        sub.pCommandBuffers = &cmd;
        VkPipelineStageFlags stage = VK_PIPELINE_STAGE_ALL_COMMANDS_BIT;
        if (wait) {
            sub.waitSemaphoreCount = 1;
            sub.pWaitSemaphores = &wait;
            sub.pWaitDstStageMask = &stage;
        }
        if (signal) {
            sub.signalSemaphoreCount = 1;
            sub.pSignalSemaphores = &signal;
        }
        OK(vkQueueSubmit(queue, 1, &sub, last ? fence : VK_NULL_HANDLE));
    }
    void finish() {
        OK(vkWaitForFences(d, 1, &fence, VK_TRUE, 5000000000ull));
        OK(vkResetFences(d, 1, &fence));
    }
    void close() {
        vkDestroyFence(d, fence, nullptr);
        vkDestroyCommandPool(d, pool, nullptr);
        vkDestroySemaphore(d, ready, nullptr);
        vkDestroySemaphore(d, done, nullptr);
        vkDestroyImage(d, image, nullptr);
        vkFreeMemory(d, memory, nullptr);
    }
};
