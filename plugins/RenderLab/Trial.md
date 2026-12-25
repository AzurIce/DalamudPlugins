# RenderLab 单插件本机试用包

仓库本机开发部署后，直接使用仓库 `bin/Debug` 版的 `/renderlab` 主窗。启动和停止按钮管理本机 UE 与 GPU 桥，请勿同时加载本包 DLL 或重复执行 start。详见 [主窗操作](RenderLab.md#游戏内使用)。

## 独立试用包的手动诊断

本目录包含 RenderLab Debug、独立 UE 进程、已部署的场景资源、Vulkan 头文件和 GPU 桥源码。Linux 本机需原有 Wine、DXVK、winegcc、g++、Python 3.10+ 及 ue-runtime。如 Nix 清理了原运行环境，可在 ffxiv-ue 的 ue-runtime shell 内执行启动命令。默认游戏目录为 `~/LinuxGames/ffxiv/game`，prefix 为 `~/.eorzea/prefix`，可用 `--game` 和 `--prefix` 指定。

1. 在包根目录运行 `./start --check`。它校验启动清单和本机依赖，不打开游戏共享内存。Fiendwater SHA-256 应以 `56f0c6dcf76eba74` 开头。
2. 下次测试会话先停用旧的两个开发插件条目，仅添加本目录下 `plugins/RenderLab/RenderLab.dll`，保留同目录 JSON。Wine 路径可用 `printf 'Z:%s\n' "$PWD/plugins/RenderLab/RenderLab.dll" | tr / '\\'` 查看。
3. 登录进图，保持原版画面，场景同步和姿态默认开启。停止其他发布器，确保 47162–47164 空闲、游戏使用同一 prefix 和显卡、BackBuffer 为 RGBA8 UNORM 单采样。在包根目录执行 `./start --fps 30`，保留终端。每次启动在 `~/.cache/rl-vulkan/run-*/` 构建辅助程序并记录日志。
4. 等待 `GPU ready` 后输入 `/renderlab gpu-test`。在 `/renderlab` 的UE「采样」「性能」页确认双 TCP 和 ACK 推进，再输入 `/renderlab gpu` 请求注入，按需用 `/renderlab skip on` 跳过原版 3D。缺帧时不会自动取消跳过。改变窗口分辨率后要重启桥。若未收到场景，检查主窗同步开关或执行 `/renderlab sync on`。
5. 按需在「UE 设置」恢复原值，先用 `/renderlab off` 恢复原版，再用 `/renderlab sync off` 停止采集，终端按 Ctrl+C。回退时下次启动只启用旧包的两个原开发条目并使用旧包的 start，避免同时加载。

详细命令与统计见 [RenderLab](RenderLab.md)，八项 UE 参数见 [设置说明](UeRenderSettings.md)。本包仅供本机实验，离屏验证无法确认实机 DXVK 握手、原生界面叠加或最终延迟。
