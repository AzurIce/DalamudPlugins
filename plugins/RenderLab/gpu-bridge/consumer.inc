// 3-slot Ring Buffer async producer (UE Vulkan Layer side).
// Uses per-slot VkCommandBuffer + VkFence + lightweight fence watcher thread.
// Completely removes vkQueueWaitIdle and arm-file / Python hot-path handshakes.

struct RingSlotResources {
    VkImage image = VK_NULL_HANDLE;
    VkDeviceMemory memory = VK_NULL_HANDLE;
    VkCommandBuffer cmd = VK_NULL_HANDLE;
    VkFence fence = VK_NULL_HANDLE;
    SlotInfo info{};
    std::atomic<bool> inFlight{false};
};

struct PendingCapture {
    VkImage image = VK_NULL_HANDLE;
    Clock::time_point captureTime{};
    int64_t captureMonoUs = 0;
    MarkerSnapshot marker{};
};

struct WatcherJob {
    uint32_t slot = 0;
    uint32_t generation = 0;
    uint64_t frameSeq = 0;
    Clock::time_point captureTime{};
    Clock::time_point submitTime{};
};

static RingSlotResources ringSlots[RL_RING_MAX_SLOTS];
static uint32_t importedSlotCount = 0;
static uint32_t importedGeneration = 0;
static uint32_t activeQueueFamily = 0;
static VkCommandPool ringCmdPool = VK_NULL_HANDLE;
static uint32_t producerCursor = 0;
static uint64_t producerSeq = 0;
static bool targetsReady = false;
static Clock::time_point lastImportAttempt{};

static std::mutex dispatchMutex;
static std::mutex pendingMutex;
static std::unordered_map<VkCommandBuffer, PendingCapture> pendingCaptures;

static std::mutex watcherMutex;
static std::condition_variable watcherCv;
static std::deque<WatcherJob> watcherQueue;
static std::thread watcherThread;
static std::atomic<bool> watcherStop{false};
static bool watcherStarted = false;

static void waitAllInFlightFences() {
    std::unique_lock lock(watcherMutex);
    watcherCv.wait(lock, [] {
        if (!watcherQueue.empty()) return false;
        for (uint32_t i = 0; i < importedSlotCount; i++) {
            if (ringSlots[i].inFlight.load(std::memory_order_acquire)) return false;
        }
        return true;
    });
}

static void watcherLoop() {
    while (true) {
        WatcherJob job{};
        {
            std::unique_lock lock(watcherMutex);
            watcherCv.wait(lock, [] { return watcherStop.load(std::memory_order_acquire) || !watcherQueue.empty(); });
            if (watcherQueue.empty()) {
                if (watcherStop.load(std::memory_order_acquire)) break;
                continue;
            }
            job = watcherQueue.front();
            watcherQueue.pop_front();
        }

        VkFence fence = ringSlots[job.slot].fence;
        VkResult r = VK_TIMEOUT;
        while (r == VK_TIMEOUT) {
            r = FN(WaitForFences)(device, 1, &fence, VK_TRUE, 100000000ULL); // 100 ms poll for clean shutdown
            if (r == VK_TIMEOUT && watcherStop.load(std::memory_order_acquire)) break;
        }

        if (r == VK_SUCCESS && ringHdr) {
            int64_t fenceUs = microsSince(job.submitTime);
            int64_t totalUs = microsSince(job.captureTime);
            int64_t readyMs = unixNowMs();
            // Clear local inFlight BEFORE publishing READY so producer never sees a READY/FREE
            // slot with inFlight still true.
            ringSlots[job.slot].inFlight.store(false, std::memory_order_release);
            rl_ring_producer_publish(ringHdr, job.slot, job.generation, job.frameSeq,
                                     readyMs, fenceUs, totalUs);
        } else {
            if (r != VK_TIMEOUT) LOG("fence wait failed slot=%u r=%d", job.slot, r);
            ringSlots[job.slot].inFlight.store(false, std::memory_order_release);
            if (ringHdr) rl_ring_producer_abort(ringHdr, job.slot);
        }
        watcherCv.notify_all();
    }
}

static void ensureWatcherStarted() {
    if (watcherStarted) return;
    watcherStop.store(false, std::memory_order_release);
    watcherThread = std::thread(watcherLoop);
    watcherStarted = true;
}

