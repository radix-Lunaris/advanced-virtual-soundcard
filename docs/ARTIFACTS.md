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


## 多份当前导出与历史归档

同版本可能同时存在标准包和本地工具生成的私人包。执行清理脚本前读取所有保留的导出清单，逐一保护其 packagePath、对应源码及尚在运行的构建；现有脚本只根据标准包确定一个发布源，不能据此删除其他当前导出。私人包不上传公共 GitHub。

旧公开源码按两个 GitHub 仓库的版本标签保留。旧安装 EXE、运行时副本、重复 SDK 和可重建缓存不需要整包本地备份；私人配置、附件、签名身份、未提交源码和必要小型对应源码仍需留本机。2027-01-02 已按用户要求精简工作区外历史资料，原 archive-manifest.json 是清理前清单，不代表其旧安装包仍存在；以后以工作区交接文档及本地 cleanup 报告为准。
