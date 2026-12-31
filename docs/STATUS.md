# Auralis 开发与验收记录

## 0.4.0 界面重做与 4096 samples

记录日期：2026-12-31（Asia/Shanghai）。本轮重做 WPF 控制台与安装器，沿用 0.3.4.0 驱动；现有驱动和普通运行实例未操作。新增 2048 / 4096 samples 主引擎缓冲选项，工具栏与设备页同步，384 kHz 下单块时长 10.67 ms。硬件与 ASIO 缓冲设置独立，虚拟桥的单次传输上限不变。

- Release 应用与安装器构建通过，0 警告、0 错误。
- [DSP 整块处理](../artifacts/ui040/buffer-dsp-verification.json)：66 项通过，新增 384 kHz / 8 声道 / 4096 samples 回归，覆盖 1024、2048 边界和末帧，以及同会话内增益与路由更新；未打开音频端点。
- [设备设置界面](../artifacts/ui040/DeviceSettingsUiVerification.json)：28 项通过，含 4096 选项、384 kHz 单块时长、场景持久化与设备格式独立性。
- [音效与窗口布局](../artifacts/ui040/EffectsWorkspaceUiVerification/verification.json)：25 项通过，含 640 / 900 宽度、独立音效页面及不自动启用音效。
- [单 EXE 安装器](../artifacts/setup-0.4.0-final-verification/verification.json)：116 项通过；包括解包、载荷一致性、只读计划及 15 张实际 WPF 预览，无安装、注册表或设备变更。
- 1 / 3 / 6 / 10 路、输入 / 输出、各工作区离线截图位于 `artifacts/ui040`。

最终交付位于 `交付/Auralis-0.4.0`。应用 / 助手 / ASIO / 许可与安装 EXE 共 603 个文件的 SHA-256 与发布源一致；安装程序文件夹仅放置一个 EXE。已从该目录内的自包含 `Auralis.exe` 执行离线检查：6×6 全工作区与自适应布局通过，11 项控件绑定、A/B 地址与旧地址迁移、网络草稿保留通过；另外检查了 6 路输出、简单音效和 10 路布局。交付副本的 FileVersion 为 `0.4.0.0`，未启动真实音频或改动驱动。

交付内容、使用方式和验证范围见 [0.4.0 发布说明](RELEASE-0.4.0.md)。以下历史记录按原发生时间保留，不能作为本轮真实设备重测结果。


记录日期：2026-12-30（Asia/Shanghai）。**0.3.5 已修复安装数量增加后控制台仍显示旧通道数量的问题。** 最终 EXE 通过 116 项只读检查，实机覆盖更新后输入 / 输出页均显示 6 路，普通启动显示 6 输入 / 6 总线且引擎运行中，旧 profile 原字节保留。安装记录要求重启，此次未执行重启，随后 12 个设备均为 Code 0。本轮应用 / 安装包为 0.3.5，沿用已签名的 0.3.4.0 驱动；0.3.4 及更早证据按原发生时间保留。

## 0.3.5 安装数量与旧配置补齐

`2026-12-30T10:35:10 UTC` 只读现场记录中，`installation.json` 的输入 / 输出数量为 6 / 6，驱动收据也是 6 / 6 且列出 12 个设备，全部已启动 / Code 0；用户 profile 仍是 3 / 3。数量变更已经进入安装和驱动层，问题位于应用 `ProfileStore.LoadOrDefault`：存在旧配置时只验证不超过安装上限，没有按新增数量扩展。卸载按原设计保留 profile，因此重装仍会继续载入旧的 3×3。[修复前现场](../artifacts/channel-count-live-before.json)。

修复通过 `InstalledChannelTopology.Expand` 对载入 / 导入后的场景补齐到当前安装数量。已有输入 / 输出的稳定 ID、名称、参数、物理设备、路由与显式音效开关保留；新增通道音效关闭，涉及新增输入或输出的发送关闭，新增输出不绑定物理设备。输入 / 输出可以分别增加，ID 与 A 地址避开已有值，重复载入不继续追加。超出安装数量时不截断旧通道：手动导入报告数量不足并拒绝载入；启动载入则显示警告、使用当前安装数量的默认配置，原文件保留。覆盖更新不支持缩减的规则保持。

本次不重建内核驱动、不重签现有 INF / SYS / CAT，也不改变驱动安装流程、设备所有权或系统签名策略。应用与安装包版本为 0.3.5，驱动版本仍显示 `0.3.4.0`。

| 0.3.5 验证范围 | 结果与证据 |
| --- | --- |
| 配置载入 / 导入回归 | 最终重跑 242 项通过，覆盖旧配置按安装数量补齐、非对称数量、原配置保留、重复载入、场景导入与文件保存。使用临时 profile / 安装清单，未读取或写入真实用户 profile，未打开音频设备或操作驱动。[最终验证报告](../artifacts/installation-count-final-verification/verification.json)；[此前 242 项记录](../artifacts/installation-count-verification/verification.json)保留。 |
| 独立边界审查 | 100 个场景、3,115 项断言通过，独立 source-linked 测试覆盖 ID / A 地址冲突、自定义效果路由、导入、保存及幂等性；没有真实音频 / 用户 profile 操作。[独立报告](../artifacts/count-topology-adversarial-review/verification.json)。 |
| 构建与基础回归 | 应用 Release 构建 0 警告 / 0 错误；Core 41 项、名称 / 迁移 15 项通过。[应用构建](../artifacts/release-0.3.5-counts-app-build.log)、[Core](../artifacts/release-0.3.5-counts-core.log)、[命名](../artifacts/release-0.3.5-counts-naming.log)。 |
| 最终单 EXE | `10:42:04.587 UTC` 构建，177,046,125 字节、617 个载荷文件，包含应用 / 引擎、自签驱动、公钥证书与 ASIO。Windows PowerShell 5.1 下 116 项只读检查通过，0 失败。[构建身份](../artifacts/Auralis-Setup-0.3.5-win-x64.exe.build.json)、[验证报告](../artifacts/setup-0.3.5-counts-final-verification/verification.json)。 |
| 实机覆盖更新 | `10:44:33.009–10:44:38.397 UTC`（北京时间 18:44:33–18:44:38），正常 UAC / PnP 覆盖更新到 0.3.5，选定及安装数量均为 6 / 6，原 installationId 与原安装时间保留。安装回传 `rebootRequired=true`，本轮未重启；随后查询 12 个设备均已启动 / Code 0。后续健康状态不抹去安装阶段要求重启的记录。[更新结果](../artifacts/upgrade-0.3.5-counts-live-result.json)、[日志](../artifacts/upgrade-0.3.5-counts-live.log)、[驱动状态](../artifacts/driver-status-0.3.5-counts-live.json)。 |
| 已安装应用的真实界面 | 输入页与输出页截图各显示 6 条，诊断为 `installedCounts=6/6`、`configuredInputs=6`、`configuredOutputs=6`、36 个发送矩阵单元。两次实际包内应用 UI 烟雾启动均退出 0，显示补齐提示；烟雾模式不启动音频，真实 profile 哈希前后一致。[输入诊断](../artifacts/installed-0.3.5-counts-inputs.json)、[输入截图](../artifacts/installed-0.3.5-counts-inputs.png)、[输出诊断](../artifacts/installed-0.3.5-counts-outputs.json)、[输出截图](../artifacts/installed-0.3.5-counts-outputs.png)、[保全结果](../artifacts/installed-0.3.5-counts-smoke-result.json)。 |
| 普通启动观察 | `10:47:03 UTC` 只读 UI 观察 `passed=true`：实际安装的 0.3.5 应用持续存活，显示“6 输入 / 6 总线”“引擎运行中 · A1 硬件主时钟”，无可见错误，末次显示 XRUN 0；profile 原字节保留。此项证明当次正常启动与界面状态，不是十二设备并发波形、长稳或物理高采样率验收。[普通启动报告](../artifacts/normal-app-0.3.5-counts-observation.json)。 |
| 独立交付与最终验收 | `10:51:38 UTC` 最终汇总成功，专门的交付文件夹仅含 [Auralis-Setup-0.3.5-win-x64.exe](../交付/Auralis-完整测试签名版/Auralis-Setup-0.3.5-win-x64.exe)，哈希与冻结构建一致；五个驱动文件未变，原 profile 保留，当前安装为 6 输入 / 6 总线、12 个设备健康。安装阶段的需重启标志仍为 true，尚未进行重启后验收。旧 0.3.4 交付副本已按原哈希核对后归档。[最终汇总](../artifacts/release-0.3.5-counts-final-result.json)。 |