static void stopWatcher() {
    if (!watcherStarted) return;
    {
        std::lock_guard lock(watcherMutex);
        watcherStop.store(true, std::memory_order_release);
    }
    watcherCv.notify_all();
    if (watcherThread.joinable()) watcherThread.join();
    watcherStarted = false;
    watcherQueue.clear();
}

static void destroyTargets(VkDevice d) {
    stopWatcher();
    if (targetsReady || ringCmdPool) {
        FN(DeviceWaitIdle)(d);
    }
    for (uint32_t i = 0; i < RL_RING_MAX_SLOTS; i++) {
        if (ringSlots[i].fence) {
            FN(DestroyFence)(d, ringSlots[i].fence, nullptr);
            ringSlots[i].fence = VK_NULL_HANDLE;
        }
        ringSlots[i].cmd = VK_NULL_HANDLE;
        if (ringSlots[i].image) {
            FN(DestroyImage)(d, ringSlots[i].image, nullptr);
            ringSlots[i].image = VK_NULL_HANDLE;
        }
        if (ringSlots[i].memory) {
            FN(FreeMemory)(d, ringSlots[i].memory, nullptr);
            ringSlots[i].memory = VK_NULL_HANDLE;
        }
        ringSlots[i].inFlight.store(false, std::memory_order_relaxed);
    }
    if (ringCmdPool) {
        FN(DestroyCommandPool)(d, ringCmdPool, nullptr);
        ringCmdPool = VK_NULL_HANDLE;
    }
    importedSlotCount = 0;
    importedGeneration = 0;
    targetsReady = false;
}

