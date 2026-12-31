# ASIO 独立实现审查

审查日期：2026-12-29（UTC）。范围：原生宿主、虚拟 ASIO COM DLL、C# 共享内存桥、引擎 Insert 与 ASIO 工作区生命周期。仅运行不接触真实音频端点的数值验证；未注册驱动或改变默认设备。

## 结论

实现存在实际的 IASIO 双缓冲回调、跨进程 Float32 传输及 DSP 前 Insert，验证不是界面模拟。80 输入、80 输出与 384 kHz 的数值路径通过测试。目前仍为 x64、单客户端实现，需要第三方 DAW、物理硬件兼容性及持续实时性能验证。

## 本轮发现和处理

| 优先级 | 问题与影响 | 处理及验证 |
| --- | --- | --- |
| 高 | Router 保存旧通道步长、block 与 strip ID，停止时更改配置再启动会错配。 | 已增加引擎启动前 ConfigurationValidating；采样率、声道数、block、输入及输出 ID 顺序变化被拒绝。拓扑 reservation 回归通过。 |
| 高 | 负数、读写逆序、超容量及接近 Int64 上界的计数器可能使不安全指针越界或原生整数溢出。 | 两端读写均校验计数器，并缓存已验证的声道步长；managed 损坏计数器测试通过。 |
| 高 | 厂商 createBuffers 成功但返回空半缓冲会造成空指针访问。 | 宿主使用前逐通道验证两个缓冲，失败走 dispose 与异常清理。 |
| 中 | DAW 在 mixer 停止时持续回调产生旧 FIFO，首次启动或重启会读到历史返回。 | Router 附加及每次启动首个实际音频 block 前丢弃 capture；重启 epoch 由 native render consumer 处理，虚拟驱动启动也丢弃 render。仅 consumer 修改自己的 read 游标。initial/restart 不同样本及 resume epoch 回归通过。 |
| 中 | 有限 Float64 转 Float32 仍可能溢出为 Infinity。 | 已在转换后检查有限性。 |
| 低 | OpenVirtual 曾接受宿主通用块长，和虚拟驱动约束不一致。 | 已限定为 128–4096 帧的 2 次幂。 |

最后三个核验点也已修复：native Faulted Close 保持 application 的 engineState ownership；native --list 使用 RegGetValueW 验证字符串；AsioHostSession.Dispose 通过 finally 释放 Bridge/Process，并处理 Kill 期间进程自行退出的竞态。

## 已实际执行的验证

命令使用直接加载的工作区 DLL，不使用系统注册驱动：

~~~powershell
./artifacts/asio/Auralis.AsioHost.exe --self-test --virtual 'E:/CODEX/虚拟声卡/artifacts/asio/Auralis.VirtualAsio.dll'
./artifacts/asio/VirtualDriverTest.exe 'E:/CODEX/虚拟声卡/artifacts/asio/Auralis.VirtualAsio.dll'
./tools/dotnet/dotnet.exe run --project src/Auralis.Asio.Verification/Auralis.Asio.Verification.csproj -c Release -- artifacts/asio/Auralis.AsioHost.exe
./tests/asio/review/Run-BridgeReview.ps1
./tools/dotnet/dotnet.exe run --project tests/asio/review/LifecycleReview.csproj -c Release
~~~

