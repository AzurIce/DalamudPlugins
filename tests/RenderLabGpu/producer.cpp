#include "shared.hpp"
VkClearValue color(uint32_t rgba) {
    VkClearValue value{};
    for (int i = 0; i < 4; i++)
        value.color.float32[i] = ((rgba >> (8 * i)) & 255) / 255.f;
    return value;
}
int main() {
    VK_INIT(ApplicationInfo, app, APPLICATION_INFO);
    app.apiVersion = VK_API_VERSION_1_1;
    VK_INIT(InstanceCreateInfo, ci, INSTANCE_CREATE_INFO);
    ci.pApplicationInfo = &app;
    VkInstance instance;
    OK(vkCreateInstance(&ci, nullptr, &instance));
    uint32_t n = 1;
    VkPhysicalDevice gpu;
    OK(vkEnumeratePhysicalDevices(instance, &n, &gpu));
    VK_INIT(PhysicalDeviceIDProperties, ids, PHYSICAL_DEVICE_ID_PROPERTIES);
    VK_INIT(PhysicalDeviceProperties2, props, PHYSICAL_DEVICE_PROPERTIES_2);
    props.pNext = &ids;
    vkGetPhysicalDeviceProperties2(gpu, &props);
    VkPhysicalDeviceMemoryProperties mp;
    vkGetPhysicalDeviceMemoryProperties(gpu, &mp);
    fprintf(stderr, "Vulkan producer: %s\n", props.properties.deviceName);
    float pr = 1;
    VK_INIT(DeviceQueueCreateInfo, qinfo, DEVICE_QUEUE_CREATE_INFO);
    qinfo.queueCount = 1;
    qinfo.pQueuePriorities = &pr;
    VK_INIT(DeviceCreateInfo, dc, DEVICE_CREATE_INFO);
    dc.queueCreateInfoCount = 1;
    dc.pQueueCreateInfos = &qinfo;
    dc.enabledExtensionCount = 2;
    dc.ppEnabledExtensionNames = Extensions;
    VkDevice d;
    OK(vkCreateDevice(gpu, &dc, nullptr, &d));
    int peer = connectPeer(true);
    SharedImage s;
    s.open(d, ids, mp, 0, 0, peer, true);
    VK_INIT(ImageViewCreateInfo, vi, IMAGE_VIEW_CREATE_INFO);
    vi.image = s.image;
    vi.viewType = VK_IMAGE_VIEW_TYPE_2D;
    vi.format = Format;
    vi.subresourceRange = Range;
    VkImageView view;
    OK(vkCreateImageView(d, &vi, nullptr, &view));
    VkAttachmentDescription attachment{};
    attachment.format = Format;
    attachment.samples = VK_SAMPLE_COUNT_1_BIT;
    attachment.loadOp = VK_ATTACHMENT_LOAD_OP_CLEAR;
    attachment.storeOp = VK_ATTACHMENT_STORE_OP_STORE;
    attachment.initialLayout = attachment.finalLayout = VK_IMAGE_LAYOUT_GENERAL;
    VkAttachmentReference ref{0, VK_IMAGE_LAYOUT_GENERAL};
    VkSubpassDescription sub{};
    sub.colorAttachmentCount = 1;
    sub.pColorAttachments = &ref;
    VK_INIT(RenderPassCreateInfo, rp, RENDER_PASS_CREATE_INFO);
    rp.attachmentCount = 1;
    rp.pAttachments = &attachment;
    rp.subpassCount = 1;
    rp.pSubpasses = &sub;
    VkRenderPass pass;
    OK(vkCreateRenderPass(d, &rp, nullptr, &pass));
    VK_INIT(FramebufferCreateInfo, fb, FRAMEBUFFER_CREATE_INFO);
    fb.renderPass = pass;
    fb.attachmentCount = 1;
    fb.pAttachments = &view;
    fb.width = WIDTH;
    fb.height = HEIGHT;
    fb.layers = 1;
    VkFramebuffer target;
    OK(vkCreateFramebuffer(d, &fb, nullptr, &target));
    for (int frame = 1; frame <= FRAMES; frame++) {
        auto cmd = s.begin(0);
        s.barrier(cmd, frame == 1 ? s.family : External, s.family,
                  frame == 1 ? VK_IMAGE_LAYOUT_UNDEFINED : VK_IMAGE_LAYOUT_GENERAL,
                  VK_IMAGE_LAYOUT_GENERAL);
        VK_INIT(RenderPassBeginInfo, start, RENDER_PASS_BEGIN_INFO);
        start.renderPass = pass;
        start.framebuffer = target;
        start.renderArea.extent = {WIDTH, HEIGHT};
        VkClearValue background = color(BACKGROUND(frame));
        start.clearValueCount = 1;
        start.pClearValues = &background;
        vkCmdBeginRenderPass(cmd, &start, VK_SUBPASS_CONTENTS_INLINE);
        VkClearAttachment band{VK_IMAGE_ASPECT_COLOR_BIT, 0, color(FOREGROUND(frame))};
        VkClearRect rect{{{BAND_X(frame), 0}, {BAND, HEIGHT}}, 0, 1};
        vkCmdClearAttachments(cmd, 1, &band, 1, &rect);
        vkCmdEndRenderPass(cmd);
        s.barrier(cmd, s.family, External, VK_IMAGE_LAYOUT_GENERAL, VK_IMAGE_LAYOUT_GENERAL);
        OK(vkEndCommandBuffer(cmd));
        s.submit(cmd, frame == 1 ? VK_NULL_HANDLE : s.done, s.ready, true);
        s.finish();
    }
    char ack;
    CHECK(read(peer, &ack, 1) == 1 && ack == 'K');
    close(peer);
    vkDestroyFramebuffer(d, target, nullptr);
    vkDestroyRenderPass(d, pass, nullptr);
    vkDestroyImageView(d, view, nullptr);
    s.close();
    vkDestroyDevice(d, nullptr);
    vkDestroyInstance(instance, nullptr);
}
