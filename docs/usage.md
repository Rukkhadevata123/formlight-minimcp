# 使用指南

MiniMcp 提供 **CLI** 与 **Blazor 浏览器管理页**两种运行方式，两者共享同一套 v3 配置与 Runtime 内核。Agent 对话发生在外部 MCP 客户端，MiniMcp 向已认证客户端提供会话、项目技能和执行工具，所有者可在本机查看运行状态、日志和恢复记录。

## 1. CLI 使用方式

解压后，从下表选择入口。下文的 `minimcp` 代表对应的 CLI 路径。

| 平台与版本 | CLI | 管理页 |
| --- | --- | --- |
| Windows 自包含版 | `.\app\minimcp.exe` | `.\app\MiniMcp.Web.exe` |
| Windows 框架依赖版 | `.\cli\minimcp.exe` | `.\web\MiniMcp.Web.exe` |
| Linux 自包含版 | `./app/minimcp` | `./app/MiniMcp.Web` |
| Linux 框架依赖版 | `./cli/minimcp` | `./web/MiniMcp.Web` |

```text
minimcp check [--config <path>]
minimcp run [--config <path>]
```

- `check`：验证配置文件、路径边界、认证凭据与 Bash 路径，不启动 HTTP 服务。
- `run`：在前台启动 MCP 监听端口（以及已启用的受管隧道），输出监听地址、隧道状态与每次工具调用的完成摘要。摘要包含时间、级别、`RunId`、工具名、耗时和结果。按 `Ctrl+C` 正常退出；Linux 同时支持 `SIGTERM`。

退出码约定：

| 退出码 | 含义 |
| --- | --- |
| `0` | 校验通过，或服务正常停止。 |
| `1` | 运行时启动失败、执行异常或清理未完成。 |
| `2` | 命令行参数无效、配置错误、凭据缺失或平台不受支持。 |
| `130` | 启动完成前收到取消信号。 |

> 不要用 CLI 和浏览器管理页同时占用同一个 MCP 端口。若端口已被独立 CLI 进程占用，管理页启动时会报告端口冲突。

## 2. 浏览器管理界面（Blazor WebUI）

[查看管理页截图](screenshots.md)，对照同目录排队、取消和恢复预览。

以自包含版为例，在解压目录启动本机管理宿主。

```powershell
# Windows
.\app\MiniMcp.Web.exe --config C:\path\to\settings.json --port 8765
```

```bash
# Linux
./app/MiniMcp.Web --config /path/to/settings.json --port 8765
```

- `--port` 指定管理页监听端口，默认为 `8765`，与 `settings.json` 中的 MCP 端口分离；省略 `--config` 时读取平台默认配置路径。
- 启动后终端会输出管理页地址（默认 `http://127.0.0.1:8765`）和由 32 个十六进制字符组成的 `Management access code`。在同一管理进程中可以用该码多次登录；重启管理宿主会生成新码。
- 在桌面浏览器打开管理页，输入访问码登录。应用随发布包内置全部 CSS 与 Blazor 静态脚本，本机断网时同样可用；浅色与深色主题默认跟随系统外观，也可通过左下角按钮随时手动切换并记住偏好。

### 生命周期与多标签页行为

- **关闭所有标签页不会停止服务**：MCP 服务由 `MiniMcp.Web` 后台进程持有。关闭全部浏览器窗口后，外部客户端仍可继续调用工具；重新打开管理页会同步当前运行中的 `RunId` 与日志。
- **停止 MCP 后管理页仍可用**：在概览页停止 MCP 仅关闭 MCP 监听器与受管隧道，管理页继续在线，可查看日志、调整配置或恢复历史修改。终止 `MiniMcp.Web` 进程时才会一并关闭它托管的 MCP 服务。
- **多标签页同步**：多个标签页同时打开管理页时共享实时状态。旧标签页携带过期 `RunId` 触发操作不会误停另一页刚启动的新会话。

### 四个核心页面