最终 0.3.5 EXE SHA-256：`027645584B53FF8DDE919F2A878B31DFE4A1FD797E47CE584A6983E6CEE8BD65`。数量修复的实机界面、普通启动与软件回归分开记录；此前 0.3.4 的真实 PCM 证据保持其原范围，不扩展为 6×6 全部通道的持续传输结论。

## 0.3.4 启动自检、输入来源与音效

正常启动先以普通权限调用固定安装助手的 `driver-status --receipt <固定收据>`，只查询本软件安装清单内的设备；发现已存在但未启动的自有设备时，通过正常 Windows UAC / PnP 请求重载一次，随后重新查询。健康设备不重载，没有驱动收据的应用安装不因此提权。仍为 Code 52 时明确显示“Windows 无法验证驱动签名（Code 52）”及“重试加载驱动”按钮；手动点击可发起新的一次尝试，运行中防止重复点击，不自动循环授权。成功后刷新端点并继续启动引擎；失败显示重查得到的设备问题码、PnP 状态、错误及助手退出码，当前界面不捕获提权助手的原始 stderr。退出期间不会在助手结束后重新开启引擎。缺失设备不由该操作重建；Code 14 如实保留需重启状态。只读 UI / 软件引擎烟雾验证均跳过真实助手调用。

| 本轮范围 | 结果与证据 |
| --- | --- |
| 重启后只读自检 | 主机于北京时间 17:32:18 重启；此后读到六个原 Input01…03 / Bus01…03 均为 Code 52。只读查询准确保留问题码，未尝试修改安全策略。[重载前状态](../artifacts/driver-status-before-startup-retry.json)。 |
| 正常 PnP 实机重载 | `10:08:27.320–10:08:27.815 UTC`（北京时间 18:08:27），`driver-status → restart-driver → driver-status` 成功，六个设备均从 Code 52 变为 `Started=true / Code 0`，助手退出码 0、`rebootRequired=false`。未安装另一包、改写收据或修改系统安全策略。[实际重载结果](../artifacts/driver-reload-live-result.json)。 |
| 重载后的真实音频 | `10:09:40.924–10:09:51.223 UTC`（北京时间 18:09:40–18:09:51），真实生产 `AudioEngine` 的 Input3 → B3、48 kHz / 双声道链路复测通过：增益、静音、发送开关热修改与停止后重启均正常。实际打开 2 个私有桥与 2 个虚拟 WASAPI 流，物理音频流为 0，未修改默认角色或端点格式，也未读写用户 profile。[本轮引擎报告](../artifacts/virtual-engine-audio-driver-reload-final.json)。 |
| 助手生命周期回归 | 原有安装 / 恢复与新增生命周期完整套件 171 项通过；独立的收据、固定命令、设备所有权、PnP 标志及部分失败逻辑 34 项通过。替身测试不操作真实设备，与上方现场结果分开。[完整套件日志](../artifacts/driver-lifecycle-helper-full-verification.log)、[独立报告](../artifacts/driver-lifecycle-independent.json)。 |
| 启动提示与退出竞态 | WPF 自检 / Code 52 / 640 与 900 DIP 按钮布局 19 项、独立 client 31 项及退出 / 并发流程 23 项通过；使用替身助手，没有真实提权或音频设备。覆盖取消授权、手动再试、无自动循环、关闭期间不启动和烟雾模式隔离。[UI 报告](../artifacts/driver-recovery-ui-verification/verification.json)、[client](../artifacts/driver-recovery-client-independent.json)、[流程](../artifacts/driver-recovery-independent.json)。 |
| 输入来源与旧 ID | 来源列表排除全部自有 Input / Bus 端点，只留编号自动来源、播放器 / 网络与物理录音设备。旧虚拟播放 ID 仅在身份与编号明确且唯一时兼容映射；缺失的物理输入不按旧显示名替换。迁移 20 项、独立身份 469 项、真实 WPF 来源选择 19 项通过，未打开音频设备。[迁移](../artifacts/input-device-migration-after.json)、[身份](../artifacts/input-identity-independent-review.json)、[选择器](../artifacts/input-picker-ui-verification-effects-0.3.4.json)。 |
| 独立音效工作区 | 已移除混音台侧边处理面板；“音效”母页下分简单调节、高级参数、混响与延时。简单页使用开关 / 预设 / 强度滑块，预设与滑块不自动开启音效；窄窗口适配，滑块为普通箭头。简单页 92 项、辅助效果 48 项、母页 / 布局 25 项通过。[简单页](../artifacts/easy-processing-ui-verification-0.3.4.json)、[辅助页](../artifacts/easy-aux-ui-verification.json)、[母页](../artifacts/effects-workspace-ui-verification/verification.json)。 |
| 音效默认关闭与持久化 | 所有新配置音效、EQ / 多段动态子开关及输出保护默认关闭。独立默认值 / DisableAll 1,905 项、持久化 60 项、App 集成 38 项通过；集成测试只使用外部生成缓冲，未打开真实音频设备。正常载入 / 更新保留已保存显式开关，`DisableAll` 只在明确操作时运行。[默认值](../artifacts/effect-defaults-independent-review.json)、[持久化](../artifacts/effects-persistence-independent.json)、[集成](../artifacts/effects-integration-independent.json)。 |
| 本机当前音效配置 | 按本次用户明确要求，`09:55:47 UTC` 先备份再一次性关闭当前 profile 的音效 / 输出保护，保留主增益、声像、路由、设备及发送返回参数。该次维护未作为安装 / 启动迁移逻辑加入。[维护结果](../artifacts/current-profile-effects-disabled.json)。 |
| 最终单 EXE | `10:13:25.290 UTC` 构建，177,044,589 字节、617 个载荷文件，包含应用 / 引擎、自签驱动、公钥证书与 ASIO。Windows PowerShell 5.1 下 116 项只读检查、24 个子进程、15 张 WPF 截图通过。[构建身份](../artifacts/Auralis-Setup-0.3.4-win-x64.exe.build.json)、[验证报告](../artifacts/setup-0.3.4-driver-retry-final-verification/verification.json)。 |
| 最终版本覆盖更新 | `10:15:43.071–10:15:47.345 UTC`（北京时间 18:15:43–18:15:47），正常 UAC / PnP 完整覆盖更新成功，保留原 installationId 与原安装时间，`rebootRequired=false`；未改变系统安全策略。[实机结果](../artifacts/upgrade-0.3.4-final-live-result.json)、[日志](../artifacts/upgrade-0.3.4-final-live.log)。 |
| 最终版普通启动 | `10:16:31 UTC` 的 13.36 秒只读观察中，安装后的 0.3.4 应用持续存活，六个驱动正常并进入引擎启动阶段；所选“扬声器 (TP35 Pro)”独占打开报 `0x8889000A` 设备被其他程序占用，因此观察 `passed=false`、引擎未运行。请求 `192000 Hz / Auto / Buffer 0`，协商 192 kHz / PCM32 / 2 声道；界面完整显示失败原因。未杀占用进程、换设备、降低格式或改为共享，profile 字节保持不变。[普通启动观察](../artifacts/normal-app-driver-retry-final.json)、[包内助手只读状态](../artifacts/driver-status-packaged-final.json)。 |
| 独立交付与安装状态 | `10:18:25 UTC` 曾把 [当时安装 EXE](../artifacts/Auralis-Setup-0.3.4-win-x64.exe) 放入专门文件夹，当时目录仅一个文件，SHA-256 与构建记录一致。`10:19:04 UTC` 再确认安装后的应用 / 助手及五个驱动文件共七个哈希与包内一致，六设备均 Code 0，两个更新事务均无待恢复日志，应用仍存活。[交付记录](../artifacts/delivery-0.3.4-driver-retry-final.json)、[最终只读状态](../artifacts/installed-release-0.3.4-driver-retry-final.json)。 |

