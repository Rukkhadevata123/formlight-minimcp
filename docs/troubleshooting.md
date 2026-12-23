# 排错指南

## 1. 配置校验或启动失败

- **源码构建找不到 `Formlight.Execution.csproj`**。按[构建指南](architecture.md)核对两个同级目录和 CI 指定的提交。安装发布包不需要检出源码。
- **提示缺少 .NET 或 ASP.NET Core**。框架依赖版用 `dotnet --list-runtimes` 核对 `Microsoft.NETCore.App` 和 `Microsoft.AspNetCore.App`。也可以改用文件名带 `-self-contained` 的包，完整解压到新目录，从 `app/` 启动。若使用计划任务或 systemd，记得同步更新启动路径。详见 [Windows](windows.md) 和 [Linux](linux.md) 部署指南。
- **先运行配置检查**：执行 `minimcp check --config <settings.json>`（或在管理页**设置**点击**检查草稿与本机依赖**）。
- **v3 Schema 与严格 JSON**：`settings.json` 必须显式包含 `"schemaVersion": 3`，单文件不超过 64 KiB，字段名与 `authentication.mode`（`Local` / `CloudflareAccess`）区分大小写，拒绝未知字段、重复键和错误类型。
- **相对路径与链接限制**：`settings.json` 内的相对路径以该配置文件所在目录为基准，不会展开 `~` 或环境变量。`projects[].workspaces[].root` 不能是文件系统根目录或用户主目录，不能与 `recoveryDirectory` 相互包含；所有配置、凭据、项目与恢复路径均拒绝符号链接和 Windows junction。
- **工作区校验失败**。按报错中的数组下标定位[工作区](configuration.md)。例如 `projects[0].workspaces[1]` 指第一个项目的第二个工作区。检查目录是否存在、是否重叠，用 `git worktree list` 确认关联目录仍然有效。
- **worktree 已创建但登记失败**。运行 `git worktree list` 并核对新目录和分支。若 Git 已创建成功，重新载入设置并以原项目和工作区 ID 登记该目录。不要对同一路径反复执行创建。
- **worktree 已解除登记但目录仍存在**。核对 `git worktree list`、`git status --ignored` 与分支。需要保留或继续使用时可重新登记。切勿为通过清理检查而直接删除未核实的目录。
- **`local-mcp-token` 报错**：
  - 确认文件位于所选 `settings.json` 的**同目录**，名称严格为 `local-mcp-token`，且内容恰好为 64 个十六进制字符（32 字节随机值）。
  - 在 Linux 上，如果文件权限对同组或其他用户开放，请运行 `chmod 600 <path>/local-mcp-token`。
- **Bash 或 `/usr/bin/setsid` 找不到**：
  - Windows 需安装 Git for Windows；自动查找跳过系统目录下的 WSL `bash.exe`。若 Git 安装在非默认位置，请在 `bashPath` 填写完整的 `...\Git\usr\bin\bash.exe` 路径。
  - Linux 需安装 `bash` 与 `util-linux`（确保 `/usr/bin/setsid` 存在且可执行）。

## 2. 端口占用、启动失败与残留资源清理

- **工作区已被占用（`Another writer owns workspace`）**。检查 Agent Web、MiniMcp CLI、管理页里启动的 MCP 以及上一次 Bash 留下的进程。核对未决记录和磁盘状态。停止占用目录的宿主后再接管，或使用独立 worktree。切换端口不会释放目录。
- **端口已被占用**：如果终端里已用 CLI 启动了同一配置，或其他程序占用了配置端口，启动会失败。请先退出占用端口的进程，或在**设置**页更换监听端口后保存。
- **在网页管理端快速定位原因**：
  1. 启动失败时，页面会留在**概览**并展开**故障详情**面板，直接显示错误信息和本次失败会话的最近日志。
  2. 点击**在运行日志中查看详情 →**，会自动以该次失败的 `RunId` 筛选**运行日志**页面（宿主内存保留最近 100 条日志），便于查看失败前后的完整事件序列。
  3. 问题处理后点击左上角**← 返回概览**，再点击**重试启动**。
