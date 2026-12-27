# MiniMcp 测试与发布

先按[源码构建指南](architecture.md)准备同级 Execution 仓库。在 MiniMcp 根目录运行。Windows 使用 Git for Windows，Linux 需要 Bash、Git 与 `/usr/bin/setsid`。只有 Bash 搜索用例会调用 `rg` 或 `grep`。测试使用临时工作区、凭据与恢复目录，无需日用服务或公网隧道。

## 协议与管理端

```sh
dotnet restore MiniMcp.slnx
dotnet build MiniMcp.slnx -c Release --no-restore --no-incremental -p:AnalysisModeStyle=Recommended -warnaserror
dotnet format style MiniMcp.slnx --no-restore --verify-no-changes --severity warn
dotnet run --project tests/MiniMcp.ProtocolChecks -c Release --no-build
```

[程序入口](../tests/MiniMcp.ProtocolChecks/Program.cs) 默认执行下表十组检查。单独验证同一端点上的多个会话，可以执行以下命令。

```sh
dotnet run --project tests/MiniMcp.ProtocolChecks -c Release --no-build -- --filter mcp_sessions
```

| `--filter` | 覆盖范围 |
| --- | --- |
| `read_file` | 真实 HTTP 本机 Bearer 认证、Host 与 Origin 校验、十一个工具的发现、指定行范围读取、图片读取及工具错误后的继续调用 |
| `mcp_sessions` | 跨项目和双 worktree 同端点并行、参数清单、项目技能的按需读取与目录刷新、身份及对话错配、旧调用拒绝、C# 与 SDK 查找文件和搜索文本的结果对照、按命中行预览、双客户端并发、换客户端续用和同名工作区换目录后重启失效 |
| `bash` | Git 与文本搜索、工作目录校验、双流截断、超时、客户端取消、停服及子进程组 / Job Object 清理 |
| `configuration` | v3 路径与凭据边界、ID 和目录冲突、Git 归属与无效 worktree、旧格式拒绝、修订冲突、不同端口下的写入互斥 |
| `apply_patch` | SDK 预演、跨会话误用、删除前外部改动导致整批冲突且无记录、重新预演后提交、BOM 和行尾、Linux 权限、移动、删除与恢复前文件或备份变化检测 |
| `access` | 本地签名的 Cloudflare Access JWT 断言、JWKS 公钥校验、错误凭据拒绝与管理路由隔离 |
| `tunnel` | 受管隧道进程的独立启停、大输出、意外退出、手动重试及停服清理，核对两条输出管道的诊断级别、去重、脱敏及运行 ID，验证隧道故障不影响本机 MCP 监听器 |
| `management` | 管理宿主的启动取消、残留资源清理、过期 `RunId` 防误操作及 100 条日志缓存保留顺序。用 SDK 客户端核对会话快照、身份拒绝、排队和运行中取消、重启后旧调用拒绝、补丁记录关联及导出脱敏 |
| `settings_recovery` | 切换配置文件、按已显示修订重启生效、停服维护会话共享与外部修订失效处理 |
| `worktrees` | 临时仓库中核对 Git 起点、分支与路径冲突、登记时的外部修改、重启生效、写入占用、目录替换、凭据丢失、已暂存与未跟踪修改、被忽略文件、特殊索引、Git 锁和移除后分支保留 |

