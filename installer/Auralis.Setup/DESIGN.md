# Auralis Setup

The installer is the first operational panel of the audio console. Keep the existing graphite, sea-green input and sand output vocabulary; the user has already selected this direction for the console. The one characteristic visual is a small, live topology preview reflecting the actual selected input and output counts. It is a diagram of the installation settings, never an audio meter.

## Tokens and layout plan

- Canvas `#111318`, panel `#1A1D23`, field `#12151A`, rule `#313640`, input `#56D5BD`, output `#DDB16A`. Text `#D7DBE0` and secondary text `#9CA5B2`; status errors use `#EF767A`.
- Microsoft YaHei UI / Segoe UI for Chinese text and controls. The product name uses Segoe UI Semibold; short channel addresses use Consolas. Font sizes 12/13/16/26 DIP, a 4-DIP spacing rhythm and 3-DIP control corners.
- A compact 920 × 690 DIP window, clamped to the work area. A persistent top identity line, left-aligned configuration on the left, installed contents and the real topology preview on the right, and a shared progress/action footer. The main region scrolls on a smaller desktop.

```text
+--------------------------------------------------------------+
| Auralis                                安装程序 / 0.2.0 x64   |
| 安装 Auralis                                                 |
| 选择通道规模与安装位置。                                      |
|                                                              |
| 安装位置                           此安装包                  |
| [C:\Program Files\Auralis] [浏览]   控制台与音频引擎          |
|                                    ASIO 开发组件             |
| 输入通道        输出总线           安装所需空间               |
| [ 3  v ]        [ 3  v ]                                      |
| [IN1 IN2 IN3]  [A1 A2 A3]          开发预览范围                |
| [√] 创建桌面与开始菜单快捷方式      明确驱动限制               |
|                                                              |
| 状态 / [真实进度条]                       [关闭] [安装]       |
+--------------------------------------------------------------+
```

Plan critique: a tall marketing sidebar would reproduce the empty-space problem the user rejected. Both columns therefore contain functional information. Avoid a fake mixer, meter, waveform, oversized logo, automatic motion, or decorative step numbering. Keep the driver limitation near the install summary, visible before the user authorizes elevation.

## Interaction and review

Default quotas are independently 3 inputs and 3 output buses, selectable from 1 to 10. Changing either updates a labeled topology diagram immediately. Browse chooses a parent directory and appends Auralis; manually selected paths are validated before elevation. Progress is supplied by the real backend; an unknown fraction produces an indeterminate bar. Installation locks options and prevents an unsafe close. Completion offers launching the installed application; errors retain the selected settings and support retry. Elevation cancellation stays on the settings page.

Preview states are explicit read-only UI automation entry points; they cannot invoke installation or launch an application. Actual WPF screenshots and UI checks should cover options, progress, completion, errors, 1/10 counts and constrained work areas before delivery.

## First rendered review

The real WPF window was rendered at 920 × 690 DIP for default 3 × 3, maximum 10 × 10, progress, completion and error states, and at 700 × 490 DIP for the constrained case. Both full-size configuration views fit without scrolling or clipped addresses. The constrained view keeps its actions visible and scrolls only the main region. The first render exposed that completion and failure explanations could fall below the fold; those messages now sit immediately after the page heading. The fixed footer also states the application-preview driver limitation, so the constrained view communicates it without scrolling. These review images use `artifacts/setup-ui-review-*`; final release diagnostics should be regenerated after the message placement correction.

## Complete test-signed build

When metadata declares `appOnly=false` and `driverSigningMode=test-self-signed`, the installer uses 920 × 840 DIP, still capped to the desktop work area. The package summary identifies the test self-signed driver and the complete test-signed edition. The compact full-width 驱动与证书 section states that Windows installs the driver and a failure displays its specific reason. It contains no instructions for changing the Windows boot or security configuration.

The certificate checkbox is initially clear. Its label names the exact LocalMachine Root and TrustedPublisher stores. The displayed SHA-256 is the certificate hash from the embedded package metadata and can be selected/copied. Clicking install without consent displays a reason, focuses the checkbox and never calls the installation backend. Checking it authorizes certificate trust only as part of this driver's installation. Application-only and other signing modes never display the authorization or pass it to the backend. A Windows driver installation failure remains a failure of the selected complete installation.