最终 EXE SHA-256：`5293520731E26A3B0FA4B23BC937ED833E59D0895C26E6B0123B63F852B83597`。10:08:27 UTC 实际重载时使用的助手 SHA-256 为 `1ED612B92E99B517DB0C28C50C6C99D576BDFF9EB17013FD63401AF6989A300D`，随后 PnP 标志解释修正后的最终包状态亦已只读确认健康。该成功只证明目标机当次 Windows 加载条件下的正常设备重启；程序没有提供绕过签名验证的能力。虚拟链路 PCM 已通过，不等于本机当前独占硬件输出已可用；早先 09:08–09:10 UTC 的成功也不能当作重启后持续运行证据。

## 0.3.4 实机更新、桥接与引擎验收

| 范围 | 实际结果与证据 |
| --- | --- |
| 历史更新的恢复收尾 | `08:59:16.992–08:59:17.673 UTC`，正常生产恢复代码完成旧应用与外层事务恢复。10 项只读保全检查通过：原安装身份 / 时间、设备实例 / 配额、旧文件哈希及 profile 原字节均保留，两个恢复日志均已清理。[恢复结果](../artifacts/pending-recovery-0.3.4-live-result.json)、[保全检查](../artifacts/pending-recovery-0.3.4-preservation.json)。 |
| 0.3.3 → 0.3.4 覆盖更新 | `09:07:56.826–09:08:00.863 UTC`（北京时间 17:07:56–17:08:00），正常 UAC / Windows PnP 更新成功。六个原 Input01…03 / Bus01…03 实例绑定 `oem77.inf` / `0.3.4.0`，均为 Code 0；安装身份、原安装时间和用户配置保留，事务已提交，无待恢复日志。[实机结果](../artifacts/upgrade-0.3.4-retry-live-result.json)、[安装日志](../artifacts/upgrade-0.3.4-retry-live.log)。 |
| 真实私有 Query | `09:08:51 UTC`，六个 Wave 接口的 12 次桥接 Query 成功；生产 `OpenInput1` / `OpenBus1` 均取得 ABI 1 / 88 字节信息，此前 Windows 998 不再出现。拓扑接口不提供该属性而返回 1170，生产选择继续到 Wave 接口。[实机探针](../artifacts/private-bridge-live-probe-after.json)。 |
| 双向真实 PCM | `09:09:27–09:09:32 UTC`，Input3 公开播放 → 驱动 → 生产私有读取，以及生产私有写入 → 驱动 → Bus3 公开录音均通过。48 kHz / 双声道，8 个分离波形窗口的相关性、幅度及残差均合格；输入方向最大归一误差约 `7.02e-8`，总线方向约 `9.13e-4`。测试未打开物理音频流、修改默认设备或写入端点格式。[PCM 报告](../artifacts/virtual-bridge-audio-integration.json)。 |
| 生产引擎与热调节 | `09:10:13–09:10:24 UTC`，真实 `AudioEngine` 的 Input3 → B3 链路六阶段全部通过：0 dB、−6 dB、静音、取消静音并关闭发送、重开发送、停止后重新启动。−6 dB 线性增益实测 `0.50114946–0.50122718`；静音 / 关闭发送各验证 24,000 个真实捕获帧为零，并同时确认输入仍在。16 个波形窗口通过，六阶段内 139 次状态观察最大 xrun 为 0；2 次启动、2 次停止及释放成功。只读枚举物理元数据，没有初始化或启动物理流。[引擎报告](../artifacts/virtual-engine-audio-integration.json)。 |
| 原配置普通启动（早先失败） | `09:11:55 UTC` 只读 UI 观察失败：更新后原先保存的 Input1 Windows 端点 ID 消失，程序准确报告设备缺失。profile 原字节未改动；随后已加入严格身份的旧 ID 兼容修复，最终版普通启动已跨过此阶段，现停在物理输出独占冲突，见本文首节。[当次失败观察](../artifacts/normal-application-0.3.4-live-observation.json)。 |

驱动修复使用长度检查后的受保护复制，移除了对 PortCls 已捕获 / 映射内核缓冲按原 IRP UserMode 重复 `ProbeForWrite` 的错误。离线补充证据为 WDK `/kernel /W4 /WX`、InfVerif `/v /w`、7 套 native、47 项保护页复制、366 项命名 / 二进制及 25 项签名检查；本轮真实 Query 与 PCM 另行证明修复已跨过实际框架边界。[修复记录](../artifacts/driver-0.3.4-bridge-fix-verification.json)、[复制复核](../artifacts/portcls-buffer-independent-review.json)、[签名记录](../artifacts/signing/release-0.3.4-bridge-fix-signing.json)。

覆盖更新仅支持原安装路径，保留 installationId 和原设备实例；输入 / 输出配额可保持或增加，不可缩减。生产恢复代码在 PowerShell 7 和 Windows PowerShell 5.1 各通过 325 项隔离文件系统场景，包括 `commit-ready` 收尾、helper 日志已清后的中断与证书拥有权恢复；原生设备和注册表边界在这些场景中使用替身，实际现场结果以上表为准。[独立恢复验收](../tests/upgrade-shutdown/FINAL-UPDATE-RECOVERY-0.3.4.md)。

