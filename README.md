# Auralis 虚拟音频工作站

Windows x64 原生音频工作站：WPF 控制台、自制 WaveRT 驱动、音频引擎和独立 ASIO 模块。输入条与输出总线在安装时分别选择 1–10 条，默认各 3 条。输入只公开为 Windows 播放入口，总线只公开为 Windows 录音出口，引擎通过带版本协议的私有 KS PCM 桥接读写驱动。混音内部使用 float32，最高配置为 384 kHz；外部格式仍以接口和设备的实际协商结果为准。

**0.4.0 重做整个控制台与安装器界面。** 混音台按 1–10 路自适应，输入与输出在同一母页内切换，音效使用独立页面；路由、声道、应用、录放、场景、网络、ASIO、控制与设备页面采用统一视觉与操作层级。引擎缓冲可选 128 / 256 / 512 / 1024 / 2048 / 4096 samples，主工具栏与设备设置同步。384 kHz 下 4096 samples 对应 10.67 ms 单块时长，设备缓冲仍可独立设置。应用与安装器为 0.4.0，沿用 0.3.4.0 驱动；本轮验证为离线与界面验证，未安装、重载或改动当前驱动。详见 [0.4.0 发布说明](docs/RELEASE-0.4.0.md)。

## 运行与构建

本仓库包含应用、音频引擎、驱动、ASIO、安装器及验证源码。安装包、便携包、构建缓存、下载的 SDK 和本机签名材料不提交到 Git；构建脚本会获取所需的项目内工具链。

构建产物整理见 [artifacts 保留规则](docs/ARTIFACTS.md)。`./scripts/Clean-Artifacts.ps1` 默认预览，添加 `-Apply` 才删除旧版和重复临时产物；最新版安装包、对应发布源、签名材料及验证记录会保留。

本地交付目录为 `交付/Auralis-0.4.0`，由 `scripts/Prepare-Delivery.ps1` 整理生成，不随源码提交。已有正常驱动时，从托盘退出旧版后，直接运行 `直接运行/app/Auralis.exe`。完整安装器单独位于 `安装程序/Auralis-Setup-0.4.0-win-x64.exe`，包含驱动安装步骤。安装、更新和路由步骤见 [中文安装指南](docs/TEST-SIGNED-INSTALL.md)。

安装数量是控制台需要显示的输入条与输出总线数量。更新增加数量后，启动会补齐旧配置中缺少的通道；导入较少通道的场景同样补齐。原有通道参数、设备、发送路由与显式音效开关保留；新增输出不自动绑定物理设备，涉及新通道的发送默认关闭，按需选择设备和开启发送即可使用。卸载仍保留用户配置；本修复不要求删除旧配置，也不改变覆盖更新不能缩减数量的规则。

开发环境也可通过 [Start-Auralis.cmd](Start-Auralis.cmd) 直接启动。正常启动先只读检查本软件安装清单内的驱动；已存在但未启动的自有设备通过 Windows 正常 PnP 流程重试加载一次，此时才请求管理员授权。重试后重新读取设备状态，全部正常后自动启动引擎；仍是 Code 52 时，界面显示“Windows 无法验证驱动签名（Code 52）”及“重试加载驱动”按钮。失败显示重新查询的设备问题码、PnP 状态和错误，并附助手退出码。健康设备和没有驱动收据的应用安装不请求重载授权。程序不会循环重试或修改系统签名策略；只读烟雾 / 诊断模式不运行重载助手或打开音频设备。

引擎主按钮为“重启引擎”。点击窗口 X 收到托盘，音频继续运行；从窗口菜单或托盘选择“退出 Auralis”才会停止并退出。启动或重连失败会显示实际错误。

开发使用项目内 .NET 10 SDK，不修改系统 PATH：

~~~powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Get-DotNet.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build.ps1
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Verify.ps1
# 可选：只构建内核驱动与 ASIO，不安装或注册
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build.ps1 -IncludeDriver -IncludeAsio
# 可选：原生传输与 ASIO 回调测试
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Verify.ps1 -IncludeNative -IncludeAsio
~~~