[会话用例](../tests/MiniMcp.ProtocolChecks/McpWorkspaceChecks.cs) 用两个 SDK 客户端验证同名文件、不同工作区的路由和断开后重新连接。与之对应的[执行库测试](https://github.com/Rukkhadevata123/formlight-execution/blob/main/docs/testing.md)覆盖 `sessions`、`execution`、`workspace_patches`、`ownership` 和 `patch_faults`。要重放最终清单故障，请在同级 Execution 仓库运行它自己的检查程序。

## 对照已发布版本

在 Linux Bash 或 Windows Git Bash 中运行。首次需要下载 [v2.0.1](https://github.com/Rukkhadevata123/formlight-minimcp/releases/tag/v2.0.1) 的框架依赖包。[脚本](../eng/check-previous.sh) 校验 SHA-256 并解压 CLI，也可以直接指定已解压的 DLL。

```sh
bash eng/check-previous.sh
# 已有对应发布包时使用下面一行代替
dotnet run --project tests/MiniMcp.ProtocolChecks -c Release --no-build -- --previous-cli /path/to/cli/minimcp.dll
```

[跨版本检查](../tests/MiniMcp.ProtocolChecks/ReleaseChecks.cs) 验证两端都无法接管对方占用的目录，并核对旧版写出的记录能否由当前实现读取、预览和恢复。

## Windows 浏览器验收

安装 PowerShell 7（`pwsh`）与 Google Chrome 后，在完成上述构建的仓库根目录运行七个端到端浏览器场景。如果 Chrome 不在默认路径，可在任一命令末尾追加 `-ChromePath 'D:\Apps\Chrome\chrome.exe'`。

```powershell
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -ManagedTunnel
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -PortConflict
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -CleanupFault
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -SettingsRecovery
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -WorkspaceSessions
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -Worktrees
```

| 场景参数 | 验证内容 |
| --- | --- |
| （默认） | 双标签页同步 `RunId`，关闭管理页后仍可读文件，重开后保留日志。查找新写入的文件、搜索正文并检查日志脱敏。验证 Bash 排队、计时、命令默认展开、手动收起随调用阶段保留和标签页独立。另验收主题在侧栏导航和刷新后保留并跨标签页同步，以及防伪 Cookie 在不同端口和宿主重启时的行为 |
| `-ManagedTunnel` | 双标签页验证受管隧道的独立启停与故障重试，按同一 `RunId` 查看警告和错误，检查导出日志保留连接摘要并省略原文 |
| `-PortConflict` | 真实占用端口触发启动失败，经故障详情按 `RunId` 查看日志并返回概览重试恢复 |
| `-CleanupFault` | 注入首次清理失败，验证“清理未完成”状态、按 `RunId` 排障及执行残留资源清理后再启动 |
| `-SettingsRecovery` | 验证项目和工作区增删、分支展示、双标签页修订冲突、离页保护、配置下载、待重启差异、切换恢复对象、重启使旧会话失效，以及 360px 窄屏下的完整反向 diff 阅读与显式确认恢复 |
| `-WorkspaceSessions` | 两个项目、两个 Git worktree 和四个会话。验证共用目录、分支变更、双标签页重连、取消排队补丁和运行中 Bash、不同日志筛选与脱敏导出、跳转到指定工作区的补丁记录及 360px 布局 |
| `-Worktrees` | 从设置页预览、取消并确认创建，重启后从新工作区执行 Bash。检查停服前限制、拒绝移除用户创建的目录、预览后新增文件、360px 布局、移除成功后保留分支 |

验收 Release 发布包（除 `-CleanupFault` 使用专用测试宿主外）时，可传入 `-Configuration Release` 与解压后的 `-PublishedWebPath`：

```powershell
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -PublishedWebPath .\artifacts\unpacked\web\MiniMcp.Web.exe -SettingsRecovery
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -PublishedWebPath .\artifacts\unpacked-sc\app\MiniMcp.Web.exe
```

## 发布包验收与 GitHub Release

[CI](../.github/workflows/ci.yml) 在 Windows 和 Linux 上分别构建框架依赖版与自包含版。两种包都要解压后运行 CLI 和管理页。Linux 检查登录页及其 CSS、JS 和 SVG 图标，Windows 对两种包各跑一次默认浏览器场景，其余场景沿用框架依赖版或专用测试宿主。

自包含版的两个入口共用 `app/`。打包脚本先独立发布两个程序，再用两份 SHA-256 清单逐项核对合并结果。同名文件内容不同会使打包失败。复测命令见 [Windows 运行](windows.md)和 [Linux 运行与 systemd](linux.md)。

1. 在 [Directory.Build.props](../Directory.Build.props) 设置新版本的 `VersionPrefix`。确认 [CI](../.github/workflows/ci.yml) 固定的执行库提交在远端可用。分支构建和手动运行只上传 Actions 产物。
2. 在 [Actions](https://github.com/Rukkhadevata123/formlight-minimcp/actions) 确认同一提交的两个平台都通过。本地用 `git rev-parse HEAD` 核对提交。检查文档中的命令、链接、截图及三份配置示例。
3. 获准发布后给该提交打新标签并单独推送。以下示例使用 PowerShell，从项目读取正式版本号。已发布的标签不可重复使用。

   ```powershell
   $version = ([xml](Get-Content -Raw ./Directory.Build.props)).Project.PropertyGroup.VersionPrefix
   git tag -a "v$version" -m "MiniMcp $version" HEAD
   if ($LASTEXITCODE -eq 0) { git push origin "refs/tags/v$version" }
   ```

4. 标签推送会触发 [Release](../.github/workflows/release.yml) 工作流，校验版本号并直接复用该提交已通过 CI 的双平台产物创建 [GitHub Release](https://github.com/Rukkhadevata123/formlight-minimcp/releases)，无需重复构建和测试。核对两份 ZIP、两份 tar.gz 和含四行的 `SHA256SUMS`。带连字符的标签会标记为预发布。

## 重新拍摄管理页截图

在 Windows 上完成 Release 构建后，选择一个尚不存在的输出目录。可追加上文的 `-PublishedWebPath`，直接拍摄解压包中的 Web 程序。

```powershell
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -ScreenshotDirectory ./artifacts/docs-shots
```

`browser-screenshots.ps1` 使用[双项目示例](../examples/settings.multi.json)、临时仓库、随机端口和一次性凭据。它通过 MCP 实际读取项目技能、查找配置文件、定位并读取语言选项、预演和提交补丁，发起两次 Bash 调用并从概览取消排队的一次。Chrome 按 1366 像素宽和 2 倍像素密度拍摄浅色与深色概览、排队状态、日志筛选、设置、Git worktree 创建和恢复预览。截图前将页面中的本机账号和临时路径替换为示例值，检查敏感内容和布局溢出。检查生成的七张 PNG 后再更新 `docs/images/`。图片索引见[管理页截图](screenshots.md)。
