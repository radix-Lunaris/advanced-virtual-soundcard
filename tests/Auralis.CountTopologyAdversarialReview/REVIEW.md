# 安装数量同步独立审查

2026-12-30。只读审查生产 `InstalledChannelTopology.cs`、`ProfileStore.cs`、`MainWindow.Smoke.cs`；新增测试没有修改生产代码、用户配置、音频设备或安装记录。

结论：未发现阻塞项。独立 source-linked 项目执行 **100 个对抗场景、3,115 个断言，0 失败**，不引用其他项目，因此没有恢复或构建共享 obj。

覆盖：

- 原输入/输出各 1–10 的全部 100 种组合补齐至 10×10。
- 已占用的下一条默认 ID 与其 `-2` 后缀、已有高位 A/B 混合地址均无冲突；旧 ID 与地址不重编号。
- 原有输入、输出、开启的处理器/保护、稀疏路由及 ChannelMap 保持一致；宏和网络的稳定 ID 引用有效。
- 所有新增交叉路由均关闭；新增输入没有辅助发送，新增输出没有物理设备绑定和辅助返回；新增处理器开关关闭。
- 扩展不修改原对象；DSP 深复制无引用别名；重复补齐幂等。
- 旧版隐式 A 地址保持位置；超出 1–10、缩小已保存拓扑和已有重复地址均明确拒绝。
- 使用临时场景/安装记录验证生产 startup 和 import 两个路径均补齐且源场景文件 SHA-256 不变。

入口审查：普通启动通过 `LoadOrDefault`，文件导入、场景库及宏 Recall 共用 `ProfileStore.Import`。Smoke 的固定三通道场景使用显式配额重载，避免被主机安装规模改变。

边界：辅助效果 ID 依当前验证器固定为 `fx-1` / `fx-2`；本次只验证其自定义参数与开启状态，不声称支持任意效果 ID。此次没有显示真实窗口、启动引擎、访问真实用户 profile 或执行 Windows PnP 操作。

运行：

```powershell
./tools/dotnet/dotnet.exe run --project tests/Auralis.CountTopologyAdversarialReview/Auralis.CountTopologyAdversarialReview.csproj -c Release
```

证据：`artifacts/count-topology-adversarial-review/verification.json`，含本次生产源码 SHA-256；日志 `artifacts/count-topology-adversarial-review.log`。