## 工作区与信号流

| 工作区 | 已编写的处理路径，验收范围见功能表 |
| --- | --- |
| 混音台 / 路由 | 输入、发送及总线独立增益，稳定 A/B 输出地址与设备绑定，静音、独听、逐声道映射与 N×N 增益矩阵，真实电平 |
| 音效 | 独立母选项卡，按输入 / 输出选择目标；简单调节提供开关、预设和强度滑块，高级参数保留完整通道处理 |
| 混响与延时 | 音效页内两条辅助总线，简易预设、发送 / 返回勾选，保留前/后推子发送、高级参数及可选采样峰值前瞻限幅 |
| 录放 | 播放、定位、循环、声道映射，指定总线录成最多 80 声道 WAV/RF64，PCM16/24/32 或 float32 |
| 网络 / 控制 | VBAN 多声道音频、流与源地址映射、实际丢包统计、MIDI、快捷键、声明式宏及受限远程宏 |
| 应用 / 场景 / 设备 | 实际 Windows 应用会话音量与静音，命名场景及导入导出，设备、格式与缓冲诊断 |
| ASIO / Insert | 独立原生硬件宿主、虚拟 ASIO 驱动及插入处理链；见 [ASIO 说明](docs/asio.md) |

~~~mermaid
flowchart LR
    Apps[Windows 应用] --> VR[虚拟输入 1 / 播放端]
    VR --> VC[私有 KS PCM 输入桥接]
    VC --> I1[输入条 1 / 输入 DSP]
    Providers[设备 / 文件 / VBAN / ASIO] --> I2[输入条 2 / 输入 DSP]
    I1 -->|send A1| A1[A1 总线 / 累加与总线 DSP]
    I2 -->|send A1| A1
    I1 -->|send B1| B1[B1 总线 / 累加与总线 DSP]
    I2 -->|send B1| B1
    A1 -->|bus.DeviceId| HW[绑定的硬件播放设备]
    B1 -->|私有 KS PCM 输出桥接| Bus[虚拟总线 1 / 录音端]
    Bus --> Clients[会议与直播软件]
    A1 --> Consumers[录音 / VBAN / ASIO]
    B1 --> Consumers
~~~

实际混音路由为“输入条 → 已开启的发送（send）→ 输出总线”。A 类总线输出到绑定的硬件设备；B 类总线由私有桥接送入同编号虚拟录音端。每个输入可同时发送到多条总线，各发送独立开关和增益，多输入在同一总线相加；发送引用稳定总线 `Id`，不随输出条重排而串线。

这里的 send 指输入到输出总线的直达发送。关闭一条发送只停止这条路径；辅助效果返回及延迟 / 混响尾音有独立路径。Insert 取输入 DSP 前的信号，不受输出总线静音控制。

`A1…A10` 表示硬件输出地址，`B1…B10` 表示对应编号的自有虚拟总线，输出总数仍为 1–10 条，默认 A1、A2、A3。A1 可绑定耳机，A2 可绑定音箱；B1 只对应“虚拟总线 1”的录音端，Bn 同理。该录音出口由引擎通过私有 KS PCM 桥接供给，不再要求或打开配对的公开播放端；缺失或错号明确报错，不退到系统默认设备。外部 ASIO / 网络 / 录音仍通过各自路径消费总线信号。

场景保存总线地址与稳定 ID，发送不会随输出条重排而串线。旧英文 Auralis 端点名仍参与识别；已有场景中的错误 B 编号或设备绑定需按错误提示修正。A1 是优先硬件主时钟；未连接时按编号选择其他已连接 A 输出，再回退软件时钟，B 总线不充当主时钟。活动的外部 ASIO 时钟另行接管。