1. **概览（`/`）**
   - **尚未启动**：直接预览已保存配置中的待启动项目、监听地址、Bash 与恢复目录，点击**启动服务**生效；若配置文件尚不存在，提供直达设置页的引导。
   - **启动中**：显示当前阶段，并提供**取消启动**按钮。
   - **运行中**可查看当前项目、系统执行账号、会话与执行工具、可复制的 MCP 地址、`/healthz` 健康检查链接、`RunId`、独立的 Cloudflare 隧道控制（启动 / 停止 / 重试）及最近 5 条运行日志。若保存了新配置，原地展开待重启提示及**重启并应用配置**按钮。
   - 工作区下列出各个**工作会话**。每行显示当前调用、从发起到现在的耗时和最近一次结果。多个会话共用目录时会有提示。打开概览、新建会话或 Bash 结束后会重新核对分支。外部切换分支后可点**刷新分支**，发现分支变化时请核对目录并重新打开会话。
   - 在目标调用旁点**取消调用**。页面显示调用编号的前八位，服务核对完整的 `RunId` 与 `CallId`。排队中取消不会启动命令或写入补丁。运行中的 Bash 会清理进程树，已产生的副作用可能保留。文件安装开始后，等待补丁完成或回滚，再点**查看记录**核对实际结果。
   - **当前 Bash 调用**还会显示会话编号、相对工作目录和当前阶段的已用秒数。`.` 表示工作区根目录。“等待执行”表示正在等工作区写锁，进入“运行中”后重新计时。命令默认展开。点**收起命令**可在当前标签页收起该命令，状态随这条调用保留到执行结束。最后一次完成的调用会显示在**最近 Bash 调用**卡片中，包含退出码、耗时与完成时间，直到下一次调用。历史日志仅保留完成摘要。
   - **启动失败 / 清理未完成**：用户留在概览页原地即可看到故障详情与本次失败的最近日志，并通过**在运行日志中查看详情 →**一键带着 `runId` 跳转到日志页。若启动失败且资源清理未完成，主按钮会切换为**停止并清理残留资源**，清理完毕后再重试启动。
2. **运行日志（`/logs`）**
   - 宿主在内存中保留最近 **100 条**脱敏日志。可按运行、项目和工作区筛选。会话编号从每次启动时重新分配，先选运行再选工作会话，也可从概览直接点击会话编号。筛选条件保存在当前标签页的网址里，刷新后仍然有效。
   - 可勾选单条或多条后**复制选中**、**复制筛选结果**或**下载 `.log`**。每次工具调用结束写一条摘要。核验过的会话附项目、工作区和显示编号，执行工具附 `callId`。点击带有 `changeId` 的条目中的**查看记录**可前往相应工作区。省略原始会话句柄、对话元数据、凭据、命令、文件路径、正文、补丁和终端输出。
   - 受管隧道的连接、重试和故障摘要以 `cloudflared ·` 开头。CLI 和管理页均按连接器报告的级别显示，导出时保留这些摘要。[隧道诊断说明](cloudflare.md)
   - **清空日志缓存**会影响同一管理进程下所有标签页共用的内存缓存，因此需要二次确认。
3. **修改记录与恢复（`/recovery`）**
   - 恢复清单使用格式 2，记录目录身份以及 Git 分支或 detached HEAD 的提交。恢复前需核对实际工作区、文件内容和备份。遇到不可用的记录，先保留原件并按[排错指南](troubleshooting.md)检查。
   - 先用下拉列表选择项目和工作区，核对实际目录与分支。切换工作区会清空原来的反向预览。运行时使用正在生效的清单，停服后读取已保存配置。离线恢复无需启动监听器或加载本机凭据，确认前会重新检查配置修订与写入权。
   - 选择任意一条 `apply_patch` 提交记录后，右侧完整展示**未截断的反向预览 diff**（带原始换行符与控制字符转义标记），并自动检查当前文件是否与记录冲突。
   - 确认无误后点击**恢复所选记录…**并在弹出的确认框中再次确认。恢复过程会自动创建一条新的备份记录（可继续回溯）；若目标文件在预览后被外部修改或备份损坏，恢复会被拒绝，保护磁盘现状。
