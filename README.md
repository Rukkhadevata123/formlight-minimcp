# formlight-minimcp

MiniMcp 提供 CLI 和 Blazor 本机管理页。通过本机 Bearer 认证的 MCP 客户端可以用 `read_file` 分行读取项目文件，也可以用 `bash` 搜索、查询 Git 或运行构建。Bash 使用启动 MiniMcp 的系统账号，拥有该账号的文件、程序和网络访问权限。

## 构建与验收

在仓库根目录用 .NET 11 SDK 执行以下命令。

```powershell
dotnet restore MiniMcp.slnx
dotnet build MiniMcp.slnx --no-restore
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build
dotnet package list --project MiniMcp.slnx --include-transitive --no-restore
```

检查使用临时 v2 配置和独立 SDK 客户端。可在测试命令末尾加 `-- --filter read_file`、`-- --filter bash` 或 `-- --filter configuration` 单独运行一组。前两组通过真实 HTTP 核对认证、工具发现和执行结果，显示协议版本 `2026-07-28`。配置组验证项目选择、恢复目录、保存和旧草稿冲突。Bash 集成检查还需要 Git，以及 Bash 的 `PATH` 中可用的 rg 或 grep。

日常构建使用 SDK 默认的分析规则。阶段验收时可以用 SDK 的 `Recommended` 风格规则组做一次额外扫描，检查包括 `System.Threading.Lock` 在内的现代 C# 用法。

```powershell
dotnet build MiniMcp.slnx --no-restore --no-incremental -p:AnalysisModeStyle=Recommended
```

## 本机运行

在当前 OS 用户可访问的私有目录中创建 `settings.json`，将 `projectRoot` 指向要操作的项目。设置文件位于项目之外，相对路径以设置文件所在目录为基准。

```json
{
  "schemaVersion": 2,
  "projectRoot": "./my-project",
  "port": 8000,
  "bashPath": "",
  "authentication": { "mode": "Local" },
  "recoveryDirectory": ""
}
```

在设置文件所在目录生成 `local-mcp-token`。文件保存 32 个随机字节的十六进制表示，共 64 个字符。Windows 可在 PowerShell 中执行。

```powershell
if (-not (Test-Path -LiteralPath ./local-mcp-token)) {
    [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) |
        Set-Content -LiteralPath ./local-mcp-token -Encoding ascii
}
```

Linux 可执行 `(umask 077; set -C; openssl rand -hex 32 > local-mcp-token)`，并确保文件仅对当前用户可读写。

在仓库根目录校验并启动，下面的 `./settings.json` 替换为实际路径。

```powershell
dotnet run --project src/MiniMcp.Cli --no-build -- check --config ./settings.json
dotnet run --project src/MiniMcp.Cli --no-build -- run --config ./settings.json
```

省略 `--config` 时读取 Windows `%LOCALAPPDATA%\MiniMcp\settings.json` 或 Linux `$XDG_CONFIG_HOME/minimcp/settings.json`（默认 `~/.config/minimcp/settings.json`）。`recoveryDirectory` 留空或省略时，Windows 默认使用 `%LOCALAPPDATA%\MiniMcp\recovery`，Linux 默认使用 `$XDG_STATE_HOME/minimcp/recovery`（默认 `~/.local/state/minimcp/recovery`）。自定义恢复目录须与项目目录互不包含。

Windows 使用 Git for Windows，Linux 需要 Bash 和 util-linux 的 `/usr/bin/setsid`。`bashPath` 留空或省略时自动查找，也可以指定本机 Bash 路径。`check` 会显示解析后的 Bash、项目、监听端口和恢复目录。Git、rg 等程序由非交互 Bash 的 `PATH` 查找。

每次 `bash` 调用都启动新的非交互 shell，默认在项目根目录执行。可传项目内的相对目录 `workdir` 和 `timeout_seconds`（默认 30 秒，范围 1–600，从开始执行计时）。同一次服务运行中的 Bash 调用排队执行。结果分别返回 `stdout`、`stderr`、`exitCode`、`timedOut` 和 `outputTruncated`。每路最多保留 16,000 个 UTF-16 代码单元；超时返回已捕获的输出和空退出码。命令结束、超时、取消或正常停服时清理同组的子进程。通过 Bash 或 Git 修改文件的恢复由调用方负责。

启动后在同机客户端连接 `http://127.0.0.1:8000/mcp`，每次请求携带 `Authorization: Bearer <令牌>`，令牌使用 `local-mcp-token` 中的 64 个字符。`/healthz` 在同一端口提供基本存活检查。按 Ctrl+C 停止，Linux 上也可用 SIGTERM。Cloudflare Access 和受管隧道安排在后续阶段。

工作区路径检查、行范围契约和 HTTP 验收场景迁自 `winui-final`，沿用 MIT 授权。

## 浏览器管理

用上面的 v2 `Local` 配置启动本机管理进程。将示例中的 `--config` 值替换为实际设置文件路径。

```powershell
$settingsFile = (Resolve-Path -LiteralPath ./settings.json).Path
dotnet run --project src/MiniMcp.Web --no-build -- --config $settingsFile --port 8765
```

在 `http://127.0.0.1:8765` 输入终端显示的管理访问码，然后点击「启动服务」。`--port` 设置管理页端口，MCP 仍用设置文件中的端口。已经以 CLI 启动同一配置时，先退出 CLI 释放 MCP 端口。

打开第二个标签页，两页会显示同一个 `RunId`。关闭所有管理标签页后，用携带 MCP Bearer 令牌的客户端调用 `read_file`。重新打开管理页时可以看到同一个 `RunId` 和保留的日志。点击「停止服务」后，管理页仍可访问，再启动会生成新的 `RunId`。退出管理进程会关闭它启动的 MCP 监听器。
