# MiniMcp

MiniMcp 在 Windows 或 Linux 上运行。用 CLI 或本机 Blazor 管理页启动一次服务，多个对话就能通过同一个 Streamable HTTP 端点分别处理不同项目。需要在同一仓库并行修改时，可登记已有的 Git worktree，也可在本机管理页创建新分支和独立目录。

服务提供六个工具。先列出项目并建立工作会话，后续调用带上该会话的三项标识。

| 工具 | 用途 | 关键边界 |
| --- | --- | --- |
| `list_projects` | 列出已登记的项目和工作区、可用性与 Git 状态 | 不返回本机根目录路径 |
| `open_session` | 用 `project_id` 和 `workspace_id` 建立会话，返回两项 ID 和 `session_id` | 只打开已有工作区，不会切换分支 |
| `close_session` | 用 `session_id` 关闭会话，取消等待中的操作和正在运行的命令 | 等待已开始的文件安装收尾，保留磁盘修改 |
| `read_file` | 按 1 开始的包含式行号读取项目内 UTF-8 文本文件 | 仅限项目相对路径，单文件上限 256 KiB，返回正文上限 16,000 字符；拒绝符号链接与私密路径。 |
| `bash` | 启动一次非交互 Bash，用于目录列举、文本搜索、Git 查询与构建 | 默认工作目录为项目根，以启动 MiniMcp 的系统账号权限执行；超时范围 1–600 秒，结束后清理同组子进程；副作用不在补丁恢复范围内。 |
| `apply_patch` | 预览（`dry_run=true`）或应用多文件文本补丁（新增、更新、移动、删除） | 实际写入前整批预检并自动保存完整恢复记录；支持在本机管理页查看未截断反向 diff 并明确确认恢复。 |

MiniMcp 面向所有者授权的客户端：由所有者通过 CLI 或本机管理页显式启动，已认证客户端可调用上述全部工具。需要进一步限制文件或网络范围时，请使用受限系统账号、容器或虚拟机运行。详情见[安全边界与恢复范围](docs/security.md)。

## 开始使用