static bool importTargets(uint32_t queueFamily) {
    auto now = Clock::now();
    if (lastImportAttempt.time_since_epoch().count() != 0 &&
        std::chrono::duration_cast<std::chrono::milliseconds>(now - lastImportAttempt).count() < 250) {
        return false;
    }
    lastImportAttempt = now;

    if (!ringHdr) return false;
    uint32_t hdrMagic = __atomic_load_n(&ringHdr->magic, __ATOMIC_ACQUIRE);
    uint32_t hdrVer = __atomic_load_n(&ringHdr->protocol_version, __ATOMIC_RELAXED);
    uint32_t hdrGen = __atomic_load_n(&ringHdr->generation, __ATOMIC_ACQUIRE);
    uint64_t hdrSess = __atomic_load_n(&ringHdr->session_id, __ATOMIC_ACQUIRE);
    if (hdrMagic != RL_RING_MAGIC || hdrVer != RL_RING_VERSION || hdrGen == 0 || hdrSess == 0)
        return false;

    BatchMeta batch{};
    int fds[RL_RING_MAX_SLOTS] = {-1, -1, -1};
    uint32_t fdCount = 0;
    if (!exchangeBatchFds(batch, fds, fdCount, false)) {
        LOG("no batch image descriptors");
        return false;
    }

    auto closeRemaining = [&](uint32_t from) {
        for (uint32_t i = from; i < fdCount; i++) {
            if (fds[i] >= 0) {
                close(fds[i]);
                fds[i] = -1;
            }
        }
    };

    if (fdCount == 0 || fdCount > RL_RING_MAX_SLOTS || batch.slotCount != fdCount) {
        closeRemaining(0);
        LOG("invalid batch slot count %u", fdCount);
        return false;
    }

    uint32_t expectedW = __atomic_load_n(&ringHdr->width, __ATOMIC_RELAXED);
    uint32_t expectedH = __atomic_load_n(&ringHdr->height, __ATOMIC_RELAXED);
    if (!expectedW || !expectedH) {
        expectedW = width.load(std::memory_order_relaxed);
        expectedH = height.load(std::memory_order_relaxed);
    }

    for (uint32_t i = 0; i < fdCount; i++) {
        const auto &m = batch.slots[i];
        if (memcmp(uuid, m.uuid, 16) || !m.width || !m.height || m.width > 8192 || m.height > 8192 ||
            m.format != VK_FORMAT_R8G8B8A8_UNORM || m.count > 32 || m.memType >= 32 ||
            m.width != expectedW || m.height != expectedH) {
            closeRemaining(0);
            LOG("incompatible slot %u image/GPU (%ux%u vs %ux%u)", i, m.width, m.height, expectedW, expectedH);
            return false;
        }
    }
    width.store(expectedW, std::memory_order_relaxed);
    height.store(expectedH, std::memory_order_relaxed);

    destroyTargets(device);

    S(CommandPoolCreateInfo, poolCi, COMMAND_POOL_CREATE_INFO);
    poolCi.flags = VK_COMMAND_POOL_CREATE_RESET_COMMAND_BUFFER_BIT;
    poolCi.queueFamilyIndex = queueFamily;
    VkResult r = FN(CreateCommandPool)(device, &poolCi, nullptr, &ringCmdPool);
    if (r) {
        closeRemaining(0);
        LOG("CreateCommandPool failed %d", r);
        return false;
    }

    S(CommandBufferAllocateInfo, cbAi, COMMAND_BUFFER_ALLOCATE_INFO);
    cbAi.commandPool = ringCmdPool;
    cbAi.level = VK_COMMAND_BUFFER_LEVEL_PRIMARY;
    cbAi.commandBufferCount = fdCount;
    VkCommandBuffer cmds[RL_RING_MAX_SLOTS]{};
    r = FN(AllocateCommandBuffers)(device, &cbAi, cmds);
    if (r) {
        closeRemaining(0);
        destroyTargets(device);
        LOG("AllocateCommandBuffers failed %d", r);
        return false;
    }

    for (uint32_t i = 0; i < fdCount; i++) {
        const auto &m = batch.slots[i];
        S(ImageFormatListCreateInfo, list, IMAGE_FORMAT_LIST_CREATE_INFO);
        list.viewFormatCount = m.count;
        list.pViewFormats = (const VkFormat *)m.types;

        S(ExternalMemoryImageCreateInfo, ext, EXTERNAL_MEMORY_IMAGE_CREATE_INFO);
        ext.handleTypes = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
        ext.pNext = m.count ? &list : nullptr;

        S(ImageCreateInfo, ci, IMAGE_CREATE_INFO);
        ci.pNext = &ext;
        ci.imageType = VK_IMAGE_TYPE_2D;
        ci.extent = {m.width, m.height, 1};
        ci.mipLevels = ci.arrayLayers = 1;
        ci.samples = VK_SAMPLE_COUNT_1_BIT;
        ci.format = (VkFormat)m.format;
        ci.flags = m.flags;
        ci.usage = m.usage;

        r = FN(CreateImage)(device, &ci, nullptr, &ringSlots[i].image);
        if (r) {
            closeRemaining(i);
            destroyTargets(device);
            LOG("CreateImage slot %u failed %d", i, r);
            return false;
        }

        VkMemoryRequirements req{};
        FN(GetImageMemoryRequirements)(device, ringSlots[i].image, &req);
        if (req.size != m.bytes || !(req.memoryTypeBits & (1u << m.memType))) {
            closeRemaining(i);
            destroyTargets(device);
            LOG("requirements mismatch slot %u req=%lu meta=%lu", i, (unsigned long)req.size,
                (unsigned long)m.bytes);
            return false;
        }

        S(ImportMemoryFdInfoKHR, in, IMPORT_MEMORY_FD_INFO_KHR);
        in.handleType = VK_EXTERNAL_MEMORY_HANDLE_TYPE_OPAQUE_FD_BIT;
        in.fd = fds[i];

        S(MemoryDedicatedAllocateInfo, ded, MEMORY_DEDICATED_ALLOCATE_INFO);
        ded.image = ringSlots[i].image;
        ded.pNext = &in;

        S(MemoryAllocateInfo, alloc, MEMORY_ALLOCATE_INFO);
        alloc.allocationSize = m.bytes;
        alloc.memoryTypeIndex = m.memType;
        alloc.pNext = &ded;

        r = FN(AllocateMemory)(device, &alloc, nullptr, &ringSlots[i].memory);
        if (r) {
            // AllocateMemory failed: FD was NOT consumed, close i..fdCount-1.
            closeRemaining(i);
            destroyTargets(device);
            LOG("AllocateMemory slot %u failed %d", i, r);
            return false;
        }
        // Vulkan owns fds[i] after successful import.
        fds[i] = -1;

        r = FN(BindImageMemory)(device, ringSlots[i].image, ringSlots[i].memory, 0);
        if (r) {
            closeRemaining(i + 1);
            destroyTargets(device);
            LOG("BindImageMemory slot %u failed %d", i, r);
            return false;
        }

        S(FenceCreateInfo, fci, FENCE_CREATE_INFO);
        fci.flags = VK_FENCE_CREATE_SIGNALED_BIT;
        r = FN(CreateFence)(device, &fci, nullptr, &ringSlots[i].fence);
        if (r) {
            closeRemaining(i + 1);
            destroyTargets(device);
            LOG("CreateFence slot %u failed %d", i, r);
            return false;
        }

        ringSlots[i].cmd = cmds[i];
        ringSlots[i].info = m;
        ringSlots[i].inFlight.store(false, std::memory_order_relaxed);
    }

    importedSlotCount = fdCount;
    importedGeneration = hdrGen;
    activeQueueFamily = queueFamily;
    producerCursor = 0;
    producerSeq = 0;
    targetsReady = true;
    ensureWatcherStarted();
    LOG("imported %u ring slots %ux%u gen=%u qf=%u", importedSlotCount, expectedW, expectedH,
        importedGeneration, activeQueueFamily);
    return true;
}

