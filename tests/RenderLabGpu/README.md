# RenderLab 跨进程 GPU 纹理测试

这个独立实验验证 Linux Vulkan 生产者与 Wine 下的 D3D11 消费者能否连续交接同一块显存。只在测试进程中启用 Vulkan 层，不修改 DXVK、游戏目录或现有 Wine prefix。

## 运行

需要 Linux x86-64、g++、Vulkan 头文件与加载器、pkg-config、Wine 和 winegcc。选择一个同时支持外部显存与外部信号量 FD 的 GPU。生产端假定只有一个物理设备，队列族 0 支持图形。NixOS 有 NVIDIA ICD 时脚本会优先使用它，其他环境可用 VK_DRIVER_FILES 指定。

从 DalamudPlugins 根目录运行，首个参数为含有 d3d11.dll 和 dxgi.dll 的 x64 目录。

```bash
tests/RenderLabGpu/run.sh ~/.eorzea/tools/dxvk/dxvk-async-1.10.1/x64 --window
tests/RenderLabGpu/run.sh ~/.eorzea/tools/dxvk-gplasync-v3.0-1/x64 --window
```

| 参数 | 目标 | 像素校验 |
| --- | --- | --- |
| 省略 | 独立 D3D11 纹理 | 全帧读回 |
| --window | 窗口 BackBuffer，调用 Present | 呈现前全帧读回 |
| --present | 窗口 BackBuffer，调用 Present | 无读回 |

每次运行创建临时目录和 Wine prefix，结束自动清理。窗口显示 64 帧后关闭。校验比较 3365 × 1318 的 RGBA8 纹理，桌面最终显示尺寸可能受窗口管理器缩放影响。窗口校验模式预期输出 `frames=64 presented=64 verified=64`。任意像素不符会返回非零退出码。

## 数据路径

1. producer.cpp 创建专用显存、一个 RGBA8 图像和 ready、done 两个二进制信号量。用 Unix socket 的 SCM_RIGHTS 一次传递三个 OPAQUE_FD，接收方校验设备 UUID、驱动 UUID 与显存要求。
2. layer.cpp 作为测试专用的 Linux 显式 Vulkan 层，在 Wine 创建宿主设备时请求外部显存与信号量 FD 扩展。它在该设备上导入共享资源。仅支持单实例、单设备测试。
3. consumer.c 用 IDXGIVkInteropDevice1::CreateTexture2DFromVkImage 包装导入端的 VkImage，由 IDXGIVkInteropSurface 查询 DXVK 预期布局。两端的 VkImage 句柄各自独立。
4. 生产者用 Vulkan render pass 绘制随帧号改变颜色及位置的色条，释放队列族所有权并发出 ready。消费端通过 DXVK 队列锁提交获取与布局转换，调用 D3D11 CopyResource，刷新 DXVK 后再释放所有权并发出 done。生产者等 done 后才能重用纹理。socket 不发送像素。
5. 校验模式只读回 D3D11 目标。即使关闭校验，两端仍等待本地 fence 以重用命令缓冲。这是正确性实验，不衡量游戏帧率。

## 已验证范围

在 RTX 4070 Ti SUPER、Wine 11.23 Staging 下，DXVK 1.10.1-async 和 3.0-gplasync 均通过离屏与窗口校验。1.10.1-async 还通过无读回呈现。没有改动游戏所用版本。

消费者是 winegcc 构建的 Winelib 程序，可直接调用宿主层的导出函数。普通 Windows PE 程序中的 Dalamud C# 插件不能直接照搬 dlopen 调用。接入游戏仍需可用的宿主通信接口、UE 最终画面写入、独立帧率的多槽交接和窗口重建管理。请勿将本测试层全局启用。