All installer settings and certificate consent lock during an installation. The read-only options preview preserves the initial unchecked state; progress and completion previews check consent to depict states that a real test-driver installation can reach. They remain unable to install or launch anything. UI diagnostics validate the edition identity, Windows installation explanation, certificate identity and consent-to-option binding. Existing layout and completion-state checks remain in place. Package integrity validation progress is retained. The UI passes authorized settings to the backend and displays its actual progress, success, failure or restart-required result; Windows determines the driver installation outcome. A new actual-render review is required after rebuilding the installer.

## Restart required

The backend's `RebootRequired` result selects a separate completion state. The heading and fixed status bar explicitly say installation completed and Windows must restart. The primary button says 完成 and closes only the installer; no application launch path is retained for this state. Setup never initiates a restart. Completion offers 打开 Auralis only when the backend returns an application path. A successful operation without that path, including update cleanup, instead offers 完成, closes the installer, and does not suggest opening the console. The read-only `reboot` preview and visual diagnostics cover the separate action and restart copy, and the single-EXE verifier renders it at default, maximum and compact layouts.

## In-place updates

A matching existing installation changes the primary action to 更新 and keeps its original path read-only. Each channel selector starts at that installation's current limit and permits increases through 10, preserving saved routing and profiles. Certificate consent stays explicit and initially unchecked for a test-signed update. The compact page explains that the old app exits normally, existing devices update in place, and user scenes and settings are retained. Real backend errors distinguish a restored previous application from retained recovery records; the UI never claims a successful rollback on its own.

## Interrupted update recovery

The window reads a validated pending recovery record before ordinary existing-installation discovery. A pending transaction replaces the normal install action with an amber recovery area directly below the heading. Its two explicit actions are 恢复旧应用 and 重试驱动恢复. The first restores the old control application only; its result never implies that the driver has recovered. Once that application state is recorded, the heading says 旧应用已恢复，驱动仍待恢复 and only driver retry remains available. A transaction that has already recorded driver recovery instead explains that application and installation records still require finalization. A commit-ready transaction offers only 完成更新收尾; a committed transaction offers only 完成更新清理. Both hide and disable application and driver recovery actions, and neither claims that its driver is awaiting recovery.

The original install path and quotas stay visible and locked. The recovery area displays selectable backup and recovery-record paths and asks the user to retain those files. Normal installation and automatic launch remain unavailable throughout recovery. Recovery calls pass their separate RecoveryAction through the existing worker transport, always with TrustTestCertificate=false; the certificate checkbox is cleared, disabled, and accompanied by an explanation that recovery adds no certificate trust. Ordinary installation keeps its unchanged explicit certificate authorization. No recovery entry point changes Windows boot or security configuration.

Every operation re-reads the durable pending record before choosing its next screen. A backend DriverRecoveryPending result stays in the recovery state even when the old application has been restored. A failed record validation locks actions and displays its actual cause; changing a field cannot dismiss that condition. Full success with no pending record is required for 恢复完成 or 更新清理完成. Restart-required recovery uses the same explicit manual-restart state as installation and retains no application launch path. The UI neither deletes records itself nor infers driver success from the absence of a message.

Read-only recovery, recovery-error, recovery-restored, recovery-cleanup, recovery-commit-ready, recovery-cleanup-complete, recovery-complete and recovery-reboot previews use synthetic records and never invoke installation, recovery, trust changes or application launch. The cleanup-complete preview has no application path and verifies its 完成 action; ordinary completion previews use a synthetic application path to preserve coverage of the launch action without launching anything. All previews reset their configuration from supplied preview options so a real interrupted update cannot leak its paths or state into generated review images. Structural diagnostics cover locked paths and quotas, separated recovery actions, retained locations, disabled trust authorization, pending-versus-complete behavior, committed cleanup, completion without an application path, and restart restrictions. The recovery actions live in the scrolling content rather than adding a third footer button, preserving the constrained 700 × 490 DIP layout. Actual failure details appear before the recovery area, so even a small window exposes the reason immediately.
