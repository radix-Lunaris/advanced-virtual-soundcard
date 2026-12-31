# 虚拟端点传声验证

默认没有执行模式，必须明确选择以下一种模式。两种现场模式均不会 Initialize 或 Start 物理音频流，也不会设置 Windows 默认设备、端点格式、音量或用户场景文件。验证器本身仅枚举名称、ID、原始接口名称与方向元数据，不激活物理设备；生产引擎模式会由 AudioEngine 正常枚举设备，期间只读激活物理设备 IAudioClient 并调用 GetMixFormat。随后精确选取本产品 Input 3 播放端点与 Bus 3 录音端点；缺失、重复、原始接口身份冲突或残留反向端点均明确失败。

纯托管信号自测，不访问音频设备：

```powershell
./tools/dotnet/dotnet.exe run --project tests/Auralis.BridgeAudioIntegrationVerification/Auralis.BridgeAudioIntegrationVerification.csproj -c Release -- --self-test --output artifacts/bridge-audio-signal-self-test.json
```

真实虚拟端点测试须先安装修复私有 KS 协议的 0.3.4 或后续驱动，并退出本产品控制台以避免现有路由转发或污染测试数据。两种现场模式都会先通过生产 VirtualCableClient 查询 Input 3 和 Bus 3；私有桥查询失败时不会创建任何 WASAPI 音频流。准备完成后可分别执行以下命令。

直接验证两条私有桥路径：

```powershell
./tools/dotnet/dotnet.exe run --project tests/Auralis.BridgeAudioIntegrationVerification/Auralis.BridgeAudioIntegrationVerification.csproj -c Release -- --run-virtual-audio --output artifacts/virtual-bridge-audio-integration.json
```

同一 MTA 线程依次验证：

1. Windows Input 3 共享播放 → 驱动环形缓冲 → 生产 VirtualCableClient.Read。
2. 生产 VirtualCableClient.Write → 驱动环形缓冲 → Windows Bus 3 共享录音。

每条路径使用峰值 0.02 的 1.6 秒确定性双声道信号与 0.6 秒尾部。按实际源/目标采样率生成并重采样参考信号，在 ±1 秒延迟内匹配两段各 120 ms 的波形。每个声道均需 NCC ≥ 0.98、归一化残差 ≤ 0.1、增益 0.9–1.1；静音、错误信号、错声道及后半段不连续不会通过。

该模式音频循环总期限为 12 秒。退出码 0 表示两条路径均通过，1 表示失败。

验证生产引擎及热修改：

```powershell
./tools/dotnet/dotnet.exe run --project tests/Auralis.BridgeAudioIntegrationVerification/Auralis.BridgeAudioIntegrationVerification.csproj -c Release -- --run-engine-virtual-audio --output artifacts/virtual-engine-audio-integration.json
```

该模式建立独立的内存场景，仅包含 Input 3、B3 和一条路由：Windows Input 3 共享播放 → 生产 AudioEngine 私有桥输入和 DSP → B3 私有桥输出 → Windows Bus 3 共享录音。外部播放、录音客户端在引擎停止及重新启动期间保持存活。依次验证六个阶段：

1. 启动后的单位增益传声。
2. 输入增益热改为 −6 dB。
3. 输入静音热改。
4. 输入恢复非静音，仅禁用路由。
5. 路由恢复后的单位增益传声。
6. 引擎 Stop/Start 后使用新信号再次传声。

每阶段先清理 0.22 秒残留数据，再发送峰值 0.02 的 1.1 秒确定性信号及 0.3 秒尾部。参考波形按照真实端点采样率换算，并使用至多 ±6000 ppm 的单一时钟补偿，报告估计偏差与实际补偿值；仍需通过上述严格波形判据。静音及路由禁用阶段检查信号持续发送时的 0.4–0.9 秒窗口，要求输出接近静音，同时至少五个新鲜输入电平状态覆盖 0.30 秒以上、每次输入 RMS 大于 0.00125 且引擎处理帧数持续递增，防止将输入中断误判为静音成功。

报告记录六阶段实际状态、电平、波形指标、处理帧数、配置热改是否要求重开设备，以及 Stop/Start 和资源释放过程。活动端点按条带 ID 和公开端点 ID 核对。音频循环总期限为 25 秒，每次 Start/Stop 等待上限为 4 秒。退出码 0 要求六阶段均通过、两次成功启动及停止，并完成引擎释放。

成功或失败都会释放客户端并写出 JSON；原有端点格式只读取，测试不保存 PCM 或采集文件。当前仅完成 Release 构建及纯托管自测，尚未执行任何现场原始桥或生产引擎音频验证。
