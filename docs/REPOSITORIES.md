# 仓库、贡献历史与双推

组织 [radix-Lunaris/Auralis](https://github.com/radix-Lunaris/Auralis) 为主仓库，个人 [Lunaris617/Auralis](https://github.com/Lunaris617/Auralis) 为备份。公共源码、main、版本标签和发行版在两边保持一致。只同步项目发布范围，不镜像各仓库的 PR、Issue、Actions 运行或本地临时分支。

## 本机 Git 配置

当前工作副本已配置 origin（组织）、backup（个人）、publish（两个 push URL），并将默认推送远端设为 publish。新克隆需要执行等价配置：

```powershell
git remote set-url origin https://github.com/radix-Lunaris/Auralis.git
git remote add backup https://github.com/Lunaris617/Auralis.git
git remote add publish https://github.com/radix-Lunaris/Auralis.git
git remote set-url --add --push publish https://github.com/radix-Lunaris/Auralis.git
git remote set-url --add --push publish https://github.com/Lunaris617/Auralis.git
git config remote.pushDefault publish
git branch --set-upstream-to=origin/main main
git fetch origin
git fetch backup
```

远端名称已存在时先检查，再修改；不要直接重复添加 push URL。首次克隆默认只获取 origin，Git 配置不会随源码自动传到其他机器。

## 每次交付

1. 获取并比较两个 main；保留其他开发者的新提交与原作者信息。只快进，不用强推解决普通分歧。
2. 验证并提交公共源码，检查本次提交及其祖先均无本地专用附件、私人配置或签名材料。
3. 推送同一个 main 和发布标签到 publish，分别用 ls-remote 核对两边 ref SHA。每个服务器的 atomic push 无法让两个服务器成为一个事务；任一边失败须补齐。
4. Git 推送不包含 GitHub Release。两边创建相同 tag、标题、说明和 draft/prerelease 状态的 Release，上传同一份已验证标准包、SHA256、GPL 对应源码 ZIP 和源码 SHA256。保留同一标签对应的已有资产，修改前先比较哈希；不要覆盖不一致的附件。
5. 将当前版本设为两边 Latest。核对两边 Release 文件名、长度、SHA256 及标签指向，再向用户交付。

```powershell
git push --atomic publish main 'refs/tags/vX.Y.Z'
git ls-remote origin refs/heads/main 'refs/tags/vX.Y.Z*'
git ls-remote backup refs/heads/main 'refs/tags/vX.Y.Z*'
```

安装 EXE 不提交到 Git；只将标准包作为 Release 附件。私人定制包继续留本机，不上传。Release 附件不上传含本机路径的原始 build.json。公共包必须先按开发基线隔离私人配置，不得直接从本机已恢复的私人配置重新构建标准包。

## 历史对齐记录

2027-01-02 对齐了两个原本不相连的历史，保留组织贡献者 radix-angelicae 的原作者信息。Initial commit（252678a）与原始源码导入（e95727a）原 SHA 保留。两条后续提交因移除历史中的本地附件目录而变更 SHA，原作者、邮箱、时间和提交说明保留，并带 Original-Commit 追溯行。合并以已经验证的 2.0.0 产品源码为准，没有把旧代码覆盖回当前版本。旧版本发布标签保留原指向。

组织 main 的这一次覆盖按用户明确指示使用 force-with-lease 并核对旧 SHA；以后不沿用该授权。GitHub 的 Contributors 列表可能延迟刷新，以 main 可达的实际作者提交及 GitHub 账户关联为准。

本次对齐前两边均没有 GitHub Release，因此发布当前 2.0.0；旧 1.2.0、1.3.0、1.3.1 以已有标签保存源码，不为已清理的旧安装包虚构发行附件。