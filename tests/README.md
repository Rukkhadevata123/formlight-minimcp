# 测试清单

在仓库根目录使用 .NET 11 SDK 构建并运行跨平台检查。Windows 需要 Git for Windows；Linux 需要 Bash、Git 与 `util-linux` 提供的 `/usr/bin/setsid`；Bash 搜索用例调用 `PATH` 中的 `rg` 或 `grep`。

## 协议与运行时检查

```powershell
dotnet restore MiniMcp.slnx
dotnet build MiniMcp.slnx --no-restore
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build
```

可在末尾追加 `-- --filter <组名>` 单独运行某一组，例如：

```powershell
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build -- --filter patch_faults
```

所有检查都使用独立的临时目录，按需创建项目、v3 配置、凭据与恢复目录，不接触用户的 MiniMcp 配置。`read_file`、`mcp_sessions`、`bash`、`apply_patch`、`access`、`tunnel` 和 `management` 使用官方 MCP SDK 客户端通过真实 HTTP 往返验证，协商协议版本为 `2026-07-28`。

`sessions`、`execution`、`workspace_patches`、`ownership`、`mcp_sessions` 和 `worktrees` 需要能从 `PATH` 调用 Git。各组独立创建临时仓库、两个关联 worktree 和一个普通目录。`mcp_sessions` 将清单写入实际的 v3 配置，重新加载后使用两个 SDK 客户端访问同一端点。

单独运行 `--filter execution` 可重放 `ExecutionScript.cs` 中读取断言、选择预设命令的场景。`ExecutionChecks.cs` 用标记文件控制两个 worktree 的完成顺序。`--filter workspace_patches` 重放读取、预演、提交、运行测试和核对记录的流程。`WorkspacePatchChecks.cs` 另从本机宿主确认反向补丁，核对两边的 Git 状态、文件字节和备份。测试无需模型、HTTP 服务或隧道。

```powershell
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build -- --filter workspace_patches
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build -- --filter ownership
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build -- --filter mcp_sessions
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build -- --filter worktrees
```

`ownership` 启动独立测试宿主，两端对同一目录使用不同配置和恢复目录。可写的 `ExecutionRuntime` 从启动到收尾持续持有写入权，显式只读实例不申请写入权。测试通过管道控制停服和强制退出时机，检查临时子进程的 PID、标记文件以及中断的恢复记录。离线恢复在确认时申请写入权。

`mcp_sessions` 分别通过本机 Bearer 和本地签名的 Access JWT 访问同一个实例内的多个工作区。测试复用生产的 MCP 注册和认证路径，重放 `ExecutionScript.cs` 的输入，对照进程内执行结果，检查断开重连、会话关闭、日志脱敏和停服。无需公网连接。