static bool recordSlotCopy(uint32_t slotIdx, VkImage srcImg) {
    auto &slot = ringSlots[slotIdx];
    VkCommandBuffer cmd = slot.cmd;
    if (FN(ResetCommandBuffer)(cmd, 0) != VK_SUCCESS) return false;

    S(CommandBufferBeginInfo, bi, COMMAND_BUFFER_BEGIN_INFO);
    bi.flags = VK_COMMAND_BUFFER_USAGE_ONE_TIME_SUBMIT_BIT;
    if (FN(BeginCommandBuffer)(cmd, &bi) != VK_SUCCESS) return false;

    // 1) Acquire target[slot] from VK_QUEUE_FAMILY_EXTERNAL and transition source PRESENT -> TRANSFER_SRC.
    VkImageMemoryBarrier pre[2]{};
    pre[0].sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    pre[0].srcAccessMask = 0;
    pre[0].dstAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    pre[0].oldLayout = VK_IMAGE_LAYOUT_UNDEFINED;
    pre[0].newLayout = VK_IMAGE_LAYOUT_GENERAL;
    pre[0].srcQueueFamilyIndex = VK_QUEUE_FAMILY_EXTERNAL;
    pre[0].dstQueueFamilyIndex = activeQueueFamily;
    pre[0].image = slot.image;
    pre[0].subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};

    pre[1].sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    pre[1].srcAccessMask = VK_ACCESS_MEMORY_WRITE_BIT;
    pre[1].dstAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    pre[1].oldLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
    pre[1].newLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    pre[1].srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    pre[1].dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    pre[1].image = srcImg;
    pre[1].subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};

    static constexpr VkPipelineStageFlags kBackbufferStages =
        VK_PIPELINE_STAGE_COLOR_ATTACHMENT_OUTPUT_BIT |
        VK_PIPELINE_STAGE_COMPUTE_SHADER_BIT |
        VK_PIPELINE_STAGE_TRANSFER_BIT;

    FN(CmdPipelineBarrier)(cmd, kBackbufferStages, VK_PIPELINE_STAGE_TRANSFER_BIT,
                           0, 0, nullptr, 0, nullptr, 2, pre);

    // 2) Full-frame GPU-to-GPU image copy.
    VkImageCopy region{};
    region.srcSubresource = region.dstSubresource = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 0, 1};
    region.extent = {slot.info.width, slot.info.height, 1};
    FN(CmdCopyImage)(cmd, srcImg, VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL,
                     slot.image, VK_IMAGE_LAYOUT_GENERAL, 1, &region);

    // 3) Restore source TRANSFER_SRC -> PRESENT_SRC_KHR and release target[slot] to VK_QUEUE_FAMILY_EXTERNAL.
    VkImageMemoryBarrier post[2]{};
    post[0].sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    post[0].srcAccessMask = VK_ACCESS_TRANSFER_WRITE_BIT;
    post[0].dstAccessMask = 0;
    post[0].oldLayout = VK_IMAGE_LAYOUT_GENERAL;
    post[0].newLayout = VK_IMAGE_LAYOUT_GENERAL;
    post[0].srcQueueFamilyIndex = activeQueueFamily;
    post[0].dstQueueFamilyIndex = VK_QUEUE_FAMILY_EXTERNAL;
    post[0].image = slot.image;
    post[0].subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};

    post[1].sType = VK_STRUCTURE_TYPE_IMAGE_MEMORY_BARRIER;
    post[1].srcAccessMask = VK_ACCESS_TRANSFER_READ_BIT;
    post[1].dstAccessMask = VK_ACCESS_MEMORY_READ_BIT | VK_ACCESS_MEMORY_WRITE_BIT;
    post[1].oldLayout = VK_IMAGE_LAYOUT_TRANSFER_SRC_OPTIMAL;
    post[1].newLayout = VK_IMAGE_LAYOUT_PRESENT_SRC_KHR;
    post[1].srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    post[1].dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED;
    post[1].image = srcImg;
    post[1].subresourceRange = {VK_IMAGE_ASPECT_COLOR_BIT, 0, 1, 0, 1};

    FN(CmdPipelineBarrier)(cmd, VK_PIPELINE_STAGE_TRANSFER_BIT, kBackbufferStages,
                           0, 0, nullptr, 0, nullptr, 2, post);

    return FN(EndCommandBuffer)(cmd) == VK_SUCCESS;
}