- **状态显示“清理未完成”**：请先点击概览页的**停止并清理残留资源**。清理成功后状态变为**已停止**，此时可再次点击**启动服务**。

## 3. 浏览器管理页登录、403 或草稿冲突

- **忘记管理访问码**：`MiniMcp.Web` 每次启动都会在终端打印新的 32 位十六进制 `Management access code`（仅存内存，不落盘）。若已找不到输出，重启 `MiniMcp.Web` 即可生成新访问码。
- **访问管理页返回 `400 Bad Request`**：用终端打印的 `http://127.0.0.1:<管理端口>` 打开；管理端只接受 `127.0.0.1` 这个主机名。
- **访问管理页返回 `403 Forbidden`**：请直接在本机打开管理地址。管理端会拒绝跨源 `Origin`，以及携带 `CF-Ray`、`CF-Connecting-IP` 或 `Cf-Access-Jwt-Assertion` 的请求。
- **保存设置提示磁盘文件已变更（修订冲突）**：说明另一个标签页或外部编辑器已修改了磁盘上的 `settings.json`。请点击**放弃草稿并重载**获取最新版本后再做修改。
- **改完配置未立即生效**：正在运行的 MCP 服务始终使用启动时读取的配置快照。保存后请在概览页或设置页点击**重启并应用配置**。
- **关闭浏览器后服务是否停止**：不会。只要 `MiniMcp.Web` 进程仍在运行，MCP 服务会继续响应外部客户端。

## 4. `Local` 请求被拒绝或工具调用失败

