# 单 EXE 安装器审查

日期：2026-12-30。当前范围为 `installer/Auralis.Setup`、单文件构建脚本、完整测试签名驱动的安装 / 卸载后端与共享证书策略。最终产物与签名身份见 [STATUS](../STATUS.md)。

## 当前 0.3.0 完整测试签名版

最终交付为 `交付/Auralis-完整测试签名版/Auralis-Setup-0.3.0-win-x64.exe`，176,737,389 字节、614 个载荷文件，构建时间 `2026-12-30T04:55:49.4082896Z`。SHA-256 为 `60235A958DBF754DCFE992721BF025346D00AC9C26158E1AE79FE2124ED66999`。单独的交付文件夹仅含此 EXE；包内含应用、引擎、运行时、测试签名 INF/SYS/CAT、公钥证书和 ASIO 对应源码，不含私钥。

真实 Windows PowerShell 5.1 下的[最终只读验收](../../artifacts/setup-full-final-verification/verification.json)为 **116 项通过、0 失败，24 个子进程退出码均为 0**。15 张实际 WPF 截图覆盖默认 3×3、最大 10×10 和 700×490 紧凑布局，每种布局包含设置、进度、完成、错误和需重启五种状态。状态截图为只读预览，不是实际安装成功证据。

安装 / 目录包套件在指定 `HelperPath`、`PackagePath` 后 78 项通过，卸载 64 项、共享证书函数 62 项、helper 40 项和 CLI 20 项通过。异常 devnode 状态触发回滚；后端 `rebootRequired` 传回界面，需要重启时提示手动重启并禁止立即启动控制台。

从最终 EXE 独立抽取的驱动包[离线验签 25/25 通过](../../artifacts/signing/full-package-final-verification.json)，包含固定证书、SYS 嵌入签名、CAT 签名和目录成员摘要。[冻结源产物一致性](../../artifacts/signing/full-package-source-parity.json)检查通过。构建前本轮[签名回归](../../artifacts/signing/final-regression-v2/verification.json)的 8 个场景通过：合法基线通过，7 种篡改或非法载荷被拒绝。

完整安装要求当前内核已运行 TESTSIGNING，且 Secure Boot 关闭或不适用；未知状态即拒绝，待重启配置不能代替当前状态。用户需明确勾选同意将固定证书导入 LocalMachine Root 和 TrustedPublisher；卸载 / 回滚仅删除此次新增且仍匹配的项目，保留之前已有的相同证书。安装器不修改 BCD、Secure Boot 或 HVCI，ASIO 仍需用户独立显式注册。

开发主机查询为 `testSigningEnabled=false`、`eligible=false`，拒绝安装符合预期。本轮未执行提权安装、证书信任变更、设备安装 / 卸载或内核加载；实际 UAC、回滚、重启后端点传输及 HVCI 兼容仍需目标测试机验收。自签校验通过不等于微软生产签名或默认安全策略下的零售安装资格。汇总见 [full-release-verification-summary.json](../../artifacts/full-release-verification-summary.json)。

## 历史 0.2.0 AppOnly 审查

以下保留 0.2.0 应用预览包的审查记录；其不含驱动的描述只适用于该历史包。该版本单 EXE 只读验证为 82 项通过、19 个正常退出的子进程和 12 张四状态截图，见[历史报告](../../artifacts/setup-final-verification/verification.json)。

安装窗口保持普通用户权限，实际安装由 UAC 子进程执行。只读传输探针复用生产命名管道，验证受限 ACL、双方进程 ID、随机令牌、包含中文和单引号的路径，以及进度和结果回传。探针没有调用安装事务。

离线载荷使用内嵌 ZIP 和逐文件清单。安装前核对归档 SHA-256，解包时核对路径、重复条目、文件数、长度和 SHA-256。暂存目录位于 Program Files，使用显式权限；清理目标限定为安装器生成的 GUID 目录。后端通过系统 PowerShell 的 UTF-16LE EncodedCommand 接收经过转义的路径与参数。相同调用包装在真实 Windows PowerShell 5.1 下执行 AppOnly `-Plan` 已通过。

审查中发现并修正的项目：

- 安装事务提交后，日志复制或临时文件清理失败不应把安装误报为失败；日志复制失败时保留暂存日志。
- 同一磁盘的剩余空间比较使用不区分大小写的卷名。
- 验证工具的 Windows argv 引用算法正确处理空参数、内嵌引号和尾部反斜杠。
- 卸载自提权进程显式使用系统 PowerShell 与 `-ExecutionPolicy Bypass`。
- Windows PowerShell 5.1 读取 UTF-8 无 BOM 的安装清单时显式指定 UTF8，避免中文安装路径乱码。

Windows 卸载项固定在 HKLM 的 64 位 Auralis 键，绑定安装 ID 和规范化目录；卸载和回滚检查拥有权后才删除。界面进度来自后端实际阶段；完成、错误截图使用明确隔离的只读预览模式。

0.2.0 审查期间没有执行实际提权安装、注册表写入、设备安装、ASIO 注册或卸载。当时的 AppOnly 开发预览包不包含内核驱动；只读验证不能证明真实 UAC 交互、安装回滚和系统卸载行为已通过测试机验收。当前 0.3.0 完整测试签名包的范围与限制见上文。