4. **运行配置（`/settings`）**
   - 在「项目与工作区」中添加项目，填写项目 ID，再为各工作区填写 ID 和已有目录。可在同一项目登记多个 Git worktree。移除登记不会删除目录或分支。
   - 检查草稿后核对每个工作区的绝对路径和分支。保存时运行中的服务仍使用原清单。核对待重启差异后，点击「重启并应用配置」。
   - 提供**检查草稿与本机依赖**（不写盘即校验）、**放弃草稿并重载**、**下载已保存配置**以及**保存并使用配置**。存在未保存修改时离开页面会触发离开确认，防止草稿丢失。

### 在本机创建和清理 Git worktree

已有目录可在**设置**中直接登记。要把同一仓库的两项任务放在不同目录，先保存或放弃当前草稿，再点**管理 Git worktree**。此页使用已保存的配置。运行中的 MCP 继续使用启动时的清单。

1. 选择一个已有提交的 Git 工作区，例如 `notes/main`。输入新工作区 ID `docs`、新分支 `task/docs` 和一个尚不存在的目录。父目录须已存在。相对路径按配置文件所在目录解析，Linux 使用默认配置目录时可填 `../../notes-docs`。
2. 点**预览创建**，核对来源、起点提交、分支和目标路径。确认**创建并登记**后，Git 从该提交创建关联工作区。原目录中的未提交修改不会带过去。若起点或目录已变，请重新预览。
3. 若服务正在运行，等当前任务结束后在概览点**重启并应用配置**。重启会使旧句柄失效。在两个对话中分别为 `notes/main` 和 `notes/docs` 打开工作会话。
4. 任务结束后，选择 `notes/docs` 并点**查看差异与清理条件**。核对文件状态、相对创建起点的差异及未合入来源分支的提交数。来源为 detached HEAD 时按起点提交比较。差异和文件状态各显示最多 16,000 个字符。日志入口可按工作区查看测试命令的退出码，详细测试输出仍保留在调用方。

[![创建工作区前核对 Git 提交、分支和目录](images/worktrees.png)](images/worktrees.png)

| 需要的结果 | 本机操作 |
| --- | --- |
| 下次继续原任务 | 点**保留工作区**，登记、目录和分支都保留 |
| 停止通过 MCP 使用该目录 | 在设置里点**解除登记**并保存，重启后生效。目录和分支保留 |
| 删除管理页创建的独立目录 | 先停止服务，选择工作区并检查差异。确认**解除登记并移除目录**后，先保存配置，再执行普通的 `git worktree remove`，保留分支和历史恢复记录 |
| 合并成果或删除分支 | 在 Git 中另行决定。管理页不会自动合并、删除分支、提交或推送 |

有未提交修改、未跟踪文件、被忽略的文件或特殊索引标志时，管理页会阻止清理。请特别检查 `artifacts/` 和构建目录。若需要保留未合并提交，记下分支名，后续仍可从该分支重新检出。出现部分完成提示时按[排错指南](troubleshooting.md)核对实际状态。

### 用两个对话跟踪一次修改

1. 下载[双项目配置](../examples/settings.multi.json)。把 `notes` 和 `handbook` 的目录改为本机两个已有项目的根目录，按 [Windows](windows.md) 或 [Linux](linux.md) 指南准备凭据并启动服务。让两个对话使用同一个 MCP 连接。
2. 在第一个对话中说“在 handbook 的 main 工作区打开会话，读 README.md 的前十行”。在第二个对话中说“在 notes 的 main 工作区打开会话，先读 preferences.json，再预演把主题改为 system”。请根据实际文件名调整任务。核对预演后再指示客户端提交。
3. 在 `notes/main` 中执行检查命令时，`handbook/main` 仍可独立工作。若另开会话也在 `notes/main` 执行命令，概览会标出共用目录。下图的会话 #2 正在运行，#3 等待执行。点 #3 旁的**取消调用**，核对 #2 仍在运行。

[![同一工作区内两个会话的 Bash 命令与单次取消入口](images/overview-bash.png)](images/overview-bash.png)

4. 在日志页先选运行，再选 `notes/main`，可同时查看 #2 的退出码和 #3 的取消结果。需要单独跟踪时，再选一个工作会话。在补丁提交行点**查看记录**，核对恢复页的项目、目录、分支与 `changeId`。查看预览不会改动文件。