### 同日历史失败与加载条件

`08:33:26–08:33:32 UTC` 的首次更新及首次回退曾出现 Code 52 / `CM_PROB_UNSIGNED_DRIVER`；CI 事件 3089 为 `VerificationError=7 / Invalid root certificate`。`08:43:12.807–08:43:14.415 UTC`，正常 helper 已恢复六个旧版设备；之后完成上表的外层恢复与新版更新。历史材料保留：[首次失败](../artifacts/upgrade-0.3.4-live-result.json)、[失败后保全](../artifacts/upgrade-0.3.4-preservation-independent.json)、[旧驱动恢复](../artifacts/normal-driver-recovery-0.3.4-result.json)、[CI 事件](../artifacts/signing/code52-0.3.4-ci-events.json)。

恢复前只读观察到主机加载条件变化，项目没有执行该变化；实际安装与恢复记录均为 `policyChangesMade=false`。本次成功仅证明当前目标机状态下的加载和上述传输，不保证默认强制签名环境或重启后仍接受自签包。安装器不作安全环境预判，使用正常 Windows PnP 并显示系统实际错误，也不修改系统安全策略。物理 DAC 的 384 kHz / 32 位 / 8 声道、最大规模长稳、加载移除、睡眠恢复、HLK 与生产签名仍待单独验收。

## 历史 0.3.3 离线交付与后续实机失败

- 历史安装器：[artifacts/Auralis-Setup-0.3.3-win-x64.exe](../artifacts/Auralis-Setup-0.3.3-win-x64.exe)。**此版本后续实机私有桥接报 Windows 998，以下离线测试不能作为功能可用结论。** 交付文件夹留给后续冻结版本；[安装说明](TEST-SIGNED-INSTALL.md)现记录 0.3.4 的实际更新限制与恢复状态。
- EXE 为 **176,957,549 字节**，内嵌 **615 个载荷文件**；构建时间 `2026-12-30T07:28:40.4896560Z`（北京时间 15:28:40）。SHA-256：`56BD54342FB96452A4E51A67A1FF5AF6CCCA8120CA8263A5D74DC6E48E531058`。见 [构建元数据](../artifacts/Auralis-Setup-0.3.3-win-x64.exe.build.json) 与 [artifacts 副本](../artifacts/Auralis-Setup-0.3.3-win-x64.exe)。
- 控制台采用无系统边框的紧凑自适应窗口、常规箭头指针和原创图标。普通启动自动尝试开启引擎，主操作为“重启引擎”；X 收到托盘后继续音频，菜单 / 托盘“退出 Auralis”停止并释放服务。托盘不可用时退回最小化。
- 推子、静音、发送和 DSP 在音频块边界实时更新；设备、格式或拓扑变化自动串行重新连接。失败时尝试恢复上一份成功配置，恢复失败同样报告；不承诺无断流或所有热拔插情况都能自动恢复。
- 虚拟端点已改为 **Input 只公开 Render（播放入口）、Bus 只公开 Capture（录音出口）**，引擎通过版本化私有 KS PCM 桥接读写驱动环形缓冲，不打开配对的公开 Input Capture / Bus Render。默认计划 3 个输入播放入口与 3 个总线录音出口，最多各 10 个；Bn 仅对应同编号 Bus Capture。外部 ASIO 时钟优先，否则选择已连接 A1、其他已连接 A 输出、软件时钟，B 不充当主时钟。
- 旧 Input03 的 Render 384 kHz / PCM32、Capture 44.1 kHz / PCM32 已复现共用 FormatGate 导致共享录音初始化失败 `0x8889000F`。这是修复依据，不能当作新架构传输成功的证据。
- INF 使用“虚拟输入 1…10”“虚拟总线 1…10”及“播放 / 录音”短名，移除 Sample；`DriverVer=12/30/2026,0.3.3.0`。名称声明与二进制检查已通过，Windows 缓存和最终显示仍待新版驱动重新安装 / 枚举确认。安装器不支持覆盖安装，需用户先显式退出并卸载旧软件再安装新版；开发过程不卸载主机已有设备。
- “音频设置”逐物理设备协商 Sample Rate、PCM 位深和 Buffer Size；虚拟端点点击“应用格式”后，通过兼容 PolicyConfig 接口写入并回读默认格式。默认、请求、活动格式分别显示，Bridge Buffer 为单次传输上限，非驱动 Ring 容量或共享周期。端点、内部混音与物理设备的时钟 / 格式分开转换，内部 float32。真实格式写入与新驱动传输尚未实测。
- “系统声音接管”默认关闭；引擎须有虚拟输入到明确物理 A 输出的有效路径，显式开启后才设置三个 Windows 播放默认角色。真正停止、有效路径失效或退出时，只恢复仍由本次接管持有的角色；托盘继续音频时保留接管。只影响跟随默认输出的应用，不绕过 Windows 共享引擎。接管 / 恢复本轮只以 fake policy 验证。
- 安装继续走正常 Windows PnP，不按 TESTSIGNING、Secure Boot 或 HVCI 预先阻断，不修改系统策略；Windows 决定是否接受自签驱动并返回实际原因。ASIO 仍需单独显式注册，本轮未注册。

当时冻结的离线证据如下；均未覆盖后来触发 Windows 998 的真实 PortCls 缓冲边界，各套件数量不合并计算：

| 验证 | 结果与实际范围 |
| --- | --- |
| 最终单 EXE | **116 项通过、0 失败，24 个只读子进程退出码均为 0**；验证哈希、解包、签名、认证管道及安装计划。[verification.json](../artifacts/setup-0.3.3-final-verification/verification.json)。未执行安装、注册表或设备变更。 |
| 安装界面 | **15 张真实 WPF 截图**：默认 3×3、最大 10×10 均为 920×840 DIP，小窗 700×490 DIP，各含设置 / 进度 / 完成 / 错误 / 需重启五种预览状态。[默认设置](../artifacts/setup-0.3.3-final-verification/snapshots/default-3x3-options.png)。 |
| Release 解决方案与软件路由 | 构建 **0 警告、0 错误**；Core **41/0**、完整总线路由 **60/0**、DSP **65/0**、命名解析 **15/0**。日志为 artifacts/release-0.3.3-{solution-build,core,bus,dsp,naming}.log；这些结果不证明真实新驱动传输。 |
| 驱动构建与原生测试 | Release x64 **14 个 C++ 文件**，`/kernel /W4 /WX`，InfVerif `/v /w` 通过；**6 套原生测试通过**，含编译格式 192 项、计数换算两路各 152 项、EOS 13640 案例、bridge 189 项。端点声明 / 二进制检查 **366 项**通过。见 [driver/VALIDATION.md](../driver/VALIDATION.md)。 |
| 独立桥接协议 | [纯内存 native 协议](../artifacts/bridge-protocol-review.json) **49804 项、0 失败**；[managed 桥接](../artifacts/managed-bridge-review.json) **21/0**，覆盖 ABI、generation、cursor、防重放与生命周期；未装驱动，managed 未调用原生传输。 |
| 每设备格式与转换 | [格式](../artifacts/device-formats-verification.json) **15/0**、[rate / generation](../artifacts/device-render-rates-verification.json) **16/0**；均未打开音频端点。 |
| 虚拟默认格式与显示 | [setter / ABI](../artifacts/virtual-endpoint-format-verification.json) **66/0**，fake policy、真实写入 0 次；[设备 UI](../artifacts/device-settings-ui-verification.json) **23/0**，使用合成活动状态、未打开端点。 |
| 系统声音接管 | [Core](../artifacts/system-audio-routing-verification.json) **20/0**、[WPF 集成](../artifacts/system-audio-ui-verification.json) **24/0**；fake policy，未变更主机默认设备、未创建音频 worker。 |
| 热配置及连续 DSP | [App 热配置日志](../artifacts/verification/hot-configuration-desktop.log) **29/0**，外部内存缓冲、未打开端点；[连续 DSP](../artifacts/live-dsp-verification.json) **12/0、6932 断言、1122 次更新**，连续 MixerSession 的实际数字样本，不涉及物理设备或播放。 |
| 桌面生命周期 | [54/0](../artifacts/desktop-lifetime-verification.json)，真实 WPF 和原生托盘；音频 worker 被抑制，启动失败夹具在打开客户端前拒绝。验证自动启动请求、错误、关闭到托盘、恢复和退出，不证明后台持续音频。 |
| 本轮测试签名 | 重签后 **25 项**通过，沿用原证书身份，INF/SYS/CAT 已更新，载荷仅五个公有驱动文件、无私钥。[签名记录](../artifacts/signing/release-0.3.3-directional-signing.json)。最终 EXE 的生产 helper 再次验证签名有效。 |