从 [GitHub Releases](https://github.com/Rukkhadevata123/formlight-minimcp/releases) 下载一个平台包和同一版本的 `SHA256SUMS`。**首次使用推荐自包含版**，解压即可启动 CLI 或管理页，无需安装 .NET。已安装运行时的机器可以选下载量更小的框架依赖版。

| 平台 | 自包含版 | 框架依赖版 |
| --- | --- | --- |
| [Windows x64](docs/windows.md) | `minimcp-win-x64-self-contained.zip` | `minimcp-win-x64.zip` |
| [Linux x64](docs/linux.md) | `minimcp-linux-x64-self-contained.tar.gz` | `minimcp-linux-x64.tar.gz` |

自包含版从 v2.0.1 起提供，CLI 和管理页共用 `app/` 下的运行时，更新运行时需更换整个包。框架依赖版保留 `cli/` 和 `web/`，本机需具备 `Microsoft.NETCore.App` 和 `Microsoft.AspNetCore.App` 11.0.1 或后续 11.0 补丁版。从源码构建需要 **.NET 11 SDK**。

两种包都需要另外准备外部工具。Windows 使用 [Git for Windows](https://git-scm.com/install/windows) 的 Git Bash，Linux 需要 Bash 与 `util-linux` 提供的 `/usr/bin/setsid`。项目根为 Git 工作区时，建立会话、补丁和恢复需要在服务账号的 `PATH` 中找到 `git`。Bash 搜索可用 `rg` 或 `grep`，启用受管隧道时需要 [cloudflared](https://developers.cloudflare.com/tunnel/downloads/)。

**升级前请核对配置和恢复记录。** 配置只接受 v3，旧版 `projectRoot` 请按[配置说明](docs/configuration.md)手动改写。恢复清单使用独立的格式 2，记录目录身份和 Git 状态。格式 1 的备份原样保留，无法在新版中直接恢复。详见[使用指南](docs/usage.md)。

### 1. 准备配置文件与本机凭据

在项目目录之外的私有目录（例如 Windows `%LOCALAPPDATA%\MiniMcp\` 或 Linux `~/.config/minimcp/`）创建 `settings.json`，可参考 [本机配置示例](examples/settings.local.json)：

```json
{
  "schemaVersion": 3,
  "projects": [
    { "id": "default", "workspaces": [{ "id": "main", "root": "./my-project" }] }
  ],
  "port": 8000,
  "bashPath": "",
  "authentication": {
    "mode": "Local"
  },
  "recoveryDirectory": ""
}
```

将 `root` 改为已有工作区的路径。相对路径从配置文件所在目录解析。在 Linux 默认配置目录下，可用 `../../my-project` 指向家目录中的项目。要试用下方截图里的两个项目，下载[双项目配置](examples/settings.multi.json)，将两个 `root` 分别改为自己的目录。多个项目共用同一端口和认证，详见[多项目与 worktree 示例](docs/configuration.md)。

在 `settings.json` 所在目录打开终端，生成包含 64 个十六进制字符的本机凭据文件 `local-mcp-token`：

- **Windows（PowerShell）**：

  ```powershell
  if (-not (Test-Path -LiteralPath ./local-mcp-token)) {
      $bytes = New-Object byte[] 32
      $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
      try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
      (-join ($bytes | ForEach-Object { $_.ToString('x2') })) |
          Set-Content -LiteralPath ./local-mcp-token -Encoding ascii
  }
  ```

- **Linux**：

  ```bash
  (umask 077; set -C; openssl rand -hex 32 > local-mcp-token)
  ```

Linux 要求 `local-mcp-token` 仅对当前用户可读写（`chmod 600`）。

### 2. 启动本机管理界面（推荐）

按平台指南校验并完整解压发布包，在解压目录中运行。以下示例使用自包含版。框架依赖版将管理页路径中的 `app` 换为 `web`，CLI 路径中的 `app` 换为 `cli`。

```powershell
# Windows
.\app\MiniMcp.Web.exe --config C:\path\to\settings.json --port 8765
```

```bash
# Linux
./app/MiniMcp.Web --config /path/to/settings.json --port 8765
```

从源码运行时，在仓库根目录构建。以下命令使用平台默认配置；配置保存在其他位置时，追加 `--config <配置文件的绝对路径>`。

```powershell
dotnet build MiniMcp.slnx
dotnet run --project src/MiniMcp.Web --no-build -- --port 8765
```

打开终端输出的地址 `http://127.0.0.1:8765`，输入同一终端打印的 `Management access code` 登录，然后在**概览**页点击**启动服务**。管理宿主每次启动都会生成新访问码，在该进程运行期间可以重复使用。

- 关闭所有浏览器标签页后，已启动的 MCP 服务仍继续在后台运行；重新打开管理页可继续查看同一会话与保留日志。
- 在界面中点击**停止服务**后，管理页仍可访问，可继续排查日志、修改配置或审阅历史修改记录。
- **概览**按项目和工作区列出会话、排队中的调用、执行耗时和最近结果。共用目录时可以单独取消一次调用。点击会话编号查看日志，点击补丁记录核对工作区与修改内容。
- **运行日志**按运行、项目、工作区和会话筛选。各标签页独立保留筛选条件。工具调用和受管 `cloudflared` 隧道的脱敏摘要也会在 CLI 终端显示。命令正文只在本机概览的 Bash 卡片中展示。
- 修改并保存配置不会热更新正在运行的会话，需在概览或设置页点击**重启并应用配置**生效。

### 3. 或从 CLI 直接运行

```powershell
# 校验配置、本机凭据与 Bash 路径
.\app\minimcp.exe check --config C:\path\to\settings.json
# 前台运行 MCP 服务（Ctrl+C 停止，Linux 亦支持 SIGTERM）
.\app\minimcp.exe run --config C:\path\to\settings.json
```

Linux 自包含版使用 `./app/minimcp`，框架依赖版使用 `./cli/minimcp`。从源码运行时，将可执行文件路径替换为 `dotnet run --project src/MiniMcp.Cli --no-build --`。省略 `--config` 时默认读取平台配置目录下的 `settings.json`。

### 4. 连接客户端

- **本机 `Local` 模式**：在 MCP 客户端连接 `http://127.0.0.1:8000/mcp`（端口以配置为准），传输方式为 Streamable HTTP，请求头携带 `Authorization: Bearer <local-mcp-token 内容>`。本机健康检查为 `http://127.0.0.1:8000/healthz`。
- **远程 `CloudflareAccess` 模式**：使用 Cloudflare Access、Managed OAuth 与 Tunnel 接入远程客户端（例如 ChatGPT 网页版），详见 [Cloudflare 远程接入指南](docs/cloudflare.md)。切勿将 `Local` 模式或管理端端口暴露到公网。

**升级后请刷新客户端的工具清单。** 在两个对话中分别选择项目和工作区，每个对话调用一次 `open_session`，之后沿用自己的会话标识。不同工作区可并行执行命令和写入，同一目录的写操作排队。旧客户端缺少会话参数的调用会失败。三个执行工具的业务结果位于 `structuredContent.data`，详见[会话调用示例](docs/usage.md)。

## 界面预览

以下截图来自实际运行的 Blazor 管理页，以 2 倍像素密度截取。账号和本机路径使用示例值，端口以你的配置为准。点击图片可查看原图。

**两个对话共用一个连接。** 会话 #1 正在处理 `handbook/main`，会话 #2 刚在 `notes/main` 提交补丁。点击会话编号可查看各自的日志。

[![概览中两个项目各自的会话、分支和最近结果](docs/images/overview.png)](docs/images/overview.png)

**从提交追到原工作区。** 在补丁结果旁点“查看记录”，核对目录、分支和完整反向差异，再决定是否恢复。

[![notes 工作区内 preferences.json 的反向预览与恢复入口](docs/images/recovery.png)](docs/images/recovery.png)

<details>
<summary>展开查看同目录排队、取消结果、双项目设置、Git worktree 与深色概览</summary>

会话 #2 执行检查时，另一个共用目录的会话 #3 正在等待。点会话 #3 旁的“取消调用”只会撤掉这一项。

[![notes 的两个会话共用目录，分别显示运行中和等待执行](docs/images/overview-bash.png)](docs/images/overview-bash.png)

筛选到 `notes/main` 后，可以看到一个命令已取消，另一个命令正常退出。勾选预演与提交两条记录即可复制摘要。

[![运行日志中选中的补丁记录、已取消的调用和退出码 0](docs/images/logs.png)](docs/images/logs.png)

[![设置页中 notes 和 handbook 的目录与分支校验结果](docs/images/settings.png)](docs/images/settings.png)

在**设置 → 管理 Git worktree** 预览起点提交、分支和目标目录，确认后创建并登记。重启服务后可在另一个对话中打开 `notes/docs`。工作完成后可查看差异并保留目录，或按[清理条件](docs/usage.md)移除由管理页创建的工作区。

[![从 notes/main 创建 task/docs 分支并将新目录登记为 notes/docs](docs/images/worktrees.png)](docs/images/worktrees.png)

[![深色主题下的双项目概览](docs/images/overview-dark.png)](docs/images/overview-dark.png)

</details>

## 文档导航

可以在[文档站](https://yoimiyalove.top/formlight-minimcp/)按关键词搜索安装、配置和排错指南。

- [配置说明](docs/configuration.md)：v3 `settings.json` 完整字段、平台默认路径、`local-mcp-token` 与依赖校验。
- [使用指南](docs/usage.md)：CLI 与 Blazor 管理页日常操作、`read_file` / `bash` / `apply_patch` 工具参数及恢复流程。
- [Cloudflare 远程接入](docs/cloudflare.md)：Access 应用、Managed OAuth、受管 Tunnel 与 ChatGPT 网页版连接步骤。
- [安全边界与恢复范围](docs/security.md)：可信执行模型、认证与管理端隔离、文件工具约束与补丁恢复上限。
- [Windows 运行](docs/windows.md) · [Linux 运行与 systemd](docs/linux.md)：发布包部署、源码构建、依赖安装与后台自启动。
- [排错指南](docs/troubleshooting.md)：配置校验、本机凭据、端口占用与残留资源清理、Cloudflare 网关及恢复冲突排查。

## 构建与检查

在仓库根目录使用 .NET 11 SDK 构建并运行跨平台协议与运行时检查：

```powershell
dotnet restore MiniMcp.slnx
dotnet build MiniMcp.slnx --no-restore
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build
```

静态分析与风格检查：

```powershell
dotnet build MiniMcp.slnx --no-restore --no-incremental -p:AnalysisModeStyle=Recommended
dotnet format style MiniMcp.slnx --no-restore --verify-no-changes --severity warn
```

各组检查的覆盖范围、Windows Chrome 浏览器验收命令和 GitHub Release 发布步骤见[测试清单](tests/README.md)。

## 实现参考与许可证

补丁引擎与进程清理采用 C# 实现：补丁格式参考 [OpenAI Codex apply-patch 解析器](https://github.com/openai/codex/blob/main/codex-rs/apply-patch/src/parser.rs)（Apache-2.0）；一次性 Bash 的接口设计参考 [DeepSeek Harness tool-bash](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/shell/tool-bash/README.md)（MIT）；进程组清理使用 Linux [`setsid`](https://man7.org/linux/man-pages/man1/setsid.1.html) 与 Windows [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)。

本项目采用 [MIT 许可证](LICENSE)。
