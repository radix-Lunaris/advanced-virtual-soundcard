# 构建产物保留规则

`artifacts/` 和 `交付/` 是本地生成目录，不随 Git 源码提交。下载的 SDK、签名私钥和本机证书同样不提交。

清理脚本保留最新版本的安装 EXE、对应 `.build.json` 与其 `packagePath` 发布源；交付目录不属于删除范围。它同时保留 `artifacts/app`（开发启动入口）、`artifacts/asio`、`artifacts/signing/private` 签名材料、配置备份，以及历史验证 JSON、日志和截图。

可再生成的旧安装包、旧版解包目录、安装器 `publish/resources` 临时文件，以及验证目录的 `extracted-payload`、`runtime-cache`、`single-file` 副本可以清理。历史记录中的旧 EXE、旧构建目录和解包载荷路径可能因此失效；验收结果与构建身份记录仍保留。

后续构建后先预览，再执行清理：

```powershell
./scripts/Clean-Artifacts.ps1
./scripts/Clean-Artifacts.ps1 -Apply
```

脚本从最新版本构建清单读取需保留的发布源，删除范围限定在项目 `artifacts` 内，不处理交付目录、已安装程序或驱动。默认只预览；不会自动定时删除。

本机最近一次删除明细和空间统计位于 `artifacts/cleanup/latest-result.json`，保留产物核对结果位于 `artifacts/cleanup/verification.json`。这些记录也不提交到 Git。