| 历史 0.3.3 驱动文件 | SHA-256 |
| --- | --- |
| AuralisCable.inf | `93A03F652A641950C3AA01D07BAD383D5FE2C77228511E0830C63F28D526AF94` |
| AuralisCable.sys（测试签名，141216 字节） | `0829F9D09CF025D9E10CE6E2E592C9EB7C807DF4FCA9FDF86AEC28E053061DBD` |
| AuralisCable.cat | `022AF9945314ADEB02FD091333B22058E40EAAC86404840450EE79430378F290` |
| Auralis-Test.cer（公钥） | `2C57DE02D63E588ACEE743E40B8F04DBD4F445501B676A2B2C5C1EFB9671ADCF` |

证书主题为 `CN=Auralis Development Test Signing, O=Auralis Local Development`，SHA-1 标识 `5CED3E7BBDC79ECBE6418F91B9BDBF20A4F972C8`；签名时间 `2026-12-30T07:22:00.8551001Z`。上述为 0.3.3 历史身份，不能验证 0.3.4 重建文件。历史签名元数据见 [release-0.3.3-directional-signing.json](../artifacts/signing/release-0.3.3-directional-signing.json)。

**交付后、0.3.4 更新前的实机结果：** 0.3.3 曾安装 / 运行，私有属性处理器可达，但缓冲复制操作报 Windows 998，未通过 PCM 传输验收。随后 Code 52、正常恢复及 0.3.4 成功复测均记录在本文首节。此前“未安装”的表述只描述上表离线构建阶段。20 个同时实例、真实 Windows 格式写入和默认角色接管 / 恢复、物理 DAC 的 384 kHz / 32 位 / 8 声道、多设备长稳、拔插 / 睡眠、Driver Verifier / HLK 及生产签名仍未完成。

## 上一版 0.3.2 交付与验收

- 已交付安装程序副本：[artifacts/Auralis-Setup-0.3.2-win-x64.exe](../artifacts/Auralis-Setup-0.3.2-win-x64.exe)。下述产物与数字保留为 0.3.2 证据，不代表 0.3.3 已完成验收。
- 安装流程不再根据 TESTSIGNING、Secure Boot 或 HVCI 状态预先阻断。保留本包证书的明确授权、载荷完整性和签名验证后，调用 Windows 正常 PnP 驱动安装，由系统决定是否接受并返回实际结果。
- 自签身份没有改变：Windows 仍可因签名、代码完整性或其他设备问题拒绝安装或加载；导入证书不等于微软生产签名，也不保证默认 Windows 一定可用。安装器不修改 BCD、Secure Boot 或 HVCI。
- [安装指南](TEST-SIGNED-INSTALL.md)以常规安装为先，随后提供失败排查与可选专用测试环境说明；无需先按测试模式教程操作才能点击安装。

- 最终 EXE 为 **176,739,437 字节**，内嵌 **614 个载荷文件**；构建时间 `2026-12-30T06:15:23.8323645Z`（北京时间 14:15:23）。SHA-256：`1DF6F510C6FE81E1A87CC7B611336C5FA6EB60F86EAB7A37FEDB74B7B91F1E5F`。[构建元数据](../artifacts/Auralis-Setup-0.3.2-win-x64.exe.build.json)、[artifacts 副本](../artifacts/Auralis-Setup-0.3.2-win-x64.exe)及[本轮汇总](../artifacts/windows-install-release-verification-summary.json)保留在交付文件夹之外。
- [最终只读验收](../artifacts/setup-windows-install-final-verification/verification.json)：**116 项通过、0 失败，24 个子进程退出码均为 0，15 张实际 WPF 截图**。默认 3×3、最大 10×10 为 **920×840 DIP**，紧凑布局为 **700×490 DIP**；各覆盖设置、进度、完成、错误、需重启五种预览状态。[默认设置截图](../artifacts/setup-windows-install-final-verification/snapshots/default-3x3-options.png)。
- 新版只读安装计划和独立系统诊断均通过验证。诊断报告明确 `diagnosticOnly=true`、`usedByInstallation=false`；即使观察到 `eligible=false`，也不会用来阻断安装。诊断不在生产安装路径上。
- 真实 Windows PowerShell 5.1 下，指定实际安装包和 `HelperPath` 的源脚本验证 **86 项通过**，包含中文 helper 原始错误传播；[验证日志](../artifacts/installer-0.3.2-source-verification.log)。后端 C# **53 项**、Windows PowerShell 5.1 CLI **24 项**均通过。`SetupEngine` 设置 `ProgressPreference`，避免 PowerShell 5.1 进度 CLIXML 混入错误文本；只读传输探针通过。
- 设备状态处理保留 Windows 实际结果：**Code 14 且该设备本次更新确实要求重启**时，显示已安装、待重启；Code 10 / 31 / 52 等仍报告失败，不会因其他设备要求重启而隐藏。包内 INF、SYS、CAT、公钥证书、签名元数据五个驱动文件的哈希保持不变，签名身份见下方 0.3.0 记录。
- 本轮没有实际安装驱动、导入证书或改变系统启动策略；上述代码路径、只读计划与界面预览不等于真实设备安装、加载或双向传输验收。下方旧版本的环境预判行为与验收数字仅属于对应历史版本。

## 历史 0.3.1 安装向导精简