[![按 notes/main 筛选，查看补丁提交与两条命令的结果](images/logs.png)](images/logs.png)

### 日志摘要

工具调用完成和受管隧道的连接诊断会生成以下摘要。管理页保留最近 100 条运行日志。从 CLI 启动的服务在终端输出摘要。

| 日志来源 | 级别 | 摘要格式与示例 | 省略内容 |
| --- | --- | --- | --- |
| 会话工具 | 信息 / 错误 | `open_session · 12 ms · 成功 · default/main · 会话 #2` | 会话句柄、对话标识与认证身份 |
| `find_files` / `search_text` | 信息 / 错误 | `search_text · 18 ms · 成功` | 目录、过滤条件、查询和结果 |
| `read_file` | 信息 / 错误 | `read_file · 9 ms · 成功`（失败或已取消时分别标记） | 文件路径与正文 |
| `read_image` | 信息 / 错误 | `read_image · 11 ms · 1920×1080 · image/png` | 文件路径与图片字节 |
| `list_skills` / `read_skill` | 信息 / 错误 | `read_skill · 6 ms · 成功` | 技能名称、说明、资料路径与正文 |
| `bash` | 信息 / 错误 | `bash · 73 ms · 退出码 0`（超时记为错误 `超时`） | 命令正文与 stdout/stderr |
| `apply_patch` | 信息 / 错误 | `apply_patch · 20 ms · 预演 · 2 个文件` / `apply_patch · 158 ms · 已提交 · 2 个文件 · changeId=<UUID>` | 补丁原文与文件路径 |
| 受管隧道 | 信息 / 警告 / 错误 | `cloudflared · 已连接 Cloudflare 边缘节点 · 连接 #0 · quic` | URL、请求头、凭据与原始输出 |

## 3. MCP 客户端连接与工作会话

客户端通过 Streamable HTTP 连接 MCP 端点：

- `Local` 模式：`http://127.0.0.1:<port>/mcp`，每次请求携带 `Authorization: Bearer <local-mcp-token 内容>`。
- `CloudflareAccess` 模式：`https://<你的域名>/mcp`，经 Cloudflare Managed OAuth 登录后由边缘网关附加 `Cf-Access-Jwt-Assertion`。
- 健康检查：`http://127.0.0.1:<port>/healthz`（返回 `200 OK` 与 `{"status":"ok"}`）。

### 建立和关闭会话

连接后确认客户端发现了十一个工具。每个对话独立打开工作会话并保存返回的标识。HTTP 连接断开后可以在同一服务实例上续用仍有效的会话。换任务、换工作区或重启服务后重新打开会话。

### `list_projects`

不需要参数。从 `projects[].workspaces[]` 选择 `available` 为真的工作区。Git 分支显示在 `branch`，detached HEAD 显示在 `commit`。结果只包含已登记的项目和工作区，不会自动开放同一仓库的其他检出目录。

### `open_session`

使用清单中的项目和工作区 ID。以[单项目示例](configuration.md)为例，打开 `default/main` 后，可在同一客户端继续为其他工作区分别建立会话。

调用 `open_session` 时传入 `{"project_id":"default","workspace_id":"main"}`。保存返回的 `project_id`、`workspace_id` 和 `session_id`。

每次调用 `list_skills`、`read_skill`、`find_files`、`search_text`、`read_file`、`read_image`、`bash` 或 `apply_patch` 都要带上这三个标识。各工具的其他参数见下文。路径用 `/` 分隔。

例如，以下是读取 README 开头的 `read_file` 参数。把示例 UUID 替换成上一步实际返回的值。

```json
{
  "project_id": "default",
  "workspace_id": "main",
  "session_id": "5f096058-5ccc-4432-a53d-7a5afcf01233",
  "path": "README.md",
  "start_line": 1,
  "end_line": 10
}
```