static bool ringActiveForCurrentSize() {
    if (!ringHdr || !getenv("RL_SOCKET")) return false;
    if (__atomic_load_n(&ringHdr->magic, __ATOMIC_ACQUIRE) != RL_RING_MAGIC) return false;
    if (__atomic_load_n(&ringHdr->protocol_version, __ATOMIC_RELAXED) != RL_RING_VERSION) return false;
    if (__atomic_load_n(&ringHdr->session_id, __ATOMIC_ACQUIRE) == 0) return false;
    uint32_t flags = __atomic_load_n(&ringHdr->flags, __ATOMIC_ACQUIRE);
    if (!(flags & RL_RING_FLAG_ACTIVE) || (flags & RL_RING_FLAG_SHUTTING_DOWN)) return false;
    uint32_t rw = __atomic_load_n(&ringHdr->width, __ATOMIC_RELAXED);
    uint32_t rh = __atomic_load_n(&ringHdr->height, __ATOMIC_RELAXED);
    return rw > 0 && rh > 0 && rw <= 8192 && rh <= 8192;
}

// UE -RenderOffscreen transitions its rendering backbuffer to PRESENT_SRC_KHR without a swapchain.
// Record intent only; never mutate UE's command buffer and never block on vkQueueWaitIdle.
static void capture(VkCommandBuffer cmd, VkImage image, VkImageLayout before, VkImageLayout after) {
    if (owner || after != VK_IMAGE_LAYOUT_PRESENT_SRC_KHR)
        return;
    VkImage curSource = source.load(std::memory_order_acquire);
    if (!curSource) {
        std::lock_guard lock(guard);
        curSource = source.load(std::memory_order_acquire);
        if (!curSource) {
            if (!candidates.count(image))
                return;
            source.store(image, std::memory_order_release);
            curSource = image;
            LOG("offscreen image %p (initial before=%d)", image, (int)before);
            if (before == VK_IMAGE_LAYOUT_UNDEFINED)
                return;
        }
    }
    if (curSource != image || before == VK_IMAGE_LAYOUT_UNDEFINED)
        return;

    // Keep legacy transitions counter at 0x650 alive for ReadProfile() and check_profile.py.
    if (profile) __atomic_add_fetch(profile + 0x650 / 8, 1, __ATOMIC_RELAXED);
    if (!ringActiveForCurrentSize())
        return;

    __atomic_add_fetch(&ringHdr->producer_present_count, 1, __ATOMIC_RELAXED);
    PendingCapture cap{};
    cap.image = image;
    cap.captureTime = Clock::now();
    cap.captureMonoUs = monoNowUs();
    cap.marker = readMarker();

    std::lock_guard lock(pendingMutex);
    pendingCaptures[cmd] = cap;
}

static void barrier1(VkCommandBuffer cmd, VkPipelineStageFlags src, VkPipelineStageFlags dst,
                     VkDependencyFlags flags, uint32_t nm, const VkMemoryBarrier *m, uint32_t nb,
                     const VkBufferMemoryBarrier *b, uint32_t ni, const VkImageMemoryBarrier *i) {
    FN(CmdPipelineBarrier)(cmd, src, dst, flags, nm, m, nb, b, ni, i);
    for (uint32_t j = 0; j < ni; j++)
        capture(cmd, i[j].image, i[j].oldLayout, i[j].newLayout);
}