- **HTTP `401 Unauthorized`**：检查客户端是否在每次 `/mcp` 请求中都发送了 `Authorization: Bearer <64位十六进制令牌>`，并确认复制时未混入多余空格或换行。
- **HTTP `400 Bad Request`**：检查 MCP 地址的主机名是否为 `localhost` 或 `127.0.0.1`。
- **HTTP `403 Forbidden`**：如果客户端发送了 `Origin`，请核对它与 MCP 请求的协议、主机名和端口是否一致。
- **`bash` 找不到 `rg` 或 `git`**：每次 `bash` 调用以非交互 `--noprofile --norc` 模式启动，不会加载交互式 `.bashrc` / `.bash_profile`。请确保 `git`、`rg` 等程序位于系统或服务进程的默认 `PATH` 中。
- **`bash` 返回 `timedOut: true` 或 `outputTruncated: true`**：默认超时 30 秒，可按需提高 `timeout_seconds`（最高 600 秒）；`stdout` 与 `stderr` 各上限 16,000 字符，建议缩小命令输出范围。
- **客户端缺少工具或提示缺少会话参数**　查找和搜索工具需要 2.4.0 或更高版本。升级后刷新工具清单，调用 `list_projects` 和 `open_session`，再按[使用指南](usage.md)传回三个标识。服务重启后要重新建立会话。
- **找不到文件或匹配行**　检查当前工作区、`directory`、`glob` 和文本大小写。先核对[搜索范围与限制](usage.md#find_files)，有跳过或截断时缩小目录范围。已知文件路径时可直接尝试 `read_file`。
- **找不到项目技能**　确认服务已升级到 2.3.0 或更高版本，刷新客户端工具清单。在同一工作会话中用 `list_skills` 检查 `invalid` 和 `tooMany`，再用 `read_skill` 按名读正文。检查[目录名称、头部格式和文件限制](usage.md#list_skills)。
- **怀疑命令卡住或排队过久**。在概览中找到对应工作区，核对共用目录的会话、调用编号和命令。**等待执行**表示正在等工作区写锁，`timeout_seconds` 从取得锁后开始计时。点目标行的**取消调用**可撤掉该次等待，其他会话继续工作。需要并行写入时，可登记独立的 Git worktree。
- **取消后仍看到修改**。点击概览里的会话编号查看最终结果。Bash 可能已经写入文件，补丁在安装开始后会完成或尝试回滚。有 `changeId` 时点**查看记录**，核对工作区、分支和反向预览。遇到结果待核实或部分失败时，先检查磁盘再决定如何处理。
- **日志里找不到会话**。显示编号只在一次运行中有效，先选对运行，再核对项目与工作区。宿主只缓存最近 100 条，已被挤出的记录无法从日志页找回。服务重启后，历史补丁可从**修改记录**按原工作区查找。

## 5. 本机正常，Cloudflare 公网连接失败

先在本机确认服务与网关状态：

```bash
curl --fail http://127.0.0.1:8000/healthz
curl -i http://127.0.0.1:8000/mcp
curl -i https://mcp.example.com/.well-known/oauth-authorization-server
```

按以下顺序排查：

1. **公网路由目标**：确认 Tunnel 的 Published application 指向 `http://127.0.0.1:<MCP 端口>`（与 `settings.json` 的 `port` 一致，而非管理页端口 `8765`），且域名 DNS 正常。
2. **OAuth 登录失败**：核对 Access 应用的 **Managed OAuth** 是否已启用、**Allowed redirect URIs** 是否与客户端页面显示的回调地址完全一致，以及登录邮箱是否被 Allow 策略覆盖。
3. **JWT 校验拒绝（`401`）**：核对 `authentication.team`（只填前缀）、`authentication.audience`（Access 应用的 AUD Tag，而非 Tunnel token）、`authentication.publicOrigin`（仅 HTTPS 根地址，不加 `/mcp`），以及本机系统时间与访问 `https://<team>.cloudflareaccess.com/cdn-cgi/access/certs` 的网络连通性。
4. **受管隧道诊断与进程退出**。在 CLI 终端或管理页的**运行日志**中按 `RunId` 查找 `cloudflared ·` 开头的条目，可查看连接超时、DNS 解析失败或隧道凭据无效等摘要。连接详情需要支持 JSON 日志的 cloudflared（2025.6.1 或更新版本）。隧道仍在线时，可在 Cloudflare Dashboard 的 **Networking → Tunnels → 对应隧道 → Live logs** 查看实时输出。隧道退出后本机 MCP 仍在运行，修复后可在概览页点击**重试隧道**。若 token 泄漏，请在 Cloudflare 轮换后更新本机 token 文件。

## 6. 补丁被拒绝或恢复出现冲突

- **带版本提交返回 `Conflict`**。检查是否使用原工作会话和原补丁。即使差异片段看起来没变，文件的其他行、权限或移动目标也可能有变化。重新读取并预演。没有 `data.revision` 时，先确认运行的是 2.2.0 或更新版本，并让客户端刷新工具列表。

- **补丁解析或匹配失败**：检查补丁是否以 `*** Begin Patch` / `*** End Patch` 包裹，路径为项目内相对 `/` 路径，且 `@@` 上下文与当前文件内容精确唯一匹配。私密文件、符号链接、超过 256 KiB 的单文件、超过 1 MiB 或 64 个操作的批次，以及超出 256 KiB 预览上限的补丁会被拒绝，请拆分提交。
- **恢复存储已满或不可用**：恢复目录上限为 1,000 个记录槽位与 1 GiB 字节，程序不会自动删除旧记录。满额或存在目录链接时新补丁与恢复均会受阻，请在确认无需保留旧备份后手工清理恢复目录。
- **恢复预览显示冲突**：说明目标文件在补丁提交后已被外部工具、手动编辑或 `bash` 修改。请先检查当前磁盘文件，决定保留哪些内容后再重新载入记录预览。
- **记录或备份无法验证**。先确认选中了提交时的工作区和恢复目录，保留原始清单与备份。清单格式不受支持、备份缺失或校验失败时，管理页无法据此恢复。不要手改清单或重复提交补丁。
- **最终记录写入失败或中途断线**：若调用返回未完成确认或 `Applying` 状态，请先打开管理页**修改记录**，按提示的 `changeId` 核对磁盘实际内容与清单状态，不要直接重复执行同一补丁。
