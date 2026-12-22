# Linux 运行与 systemd

## 1. 环境准备

- **自包含版**适用于使用 glibc 的 Linux x64，包内已带 .NET 和 ASP.NET Core 运行时。系统仍需满足 [.NET 的原生库依赖](https://learn.microsoft.com/en-us/dotnet/core/install/linux)。
- **框架依赖版**需要本机安装 `Microsoft.NETCore.App` 和 `Microsoft.AspNetCore.App` 11.0.1 或后续 11.0 补丁版。CLI 也需要这两项。
- **从源码构建**：Linux x64 + **.NET 11 SDK**。
- **必需工具**：`bash` 与 `util-linux` 提供的可执行 `/usr/bin/setsid`（用于 `bash` 与受管隧道的进程组清理）。
- 项目根为 Git 工作区时，建立会话、补丁和恢复需要在服务账号的 `PATH` 中找到 `git`。普通目录不依赖 Git。Bash 搜索可用 `ripgrep`（`rg`）或 `grep`，启用受管隧道时需要 `cloudflared`。

常见发行版依赖检查示例：

```bash
# Debian / Ubuntu 参考
sudo apt-get update && sudo apt-get install -y bash util-linux git ripgrep

# Arch Linux 参考
sudo pacman -Syu --needed bash util-linux git ripgrep cloudflared

command -v bash git rg cloudflared
test -x /usr/bin/setsid && echo "setsid OK"

# 仅框架依赖版需要核对这两项运行时
dotnet --list-runtimes
```

.NET 安装步骤请以 [Microsoft Linux 安装文档](https://learn.microsoft.com/en-us/dotnet/core/install/linux)为准。

如果框架依赖版找不到装在 `$HOME/.dotnet` 的运行时，请在启动它的环境中设置 `export DOTNET_ROOT="$HOME/.dotnet"`。使用 systemd 用户服务时，把 `Environment=DOTNET_ROOT=%h/.dotnet` 加入下方的 `[Service]` 段。安装到其他位置时换成实际目录。

## 2. 首次配置与运行

### 方式 A：使用 GitHub Release 发布包（推荐）

从 [GitHub Releases](https://github.com/Rukkhadevata123/formlight-minimcp/releases) 选择一个归档和同一版的 `SHA256SUMS`。以下示例使用自包含版。若选框架依赖版，把 `archive` 改为 `minimcp-linux-x64.tar.gz`，并按表中路径启动。

| 下载文件 | CLI | 管理页 |
| --- | --- | --- |
| `minimcp-linux-x64-self-contained.tar.gz` | `app/minimcp` | `app/MiniMcp.Web` |
| `minimcp-linux-x64.tar.gz` | `cli/minimcp` | `web/MiniMcp.Web` |

```bash
archive=minimcp-linux-x64-self-contained.tar.gz
awk -v file="$archive" '$2 == file' SHA256SUMS | sha256sum --check - &&
  mkdir "$HOME/minimcp" &&
  tar -xzf "$archive" -C "$HOME/minimcp"
```

请解压到新目录并保留完整目录结构。升级时先停止旧实例，再切换程序路径。自包含版通过更换整个包更新运行时，配置和恢复记录继续保存在程序目录之外。

1. 创建配置目录、v3 `settings.json` 与 `local-mcp-token`（权限必须为 `600`）：

   ```bash
   install -d -m 700 "$HOME/.config/minimcp"
   (umask 077; set -C; openssl rand -hex 32 > "$HOME/.config/minimcp/local-mcp-token")
   ```

   参考[配置说明](configuration.md)与 [examples/settings.local.json](../examples/settings.local.json) 编写 `$HOME/.config/minimcp/settings.json`，将 `projects[].workspaces[].root` 指向已有工作区，例如 `../../my-project`。不要把工作区建在 `.config` 内。默认恢复目录为 `$XDG_STATE_HOME/minimcp/recovery/`（缺省 `~/.local/state/minimcp/recovery/`）。

2. 校验并运行 CLI：

   ```bash
   "$HOME/minimcp/app/minimcp" check
   "$HOME/minimcp/app/minimcp" run
   ```

   如需指定其他配置文件，追加 `--config /path/to/settings.json`。默认端口 `8000`，可在另一终端检查健康端点：

   ```bash
   curl --fail http://127.0.0.1:8000/healthz
   ```

   按 `Ctrl+C` 或发送 `SIGTERM` 即可平滑退出。

3. 若要由浏览器管理服务，先停止前台 CLI，再启动 Blazor 管理页。

   ```bash
   "$HOME/minimcp/app/MiniMcp.Web" --port 8765
   ```

   管理页仅监听 `127.0.0.1:8765`，在浏览器打开并输入终端输出的 `Management access code`。在概览点击「启动服务」，再按[使用指南](usage.md)连接客户端。如果部署在无桌面环境的 Linux 主机上，可通过本机 SSH 端口转发（例如 `ssh -L 8765:127.0.0.1:8765 user@host`）在本地电脑浏览器中安全访问管理页；切勿将管理端口暴露给公网或 Cloudflare Tunnel。

### 方式 B：从源码构建与发布

先按[源码构建指南](architecture.md)检出同级的 `formlight-execution`，再在 `formlight-minimcp` 根目录运行。发布包用户无需准备这两个仓库。

```bash
dotnet restore MiniMcp.slnx
dotnet build MiniMcp.slnx --no-restore

# 校验与运行 CLI
dotnet run --project src/MiniMcp.Cli --no-build -- check --config "$HOME/.config/minimcp/settings.json"
dotnet run --project src/MiniMcp.Cli --no-build -- run --config "$HOME/.config/minimcp/settings.json"

# 或运行浏览器管理页
dotnet run --project src/MiniMcp.Web --no-build -- --config "$HOME/.config/minimcp/settings.json" --port 8765
```

在仓库根目录运行与 CI 相同的自包含发布脚本。第二个参数指定尚不存在的输出目录，完成后取其中的 `stage/`，包含 `app/`、`LICENSE` 和 `Formlight.Execution.LICENSE`。

```bash
bash eng/publish-self-contained.sh linux-x64 artifacts/linux-sc
```

若需要框架依赖版，执行以下命令。

```bash
dotnet build MiniMcp.slnx -c Release --no-restore
dotnet publish src/MiniMcp.Cli -c Release --no-build --no-restore --no-self-contained -o "$HOME/minimcp/cli"
dotnet publish src/MiniMcp.Web -c Release --no-build --no-restore --no-self-contained -o "$HOME/minimcp/web"
```

## 3. 使用 systemd 用户服务长期运行

先在前台确认 `check`、`run` 与客户端连接均正常工作，再创建 `~/.config/systemd/user/minimcp.service`。将 `YOUR_USER` 替换为实际用户名。使用框架依赖版时，将 `WorkingDirectory` 和 `ExecStart` 两处的 `/minimcp/app` 改为 `/minimcp/cli`。

```ini
[Unit]
Description=MiniMcp Service
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
WorkingDirectory=/home/YOUR_USER/minimcp/app
ExecStart=/home/YOUR_USER/minimcp/app/minimcp run --config /home/YOUR_USER/.config/minimcp/settings.json
Restart=on-failure
RestartSec=5
TimeoutStopSec=15

[Install]
WantedBy=default.target
```

启用与日常运维命令：

```bash
systemctl --user daemon-reload
systemctl --user enable --now minimcp.service
systemctl --user status minimcp.service
journalctl --user -u minimcp.service -f
systemctl --user restart minimcp.service
systemctl --user stop minimcp.service
```

注意事项：

- 服务以当前系统用户身份运行，复用该用户的 XDG 目录、配置文件与文件权限；切勿在 unit 文件中直接写入任何 token 正文。
- 启用 `tunnel.enabled` 时由 MiniMcp 自动拉起和停止 `cloudflared`，无需另建 Tunnel 服务。
- 若希望用户注销 SSH 会话后服务仍继续运行，按需启用 linger：`loginctl enable-linger YOUR_USER`。
- 停用自启动：`systemctl --user disable --now minimcp.service`。
- 如果进程被 `SIGKILL` 强制杀死，无法执行托管清理，重启前请确认没有残留子进程。

## 4. 跨平台检查

在仓库根目录运行全部协议与运行时检查。

```bash
dotnet build MiniMcp.slnx
dotnet run --project tests/MiniMcp.ProtocolChecks --no-build
```

各测试组详情见[测试清单](testing.md)。
