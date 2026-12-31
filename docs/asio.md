# ASIO host、虚拟 ASIO 与 Insert

本模块包含真实的 x64 ASIO 硬件宿主、虚拟 ASIO COM 驱动、版本化共享内存音频传输，以及混音引擎的独立 Insert 接口。构建和验证均不安装、注册驱动，不改变启动安全设置，也不自动打开现有硬件。

## 已实现的音频路径

| 模式 | 发送 | 返回 | 作用 |
| --- | --- | --- | --- |
| Hardware I/O | 混音后输出总线 → 已安装 ASIO 驱动输出 | ASIO 驱动输入 → 按顺序分组的输入 strips | 使用厂商 ASIO 缓冲与回调 |
| Virtual Loopback | 混音后总线 → DAW 的 ASIO 输入 | DAW 的 ASIO 输出 → Auralis 外部输入 | 常规双向音频交换 |
| Insert | 选中 strip 的 DSP 前原始输入 → DAW 的 ASIO 输入 | DAW 输出 → 替换同 strip 原始输入，再进入 Auralis DSP | 真正的逐 strip 插入链 |

Insert 与总线 loopback 是不同模式。Insert 默认全局旁路，且默认没有选中 strip。启用某个 strip 后，只发送该 strip 的干声；未选中 strip 发送零并保留原始输入。返回不完整、驱动停止或回调超过 250 ms 没有推进时，整个当前返回 block 不覆盖干声。旁路仍消耗返回队列，避免积压。未默认建立总线到输入的反馈路由。

Insert 是延迟后的替换；当前没有自动时间对齐、跨设备延迟补偿或插件延迟探测。界面给出的往返帧数为两个 ASIO 缓冲、一个引擎 block 与当前两端队列的合计估计，未包括 DAW 插件延迟、硬件转换器或未知设备延迟。切换旁路/启用或返回恢复时当前没有交叉淡化。

## 规格与边界

- 默认每个方向 6 个 ASIO 声道，即默认 3 条 strip × 2 声道。每条 strip 可为 2/4/6/8 声道，最多 10 条；虚拟驱动最多 80 输入和 80 输出。80×80 Insert 指 80 条单向发送和 80 条单向返回。
- 精确配置采样率为 32000、44100、48000、64000、88200、96000、128000、176400、192000、256000、352800、384000 Hz。物理设备还必须通过真实 canSampleRate/setSampleRate/getSampleRate 查询；软件上限不代表硬件能力。
- 虚拟驱动向 DAW 提供 Float32 LSB。硬件宿主转换 PCM16/24/32、32 位容器中的 16/18/20/24 有效位，以及 Float32/64，均含 LSB/MSB；DSD 拒绝打开。浮点桥保留有限浮点余量，非有限样本归零，整数输出削波到格式范围。
- 硬件宿主使用真实驱动双缓冲、bufferSwitch 或 bufferSwitchTimeInfo 回调。虚拟驱动也提供两种回调、时间信息、采样位置、停止与不重新分配的重启。
- 虚拟 ASIO 使用软件时钟。虚拟缓冲为 128–4096 帧的 2 次幂；宿主协议支持 32–8192 帧，实际值由被打开的驱动范围、固定缓冲和步长决定。
- 每个命名桥只允许一个存活应用端与一个原生端；虚拟驱动目前只允许一个 DAW 客户端。32-bit DAW/驱动和多客户端虚拟 ASIO 尚未实现。
- 两个 SPSC 环各容纳 16384 帧。队满丢弃新帧并计数；不足补零并计数；不会覆盖另一进程的读游标。
- 每次混音引擎启动时，应用在首个音频 block 丢弃旧 capture 积压；发送 epoch 请求，由原生 render 消费者在自己的下一回调丢弃旧 render 积压。两个消费者只修改各自拥有的读游标。native callback/frame 计数沿当前共享映射生命周期累计，引擎以启动差值作为时钟基线。
- ASIO 可通过真实回调累计帧数作为混音引擎主时钟；WASAPI 输出此时作为从设备匹配该时钟。主时钟回退或连续两秒不推进会明确停机。未使用 ASIO 主时钟时，不保证与另一个独立设备时钟长期无漂移。
- 生命周期和配置变更必须在混音引擎停止后进行。ASIO 输入 strip 应选择“外部输入”；ASIO 输出总线可选择外部输出，避免同时打开不需要的 WASAPI 设备。已挂载 router 会锁定桥格式直至 Dispose。
- 保持 ASIO 连接时若修改采样率、每条声道数、block、输入/输出 strip 顺序或 ID，路由器会在音频线程启动前拒绝启动并要求断开后重连。损坏、逆序或超范围环计数会在访问音频指针前被拒绝；两端使用配置时缓存的声道步幅。

## 构建与验证

需要 Windows x64、Visual Studio C++ 工具与 Windows SDK。无需全局安装 ASIO SDK 或修改 PATH。

~~~powershell
./scripts/Build-Asio.ps1 -Test
./tools/dotnet/dotnet.exe run --project src/Auralis.Asio.Verification -c Release -- artifacts/asio/Auralis.AsioHost.exe
~~~