上述工具在 `structuredContent` 中返回目标项目和工作区、`callId`、`outcome`、进程清理状态 `cleanup`，以及下文所列的业务字段 `data`。Bash 非零退出仍返回 `Completed`，需检查 `data.exitCode`。超时返回 `TimedOut` 和已捕获输出。执行层拒绝或失败时，`isError` 为真，错误文本带分类，可以从 `_meta["minimcp/outcome"]` 和 `_meta["minimcp/cleanup"]` 读取分类与清理状态。已经分配调用 ID 的错误还会带上 `_meta["minimcp/callId"]`。客户端可能把工具错误包装成异常，请单独保留同批其他调用的结果。若已产生补丁记录，`_meta["minimcp/patch"]` 可用于核对变更 ID、文件状态与清单验证结果。

每个运行实例最多保留 128 个工作会话，连续空闲 30 分钟后失效。服务重启后旧句柄全部失效。缺少或错配标识会被拒绝。遇到身份或工作区变化时先核对目标，再重新建立会话。写入结果不确定时先检查文件与原恢复目录，避免重复提交。

### `close_session`

结束任务时仅传入 `session_id`。服务取消该会话中排队的工作和运行中的 Bash，等待已开始的文件安装收尾，保留工作区文件。其他会话继续执行。

### `list_skills`

只需传入三个会话标识。服务读取工作区下 `.agents/skills/<名称>/SKILL.md` 的头部，按名称排序。返回的 `data.skills` 每项仅含 `name` 和 `description`。`data.invalid` 表示跳过的无效项数。缺少技能目录时列表为空。直属子目录超过 128 个时，整份列表为空且 `data.tooMany` 为真。

例如，将以下内容保存为工作区的 `.agents/skills/build/SKILL.md`。名称要与目录名一致，使用小写英文字母、数字和连字符，最多 64 个字符，连字符不可连续或放在首尾。头部需在前 4 KiB 内结束，说明最多 1,024 个 UTF-16 代码单元。

```markdown
---
name: build
description: 查看本项目的构建步骤
---
先查看 references/checks.md 里的测试说明。
```

### `read_skill`

在调用 `list_skills` 的同一会话内，给三个标识加上 `"name": "build"` 读取正文。确认需要更多资料时再指定 `file`。路径相对于这一项的技能目录。

如果提示尚未列出技能，先调用 `list_skills`。如果提示名称不在当前索引中，请核对返回的名称、`invalid` 和 `tooMany`。空列表也是有效结果，目录未变化时无需重复列举。

以下示例假设资料文件存在，`call` 返回工具的 `structuredContent`，遇到错误即停止。

```js
const session = { project_id, workspace_id, session_id };
const { data } = await call("list_skills", session);
if (data.skills.some(skill => skill.name === "build")) {
  const args = { ...session, name: "build" };
  const main = await call("read_skill", args);
  const guide = await call("read_skill", { ...args, file: "references/checks.md" });
}
```

返回的 `data` 含 `name`、`description`、`file` 与 `content`。只读 UTF-8 的 `.md` 和 `.txt` 文件，每份上限 64 KiB。重新列目录会清除该会话的已读状态，读取资料前需要再次打开对应的 `SKILL.md`。如果说明变化导致 `Conflict`，请重新列目录并核对内容。

### `find_files`

按路径查找文件，返回 `data.paths` 中的工作区相对路径。`name` 按路径子串匹配，忽略大小写。`max_depth` 可以设为 0 到 64，设为 0 只看指定目录下一层文件，省略时递归查找。`limit` 默认 100。

两个搜索工具都接受以下范围参数。

| 参数 | 用法 |
| --- | --- |
| `directory` | 从指定工作区相对目录开始，默认 `.` |
| `glob` | 忽略大小写。`*.cs` 匹配任意深度的文件名。带 `/` 时相对于 `directory` 匹配路径，例如 `src/**/Test?.cs` |
| `limit` | 返回项数上限，1 到 200 |

搜索只查当前工作区，跳过隐藏项、链接、受保护文件以及 `bin`、`obj`、`node_modules`、`build`、`target`、`out`、`dist`、`vendor` 和 `third_party` 目录。两个工具都跳过超过 256 KiB 的文件。`find_files` 会列出空文件，`search_text` 会跳过空文件并计入 `skipped`。每次最多遍历 25,000 个目录项，文本搜索还限制在 4,096 个文件和 32 MiB 内。返回的路径与片段合计最多 16,000 个 UTF-16 代码单元。