0.3.4 驱动使用“虚拟输入 n”“虚拟总线 n”短中文名称，`DriverVer=12/30/2026,0.3.4.0`。同日 09:08 UTC 六个设备加载后，私有桥接 12 次 Query、Input3 公开播放到私有读取、私有写入到 Bus3 公开录音均通过；10:08 UTC 又通过正常 PnP 恢复了重启后出现的六个 Code 52，具体时间与结果分开记录。覆盖更新仅使用原安装路径，保留 installationId 和原设备实例 ID；输入 / 输出配额可保持或增加，不支持缩减。

混音采样率可选 32、44.1、48、64、88.2、96、128、176.4、192、256、352.8、384 kHz；默认 48 kHz / 2 声道。推子、静音、发送与 DSP 参数实时应用；设备、格式或拓扑变化自动短暂重连，失败时尝试恢复先前设置，不承诺无断流。

在“音频设置”中，物理设备逐个设置 Sample Rate、Bit Depth 与 Buffer Size，独占模式严格请求设备格式，共享模式遵循 Windows；不支持的显式请求会报错。虚拟端点默认采样率 / 位深需点击“应用格式”，通过兼容策略接口写入后重新读取，错误会原样反馈。Windows 默认格式、请求格式和当前活动格式分别显示；Bridge Buffer 表示单次私有传输上限，不是驱动环形缓冲或 Windows 共享周期。端点、内部混音与物理设备的格式及时钟分开转换。软件验证未写入真实 Windows 默认格式或证明物理 DAC 的 384 kHz 能力。

控制台改用无系统边框的紧凑窗口、原创图标和常规箭头指针。“混音”母选项卡内分输入、输出子页；窗口随当前通道数量适配，达到屏幕可用范围后滚动。

输入来源只提供自动虚拟输入、播放器 / 网络输入及物理录音设备，不列出本软件的虚拟 Input / Bus 端点，避免误选回环。“音效”独立母页分简单调节、高级参数、混响与延时。新配置的全部音效与输出保护默认关闭；选择预设或调整滑块不会自行打开音效，使用开关显式开启。“关闭全部音效”保留主音量、声像、设备和路由；正常启动与覆盖更新保留用户已保存的音效开关。

界面采用专业音频单位：Sample Rate 使用 kHz，Buffer Size 使用 samples（每声道采样点数），电平和增益使用 dBFS / dB。引擎缓冲旁的毫秒值仅表示单个处理缓冲的时长，例如 48 kHz 下 256 samples 为 5.33 ms；硬件缓冲、DSP、转换器及外部软件另有延迟，不能据此推断实际往返延迟。

## 处理边界

“系统声音接管”默认关闭。在“音频设置”中选定虚拟输入，并先建立通向明确物理 A 输出的有效路径，再显式开启；它将 Windows 的三个播放默认角色切到所选输入。引擎真正停止或程序退出时，仅恢复仍由本次接管持有的角色，保留用户或其他软件后来的变更。X 收到托盘时引擎继续，接管也继续。它只影响跟随默认输出的应用，部分应用需重新开始播放。接管与恢复已通过 fake policy 软件验证，尚未改变主机默认设备进行实测。

接管默认输出不绕过 Windows 共享音频引擎。独占 WASAPI / 硬件 ASIO 仅可绕过相应物理输出的共享处理阶段；AudioSrv/AudioDG、PnP、安全机制和上游应用处理仍存在，不能称为替换全部 Windows 音频系统。

内部 float32 与 PCM32 是不同数值表示，混音或处理后不宣称 PCM32 逐位透明。空间定位采用扬声器模型，不宣称 HRTF；噪声底衰减不是 AI 降噪；采样峰值前瞻限幅不等同于真峰值。实际往返延迟需要测量，不能用缓冲数值代替。

媒体访问在后台线程。压缩文件依赖可用的 Windows 解码器，先转换为临时磁盘缓存；大文件使用有界内存，RF64 的测试范围单独记录。

## 驱动与安装

