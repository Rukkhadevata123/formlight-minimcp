# Windows 运行

## 1. 环境准备

- **运行发布包**：Windows x64 + **ASP.NET Core Runtime 11.0.1 或后续 11.0 补丁版**（包含 `Microsoft.AspNetCore.App` 与 `Microsoft.NETCore.App`）。
- **从源码构建**：Windows x64 + **.NET 11 SDK**。
- **Bash 依赖**：安装 [Git for Windows](https://git-scm.com/install/windows)（MiniMcp 自动查找含 `msys-2.0.dll` 的 `usr\bin\bash.exe`，也可在 `settings.json` 中显式填写 `bashPath`）。
- 项目根为 Git 工作区时，建立会话、补丁和恢复还需要在启动 MiniMcp 的账号的 `PATH` 中找到 `git.exe`。仅配置 `bashPath` 不会改变服务的 `PATH`。
- **可选程序**：若希望在 `bash` 工具中使用搜索或版本控制，可安装 [ripgrep](https://github.com/BurntSushi/ripgrep/releases) 并确保 `rg` 与 `git` 在 `PATH` 中；启用受管隧道时需要 [cloudflared](https://developers.cloudflare.com/tunnel/downloads/)。

可通过以下命令确认本机依赖：

```powershell
dotnet --list-runtimes
git --version
```

## 2. 安装与运行

### 方式 A：使用 GitHub Release 发布包（推荐）

从 Releases 下载 `minimcp-win-x64.zip` 与 `SHA256SUMS`，核对哈希后解压到固定目录（例如 `C:\MiniMcp`），保留完整的 `cli\`、`web\` 目录结构与 `LICENSE`：

```powershell
Get-FileHash .\minimcp-win-x64.zip -Algorithm SHA256
Expand-Archive .\minimcp-win-x64.zip -DestinationPath C:\MiniMcp
```

1. 在 `%LOCALAPPDATA%\MiniMcp\` 创建 v3 `settings.json`。将 `projects[].workspaces[].root` 指向已有项目；若沿用示例中的 `./my-project`，先在配置目录下创建 `my-project`。在同目录生成 `local-mcp-token`。参见[配置说明](configuration.md)与[本机配置示例](../examples/settings.local.json)。

   ```powershell
   $cfgDir = Join-Path $env:LOCALAPPDATA 'MiniMcp'
   New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
   $tokenFile = Join-Path $cfgDir 'local-mcp-token'
   if (-not (Test-Path -LiteralPath $tokenFile)) {
       $bytes = New-Object byte[] 32
       $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
       try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
       (-join ($bytes | ForEach-Object { $_.ToString('x2') })) |
           Set-Content -LiteralPath $tokenFile -Encoding ascii
   }
   ```

2. 先用 CLI 校验配置：

   ```powershell
   C:\MiniMcp\cli\minimcp.exe check
   ```

3. 启动浏览器管理页（推荐）或直接以 CLI 前台运行：

   ```powershell
   # 启动浏览器管理页（默认端口 8765，可按需修改 --port）
   C:\MiniMcp\web\MiniMcp.Web.exe --port 8765

   # 或直接前台运行 CLI（按 Ctrl+C 停止）
   C:\MiniMcp\cli\minimcp.exe run
   ```

   如果配置文件不在 `%LOCALAPPDATA%\MiniMcp\settings.json`，在命令后追加 `--config C:\path\to\settings.json`。

### 方式 B：从源码构建与发布

在仓库根目录执行：

```powershell
dotnet restore MiniMcp.slnx
dotnet build MiniMcp.slnx --no-restore

# 运行浏览器管理页
dotnet run --project src/MiniMcp.Web --no-build -- --config C:\path\to\settings.json --port 8765

# 或运行 CLI
dotnet run --project src/MiniMcp.Cli --no-build -- check --config C:\path\to\settings.json
dotnet run --project src/MiniMcp.Cli --no-build -- run --config C:\path\to\settings.json
```

可用以下命令生成依赖本机 ASP.NET Core Runtime 的发布目录。

```powershell
dotnet build MiniMcp.slnx -c Release --no-restore
dotnet publish src/MiniMcp.Cli -c Release --no-build --no-restore --no-self-contained -o C:\MiniMcp\cli
dotnet publish src/MiniMcp.Web -c Release --no-build --no-restore --no-self-contained -o C:\MiniMcp\web
```

发布目录内包含 Blazor 静态样式与脚本，移动或复制时请保留整个目录。

## 3. 登录后后台运行（任务计划程序）

如需在登录 Windows 后自动运行本机 MCP 服务，建议先在前台用 `minimcp.exe check` 与 `minimcp.exe run` 验证配置与端口，再用**任务计划程序**创建基本任务：

- **触发器**：当前用户登录时。
- **操作**：启动程序 `C:\MiniMcp\cli\minimcp.exe`。
- **参数**：`run --config "C:\Users\你的用户名\AppData\Local\MiniMcp\settings.json"`（若使用默认位置可仅填 `run`）。
- **起始位置**：`C:\MiniMcp\cli`。
- **安全选项**：选择实际拥有配置文件、凭据与项目权限的系统用户；切勿在命令行参数中写入任何 token。

启用受管隧道时，由 MiniMcp 自动管理 `cloudflared` 子进程生命周期，无需单独为隧道创建计划任务。停止或禁用自启动均通过任务计划程序操作。

## 4. 校验与浏览器验收

在仓库根目录运行全部协议与运行时检查，以及默认的 Windows Chrome 浏览器验收场景（需要 PowerShell 7 `pwsh` 与 Google Chrome）。

```powershell
dotnet build MiniMcp.slnx
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build
pwsh -NoProfile -File ./tests/browser-check.ps1
```

更多测试组和浏览器场景参数见[测试清单](../tests/README.md)；常见端口冲突、Git Bash 查找或认证问题见[排错指南](troubleshooting.md)。