| `--filter` | 覆盖范围 |
| --- | --- |
| `read_file` | 真实 HTTP 本机 Bearer 认证、Host 与 Origin 校验、六工具发现、指定行范围读取及工具错误后的继续调用 |
| `mcp_sessions` | 跨项目和双 worktree 同端点并行、参数清单、身份及对话错配、旧调用拒绝、C# 与 SDK 结果对照、双客户端并发、换客户端续用和同名工作区换目录后重启失效 |
| `sessions` | 两个 worktree 和一个普通目录的四会话并发读取，项目、工作区、身份与对话校验，容量、空闲过期、取消、关闭与重启隔离 |
| `execution` | 只读权限、同名工具乱序完成、跨工作区并行与同目录排队、按调用取消、目录替换与 Git 分支或 detached HEAD 变化、启动失败、非零退出、双流截断、超时和进程清理 |
| `workspace_patches` | Bash 与补丁分别授权、同目录排队取消、双 worktree 修改同一行与单侧恢复、工作区归属与旧记录拒绝、安装前后取消、清单更新失败、回滚冲突、观察者异常与停服收尾 |
| `ownership` | 跨进程写入互斥、只读接入、离线确认、目录改名、双 worktree 并行、启动失败回滚、停服收尾、强制退出后检查子进程与未决记录、重新取得写入权 |
| `bash` | Git 与文本搜索、工作目录校验、双流截断、超时、客户端取消、停服及子进程组 / Job Object 清理 |
| `configuration` | v3 路径与凭据边界、ID 和目录冲突、Git 归属与无效 worktree、旧格式拒绝、修订冲突、不同端口下的写入互斥 |
| `apply_patch` | SDK 补丁预演与提交、UTF-8 BOM / 行尾 / Linux 权限字节核对、移动与删除，以及恢复前文件或备份变化检测 |
| `patch_faults` | 备份与安装中断、回滚、最终清单替换前后故障；恢复目录链接（junction / symlink）、槽位与字节配额保护 |
| `access` | 本地签名的 Cloudflare Access JWT 断言、JWKS 公钥校验、错误凭据拒绝与管理路由隔离 |
| `tunnel` | 受管隧道进程的独立启停、大输出、意外退出、手动重试及停服清理，核对两条输出管道的诊断级别、去重、脱敏及运行 ID，验证隧道故障不影响本机 MCP 监听器 |
| `management` | 管理宿主的启动取消、残留资源清理、过期 `RunId` 防误操作及 100 条日志缓存保留顺序。用 SDK 客户端核对会话快照、身份拒绝、排队和运行中取消、重启后旧调用拒绝、补丁记录关联及导出脱敏 |
| `settings_recovery` | 切换配置文件、按已显示修订重启生效、停服维护会话共享与外部修订失效处理 |
| `worktrees` | 临时仓库中核对 Git 起点、分支与路径冲突、登记时的外部修改、重启生效、写入占用、目录替换、凭据丢失、已暂存与未跟踪修改、被忽略文件、特殊索引、Git 锁和移除后分支保留 |

### 测试入口与文件位置

所有组仍通过 `Program.cs` 分发。下面列出本轮拆出的代码，组名、命令和原有断言都保留。

| 原位置 | 当前位置 | 可单独核对的场景 |
| --- | --- | --- |
| `Program.cs` 中的临时目录、配置与凭据 | `ProtocolFixture.cs` | `configuration`、`management`、`settings_recovery` |
| `Program.cs` 中的 HTTP 请求、健康检查和认证 | `Check.cs`、`LocalToolChecks.cs` | `read_file`、`apply_patch`、`bash`。由 Kestrel 直接分配空闲端口 |
| `Program.cs` 中的文本读取和宿主停服 | `ReadFileChecks.cs`、`BashChecks.cs` | `read_file` 核对 Unicode 和行尾，`bash` 核对停止时的进程清理 |
| `browser-check.ps1` 中的宿主、端口、Chrome 和 MCP 请求 | `browser-harness.ps1` | Windows 全部浏览器场景共用，仍由入口清理临时目录和进程 |
| `browser-check.ps1` 中的概览、设置与恢复 | `browser-overview.ps1`、`browser-settings.ps1` | 默认场景与 `-SettingsRecovery`。多会话仍在 `browser-sessions.ps1` |

`apply_patch` 等待运行时报告补丁已进入 `Queued` 再取消，避免把客户端仍在发送的请求当成已经排队的工作。`bash` 的延迟写入检查保留观察窗口，用于捕捉本应退出的子进程。Linux 另核对文件权限与进程组，Windows 核对 Job Object 和目录联接。

## 静态分析与风格检查

```powershell
dotnet build MiniMcp.slnx --no-restore --no-incremental -p:AnalysisModeStyle=Recommended
dotnet format style MiniMcp.slnx --no-restore --verify-no-changes --severity warn
```

## Windows 浏览器验收

安装 PowerShell 7（`pwsh`）与 Google Chrome 后，在完成上述构建的仓库根目录运行七个端到端浏览器场景。如果 Chrome 不在默认路径，可在任一命令末尾追加 `-ChromePath 'D:\Apps\Chrome\chrome.exe'`。