产物为 artifacts/asio/Auralis.AsioHost.exe 与 Auralis.VirtualAsio.dll。使用 /MT 静态运行库构建，无需另外安装 VC++ 运行库；本组件以 /W4 /WX 构建。

验证覆盖：18 种整数/浮点转换；直接 LoadLibrary/COM 的 8×8、80×80 @384 kHz 双向传输；生产硬件 Processor 使用真实虚拟 ASIO DLL 后端的 8/80 通道；80×80 @48 kHz、非对称 8×20 @384 kHz、6×6 @32 kHz；静音欠载、非有限值归零、停止后重启；C# 与原生跨进程 8/80 通道 @384 kHz；真实引擎 DSP 前 Insert 的 80×80 @384 kHz 返回替换、未选通道干声、旁路和断流回退。

额外验证包括 native render resume epoch 丢弃旧数据且保留随后新数据、native 故障关闭不清除应用格式保留、native/C# 损坏计数拒绝、C# 捕获非有限值清洗、ASIO 连接后的数值/拓扑变化启动拒绝，以及首次启动/停止重启时不同旧 capture 波形均不重播。WPF 工作台已经实际构造与操作检查：80×80 @384 kHz Insert、默认旁路与零启用声部、配置变化拦截、断开后 80×24 @32 kHz 回环重连。

这些测试验证实现路径与数值，不代表已经在第三方 DAW 或物理 ASIO 硬件上完成兼容性、回环延迟、长时间无掉音或 80×80 @384 kHz 实时性能认证。机器上现有 ASIO 项只进行只读枚举，不会为测试自动启动它们。

## 显式注册与卸载

虚拟 ASIO 是用户态 COM DLL，不是 WaveRT 内核驱动，也不向 Windows 创建 WDM 端点。注册需要管理员权限；安装应用或运行构建脚本都不会自动注册它。

~~~powershell
# 先预览；不改变系统。
./scripts/Register-Asio.ps1 -DllPath 'C:\path\to\Auralis.VirtualAsio.dll' -Plan
# 在管理员 PowerShell 中由用户显式执行；先关闭使用该驱动的 DAW。
./scripts/Register-Asio.ps1 -DllPath 'C:\path\to\Auralis.VirtualAsio.dll'
# 关闭 DAW 后移除注册，再删除/移动 DLL。
./scripts/Register-Asio.ps1 -DllPath 'C:\path\to\Auralis.VirtualAsio.dll' -Unregister
~~~

CLSID 为 {718FA5D8-2F81-4CC4-968C-F5B4C180D77D}，显示名 Auralis Virtual Audio。只写入本组件 HKLM 64-bit COM 类与 SOFTWARE/ASIO 条目，卸载先核对注册路径属于本 DLL。硬件宿主不需要注册本虚拟驱动。

## 开发接口

Core.Asio.AsioBridge.OpenVirtual(rate,captureChannels,renderChannels,bufferFrames) 创建应用端。WriteRender 将交错 Float32 送往 DAW 输入；ReadCapture 接收 DAW 输出。NativeProcessedFrames 为无分配的原生回调累计帧数，可用于 AudioEngine.ExternalClockFramePosition。

AsioHostSession.Start(settings) 启动独立隐藏原生进程；ProbeAsync 查询真实能力；WaitUntilRunningAsync 确认启动；AsioDriverCatalog.Enumerate 只读枚举 x64 驱动。AsioAudioRouter 将桥接到引擎事件；Insert 绑定 InputsPreparedBeforeDsp，硬件/loopback 使用 InputsPreparing 与 OutputsProcessed。所有 block 缓冲在配置时分配。

## SDK 来源、许可与对应源码

已核对 Steinberg 官方开发页面、官方 SDK 下载及包内 LICENSE.txt。审阅的归档内部版本为 ASIO 2.3.5，SHA-256 为 EF5C3D2D6CE0EE83ADFD90DAD9FC1C77A7E0E82E46218312FF610919503D8DA6。下载脚本遇到不同哈希会停止，要求重新审阅。

官方来源：

- https://www.steinberg.net/developers/asiosdk-open/
- https://www.steinberg.net/asiosdk
- https://www.gnu.org/licenses/gpl-3.0.html

SDK 明确提供 Steinberg 专有许可或 GPL version 3 两种选项。原生 ASIO 组件选择 GPL-3.0-only；完整正文和 Steinberg 原始许可位于 src/Auralis.Asio/licenses。没有使用商标 logo，不作 Steinberg 认可声明。专有许可的分发/发布条件不能由本项目替代，此说明也不声称任意闭源组合已经获得许可。

分发原生二进制时对应源码包至少包含以下结构，解压后可在 Windows 离线重建：

~~~text
src/Auralis.Asio/             # 原生代码、测试、NOTICE 与许可
scripts/Build-Asio.ps1
scripts/Get-AsioSdk.ps1
scripts/Register-Asio.ps1
tools/asio/asiosdk.zip        # 已审阅 SDK 构建输入，离线校验后解压
docs/asio.md
~~~

完整产品公开发布前仍需审阅最终组合及全部依赖的许可证。