**判断结果是否完整**　`skipped` 统计无法处理的候选项，如过大或不可读的文件。`scanLimited` 表示达到扫描上限，`truncated` 表示还有匹配项因返回上限被省略。任一情况出现时，都应先缩小搜索范围，再判断是否真的没有匹配项。

### `search_text`

`query` 必填，长度 1 到 512，按行搜索 UTF-8 文本。默认区分大小写并按字面匹配，`case_sensitive=false` 忽略大小写，`regex=true` 启用 .NET 非回溯正则表达式。`context_lines` 指定命中行前后各带几行，默认 0，可设为 0 到 5。`limit` 默认 50。

`data.matches` 每个命中行返回一次。`path` 是相对路径，`line` 是命中行，`startLine` 是片段 `content` 的起始行，行号均从 1 开始。单条片段最长 2,048 个 UTF-16 代码单元。`clipped=true` 时可按行号再用 `read_file` 核对原文。

### 客户端如何引用 `@文件`

以 MiniMcp 源码为例。在同一工作会话中找出工具入口，定位方法，再预览命中行。与上面的技能示例一样，`call` 返回 `structuredContent`。

```js
const session = { project_id, workspace_id, session_id };
const files = await call("find_files", { ...session, directory: "src", name: "WorkspaceTools.cs" });
const path = files.data.paths[0];
if (path) {
  const result = await call("search_text", { ...session, glob: path, query: "SearchText(", context_lines: 2 });
  const hit = result.data.matches[0];
  if (hit) {
    const preview = await call("read_file", { ...session, path, start_line: hit.line, end_line: hit.line });
    console.log(path, hit.line, preview.data.content);
  }
}
```

客户端负责显示候选、选区与预览。发送引用前，请在原工作区重新读取所选行并与预览逐字核对。工作区或内容有变化时请重新选择。需要核对历史提交时，应另行读取该版本的文件。

### `read_file`

按行读取项目内 UTF-8 文本文件。

| 参数 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `path` | string | 必填 | 相对项目根目录的文件路径（使用 `/`）。 |
| `start_line` | int | `1` | 起始行号（从 1 开始，包含）。 |
| `end_line` | int? | `null` | 结束行号（包含；省略则读至文件末尾或字符上限）。 |

- 单文件大小上限 **256 KiB**；单次返回正文上限 **16,000 个 UTF-16 字符**。
- 返回结构包含 `path`、`startLine`、`endLine`、`totalLines`、`truncated`、`content`。

### `read_image`

读取项目内 PNG、JPEG 或静态 WebP 图片（按魔数与头结构校验，不依赖扩展名）。

| 参数 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `path` | string | 必填 | 相对项目根目录的图片路径（使用 `/`）。 |

- 单文件上限 **4 MiB**，单边最长 **4,096 像素**，总像素上限 **1,200 万**；拒绝动画 WebP、符号链接与受保护路径。
- 响应 `content` 返回摘要文本块与原生 MCP `image` 块，`structuredContent.data` 仅返回元数据（`path`、`mediaType`、`width`、`height`、`byteCount`、`sha256`），不重复输出 Base64。

### `bash`

启动一次全新的非交互 Bash（`--noprofile --norc`，标准输入关闭）执行命令，可用于项目构建、Git 查询或脚本命令；查找文件和搜索文本优先使用 `find_files` 和 `search_text`。

| 参数 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `command` | string | 必填 | 要执行的 Bash 脚本（1–65,536 UTF-8 字节，不含 NUL 字符）。 |
| `workdir` | string | `"."` | 相对项目根目录的工作目录，必须已存在且不含符号链接。 |
| `timeout_seconds` | int | `30` | 执行超时秒数，范围 `1`–`600`。 |

