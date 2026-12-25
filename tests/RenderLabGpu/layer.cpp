#include "shared.hpp"
#include <vulkan/vk_layer.h>
#include <vector>

// Explicit Linux Vulkan layer for this single-instance, single-device test.
// Get the host device at creation, before Wine wraps dispatchable handles.
static PFN_vkGetInstanceProcAddr nextInstance;
static PFN_vkGetDeviceProcAddr nextDevice;
static VkInstance instance;
static VkDevice device;
static VkPhysicalDeviceIDProperties ids{VK_STRUCTURE_TYPE_PHYSICAL_DEVICE_ID_PROPERTIES};
static VkPhysicalDeviceMemoryProperties mp;
static VkResult createInstance(const VkInstanceCreateInfo *ci, const VkAllocationCallbacks *alloc,
                               VkInstance *out) {
    auto link = (VkLayerInstanceCreateInfo *)ci->pNext;
    while (link && (link->sType != VK_STRUCTURE_TYPE_LOADER_INSTANCE_CREATE_INFO ||
                    link->function != VK_LAYER_LINK_INFO))
        link = (VkLayerInstanceCreateInfo *)link->pNext;
    if (!link)
        return VK_ERROR_INITIALIZATION_FAILED;
    auto chain = link->u.pLayerInfo;
    nextInstance = chain->pfnNextGetInstanceProcAddr;
    link->u.pLayerInfo = chain->pNext;
    auto fn = (PFN_vkCreateInstance)nextInstance(nullptr, "vkCreateInstance");
    auto r = fn(ci, alloc, out);
    if (r == VK_SUCCESS)
        instance = *out;
    return r;
}
static VkResult createDevice(VkPhysicalDevice gpu, const VkDeviceCreateInfo *ci,
                             const VkAllocationCallbacks *alloc, VkDevice *out) {
    auto link = (VkLayerDeviceCreateInfo *)ci->pNext;
    while (link && (link->sType != VK_STRUCTURE_TYPE_LOADER_DEVICE_CREATE_INFO ||
                    link->function != VK_LAYER_LINK_INFO))
        link = (VkLayerDeviceCreateInfo *)link->pNext;
    if (!link)
        return VK_ERROR_INITIALIZATION_FAILED;
    auto chain = link->u.pLayerInfo;
    nextDevice = chain->pfnNextGetDeviceProcAddr;
    link->u.pLayerInfo = chain->pNext;
    auto fn = (PFN_vkCreateDevice)chain->pfnNextGetInstanceProcAddr(instance, "vkCreateDevice");
    auto info = *ci;
    std::vector<const char *> extensions;
    for (unsigned i = 0; i < ci->enabledExtensionCount; i++)
        extensions.push_back(ci->ppEnabledExtensionNames[i]);
    for (auto ext : Extensions) {
        bool enabled = false;
        for (auto other : extensions)
            enabled |= strcmp(ext, other) == 0;
        if (!enabled)
            extensions.push_back(ext);
    }
    info.enabledExtensionCount = extensions.size();
    info.ppEnabledExtensionNames = extensions.data();
    VK_INIT(PhysicalDeviceProperties2, props, PHYSICAL_DEVICE_PROPERTIES_2);
    props.pNext = &ids;
    ((PFN_vkGetPhysicalDeviceProperties2)nextInstance(instance, "vkGetPhysicalDeviceProperties2"))(
        gpu, &props);
    ((PFN_vkGetPhysicalDeviceMemoryProperties)nextInstance(
        instance, "vkGetPhysicalDeviceMemoryProperties"))(gpu, &mp);
    auto r = fn(gpu, &info, alloc, out);
    if (r == VK_SUCCESS) {
        device = *out;
        fprintf(stderr, "RenderLab layer: %s\n", props.properties.deviceName);
    }
    return r;
}
static PFN_vkVoidFunction gdpa(VkDevice d, const char *name) { return nextDevice(d, name); }
static PFN_vkVoidFunction gipa(VkInstance i, const char *name) {
    if (!strcmp(name, "vkGetInstanceProcAddr"))
        return (PFN_vkVoidFunction)gipa;
    if (!strcmp(name, "vkGetDeviceProcAddr"))
        return (PFN_vkVoidFunction)gdpa;
    if (!strcmp(name, "vkCreateInstance"))
        return (PFN_vkVoidFunction)createInstance;
    if (!strcmp(name, "vkCreateDevice"))
        return (PFN_vkVoidFunction)createDevice;
    return nextInstance ? nextInstance(i, name) : nullptr;
}
extern "C" VkResult vkNegotiateLoaderLayerInterfaceVersion(VkNegotiateLayerInterface *v) {
    if (v->loaderLayerInterfaceVersion < 2)
        return VK_ERROR_INITIALIZATION_FAILED;
    v->loaderLayerInterfaceVersion = 2;
    v->pfnGetInstanceProcAddr = gipa;
    v->pfnGetDeviceProcAddr = gdpa;
    v->pfnGetPhysicalDeviceProcAddr = nullptr;
    return VK_SUCCESS;
}
static SharedImage shared;
static int peer;
extern "C" uint64_t importImage(unsigned family, unsigned index) {
    CHECK(device);
    peer = connectPeer(false);
    shared.open(device, ids, mp, family, index, peer, false);
    return reinterpret_cast<uint64_t>(shared.image);
}
extern "C" void recordTransfers(uint32_t layout) {
    auto expected = VkImageLayout(layout);
    auto cmd = shared.begin(0);
    shared.barrier(cmd, External, shared.family, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_GENERAL);
    if (expected != VK_IMAGE_LAYOUT_GENERAL)
        shared.barrier(cmd, shared.family, shared.family, VK_IMAGE_LAYOUT_GENERAL, expected);
    OK(vkEndCommandBuffer(cmd));
    cmd = shared.begin(1);
    if (expected != VK_IMAGE_LAYOUT_GENERAL)
        shared.barrier(cmd, shared.family, shared.family, expected, VK_IMAGE_LAYOUT_GENERAL);
    shared.barrier(cmd, shared.family, External, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_GENERAL);
    OK(vkEndCommandBuffer(cmd));
}
extern "C" void acquireImage() {
    shared.submit(shared.commands[0], shared.ready, VK_NULL_HANDLE, false);
}
extern "C" void releaseImage() { shared.submit(shared.commands[1], VK_NULL_HANDLE, shared.done, true); }
extern "C" void completeFrame() { shared.finish(); }
extern "C" void closeImage() {
    shared.close();
    CHECK(write(peer, "K", 1) == 1);
    close(peer);
}
