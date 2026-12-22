# 配置说明

MiniMcp 使用一份 v3 JSON 文件 `settings.json` 保存项目和工作区清单、监听端口、认证方式、受管隧道、Bash 路径与恢复目录。CLI 与 Blazor 管理页共用同一套读取、校验和保存逻辑。

先选一份示例，修改工作区路径和认证设置，再运行 `minimcp check --config PATH`。检查输出中的每个目录和分支，确认正确后再启动服务。

| 使用场景 | 配置示例 | 打开的工作区 |
| --- | --- | --- |
| 本机客户端首次连接 | [settings.local.json](../examples/settings.local.json) | `default/main` |
| 两个对话分别处理不同项目 | [settings.multi.json](../examples/settings.multi.json) | `notes/main` 和 `handbook/main` |
| 从远程客户端连接 | [settings.cloudflare.json](../examples/settings.cloudflare.json) | 按[远程接入指南](cloudflare.md)配置身份验证与隧道 |

使用 Agent CLI 连接本机服务时，`--minimcp-config` 指向这里的 `Local` 配置。模型与 API Key 由 Agent 单独保存。

## 默认文件位置

省略 `--config` 时，MiniMcp 按当前系统用户定位默认配置与恢复目录：

| 平台 | 默认配置文件 | 默认恢复目录 |
| --- | --- | --- |
| Windows | `%LOCALAPPDATA%\MiniMcp\settings.json` | `%LOCALAPPDATA%\MiniMcp\recovery\` |
| Linux | `$XDG_CONFIG_HOME/minimcp/settings.json`（默认 `~/.config/minimcp/settings.json`） | `$XDG_STATE_HOME/minimcp/recovery/`（默认 `~/.local/state/minimcp/recovery/`） |

- Linux 的 `XDG_CONFIG_HOME` 与 `XDG_STATE_HOME` 仅在值为绝对路径时生效，否则回退到上述默认目录。
- 传入 `--config <path>` 可选用任意位置的配置文件；`--config` 本身若是相对路径，按启动命令时的**当前工作目录**解析。
- `settings.json` 内部填写的所有相对路径，均按 **`settings.json` 所在目录**解析。JSON 不展开 `~`、环境变量或 shell 表达式；Windows 路径中的反斜杠需转义为 `\\`，或直接使用正斜杠 `/`。

## v3 配置结构与字段

每个项目至少登记一个已有工作区。即使只使用一个目录，也把路径写在 `projects[].workspaces[].root`。客户端通过项目和工作区 ID 选择目标，详见[会话调用示例](usage.md)。

```json
{
  "schemaVersion": 3,
  "projects": [
    { "id": "default", "workspaces": [{ "id": "main", "root": "./my-project" }] }
  ],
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
| `schemaVersion` | 必填，固定 `3` | 显式声明配置版本。 |
| `projects` | 必填 | 至少一个项目。每个项目的 `id` 全局唯一。 |
| `projects[].workspaces` | 必填 | 每个项目至少一个工作区，工作区的 `id` 在项目内唯一。 |
| `projects[].workspaces[].root` | 必填 | 已存在的工作区目录。不能使用文件系统根目录、用户主目录或私密目录。 |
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

### 多项目与 Git worktree

项目和工作区 ID 长度为 1–64 个字符。可用小写英文字母、数字、连字符和下划线，首字符必须是字母或数字。不同项目可复用同一个工作区名。下面的两个项目共用一个 MCP 端点。

```json
{
  "schemaVersion": 3,
  "projects": [
    {
      "id": "minimcp",
      "workspaces": [
        { "id": "main", "root": "./formlight-minimcp" },
        { "id": "webui", "root": "./minimcp-webui" }
      ]
    },
    { "id": "agent", "workspaces": [{ "id": "main", "root": "./formlight-agent" }] }
  ],
  "port": 8000,
  "authentication": { "mode": "Local" }
}
```

可先在 `formlight-minimcp` 仓库内运行 `git worktree add -b feature/webui ../minimcp-webui main`，再登记新目录，也可按[使用指南](usage.md)在本机管理页创建并登记。两种方式都使用相同的 v3 字段。同一项目下的 Git 工作区须来自同一仓库。只会开放显式登记的目录，解除登记保留原目录和分支。普通目录无需 Git。

管理页为自己创建的工作区在配置文件旁写入 `.minimcp-worktree-<编号>.json`，并将对应编号写入 Git 关联工作区的管理目录。它们用于核对来源和实际目录身份。配置下载不包含这些文件。手工登记、凭据缺失、目录被替换或归属不匹配时，管理页不会移除磁盘目录。

在两个对话中分别选择 `minimcp/webui` 和 `agent/main`，每个对话独立打开工作会话。所有项目共用认证、Bash 程序、恢复目录和配额。每个通过认证的客户端都可访问清单里的全部项目。

### JSON 严格校验规则

- 文件编码为 UTF-8（允许 UTF-8 BOM），单文件上限 **64 KiB**。
- 采用严格 JSON 反序列化：字段名与枚举值严格区分大小写，拒绝未知字段、重复键与错误类型。

## 路径隔离与符号链接限制

为防止凭据泄漏或误覆盖备份，MiniMcp 在加载和保存配置时会强制检查路径边界：

1. 工作区之间不能重复、互相包含或指向同一个物理目录，即使项目 ID 不同也会拒绝。
2. 任何工作区都不能包含配置文件、本机凭据或已启用隧道的 token 文件。工作区和恢复目录不能相互包含。这些配置和凭据文件也不能放在恢复目录内。
3. 路径及其祖先不能经过符号链接或 Windows junction。不要将工作区放在 `.git`、`.ssh`、`.config` 等私密目录中。例如，配置文件位于 `~/.config/minimcp/settings.json` 时，`../../my-project` 指向家目录下的 `my-project`。
4. 启动时一次取得全部工作区的写入权。若某个目录已被占用，启动失败并释放已取得的写入权。更换端口、配置文件或恢复目录不能绕过检查。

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

`check` 会校验 JSON、路径边界、本机凭据或 Access/Tunnel 配置及 Bash 可执行性，并逐项打印项目与工作区 ID、实际目录、Git 引用、端口、恢复目录、Bash 路径与当前运行账号。`check` 不启动监听端口，也不联网验证公网登录。

### 网页保存与重启生效

- 浏览器管理页打开配置时会记录文件的 SHA-256 修订哈希；保存前若磁盘上的 `settings.json` 已被外部或其他标签页修改，保存会被拒绝并提示重新加载草稿，避免静默覆盖。
- 正在运行的 MCP 实例始终使用**启动时读取的配置快照**，保存新配置不会热更新。若服务正在运行且保存了变更，概览页和设置页会显示差异项与**重启并应用配置**按钮；点击后停止旧实例并使用已保存配置启动新实例。重启后必须重新打开工作会话，即使项目和工作区 ID 未改变。