- 同一运行实例中的 `bash` 与 `apply_patch` 共享工作区变更锁，按序排队执行。
- 服务启动时取得工作区写入权，停服收尾后释放。同一目录已由另一个配合该约定的实例管理时，第二个写入实例无法启动。离线恢复确认也会检查占用情况。
- 返回结构包含 `exitCode`（超时时为 `null`）、`stdout`、`stderr`、`timedOut`、`outputTruncated`。`stdout` 与 `stderr` 各自最多保留 **16,000 个 UTF-16 字符**。
- 命令结束、超时、客户端取消或服务正常停服时，会自动终止同进程组（Linux `setsid`）或 Job Object（Windows）中的子进程。
- **注意**：通过 `bash` 或 Git 命令修改文件不会生成补丁恢复记录，恢复责任由调用方承担。

### `apply_patch`

以统一补丁语法批量新增、更新、移动或删除项目内的 UTF-8 文本文件。

| 参数 | 类型 | 默认值 | 说明 |
| --- | --- | --- | --- |
| `patch` | string | 必填 | 以 `*** Begin Patch` 开头、`*** End Patch` 结尾的补丁文本。 |
| `dry_run` | bool | `false` | `true` 生成完整差异、统计和版本标识，不写入磁盘。`false` 执行备份并提交。 |
| `expected_revision` | string | 省略 | 提交时传回同一工作会话预演得到的 `data.revision`。预演时不要传。省略时按当前文件执行。 |

**按预演结果提交。** 预演与提交使用相同的项目、工作区、会话和补丁正文。以下示例中 `call` 返回工具的 `structuredContent`，遇到工具错误立即停止。

```js
const args = { project_id, workspace_id, session_id, patch };
const preview = await call("apply_patch", { ...args, dry_run: true });
if (!preview.data.revision) throw new Error("缺少预演版本，请核对服务端版本并重新预演");
// 在此检查 preview.data.diff，确认后再提交。
const result = await call("apply_patch", {
  ...args, expected_revision: preview.data.revision
});
console.log(result.data.commit.changeId);
```

预演不会锁住文件。收到 `Conflict` 时先读回文件，检查修改来源，必要时更新补丁并重新预演。不要删掉版本参数来重试。若旧服务端未返回 `data.revision`，要求核对预演的客户端应停止写入。

下面的补丁会新增 `Greeting.cs`，并将 `README.md` 中唯一一行“旧内容”改为“新内容”。同一批次也支持使用 `*** Move to:` 移动文件或使用 `*** Delete File:` 删除文件。

```text
*** Begin Patch
*** Add File: Greeting.cs
+internal static class Greeting
+{
+    public static string Hello() => "Hello, MiniMcp!";
+}
*** Update File: README.md
@@
-旧内容
+新内容
*** End Patch
```

### 补丁限制与回执

- 单批补丁文本上限 **1 MiB**（UTF-8），最多 **64 个文件操作**；每个文件单文件上限 **256 KiB**；单批内每个路径只能被触及一次（链式移动需拆分为多次调用）。
- 完整 review diff 上限 **256 KiB**（UTF-8）；超出预览或计算预算时会拒绝并提示拆分补丁。
- 工具返回 `dryRun`、`diff`、`changes`、`statistics` 和 `commit`。`changes` 列出逐文件变更；预演时 `commit` 为 `null`。
- 实际提交（`dry_run=false`）在锁内复核文件，将原始字节与清单写入恢复目录，再安装变更。成功返回的 `commit` 包含 `runId`、`changeId`、`state` 和 `cleanupIncomplete`；最后一项为 `true` 表示变更已提交，临时文件仍需清理。
- 登记目录是 Git 工作区根时，建立会话、补丁和恢复需要能从服务账号的 `PATH` 调用 `git`。目录替换、切换分支、初始化 Git 仓库或改变 detached HEAD 的提交后，旧会话的写操作会被拒绝。普通目录无需 Git。
- 排队时取消不会创建记录。开始安装首个文件前仍可取消，已进入应用阶段的记录会写明回滚结果。安装开始后会完成整批或尝试回滚，取消请求本身无法证明文件未改动。
- 若调用过程中发生网络断开或最终确认异常，请先在本机管理页的**修改记录**中核对对应 `changeId` 与磁盘文件状态，避免盲目重试导致重复修改。