static void barrier2(VkCommandBuffer cmd, const VkDependencyInfo *dep) {
    auto fn = FN(CmdPipelineBarrier2);
    if (!fn)
        fn = FN(CmdPipelineBarrier2KHR);
    fn(cmd, dep);
    for (unsigned j = 0; j < dep->imageMemoryBarrierCount; j++) {
        auto &b = dep->pImageMemoryBarriers[j];
        capture(cmd, b.image, b.oldLayout, b.newLayout);
    }
}

static uint32_t lookupQueueFamily(VkQueue q) {
    std::lock_guard lock(guard);
    auto it = queueFamilies.find(q);
    return it != queueFamilies.end() ? it->second : defaultQueueFamily;
}

static void dispatchAsyncCopy(VkQueue q, const PendingCapture &cap) {
    std::lock_guard dispatchLock(dispatchMutex);
    if (!ringActiveForCurrentSize()) return;

    uint32_t curGen = __atomic_load_n(&ringHdr->generation, __ATOMIC_ACQUIRE);
    if (!targetsReady || importedGeneration != curGen) {
        if (!importTargets(lookupQueueFamily(q))) return;
    }

    {
        std::lock_guard lock(guard);
        auto eit = candidateExtents.find(cap.image);
        if (eit == candidateExtents.end() ||
            eit->second.width != ringSlots[0].info.width ||
            eit->second.height != ringSlots[0].info.height) {
            return;
        }
    }

    bool overwrite = false;
    int slotIdx = rl_ring_producer_acquire(ringHdr, &producerCursor, &overwrite);
    if (slotIdx < 0) return;

    auto &slot = ringSlots[slotIdx];
    // Belt-and-suspenders guard: if local fence is somehow still in flight, never block UE.
    if (slot.inFlight.load(std::memory_order_acquire)) {
        rl_ring_producer_abort(ringHdr, (uint32_t)slotIdx);
        __atomic_add_fetch(&ringHdr->producer_dropped_busy_count, 1, __ATOMIC_RELAXED);
        return;
    }

    if (!recordSlotCopy((uint32_t)slotIdx, cap.image)) {
        rl_ring_producer_abort(ringHdr, (uint32_t)slotIdx);
        return;
    }

    if (FN(ResetFences)(device, 1, &slot.fence) != VK_SUCCESS) {
        rl_ring_producer_abort(ringHdr, (uint32_t)slotIdx);
        return;
    }

    S(SubmitInfo, copySubmit, SUBMIT_INFO);
    copySubmit.commandBufferCount = 1;
    copySubmit.pCommandBuffers = &slot.cmd;

    auto submitStart = Clock::now();
    VkResult r = FN(QueueSubmit)(q, 1, &copySubmit, slot.fence);
    int64_t submitUs = microsSince(submitStart);
    if (r != VK_SUCCESS) {
        LOG("async copy QueueSubmit failed slot=%d r=%d", slotIdx, r);
        rl_ring_producer_abort(ringHdr, (uint32_t)slotIdx);
        return;
    }

    uint64_t seq = ++producerSeq;
    RlRingSlot *shmSlot = &ringHdr->slots[slotIdx];
    shmSlot->slot_generation = importedGeneration;
    shmSlot->frame_seq = seq;
    shmSlot->submit_mono_us = cap.captureMonoUs;
    shmSlot->submit_duration_us = submitUs;
    shmSlot->marker_camera_seq = cap.marker.camera;
    shmSlot->marker_epoch = cap.marker.epoch;
    shmSlot->marker_capture_us = cap.marker.captureUs;
    shmSlot->marker_render_frame = cap.marker.renderFrame;
    shmSlot->marker_unix_ms = cap.marker.markerMs;

    slot.inFlight.store(true, std::memory_order_release);
    {
        std::lock_guard lock(watcherMutex);
        watcherQueue.push_back(WatcherJob{(uint32_t)slotIdx, importedGeneration, seq, cap.captureTime, submitStart});
    }
    watcherCv.notify_one();
}

