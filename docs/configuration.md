# 配置说明

MiniMcp 使用单一的 v2 JSON 文件 `settings.json` 保存项目目录、监听端口、认证方式、受管隧道、Bash 路径与恢复目录。CLI 与 Blazor 管理页共用同一套读取、校验和保存逻辑。

## 默认文件位置

省略 `--config` 时，MiniMcp 按当前系统用户定位默认配置与恢复目录：

| 平台 | 默认配置文件 | 默认恢复目录 |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%\MiniMcp\settings.json` | `%LOCALAPPDATA%\MiniMcp\recovery\` |
| Linux | `$XDG_CONFIG_HOME/minimcp/settings.json`（默认 `~/.config/minimcp/settings.json`） | `$XDG_STATE_HOME/minimcp/recovery/`（默认 `~/.local/state/minimcp/recovery/`） |

- Linux 的 `XDG_CONFIG_HOME` 与 `XDG_STATE_HOME` 仅在值为绝对路径时生效，否则回退到上述默认目录。
- 传入 `--config <path>` 可选用任意位置的配置文件；`--config` 本身若是相对路径，按启动命令时的**当前工作目录**解析。
- `settings.json` 内部填写的所有相对路径，均按 **`settings.json` 所在目录**解析。JSON 不展开 `~`、环境变量或 shell 表达式；Windows 路径中的反斜杠需转义为 `\\`，或直接使用正斜杠 `/`。

## v2 配置结构与字段

本机模式示例见 [examples/settings.local.json](../examples/settings.local.json)，Cloudflare 远程接入示例见 [examples/settings.cloudflare.json](../examples/settings.cloudflare.json)。

```json
{
  "schemaVersion": 2,
  "projectRoot": "./my-project",
  "port": 8000,
  "bashPath": "",
  "authentication": {
    "mode": "Local",
    "publicOrigin": null,
    "team": null,
    "audience": null
  },
  "tunnel": {
    "enabled": false,
    "executablePath": "",
    "tokenFilePath": ""
  },
  "recoveryDirectory": ""
}
```

| 字段 | 必填/默认 | 说明 |
| --- | --- | --- |
| `schemaVersion` | 必填，固定 `2` | 显式声明配置版本；缺失或非 `2` 时校验和启动均失败。 |
| `projectRoot` | 必填 | 要开放给 MCP 客户端的项目目录，必须已存在，且不能是文件系统根目录或当前用户主目录。 |
| `port` | 可选，默认 `8000` | MCP 回环监听端口（`127.0.0.1`），范围 `1`–`65535`。 |
| `bashPath` | 可选，默认 `""` | Bash 可执行文件路径；留空或省略时自动查找。 |
| `authentication.mode` | 必填 | `Local` 或 `CloudflareAccess`（区分大小写）。 |
| `authentication.publicOrigin` | `CloudflareAccess` 必填 | Access 应用的 HTTPS 根地址（例如 `https://mcp.example.com`），不得包含 `/mcp`、路径、查询串、片段或凭据。 |
| `authentication.team` | `CloudflareAccess` 必填 | Cloudflare Zero Trust 团队前缀（1–63 位字母、数字或连字符，首尾须为字母或数字），对应签发者 `https://<team>.cloudflareaccess.com`。 |
| `authentication.audience` | `CloudflareAccess` 必填 | Cloudflare Access 应用的 AUD 标签，不得包含空白或控制字符。 |
| `tunnel.enabled` | 可选，默认 `false` | 是否由 MiniMcp 启动并管理 `cloudflared`。启用时 `authentication.mode` 必须为 `CloudflareAccess`。 |
| `tunnel.executablePath` | 可选，默认 `""` | `cloudflared` 可执行文件路径；留空时从 `PATH` 查找。 |
| `tunnel.tokenFilePath` | 启用隧道时必填 | 存放 Tunnel token 的非空可读文件路径，必须与项目、配置、本机凭据和恢复目录分开存放。 |
| `recoveryDirectory` | 可选，默认 `""` | 补丁备份与恢复记录目录；留空或省略时使用上表中的平台默认目录。 |