0.3.5 中文安装界面支持新装路径、输入 / 输出数量（各 1–10 条，默认各 3 条）、快捷方式、进度、实际错误及同路径覆盖更新。更新通过 Windows Restart Manager 请求程序正常退出，使用暂存、备份及持久恢复日志；0.3.4 的真实失败恢复和再次覆盖更新记录保留。单文件包包含应用、引擎、.NET 10、0.3.4.0 测试驱动、公钥证书及 ASIO 组件 / 源码。最终包身份与验收范围见 [验证记录](docs/STATUS.md)。

此 EXE 的「完整」指同时包含应用和测试驱动，不表示微软生产签名或所有专业功能均已完成实机验收。本次加载成功发生于目标机当前加载条件下，不能据此保证其他 Windows 配置或重启后的自签驱动加载；安装器不修改系统安全策略。证书授权和失败排查见 [中文安装指南](docs/TEST-SIGNED-INSTALL.md)。

ASIO 文件随包复制，仍需按 [ASIO 说明](docs/asio.md) 显式注册。安装界面按普通权限运行，点击安装后由系统请求管理员授权；载荷在受保护的暂存目录内完成哈希校验与解包。构建和只读验证不向开发主机导入证书、安装驱动或更改默认声音设备。最新哈希、界面截图和验收范围见 [验证记录](docs/STATUS.md)。此前 0.2.0 AppOnly 包不含内核驱动，作为历史开发产物保留。

默认新装计划为 **3 个输入播放入口 + 3 个总线录音出口**，最多各 10 个；不为每个实例同时公开播放和录音端。精确型号硬件 ID 为 ROOT\AuralisCable_Input01…Input10、ROOT\AuralisCable_Bus01…Bus10，安装器仅管理自身清单内设备。0.3.4 修复了对 PortCls 已捕获 / 映射的内核缓冲重复作用户地址探测的问题，双向真实 PCM 已通过；物理 DAC 384 kHz、最大规模长稳、睡眠恢复及 HLK 仍需分别验收。

~~~powershell
# 使用 PowerShell 7.2+ 为已构建的驱动生成自签测试证书与 CAT；不修改系统信任
pwsh -NoProfile -File scripts/Sign-Driver.ps1
# 构建完整测试签名单文件离线安装程序（不安装、不注册 ASIO）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Installer.ps1 -Version 0.4.0 -TestSigned -IncludeAsio
# 只读验证 EXE，结果及截图保留在 artifacts 下的新目录
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Verify-SetupExe.ps1 -InstallerPath artifacts/Auralis-Setup-0.4.0-win-x64.exe
# 只显示计划
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Install-Auralis.ps1 -Plan -InputCount 3 -OutputCount 3
# 可选：生成开发用文件夹包，保留 Setup.cmd 入口
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Package-Auralis.ps1 -AppOnly -IncludeAsio
~~~

测试包会校验 INF/SYS/CAT、公钥证书及目录成员的一致性；私钥不放入安装包。生产签名与测试机验收完成前，测试 SYS 不能视为零售 Windows 可直接加载的发行成品。脚本不自动开启测试签名、不更改安全启动、不替换系统默认音频设备。详见 [安装器开发说明](installer/README.md)。

## 代码与许可

| 路径 | 内容 |
| --- | --- |
| src/Auralis.Core | 引擎、DSP、ASIO 桥、媒体、网络与控制 |
| src/Auralis.App | 中文 WPF 工作台、原创控件与配置存储 |
| src/Auralis.Asio | 原生 ASIO 宿主、虚拟驱动、测试与许可 |
| driver | 基于微软 SysVAD 的 WaveRT 源码、自制传输及原生测试 |
| installer / scripts | 安装工具、工具链、构建、验证及打包 |
| tests / docs/reviews | 可运行验证和独立审查 |

SysVAD 基础代码保留微软 MIT 许可，见 driver/LICENSE.microsoft。ASIO 模块按官方 SDK 开源许可分发对应源码与许可信息，不暗示产品得到商标认证。