- 历史安装程序副本：[artifacts/Auralis-Setup-0.3.1-win-x64.exe](../artifacts/Auralis-Setup-0.3.1-win-x64.exe)。原交付文件夹现用于最新版本，0.3.1 的产物与验收记录在此保留。
- 本次更新仅精简安装向导；“驱动与证书”区域保留自签身份、本包证书授权和加载条件检查。开启 TESTSIGNING 等操作教程统一放在 [测试签名安装指南](TEST-SIGNED-INSTALL.md)。
- 驱动与测试证书沿用 0.3.0，身份见下方历史交付记录。Windows 当前 TESTSIGNING、Secure Boot 状态检查和明确证书授权继续适用；安装器不修改 BCD、Secure Boot 或 HVCI。

- 最终 EXE 为 **176,737,389 字节**，内嵌 **614 个载荷文件**；构建时间 `2026-12-30T05:41:33.2016291Z`（北京时间 13:41:33）。SHA-256：`860BBBC3C2EB1000E7C08DF5771AC5D78B5329ABC8F12DFC5C63460F2BE50576`。[构建元数据](../artifacts/Auralis-Setup-0.3.1-win-x64.exe.build.json)与 [artifacts 副本](../artifacts/Auralis-Setup-0.3.1-win-x64.exe)均保留。
- [最终只读验收](../artifacts/setup-simplified-final-verification/verification.json)：**116 项通过、0 失败，24 个子进程退出码均为 0，15 张实际 WPF 截图**。默认 3×3 与最大 10×10 的向导由 920×880 缩为 **920×840 DIP**；700×490 紧凑布局继续通过。三种布局各覆盖设置、进度、完成、错误、需重启五种预览状态。[默认设置截图](../artifacts/setup-simplified-final-verification/snapshots/default-3x3-options.png)。
- 源脚本验证 **49 项通过**。包内 INF、SYS、CAT、公钥证书、签名元数据五个驱动文件的哈希与 0.3.0 逐个一致，本轮没有重新签名。
- 本轮没有实际安装驱动、导入证书或改变启动策略；开发主机仍未启用 TESTSIGNING。截图与只读验收不表示已完成真实安装或内核加载。下方 0.3.0 数据仅属于该历史版本。

## 历史 0.3.0 完整测试签名版交付

- 历史安装程序副本：[artifacts/Auralis-Setup-0.3.0-win-x64.exe](../artifacts/Auralis-Setup-0.3.0-win-x64.exe)。原交付文件夹现用于最新版本，0.3.0 的产物与验收记录在此保留。
- 单文件离线载荷包含应用、音频引擎、.NET 10 运行时、WaveRT 测试驱动 INF/SYS/CAT、公钥测试证书和签名元数据，以及 ASIO 文件、许可与对应源码。签名私钥独立保存在本地受保护目录，不进入安装载荷。
- 中文安装界面可选路径、输入 / 输出各 1–10 条（默认各 3）和快捷方式。测试签名版增加前提说明、证书 SHA-256 和未默认勾选的明确同意项：授权导入本包证书至 LocalMachine Root、TrustedPublisher。
- 安装器要求 Windows **当前已运行于 TESTSIGNING 模式**，且 Secure Boot 关闭或不适用；不能用待重启配置代替当前状态。仅检查，不自动修改 BCD、Secure Boot 或内存完整性 / HVCI。用户手动准备步骤与官方依据见 [测试签名安装指南](TEST-SIGNED-INSTALL.md)。
- 证书信任仅针对本包固定指纹；之前已有的相同证书保留，回滚 / 卸载仅处理本次新增且仍匹配的项目。ASIO 注册继续要求用户独立显式执行。
- 本轮构建、签名和只读验证**没有向开发主机安装驱动、导入证书或更改启动安全策略**。真实 UAC 安装、证书变更、内核加载、端点传输、卸载及 HVCI 兼容仍需测试系统验收。

- 最终 EXE 为 **176,737,389 字节**，内嵌 **614 个载荷文件**；构建时间 `2026-12-30T04:55:49.4082896Z`（北京时间 12:55:49）。SHA-256：`60235A958DBF754DCFE992721BF025346D00AC9C26158E1AE79FE2124ED66999`。构建元数据见 [build.json](../artifacts/Auralis-Setup-0.3.0-win-x64.exe.build.json)，最终汇总见 [full-release-verification-summary.json](../artifacts/full-release-verification-summary.json)。交付目录经检查仅含该 EXE，文件哈希与构建记录一致。
- 本轮证书主题：`CN=Auralis Development Test Signing, O=Auralis Local Development`；有效期 `2026-12-29T04:38:53Z` 至 `2028-12-30T04:38:53Z`。证书 SHA-1 标识为 `5CED3E7BBDC79ECBE6418F91B9BDBF20A4F972C8`，内容核对使用下表 SHA-256。完整身份见 [test-signing.json](../driver/package/test-signing.json)。

| 历史 0.3.0 测试驱动文件（0.3.1 / 0.3.2 沿用） | SHA-256 |
| --- | --- |
| AuralisCable.inf | `7797132BB2F6EFBE5F89CE384C3DA47A592818F2539DFBFA20C3E3DC8505F719` |
| AuralisCable.sys（已加测试签名） | `473D9D760933E4F036A57395F48EC5BAEB5CE121673D7C19951FBCC7DD0533C8` |
| AuralisCable.cat | `5E66D0F9D8889D7EDADE1DB0D1958F86C63EAFA7C32B321EFBCEA097FA97CAB1` |
| Auralis-Test.cer | `2C57DE02D63E588ACEE743E40B8F04DBD4F445501B676A2B2C5C1EFB9671ADCF` |

本轮最终软件与只读验证结果如下，数量按各自套件记录，不合并计算：

| 验证 | 结果与证据范围 |
| --- | --- |
| 最终单 EXE | 真实 Windows PowerShell 5.1 下 **116 项通过、0 失败，24 个子进程退出码均为 0**；涵盖独立目录运行、载荷哈希与解包、生产 helper 验签、只读系统资格查询、认证管道和四种通道配额计划。[verification.json](../artifacts/setup-full-final-verification/verification.json) |
| 安装界面 | **15 张实际 WPF 截图**：3×3、10×10、700×490 三种布局，各含设置、进度、完成、错误、需重启五种只读预览状态。[默认设置](../artifacts/setup-full-final-verification/snapshots/default-3x3-options.png)、[需重启状态](../artifacts/setup-full-final-verification/snapshots/default-3x3-reboot.png)。预览不表示已执行安装。 |
| 后端与证书策略 | 指定 `HelperPath`、`PackagePath` 的安装 / 目录包套件 **78 项**、卸载 **64 项**、共享证书函数 **62 项**、helper **40 项**及 CLI **20 项**均通过；涉及异常 devnode 回滚、拥有权与证书清理、启动策略和参数拒绝路径。 |
| 独立最终驱动验签 | 从最终 EXE 独立抽取后 **25/25 通过**；校验固定公钥证书、SYS 嵌入签名、CAT 签名及 INF/SYS 目录成员摘要，无系统信任修改。[验签报告](../artifacts/signing/full-package-final-verification.json)。[一致性报告](../artifacts/signing/full-package-source-parity.json) 确认驱动、helper 和安装脚本与冻结源产物一致。 |
| 本轮签名回归 | 最终 EXE 构建前的独立回归 **8 个场景通过**：合法基线通过，7 种篡改 / 非法载荷被拒绝，包括重写元数据后的摘要或签名损坏、证书 pin、证书路径越界和私钥文件。[verification.json](../artifacts/signing/final-regression-v2/verification.json)。 |
| 包内控制台烟雾 | 实际包内应用退出码 **0**，11 个工作区；自适应、A/B 地址、旧场景迁移、网络草稿检查均为 true。[diagnostics.json](../artifacts/packaged-0.3.0-diagnostics.json)。未启动音频引擎。 |