### JSON 严格校验规则

- 文件编码为 UTF-8（允许 UTF-8 BOM），单文件上限 **64 KiB**。
- 采用严格 JSON 反序列化：字段名与枚举值严格区分大小写，拒绝未知字段、重复键与错误类型。

## 路径隔离与符号链接限制

为防止凭据泄漏或误覆盖备份，MiniMcp 在加载和保存配置时会强制检查路径边界：

1. `settings.json` 与 `local-mcp-token` 必须位于 `projectRoot` 之外，且不能位于 `recoveryDirectory` 之内。
2. `projectRoot` 与 `recoveryDirectory` 必须互不包含。
3. 启用受管隧道时，`tunnel.tokenFilePath` 必须位于 `projectRoot` 与 `recoveryDirectory` 之外，且不能与 `settings.json` 或 `local-mcp-token` 为同一文件。
4. `settings.json`、`local-mcp-token`、`tunnel.tokenFilePath`、`projectRoot` 与 `recoveryDirectory` 的路径及其祖先目录均**拒绝符号链接和 Windows junction**。

## 本机凭据（`local-mcp-token`）

当 `authentication.mode` 为 `Local` 时，MiniMcp 会读取与所选 `settings.json` 同目录下的 `local-mcp-token`：

- 文件内容必须为恰好 **64 个十六进制字符**（32 字节随机数的十六进制编码，允许末尾换行符，文件大小上限 128 字节）。
- **Linux** 额外检查文件权限：若对同组或其他用户开放了任意读/写/执行权限，校验与启动都会拒绝，须设置为 `chmod 600`。
- 诊断日志与管理界面只报告“本机凭据已就绪”或读取错误，不输出令牌正文。

生成命令：

```powershell
# Windows (PowerShell 5.1 / 7)
if (-not (Test-Path -LiteralPath ./local-mcp-token)) {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    (-join ($bytes | ForEach-Object { $_.ToString('x2') })) |
        Set-Content -LiteralPath ./local-mcp-token -Encoding ascii
}
```

```bash
# Linux
(umask 077; set -C; openssl rand -hex 32 > local-mcp-token)
```

## Bash 与外部程序定位

- **Windows**：`bashPath` 留空时自动搜索常见 Git for Windows 安装位置（`Program Files\Git`、`Program Files (x86)\Git`、`%LOCALAPPDATA%\Programs\Git`）及 `PATH` 中 Git 相关的 `cmd`/`bin`/`usr/bin` 目录，定位含 `msys-2.0.dll` 的 `usr\bin\bash.exe`，并跳过系统目录中的 WSL `bash.exe`。若显式填写了 Git 目录下的 `bin\bash.exe`，会自动解析到同安装的 `usr\bin\bash.exe`。
- **Linux**：必须安装 `util-linux` 提供的可执行 `/usr/bin/setsid`；`bashPath` 留空时依次检查 `/usr/bin/bash`、`/bin/bash` 与 `PATH` 中的 `bash`。
- `git`、`rg`、`grep` 等常用工具在 `bash` 调用时由非交互 Bash 的 `PATH` 查找，不在 `settings.json` 中单独配置。

## 校验、修订冲突与重启生效

### 命令行校验

```powershell
minimcp check --config C:\path\to\settings.json
```

`check` 会校验 JSON、路径边界、本机凭据或 Access/Tunnel 配置及 Bash 可执行性，并打印解析后的项目目录、端口、恢复目录、Bash 路径与当前运行账号。`check` 不启动监听端口，也不联网验证公网登录。

### 网页保存与重启生效

- 浏览器管理页打开配置时会记录文件的 SHA-256 修订哈希；保存前若磁盘上的 `settings.json` 已被外部或其他标签页修改，保存会被拒绝并提示重新加载草稿，避免静默覆盖。
- 正在运行的 MCP 实例始终使用**启动时读取的配置快照**，保存新配置不会热更新。若服务正在运行且保存了变更，概览页和设置页会显示差异项与**重启并应用配置**按钮；点击后平滑停止旧会话并以已保存配置启动新会话。