- 18 种 PCM/浮点格式的数值往返及非有限值处理通过。
- 实际 LoadLibrary、COM 工厂和 IASIO 回调：8×8、80×80 @384 kHz 双向数据与采样时钟通过。
- 生产硬件宿主 Processor 以真实虚拟 DLL 为 IASIO 后端：8×8、80×80 @96 kHz 通过。
- 虚拟 DLL：80×80 @48 kHz、8×20 @384 kHz、6×6 @32 kHz；classic/time-info 回调、欠载补零、非有限值、停止后重启；0 failures。
- 完整 managed/native 验证最新运行 exit 0：8×8、80×80 @384 kHz，损坏 counter、NaN、拓扑 reservation、首次及重启 stale capture，全部通过。
- 实际引擎 DSP 前 Insert：10 条输入 × 8 声道 @384 kHz；选中返回替换、未选中干声、旁路和返回断流的 dry fallback 通过。最终独立运行 528 wet / 150 dry fallback blocks。
- 新增独立 C++ 夹具 tests/asio/review/BridgeReviewTest.cpp，以 /MT /W4 /WX 编译到 artifacts/asio-review；验证两方向损坏 counter 拒绝、80 声道缓存步长、非有限值归零、consumer 丢弃 ownership、重复活跃角色拒绝、Float64 溢出及故障关闭后的格式保留，通过。运行脚本使用本机已准备的 SDK，不下载、不注册或加载真实设备。
- Dispose 的最后修复已独立做异常路径回归：先释放 Process 使 HasExited 抛异常，仍释放 Bridge；先释放 Bridge 使 RequestStop 抛异常，仍释放 Process；再次 Dispose 安全。LifecycleReview 直接引用已构建的 Release Core DLL，不重建生产输出，只启动立即退出的 cmd 进程夹具，不运行 ASIO。子审查早先报告的“缺少 finally”属于修复前快照，当前代码位于 AsioHostSession.cs:145–160。

一次 DLL 加载失败已确认由审查调用字符串的路径转义导致，修正绝对路径后同一产物通过，不列作产品缺陷。

## 代码核验

- 两种语言的头部均为 512 字节，magic、版本、偏移与固定容量一致。双向各 16384 帧，最多各 80 声道；索引用宽整数，最大配置无寻址乘法溢出。
- 初始化 gate 串行化格式及进程角色声明，一个命名桥限一个应用端和一个原生端；活进程拒绝被覆盖。Router 生命周期保留格式。
- Local 命名对象使用进程默认 ACL，属于同一登录上下文合作进程协议，不能声称可抵御恶意同用户修改共享页。创建者死在 gate 中会超时，需关闭双方重建。
- SPSC 满时丢新帧、欠载补零，带计数；各 consumer 独占读游标。回调和帧时钟按 mapping 生命周期累计，engine 使用启动基线差分。
- 虚拟 driver 停止并 join worker 后才释放双缓冲；拒绝从 callback 线程执行 stop/dispose。宿主在 stop 前关闭活动标志，在 driver stop 后释放缓冲。
- Insert 在 DSP 前发送原始输入，再读完整且活跃的返回，仅替换选中 strip。不完整返回保留当前干声，未选 strip 保留干声，未自动建立返回到发送的反馈路由。
- UI 等待 engine 停止后断开 Router 并释放桥；共享错误码、文本和 helper 退出用于错误提示，拓扑变化要求重连。

## 尚未验证和明确限制

- 未在第三方 DAW 注册或打开虚拟 ASIO，未打开厂商硬件，未验证各家 reset、面板、clock-change 与 deferred-processing 行为。
- 未测物理回环延迟、80×80 @384 kHz 的持续 CPU 余量、长时间漂移、DPC 和实际掉音率。数值回调测试不等于实时认证。
- x64、一个 DAW 客户端；32-bit 与多客户端尚未实现。此用户态 DLL 不创建 WDM 端点，也不替代 Windows 内核音频栈。
- 虚拟驱动使用软件时钟。ASIO 主时钟与 WASAPI 从设备已实现路径，但仍需真实设备长期验证。
- Insert 无自动时间对齐、插件延迟探测、跨设备补偿或恢复交叉淡化。往返帧数只是缓冲和队列估计，未含外部插件与转换器。
- 转换测试包括数值往返；有效位容器的厂商约定仍需真实设备或独立已知字节夹具验证。

## 最后构建复测

实现负责人完成最后一次 /MT /W4 /WX 构建后，审查端顺序独立重跑了完整原生 suite、VirtualDriverTest 和完整 managed/native suite，均 exit 0。原生新增 ipc-boundary-resume 也通过；直接 COM 8/80 声道 @384 kHz 分别收到 58/62 次回调，生产 Processor 8/80 声道 @96 kHz 分别收到 28/27 次回调。独立 C++ 夹具同时通过。未遗留已确认的本轮阻断缺陷；以上兼容性、能力及实时性能边界仍适用。