开发主机只读查询结果为 `testSigningEnabled=false`、`eligible=false`，安装前提检查按预期拒绝当前环境。没有执行实际 UAC 安装、证书导入、设备变更或内核加载。安装后端会把 `rebootRequired` 传至界面；需要重启时要求用户手动重启，重启前不提供启动控制台操作。下方 0.2.0 验证保留为历史证据，不作为新增测试驱动安装成功的证明。

## 当前实现范围

- Windows x64 原生 WPF 控制台、.NET 10 引擎、C++ WaveRT 内核线缆和独立 ASIO 模块。
- 输入条和输出总线分别 1–10 条，默认各 3 条；每条统一采用 2/4/6/8 声道。
- 12 个采样率：32、44.1、48、64、88.2、96、128、176.4、192、256、352.8、384 kHz。内部 float32；外部 PCM16/24/32 和 float32 由接口及设备协商。
- 实际多声道路由、声道映射/增益矩阵、通道和总线 DSP、辅助效果器、文件录放、VBAN、控制与场景工作区。Windows 应用会话读取使用真实 COM 数据。
- 输入发送采用稳定 A/B 总线地址：A1 发送至绑定的硬件设备，可同时选择多条总线。默认 A1/A2/A3；0.3.3 中 Bn 通过私有 KS 桥接写入同编号虚拟录音出口，地址随场景保存且不依赖输出条顺序。
- WASAPI 明确区分共享与独占；硬件 ASIO 宿主、提供给 DAW 的虚拟 ASIO，以及 DSP 之前的 Insert 发送/返回。

## 此前控制台界面验收

以下保留 0.3.2 及更早的实际 WPF 控件树截图和布局数据，不作为 0.3.3 无边框界面的验收结果。图中引擎停止，电平不伪造活动。“混音”母工作区内用输入总线、输出总线两个子选项卡；窗口按当前 bank 数量、发送区和矩阵高度适配，切换 bank 重新适配，相同布局刷新和参数调整保留手动尺寸。尺寸为 WPF 设备无关像素（DIP），实际像素随显示缩放变化。

| 配置 | 本机窗口尺寸（输入页 / 输出页） | 通道区域行为 |
| --- | --- | --- |
| 1×1 | 820×890 / 820×898 DIP | 当前页单条扩大填满，无横向或纵向滚动 |
| 3×3 | 916×931.33 / 916×939.33 DIP | 每页三条，无横向或纵向滚动 |
| 3×10 | 916×951.33 / 1706.67×956.67 DIP | 三条输入无需横滚；十条输出达到工作区宽度上限后横滚，推子区无纵滚 |
| 10×10 | 1706.67×1018.67 / 1706.67×1015.33 DIP | 达到屏幕工作区宽度上限后横向滚动；推子区无纵向滚动，完整矩阵独立滚动 |

当时本机工作区约 1706.67×1018.67 DIP。这些截图和 JSON 使用 artifacts/auralis-{1x1,3x3,3x10,10x10,mixed-ab}-{inputs,outputs} 命名，共十组；更早输入输出同屏、无 bank 后缀的图片不是这些布局的证据。设备名截断处保留选择器 / 提示，检查器独立滚动；采样率选择采用统一的 12 项配置源。

此前十组均通过自适应、A/B 标签与发送联动、多个旧虚拟总线迁移、网络未提交草稿保留检查；电平表数量等于当前页可见通道数量。当时混合场景显示 A1 / B1 / A3，B1 为无设备内部总线；当时设备或类别变更要求手动停止引擎。0.3.3 的 B 同编号虚拟线缆语义和自动重连见本页顶部，不能由这些旧截图推断已通过新版验证。

## 已取得的验证证据

以下为此前 A/B 地址及界面冻结后统一执行 `scripts/Verify.ps1 -IncludeNative -IncludeAsio` 的结果（退出码 0），以及单独注明的物理设备和 0.2.0 安装包验证；不同版本、场景和时间的测试数量不能简单相加。当时 Release 解决方案构建 0 警告、0 错误。0.3.0 测试签名交付的新增结果单独记在上方。

| 模块 | 最近证据 | 证据的实际范围 |
| --- | --- | --- |
| 引擎/配置/格式 | 软件主验证 41 项通过，0 失败；此前物理设备场景为 37 项 | 主验证新增 6 项地址持久化与旧配置兼容检查；包括 384 kHz/8 声道逐样本路由、外部主时钟/Insert hook 顺序、格式转换、拓扑保护和控制线程预备大资源的热更新；独立最终源码复核完成 |
| A/B 总线路由 | 独立验证 17 项通过，0 失败 | A1 特意对应第三条输出，检查实际生产设备解析、三路隔离、同时发送、关闭发送、静音、顺序变化和 2/4/6/8 声道；使用数字样本与软件时钟，未打开物理输出 |
| 物理 WASAPI | 指定 Realtek 共享有效采样吞吐约 48,542 samples/s、独占约 47,936 samples/s，0 xrun | 名义 48 kHz、2 声道、独占原生 PCM24；总线静音，未保存采集音频。短时软件计时吞吐不是硬件时钟精度测量，也不是 384 kHz 或 8 声道物理设备证明 |
| DSP | 65 项通过，0 失败；独立审查通过 | EQ、动态、声道隔离、延迟、效果器、限幅和稀疏矩阵；最大格式首次启用大资源的 RT Apply/Process 为 0 字节托管分配。周期状态报告仍可分配，未保证整个音频线程零分配或硬实时 |
| 媒体 | 283 项断言通过 | 本地数字夹具、格式/映射/定位/录音头与队列；RF64 大于 4 GB 路径使用边界夹具验证，未写出超过 4 GB 的持续实录 |
| 网络 | 23 项通过，0 失败；负责人另做 10 次独立进程重复通过 | 真实本机 UDP 的 384 kHz Float32 八声道传输、包拆分、队列、序号、重启同步、TEXT/MIDI 白名单与停止复位；未完成第三方设备互通测试 |
| 控制 | 16 个 Core 场景及实际 WPF 集成通过 | 热键注册/释放、宏、按键说话多来源恢复/超时、MIDI 消息路由；主机没有用于实测收发的物理 MIDI 控制器 |
| 应用会话 | 4 项通过，0 失败 | 真实端点和会话快照，SDK ABI 核对；音量/静音写方法已实现，未修改用户其他应用进行写入验收 |
| 原生 ASIO | 格式和实际 COM 回调套件通过 | 18 种转换组、8/80 声道高采样率双向回调、生产桥及停止/重启；未注册系统 ASIO，也未打开真实 DAW/ASIO 硬件 |
| 安装器（历史 0.2.0 AppOnly） | 基础脚本 33 项、卸载计划 18 项、目录包 62 项通过；单 EXE 独立验证 82 项通过、0 失败 | 真实 Windows PowerShell 5.1 下验证独立运行、哈希与解包、认证管道、四种通道配额计划及 12 张实际 WPF 截图；包含中文 UTF-8 无 BOM 清单和卸载自提权参数回归。未执行实际提权安装、注册表写入、设备安装/卸载或更改系统音频默认值 |
| 内核（签名前） | WDK 编译及 InfVerif Windows Driver 要求通过，5 套原生测试与独立审查通过 | 192 种格式、传输环、时间换算和 EOS 边界；当时未签名的 SYS 和 package 哈希一致。未加载、未做内核双向端点实测；后续附加测试签名会改变文件哈希 |