static bool takePendingForSubmit(const VkSubmitInfo *s, uint32_t n, uint32_t &matchIdx, PendingCapture &out) {
    std::lock_guard lock(pendingMutex);
    if (pendingCaptures.empty()) return false;
    for (uint32_t j = 0; j < n; j++) {
        for (uint32_t k = 0; k < s[j].commandBufferCount; k++) {
            auto it = pendingCaptures.find(s[j].pCommandBuffers[k]);
            if (it != pendingCaptures.end()) {
                out = it->second;
                pendingCaptures.erase(it);
                matchIdx = j;
                return true;
            }
        }
    }
    return false;
}

static bool takePendingForSubmit2(const VkSubmitInfo2 *s, uint32_t n, uint32_t &matchIdx, PendingCapture &out) {
    std::lock_guard lock(pendingMutex);
    if (pendingCaptures.empty()) return false;
    for (uint32_t j = 0; j < n; j++) {
        for (uint32_t k = 0; k < s[j].commandBufferInfoCount; k++) {
            auto it = pendingCaptures.find(s[j].pCommandBufferInfos[k].commandBuffer);
            if (it != pendingCaptures.end()) {
                out = it->second;
                pendingCaptures.erase(it);
                matchIdx = j;
                return true;
            }
        }
    }
    return false;
}

static VkResult submit(VkQueue q, uint32_t n, const VkSubmitInfo *s, VkFence f) {
    uint32_t matchIdx = 0;
    PendingCapture cap{};
    if (!takePendingForSubmit(s, n, matchIdx, cap))
        return FN(QueueSubmit)(q, n, s, f);

    if (matchIdx + 1 == n) {
        VkResult r = FN(QueueSubmit)(q, n, s, f);
        if (r == VK_SUCCESS) dispatchAsyncCopy(q, cap);
        return r;
    }
    // Split submit so copy executes right after the batch containing PRESENT_SRC_KHR.
    VkResult r = FN(QueueSubmit)(q, matchIdx + 1, s, VK_NULL_HANDLE);
    if (r != VK_SUCCESS) return r;
    dispatchAsyncCopy(q, cap);
    return FN(QueueSubmit)(q, n - (matchIdx + 1), s + matchIdx + 1, f);
}

static VkResult submit2(VkQueue q, uint32_t n, const VkSubmitInfo2 *s, VkFence f) {
    auto fn = FN(QueueSubmit2);
    if (!fn)
        fn = FN(QueueSubmit2KHR);
    uint32_t matchIdx = 0;
    PendingCapture cap{};
    if (!takePendingForSubmit2(s, n, matchIdx, cap))
        return fn(q, n, s, f);

    if (matchIdx + 1 == n) {
        VkResult r = fn(q, n, s, f);
        if (r == VK_SUCCESS) dispatchAsyncCopy(q, cap);
        return r;
    }
    VkResult r = fn(q, matchIdx + 1, s, VK_NULL_HANDLE);
    if (r != VK_SUCCESS) return r;
    dispatchAsyncCopy(q, cap);
    return fn(q, n - (matchIdx + 1), s + matchIdx + 1, f);
}

static void destroyImage(VkDevice d, VkImage image, const VkAllocationCallbacks *a) {
    bool wasSource = false;
    {
        std::lock_guard lock(guard);
        candidates.erase(image);
        candidateExtents.erase(image);
        if (owner) ownerImages.erase(image);
        if (source.load(std::memory_order_acquire) == image) {
            source.store(VK_NULL_HANDLE, std::memory_order_release);
            wasSource = true;
        }
    }
    if (wasSource && watcherStarted) {
        // Ensure no async copy command buffer is still reading the image before UE destroys it.
        waitAllInFlightFences();
    }
    FN(DestroyImage)(d, image, a);
}

static void destroyDevice(VkDevice d, const VkAllocationCallbacks *a) {
    if (owner) {
        std::lock_guard lock(guard);
        resetOwnerBatchLocked();
        ownerImages.clear();
        ownerMemories.clear();
    } else {
        {
            std::lock_guard lock(pendingMutex);
            pendingCaptures.clear();
        }
        {
            std::lock_guard dispatchLock(dispatchMutex);
            destroyTargets(d);
        }
    }
    closeShm();
    FN(DestroyDevice)(d, a);
}