```powershell
pwsh -NoProfile -File ./tests/browser-check.ps1
pwsh -NoProfile -File ./tests/browser-check.ps1 -ManagedTunnel
pwsh -NoProfile -File ./tests/browser-check.ps1 -PortConflict
pwsh -NoProfile -File ./tests/browser-check.ps1 -CleanupFault
pwsh -NoProfile -File ./tests/browser-check.ps1 -SettingsRecovery
pwsh -NoProfile -File ./tests/browser-check.ps1 -WorkspaceSessions
pwsh -NoProfile -File ./tests/browser-check.ps1 -Worktrees
```

| 场景参数 | 验证内容 |
| --- | --- |
| （默认） | 双标签页同步 `RunId`，关闭管理页后仍可读文件，重开后保留日志。验证 Bash 排队、计时、命令默认展开、手动收起随调用阶段保留、标签页独立和日志脱敏。另验收主题在侧栏导航和刷新后保留并跨标签页同步，以及防伪 Cookie 在不同端口和宿主重启时的行为 |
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

`CI and Release` 在 Windows 和 Linux 上分别构建框架依赖版与自包含版。两种包都要解压后运行 CLI 和管理页。Linux 检查登录页及其 CSS、JS，Windows 对两种包各跑一次默认浏览器场景，其余场景沿用框架依赖版或专用测试宿主。

自包含版的两个入口共用 `app/`。打包脚本先独立发布两个程序，再用两份 SHA-256 清单逐项核对合并结果。同名文件内容不同会使打包失败。复测命令见 [Windows 运行](../docs/windows.md)和 [Linux 运行与 systemd](../docs/linux.md)。

1. 在 `Directory.Build.props` 设置 `VersionPrefix`。将审阅过的改动提交到 `main` 并推送。分支构建和手动运行工作流只生成可下载的 Actions 产物。
2. 在 [Actions](https://github.com/Rukkhadevata123/formlight-minimcp/actions) 确认目标提交的两个平台都通过。如果本次更新了文档，也核对 `Deploy Docs`。在本地核对 `git rev-parse HEAD` 与已通过的提交一致。
3. 给该提交创建并单独推送新标签。下例用于首次发布 2.0.1，以后随版本号替换，保留已发布的标签。

   ```powershell
   git tag -a v2.0.1 -m "MiniMcp 2.0.1" HEAD
   git push origin refs/tags/v2.0.1
   ```

4. 标签推送会重新运行 CI。两个平台通过后，工作流使用本次验证过的归档创建 [GitHub Release](https://github.com/Rukkhadevata123/formlight-minimcp/releases)。核对两份 ZIP、两份 tar.gz 和一份含四行的 `SHA256SUMS`。带连字符的标签（如 `v2.0.1-rc.1`）会标记为预发布。

## 重新拍摄管理页截图

在 Windows 上完成 Release 构建后，选择一个尚不存在的输出目录。可追加上文的 `-PublishedWebPath`，直接拍摄解压包中的 Web 程序。

```powershell
pwsh -NoProfile -File ./tests/browser-check.ps1 -Configuration Release -ScreenshotDirectory ./artifacts/docs-shots
```

`browser-screenshots.ps1` 使用[双项目示例](../examples/settings.multi.json)、临时仓库、随机端口和一次性凭据。它通过 MCP 实际读取文件、预演和提交补丁，发起两次 Bash 调用并从概览取消排队的一次。Chrome 按 1366 像素宽和 2 倍像素密度拍摄浅色与深色概览、排队状态、日志筛选、设置、Git worktree 创建和恢复预览。截图前将页面中的本机账号和临时路径替换为示例值，检查敏感内容和布局溢出。检查生成的七张 PNG 后再更新 `docs/images/`，最后用 Folio 的 `--strict-links` 构建文档站。
