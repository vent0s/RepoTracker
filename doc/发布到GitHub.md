# 发布到 GitHub

公开仓库为 [vent0s/RepoTracker](https://github.com/vent0s/RepoTracker)。开发仓库与公开仓库可能处于不同提交。发布前单独核对目标分支，保留现有 remote 和 upstream。

## 本机审计

先按 [安全说明](../SECURITY.md) 安装检查工具并在本克隆启用钩子。提交身份使用公开用户名和 GitHub 设置中显示的隐私邮箱。以下命令需在项目根目录用 PowerShell 7 执行。

```powershell
node tools/privacy.mjs --worktree
node tools/privacy.mjs --staged
git diff --cached --check
git diff --cached
```

逐项检查新增文件、路径、提交说明、截图、原始日志和历史提交。使用合成数据和相对路径。真实个人目录、设备与网络标识、内部地址、对话原文、配置和凭据都不应公开。检查输出只在本机查看，发布前还需检查安装包内的文档与清单。

## 核对待推送范围

```powershell
$target = 'https://github.com/vent0s/RepoTracker.git'
$base = (git ls-remote --exit-code --heads $target refs/heads/main) -split '\s+' | Select-Object -First 1
if ($LASTEXITCODE -or $base -notmatch '^[a-f0-9]{40}$') { throw '无法确认公开分支' }
$tip = git rev-parse HEAD
git merge-base --is-ancestor $base $tip
if ($LASTEXITCODE) { throw '先核对公开版本和本地历史的差异' }
git log --oneline "$base..$tip"
git diff --stat $base $tip
node tools/privacy.mjs --range $base $tip
if ($LASTEXITCODE) { throw '禁止推送，请检查全部待发布提交' }
git push --dry-run $target "${tip}:refs/heads/main"
```

普通推送会带上目标尚未拥有的所有祖先。即使最终版本已经删除某项信息，较早的提交仍可能泄露它。若本地历史含有内部记录，请从公开分支的已核实版本单独整理可公开的改动，再复核完整范围。不要合并含私密内容的旧历史，不要强推或镜像推送。

获得发布授权、审计和预演均通过后，使用同一提交号和目标执行普通快进推送，重新读取远端确认结果。若曾泄露密钥，优先撤销或轮换。历史清理需要单独规划，也无法收回外部克隆。

## 自动检查和发行

[公开仓库 CI](https://github.com/vent0s/RepoTracker/actions/workflows/ci.yml) 使用标准 Windows 托管运行器，仅读取源码。推送到 main 和针对 main 的拉取请求会触发文本检查、锁定依赖恢复、Release 构建及非交互测试。外部贡献者的工作流需要维护者审批，审批前检查工作流和脚本的差异。

在 main 上手动运行还会验证便携包构建。工作流不上传产物、不创建 tag 或 Release。正式发布前从干净的已审计提交重新构建，核对许可证、签名状态、兼容性、版本号、源码提交、SourceDirty 和 SHA-256，另行确认发行范围。