历史未签名内核 SYS SHA-256：`556F1CC0AAD651E50B6E3FFDB8349581D2902833A882D0FDC528838C3AB102DD`。0.3.0–0.3.2 使用上方历史表中的测试签名身份；这些旧哈希均不能验证已修改的 0.3.3 驱动。新构建的身份须结合对应 `driver/package/test-signing.json` 与本轮冻结记录读取，不能把旧「未签名」或旧测试签名记录当作新文件状态。此前构建与验证入口见 `driver/bin/x64/Release/build.json`、`driver/VALIDATION.md`。

## 历史 0.2.0 可运行产物

- [Auralis-Setup-0.2.0-win-x64.exe](../artifacts/Auralis-Setup-0.2.0-win-x64.exe)，旧 AppOnly 单文件离线 Windows x64 安装器，176,653,933 字节（约 168.5 MiB），构建时间 2026-12-30 03:29:43（Asia/Shanghai）。内嵌应用、音频引擎、.NET 10 运行时、ASIO 文件及其对应源码，共 608 个载荷文件。
- 中文 WPF 安装界面沿用石墨灰、青绿与琥珀配色；可选安装位置、输入与输出各 1–10 条（默认各 3）及快捷方式。小窗口内容滚动，操作区固定；支持进度、失败原因与重试、完成后启动，以及 Windows「已安装的应用」卸载入口。
- 这个旧版 EXE 为明确标注的 **AppOnly 开发预览包**，不含内核驱动，不新增 Windows 虚拟音频设备；ASIO 注册仍需独立显式操作。当时的实际 UAC 交互、安装回滚和 Windows 卸载未完成测试机验收。
- 0.2.0 EXE SHA-256：`CC8B2A552B9D85EF0BE92EA2DE7C0989AF1079E866F50A2E17A6B7A10BB5938D`。校验文件与构建记录位于同目录的 `.exe.sha256`、`.exe.build.json`。
- 0.2.0 只读验收：[verification.json](../artifacts/setup-final-verification/verification.json)，82 项通过，19 个子进程均正常退出，12 张真实截图；涵盖 3×3、10×10、700×490 三种布局的设置、进度、完成、错误状态。完成与错误状态使用只读 UI 预览，不代表实际安装结果。[当时的默认安装界面](../artifacts/setup-final-verification/snapshots/default-3x3-options.png)，[安装器审查](reviews/installer-exe-review.md)。
- `Start-Auralis.cmd` 使用已更新的 `artifacts/app/Auralis.exe`，无需单独安装 .NET。
- `artifacts/Auralis-0.2.0-win-x64-app-only/Setup.cmd` 为自包含 x64 开发预览包，带 ASIO 模块、许可和对应源码；不含未签名内核驱动，安装界面可选输入/输出各 1–10，默认各 3。ASIO 注册仍为独立显式操作。
- 包内实际 EXE 已完成 A/B 混合场景、自适应与全部工作区烟雾检查；详见 `artifacts/packaged-0.2.0-diagnostics.json`。测试没有启动物理音频。
- 0.2.0 EXE 载荷、此前目录包与当时根启动目录的 `Auralis.dll` SHA-256 相同：`3BCD7FAAFDADA79A88E0D5F2D7C0BBC88761165C2FBA19836D6225D92EEDCBC8`。此前目录包构建时间为 2026-12-30 02:36:39（Asia/Shanghai）。

参考脚本：scripts/Build.ps1、scripts/Verify.ps1、scripts/Build-Driver.ps1、scripts/Sign-Driver.ps1、scripts/Test-DriverSignature.ps1、scripts/Build-Installer.ps1、scripts/Verify-SetupExe.ps1、scripts/Build-Asio.ps1；独立审查在 docs/reviews。测试使用数字样本或静音实机链路，不下载受保护音乐作为夹具。

## 必须保留的限制与外部验收门槛

1. **尚无微软生产签名驱动包，不保证默认安全策略的 Windows 接受或加载本包自签驱动。** 当前安装器由 Windows 执行正常安装并报告结果，不预判或修改系统安全策略。当前目标机的加载、私有查询和 Input3 / Bus3 双向传输已通过；重启后加载、全实例并发、加载卸载、HVCI、休眠恢复和压力测试仍需完成。
2. ASIO 当前为 x64、每个命名桥一个应用端与一个原生端、虚拟驱动一个 DAW 客户端；没有 32 位或多客户端承诺。80×80 表示最大通道容量，不表示所有 DAW/硬件与最大 DSP 组合都通过实时验收。
3. Insert 实际在输入 DSP 前发送和接回，失联时回到干声。尚无 DAW 插件延迟自动补偿、自动时间对齐或无缝切换保证。
4. Input 仅公开播放入口、Bus 仅公开录音出口，由版本化私有 KS PCM 桥接与引擎通信。0.3.4 已修复真实 PortCls 复制 Windows 998，Query、两条 PCM 路径及生产引擎热调节通过；本轮范围为 48 kHz / 双声道 / Input3 与 Bus3。各端点默认 / 活动格式与转换仍需分别校验，旧公开双向共用 FormatGate 不再作为接口合同。
5. 不支持的物理格式明确失败，不静默改采样率或改成共享模式。物理 384 kHz/32 位/8 声道要由实际设备单独验收。长时间多设备漂移、拔插、睡眠恢复及极限负载仍需测试。
6. Windows AudioSrv/AudioDG、PnP 与安全机制继续存在。默认关闭的系统声音接管只改变显式授权的默认播放角色，影响跟随默认的应用；它不绕过 Windows 共享引擎。物理 WASAPI 独占 / 硬件 ASIO 仅绕过对应物理共享阶段，不能称为完整替换 Windows 的全部音频系统。
7. 内部 float32 不保证处理后的 PCM32 逐位透明；前瞻限幅是采样峰值而非真峰值，空间处理是扬声器模型而非 HRTF，噪声底衰减不是 AI 降噪。
8. VBAN MIDI 当前为 CC/Note 短消息；没有 SysEx、running status 或任意 VoiceMeeter 参数脚本兼容。Auralis TEXT 远程宏采用受限 JSON 动作。

开发工具均采用本地路径：项目内 .NET SDK 10.0.405、MSVC 14.51.36231、Windows SDK 10.0.26100.0、便携 WDK 10.0.26100.6584。构建和测试不自动安装驱动、不注册 ASIO、不改变安全启动或测试签名设置。
