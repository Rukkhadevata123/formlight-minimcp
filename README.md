# formlight-minimcp

MiniMcp 提供 CLI 和 Blazor 本机管理页。MCP 客户端通过本机 Bearer 或 Cloudflare Access 认证后，可以用 `read_file` 分行读取项目文件，用 `bash` 搜索、查询 Git 或运行构建，用 `apply_patch` 预览并应用带恢复记录的文本修改。Bash 使用启动 MiniMcp 的系统账号，拥有该账号的文件、程序和网络访问权限。

## 构建与验收

在仓库根目录用 .NET 11 SDK 执行以下命令。

```powershell
dotnet restore MiniMcp.slnx
dotnet build MiniMcp.slnx --no-restore
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build
dotnet package list --project MiniMcp.slnx --include-transitive --no-restore
```

检查使用临时 v2 配置和项目。可在测试命令末尾加 `-- --filter <组名>` 单独运行一组。`read_file`、`bash` 和 `apply_patch` 使用独立 SDK 客户端通过真实 HTTP 调用，协议版本为 `2026-07-28`。`configuration` 验证配置保存与冲突，`patch_faults` 验证备份、安装、回滚及最终记录写入失败后的磁盘状态。Bash 集成检查需要 Git，以及 Bash 的 `PATH` 中可用的 rg 或 grep。

九个测试组的覆盖范围和 Windows 浏览器验收命令见[测试清单](tests/README.md)。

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

上面的 `Local` 配置监听 `http://127.0.0.1:8000/mcp`，每次请求携带 `Authorization: Bearer <令牌>`。两种认证方式都在同一 MCP 端口提供 `/healthz`。按 Ctrl+C 停止，Linux 上也可用 SIGTERM。

选择 `authentication.mode = "CloudflareAccess"` 时，填写 HTTPS 根地址 `publicOrigin`、团队名 `team` 和应用的 AUD 标签 `audience`。源站校验 `Cf-Access-Jwt-Assertion` 的签名、签发者、受众及有效期。受管连接使用 `tunnel.enabled`、可选的 `executablePath` 和项目外的 `tokenFilePath`。公网路由的源站填 `http://127.0.0.1:<MCP 端口>`。本机管理页可单独启停或重试连接，页面显示的是本机进程状态。用 `--filter access` 和 `--filter tunnel` 可在本机通过临时签名密钥和替身进程复验。

## 补丁与恢复

`apply_patch` 接受 `patch` 字符串，以及可选的 `dry_run`（默认 `false`）。例如，临时项目的 `notes.txt` 有一行 `draft`，可提交下面的补丁。

```text
*** Begin Patch
*** Update File: notes.txt
@@
-draft
+reviewed
*** End Patch
```

同一批可以增加、更新、移动和删除文件。路径相对项目根目录，更新块按原文精确匹配。传 `dry_run=true` 可查看完整 diff、逐文件变化和统计。超过显示或计算上限时，客户端会收到拆分补丁的提示。实际调用会按当时的文件重新预检，写入前保存并校验备份，成功后返回 `commit.changeId` 和 `commit.runId`。

管理宿主可以通过 `McpRuntime.Recovery` 读取记录，停服维护时可以用 `LocalRecoverySession.Open(configuration)`。先用 `PrepareAsync(changeId)` 取得完整反向 diff，所有者确认后再把同一份预览交给 `RestoreAsync`。确认时会复核项目文件和原记录，成功恢复会生成新的变更记录。遇到最终记录写入错误时，按错误中的记录 ID 核对文件与清单，再决定如何处理。网页上的修改记录和确认界面安排在第七步。

补丁语法、diff 和恢复清单沿用 `winui-final` 的实现与 MIT 授权。恢复清单有自己的版本号，运行配置继续使用 v2。

## 浏览器管理

用上面的 v2 `Local` 配置启动本机管理进程。将示例中的 `--config` 值替换为实际设置文件路径。

```powershell
$settingsFile = (Resolve-Path -LiteralPath ./settings.json).Path
dotnet run --project src/MiniMcp.Web --no-build -- --config $settingsFile --port 8765
```

在 `http://127.0.0.1:8765` 输入终端显示的管理访问码，然后点击「启动服务」。`--port` 设置管理页端口，MCP 仍用设置文件中的端口。已经以 CLI 启动同一配置时，先退出 CLI 释放 MCP 端口。

打开第二个标签页，两页会显示同一个 `RunId`。关闭所有管理标签页后，用携带 MCP Bearer 令牌的客户端调用 `read_file`。重新打开管理页时可以看到同一个 `RunId` 和保留的日志。点击「停止服务」后，管理页仍可访问，再启动会生成新的 `RunId`。退出管理进程会关闭它启动的 MCP 监听器。
