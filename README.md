# Auralis 虚拟音频工作站

本仓库采用 GPL-3.0-only，保留上游 MIT 与 Microsoft 驱动许可声明。当前开发基线和本地工具边界见 [开发基线](docs/DEVELOPMENT-BASELINE.md)。

[组织主仓库](https://github.com/radix-Lunaris/Auralis) · [个人备份](https://github.com/Lunaris617/Auralis) · [最新发行版](https://github.com/radix-Lunaris/Auralis/releases/latest)。源码、标签与标准发行版双向核对后同步，流程见 [仓库与双推](docs/REPOSITORIES.md)。


Windows x64 原生音频工作站：WPF 控制台、自制 WaveRT 驱动、音频引擎和独立 ASIO 模块。输入通道和输出通道在安装时分别选择 1–10 条，默认各 3 条。输入只公开为 Windows 播放入口，虚拟输出只公开为 Windows 录音出口，引擎通过带版本协议的私有 KS PCM 桥接读写驱动。混音内部使用 float32，最高配置为 384 kHz；外部格式仍以接口和设备的实际协商结果为准。

**当前版本为 2.0.0。** 标题栏和设置页显示当前运行版本。混音台分为输入和输出两页，每条通道独立调节增益、音效和路由，发送目标固定在卡片底部。拓扑页默认展示全部已配置连线，悬停可追踪单路，点击节点可返回对应通道；输入卡片可展开完整的应用会话列表并标明当前发声来源。设置页可管理强制自启动和 Windows 虚拟设备名称。登录自启动时仅显示托盘图标。详见 [安装与更新](docs/TEST-SIGNED-INSTALL.md) 和 [版本规则](docs/VERSIONING.md)。

## 运行与构建

本仓库包含应用、音频引擎、驱动、ASIO、安装器及验证源码。安装包、便携包、构建缓存、下载的 SDK 和本机签名材料不提交到 Git；构建脚本会获取所需的项目内工具链。

构建产物整理见 [artifacts 保留规则](docs/ARTIFACTS.md)。`./scripts/Clean-Artifacts.ps1` 默认预览，添加 `-Apply` 才删除旧版和重复临时产物；最新版安装包、对应发布源、签名材料及验证记录会保留。

本地开发工具或 scripts/Build-Installer.ps1 默认使用源码版本构建安装包，输出保留在 artifacts。用户安装新版本时直接运行新包，无需预先卸载。通道与路由步骤见 [中文安装指南](docs/TEST-SIGNED-INSTALL.md)。

已有安装在原路径更新。输入和输出均支持 1–10 路，默认保留现有数量。调整数量时需要再次确认，即使驱动版本相同也会重新配置。减少数量会移除超出范围的虚拟设备，保留其余通道参数和路由，并备份原配置。新增输出需自行选择物理设备和启用发送。

覆盖更新会在驱动操作前保存 Windows 中实际的通道自定义名称，并在设备就绪后按输入、输出和编号核对恢复。驱动包、数量未变且设备健康时保留现有绑定。更新后统一检查一次，仅恢复未启动的 Auralis 设备，再核对名称；打开新版应用时自动连接音频引擎，无需为正常的软件更新重启电脑。Windows 确实要求重启时仍会明确提示。名称缩减后保留记录，再次扩容按编号恢复。详见 [通道名称保留与更新重载](docs/CHANNEL-NAMES.md)。

开发环境也可通过 [Start-Auralis.cmd](Start-Auralis.cmd) 直接启动。控制台启动时先只读检查本软件安装清单内的驱动。左侧「设置」页的「强制自启动」默认关闭，驱动未启动时显示「重试加载驱动」供手动操作。开启后，当前用户登录 Windows 时以 --startup 模式进入托盘，等待音频端点稳定后自动重连一次引擎。控制台启动时如发现已有虚拟设备未启动且无需重启系统，则请求管理员授权，通过 Windows PnP 尝试重载一次。重试后重新读取设备状态，全部正常后自动启动引擎；仍是 Code 52 时，界面显示“Windows 无法验证驱动签名（Code 52）”及“重试加载驱动”按钮。失败显示重新查询的设备问题码、PnP 状态和错误，并附助手退出码。健康设备和没有驱动收据的应用安装不请求重载授权。程序不会循环重试或修改系统签名策略；只读烟雾 / 诊断模式不运行重载助手或打开音频设备。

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
| 混音台 | 输入、输出分页，每个通道都有独立电平表、推子、音效和格式入口。推子悬停时滚轮每格微调 0.1 dB，右击发送按钮可调节发送增益 |
| 拓扑 | 默认常驻全部连线，活跃路径流动发光，上游出口静音为红色，空闲连接为灰色；卡片独立显示节点状态。悬停聚焦路径，单击定位混音台，展开完整应用列表。仅应用前台且位于此页时采样与动画 |
| 设置 | 强制自启动及 Windows 通道名称 |
| 音效 | 从通道条直接进入对应音效，支持简单调节、高级参数、预设和独立开关 |
| 混响与延时 | 音效页内两条辅助效果通道，简易预设、发送 / 返回勾选，保留前/后推子发送、高级参数及可选采样峰值前瞻限幅 |
| 录放 | 播放、定位、循环、声道映射，选定输出通道录成最多 80 声道 WAV/RF64，PCM16/24/32 或 float32 |
| 应用 / 设备 | Windows 应用会话音量与静音，设备、格式与缓冲诊断 |
| ASIO / Insert | 独立原生硬件宿主、虚拟 ASIO 驱动及插入处理链；见 [ASIO 说明](docs/asio.md) |

在「设置」中编辑一个或多个 Windows 通道名称，确认「应用并重载」后会暂时中断音频。该操作需要配套的安装助手，只重载改名的设备。已配置的自定义命令按原顺序在重载前和设备就绪后执行。Windows 显示名称由端点描述和括号内的驱动接口名组成，例如 `游戏 (Auralis Input 1)`。旧驱动可能仍显示中文后缀。混音台别名和路由独立保留。

~~~mermaid
flowchart LR
    Apps[Windows 应用] --> VR[Auralis Input 1 / 播放端]
    VR --> VC[私有 KS PCM 输入桥接]
    VC --> I1[输入条 1 / 输入 DSP]
    Providers[设备 / 文件 / VBAN / ASIO] --> I2[输入条 2 / 输入 DSP]
    I1 -->|send A1| A1[A1 输出 / 累加与输出 DSP]
    I2 -->|send A1| A1
    I1 -->|send B1| B1[B1 输出 / 累加与输出 DSP]
    I2 -->|send B1| B1
    A1 -->|bus.DeviceId| HW[绑定的硬件播放设备]
    B1 -->|私有 KS PCM 输出桥接| Bus[Auralis Output 1 / 录音端]
    Bus --> Clients[会议与直播软件]
    A1 --> Consumers[录音 / VBAN / ASIO]
    B1 --> Consumers
~~~

信号从输入通道沿已开启的发送进入输出通道。每个输入可同时发送到多个输出，发送开关和增益相互独立。相同输出接收的信号会相加。发送使用稳定的输出 ID，重新排列通道不会改变连接。

这里的 send 指输入到输出通道的直达发送。关闭一条发送只停止这条路径；辅助效果返回及延迟 / 混响尾音有独立路径。Insert 取输入 DSP 前的信号，不受输出通道静音控制。

`A1…A10` 表示硬件输出地址，`B1…B10` 表示对应编号的虚拟输出，输出总数仍为 1–10 条，默认 A1、A2、A3。A1 可绑定耳机，A2 可绑定音箱；B1 只对应“Auralis Output 1”的录音端，Bn 同理。该录音出口由引擎通过私有 KS PCM 桥接供给，不再要求或打开配对的公开播放端；缺失或错号明确报错，不退到系统默认设备。外部 ASIO / 网络 / 录音仍通过各自路径消费输出信号。

场景保存输出地址与稳定 ID，发送不会随输出条重排而串线。旧英文 Auralis 端点名仍参与识别；已有场景中的错误 B 编号或设备绑定需按错误提示修正。A1 是优先硬件主时钟；未连接时按编号选择其他已连接 A 输出，再回退软件时钟，B 类输出不充当主时钟。活动的外部 ASIO 时钟另行接管。

新版 0.3.5 驱动源文件默认使用 `Auralis Input n` 和 `Auralis Output n`。以下实机记录来自旧版。

0.3.4 驱动使用“虚拟输入 n”“虚拟总线 n”短中文名称，`DriverVer=12/30/2026,0.3.4.0`。同日 09:08 UTC 六个设备加载后，私有桥接 12 次 Query、Input3 公开播放到私有读取、私有写入到 Bus3 公开录音均通过；10:08 UTC 又通过正常 PnP 恢复了重启后出现的六个 Code 52，具体时间与结果分开记录。以上为历史驱动的测试记录。

混音采样率可选 32、44.1、48、64、88.2、96、128、176.4、192、256、352.8、384 kHz；默认 48 kHz / 2 声道。推子、静音、发送与 DSP 参数实时应用；设备、格式或拓扑变化自动短暂重连，失败时尝试恢复先前设置，不承诺无断流。

在“音频设置”中，物理设备逐个设置 Sample Rate、Bit Depth 与 Buffer Size，独占模式严格请求设备格式，共享模式遵循 Windows；不支持的显式请求会报错。虚拟端点默认采样率 / 位深需点击“应用格式”，通过兼容策略接口写入后重新读取，错误会原样反馈。Windows 默认格式、请求格式和当前活动格式分别显示；Bridge Buffer 表示单次私有传输上限，不是驱动环形缓冲或 Windows 共享周期。端点、内部混音与物理设备的格式及时钟分开转换。软件验证未写入真实 Windows 默认格式或证明物理 DAC 的 384 kHz 能力。

控制台改用无系统边框的紧凑窗口、原创图标和常规箭头指针。“混音”母选项卡内分输入、输出子页；窗口随当前通道数量适配，达到屏幕可用范围后滚动。

输入来源只提供自动虚拟输入、播放器 / 网络输入及物理录音设备，不列出本软件的虚拟 Input / Bus 端点，避免误选回环。“音效”独立母页分简单调节、高级参数、混响与延时。新配置的全部音效与输出保护默认关闭；选择预设或调整滑块不会自行打开音效，使用开关显式开启。“关闭全部音效”保留主音量、声像、设备和路由；正常启动与覆盖更新保留用户已保存的音效开关。

拓扑连线按上游处理后峰值、发送增益和声道映射估算活跃状态，不表示最终混合电平，也不包含效果返回或相位抵消。应用列表按 Windows 会话峰值每秒抽样，活动会话不直接等同正在发声；峰值不可读时明确显示。电平表按 −60～0 dBFS 映射，绿色低于 −9、橙色 −9～−3、红色 −3～0，橙红区按 dB 范围保持较短，横向表分隔三色区间。

界面采用专业音频单位：Sample Rate 使用 kHz，Buffer Size 使用 samples（每声道采样点数），电平和增益使用 dBFS / dB。引擎缓冲旁的毫秒值仅表示单个处理缓冲的时长，例如 48 kHz 下 256 samples 为 5.33 ms；硬件缓冲、DSP、转换器及外部软件另有延迟，不能据此推断实际往返延迟。

## 处理边界

“系统声音接管”默认关闭。在“音频设置”中选定虚拟输入，并先建立通向明确物理 A 输出的有效路径，再显式开启；它将 Windows 的三个播放默认角色切到所选输入。引擎真正停止或程序退出时，仅恢复仍由本次接管持有的角色，保留用户或其他软件后来的变更。X 收到托盘时引擎继续，接管也继续。它只影响跟随默认输出的应用，部分应用需重新开始播放。接管与恢复已通过 fake policy 软件验证，尚未改变主机默认设备进行实测。

接管默认输出不绕过 Windows 共享音频引擎。独占 WASAPI / 硬件 ASIO 仅可绕过相应物理输出的共享处理阶段；AudioSrv/AudioDG、PnP、安全机制和上游应用处理仍存在，不能称为替换全部 Windows 音频系统。

内部 float32 与 PCM32 是不同数值表示，混音或处理后不宣称 PCM32 逐位透明。空间定位采用扬声器模型，不宣称 HRTF；噪声底衰减不是 AI 降噪；采样峰值前瞻限幅不等同于真峰值。实际往返延迟需要测量，不能用缓冲数值代替。

媒体访问在后台线程。压缩文件依赖可用的 Windows 解码器，先转换为临时磁盘缓存；大文件使用有界内存，RF64 的测试范围单独记录。

## 驱动与安装

2.0.0 单文件离线安装包包含应用、引擎、.NET 10、0.3.5.0 测试驱动和公钥证书。ASIO 可通过 -IncludeAsio 另行加入。默认播放入口名为 Auralis Input 1–10，录音出口名为 Auralis Output 1–10。已有自定义名称继续保留。

此 EXE 的「完整」指同时包含应用和测试驱动，不表示微软生产签名或所有专业功能均已完成实机验收。此前测试记录不保证此版本在其他 Windows 配置或重启后可加载；安装器不修改系统安全策略。证书授权和失败排查见 [中文安装指南](docs/TEST-SIGNED-INSTALL.md)。

若构建时包含 ASIO，仍需按 [ASIO 说明](docs/asio.md) 显式注册。安装界面按普通权限运行，点击安装后由系统请求管理员授权；载荷在受保护的暂存目录内完成哈希校验与解包。构建和只读验证不向开发主机导入证书、安装驱动或更改默认声音设备。历史版本的哈希、界面截图和验收范围见 [验证记录](docs/STATUS.md)。

默认新装计划为 **3 个输入播放入口 + 3 个虚拟录音出口**，最多各 10 个；不为每个实例同时公开播放和录音端。精确型号硬件 ID 为 ROOT\AuralisCable_Input01…Input10、ROOT\AuralisCable_Bus01…Bus10，安装器仅管理自身清单内设备。0.3.4 修复了对 PortCls 已捕获 / 映射的内核缓冲重复作用户地址探测的问题，双向真实 PCM 已通过；物理 DAC 384 kHz、最大规模长稳、睡眠恢复及 HLK 仍需分别验收。

~~~powershell
# 使用 PowerShell 7.2+ 为已构建的驱动生成自签测试证书与 CAT；不修改系统信任
pwsh -NoProfile -File scripts/Sign-Driver.ps1
# 构建完整测试签名单文件离线安装程序（不安装、不注册 ASIO）
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Build-Installer.ps1 -TestSigned
# 只读验证 EXE，结果及截图保留在 artifacts 下的新目录
powershell -NoProfile -ExecutionPolicy Bypass -File scripts/Verify-SetupExe.ps1 -InstallerPath artifacts/Auralis-Setup-2.0.0-win-x64.exe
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
