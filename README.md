# MiniMcp

MiniMcp 是运行在 Windows 和 Linux 上的 MCP 服务器。用一个连接，多个对话就能分别读取本地项目、运行命令和修改文件。你可以在本机管理页查看每个对话正在操作的目录、取消命令、审阅和恢复补丁。

不同工作区可以并行执行。同一个目录里的 Bash 和补丁会排队，查找和读取文件仍然可用。要在同一仓库并行改代码，可以在管理页为不同任务创建独立的 Git worktree。

[Windows 安装](docs/windows.md) · [Linux 安装](docs/linux.md) · [接入客户端](docs/usage.md) · [远程接入](docs/cloudflare.md) · [排错](docs/troubleshooting.md)

## 第一次连接

1. 从[最新稳定版](https://github.com/Rukkhadevata123/formlight-minimcp/releases/latest)下载对应平台的归档和 `SHA256SUMS`。按平台指南校验、解压，准备 Git Bash 或 Linux Bash。带 `-self-contained` 的包已含运行时。
2. 把[本机示例](examples/settings.local.json)保存到工作区外的私有目录，命名为 `settings.json`，把 `root` 改为已有目录。按[配置说明](docs/configuration.md)在配置旁生成 `local-mcp-token`。也可以从[两个项目](examples/settings.multi.json)开始。
3. 运行 `minimcp check` 校验配置。启动 `MiniMcp.Web`，打开 `http://127.0.0.1:8765`，输入终端显示的管理访问码，点击「启动服务」。无需管理页时可直接运行 `minimcp run`。自定义配置路径请给相应命令加 `--config PATH`。
4. 本机客户端通过 Streamable HTTP 连接 `http://127.0.0.1:8000/mcp`，使用 `Authorization: Bearer <令牌文件内容>`。管理访问码只用于管理页。远程客户端请使用 [Cloudflare Access](docs/cloudflare.md)，不要公开本机端口。

可以先让客户端「列出项目，在 default/main 打开新会话，读取 README.md 的前十行」。换一个对话时单独建立会话。查看[完整调用示例](docs/usage.md)和[管理页截图](docs/screenshots.md)。

![在概览中查看两个项目的独立工作会话](docs/images/overview.png)

## 十个工具

| 操作 | 工具与结果 |
| --- | --- |
| 选择目录 | `list_projects` 列出项目、工作区和 Git 状态。`open_session` 打开已有工作区，不切换分支 |
| 读取项目技能 | `list_skills` 查看工作区的技能名称和说明。`read_skill` 按需读取技能正文和资料 |
| 查找与读取 | `find_files` 按路径或 glob 找文件。`search_text` 按字面文本或正则表达式找出命中行。`read_file` 分行读 UTF-8 文本 |
| 执行与修改 | `bash` 执行命令，检查退出码和清理状态。`apply_patch` 可预演、核对版本并记录修改 |
| 结束任务 | `close_session` 取消等待中的操作和运行中的命令，等正在安装的补丁收尾。文件改动会保留 |

**升级到 2.4.1**　停止旧服务，换用新程序目录，沿用现有配置和恢复目录。客户端刷新工具列表后重新打开工作会话。[`find_files`](docs/usage.md#find_files) 现在能找到空文件，[`read_skill`](docs/usage.md#read_skill) 会区分尚未列出技能和名称不在索引中。工具参数不变。

**只连接可信客户端。** 通过认证的客户端可以使用全部工具。Bash 拥有服务账号的文件和网络权限。只有通过补丁工具记录的修改才有对应的恢复记录。使用前请了解[安全边界与恢复范围](docs/security.md)。

## 从源码运行

MiniMcp 负责 MCP 接入、认证和本机管理。[Formlight Execution](https://github.com/Rukkhadevata123/formlight-execution) 负责工作会话、进程和补丁恢复。开发时按[源码构建指南](docs/architecture.md)把两个仓库放在同一父目录，再运行[协议检查、浏览器验收与发布包测试](docs/testing.md)。使用发布包只需下载 MiniMcp。

[Formlight Agent](https://github.com/Rukkhadevata123/formlight-agent) 是使用同一执行库的编程助手。MiniMcp 本身不调用模型，客户端负责选择模型和安排工具调用。

[MIT 许可证](LICENSE)
