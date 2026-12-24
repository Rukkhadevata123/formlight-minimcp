# 从源码构建与跟踪请求

CLI 和 Blazor 管理页都通过 `MiniMcp.Runtime` 启动服务，直接在进程内调用 `Formlight.Execution`。安装发布包可直接看 [Windows](windows.md) 或 [Linux](linux.md) 指南。

## 准备同级目录

在空的父目录中执行。已有检出时保留自己的工作区；`formlight-execution` 对应的固定提交以 [CI 工作流](../.github/workflows/ci-release.yml) 中的 `ref` 为准。两个产品都要构建时，它们可以共用同一份 `formlight-execution` 源码。

```sh
git clone https://github.com/Rukkhadevata123/formlight-minimcp.git
git clone https://github.com/Rukkhadevata123/formlight-execution.git
# 按 ../.github/workflows/ci-release.yml 中固定的 formlight-execution 提交检出（或直接使用兼容的最新提交）
git -C formlight-execution checkout --detach <CI 中的 formlight-execution 提交>
cd formlight-minimcp
dotnet build MiniMcp.slnx -c Release
dotnet run --project tests/MiniMcp.ProtocolChecks -c Release --no-build -- --filter mcp_sessions
```

需要 .NET 11 SDK、Git 和 Bash。Windows 使用 Git for Windows，Linux 需有 `/usr/bin/setsid`。测试会自行创建临时项目与本机凭据。日常运行请先准备[配置和令牌](configuration.md)，在 MiniMcp 仓库根目录执行。

```sh
dotnet run --project src/MiniMcp.Cli -c Release --no-build -- check --config /path/to/settings.json
dotnet run --project src/MiniMcp.Web -c Release --no-build -- --config /path/to/settings.json --port 8765
```

## 从入口到一次 Bash 调用

1. [CLI](../src/MiniMcp.Cli/Program.cs) 提供 `check` 和 `run`。在 [Web](../src/MiniMcp.Web/Program.cs) 中，由 [RuntimeController](../src/MiniMcp.Web/RuntimeController.cs) 统一管理运行状态。关掉标签页不会停服，停止 MCP 后仍可在管理页检查配置和修改记录。
2. [ConfigurationStore](../src/MiniMcp.Runtime/Configuration/ConfigurationStore.cs) 读取 v3 清单。[McpRuntime](../src/MiniMcp.Runtime/McpRuntime.cs) 启动 HTTP 监听器、执行实例和可选隧道。运行期间使用启动时的配置，保存新设置后要重启才生效。
3. [WorkspaceTools](../src/MiniMcp.Runtime/Tools/WorkspaceTools.cs) 把已认证的请求绑定到工作区。`open_session` 取得工作会话，后续操作都要提供 `project_id`、`workspace_id` 和 `session_id`。请求里的对话标识只辅助区分会话。
4. [执行库](https://github.com/Rukkhadevata123/formlight-execution) 校验会话，在工作区排队并启动命令，等待进程及输出清理。MiniMcp 的 `bash` 始终是前台调用。Agent Web 的后台任务由 Agent 宿主管理。
5. [ToolResults](../src/MiniMcp.Runtime/Tools/ToolResults.cs) 转换结果，[ToolCallLogging](../src/MiniMcp.Runtime/Tools/ToolCallLogging.cs) 关联显示编号、调用和变更。排查时用管理页运行 ID 和工具返回的 `callId` 对照，避免分享会话句柄。

## 两个产品同时使用一个项目

MiniMcp 运行时会申请清单里所有工作区的写入权。Agent Web 在执行时按需申请工作区。一个目录被占用时，选择以下方法之一。

- 保持 MiniMcp 运行，让 Agent CLI 通过 `--minimcp-config` 使用它的 `Local` 端点。
- 让两个宿主各管一个 worktree。只给各自的宿主登记需要的目录。
- 在概览停止 MCP，确认清理完成后再从 Agent 打开该目录。关闭单个会话不会释放服务持有的目录。

两者各自管理配置、凭据和历史。查找补丁时使用原宿主的恢复目录。遇到不确定的写入，先核对[恢复记录](security.md)和实际文件。

`find_files` 和 `search_text` 在已绑定的 Execution 会话中以只读方式扫描工作区。每次搜索对应一次调用，沿用现有的身份校验、取消和关闭流程。客户端收到相对路径与行号后，可在同一会话里用 `read_file` [预览引用](usage.md#find_files)。搜索不占 Bash 写锁，扫描期间文件可能变化。

两个宿主共用 Execution 的 [SkillDirectory](https://github.com/Rukkhadevata123/formlight-execution/blob/main/src/Formlight.Execution/SkillDirectory.cs)。MiniMcp 仅提供会话绑定的[项目技能](usage.md#list_skills)，无需通过 Bash 探测目录。Agent 负责合并自己的全局技能、处理同名覆盖并按本轮预算选择可见条目。

MiniMcp 的 [`apply_patch`](usage.md#apply_patch) 在预演时返回执行库生成的版本，在写入时转交可选的 `expected_revision`。Agent 另外为模型维护当轮一次性的 `preview_id`，由适配器传递实际版本。它的 `commit_patch` 属于 Agent 工具集，MiniMcp 客户端仍然只需调用 `apply_patch`。

## 实现参考

共享执行库用 C# 实现补丁引擎与进程清理。补丁格式参考 [OpenAI Codex apply-patch 解析器](https://github.com/openai/codex/blob/main/codex-rs/apply-patch/src/parser.rs)（Apache-2.0）。一次性 Bash 的接口设计参考 [DeepSeek Harness tool-bash](https://github.com/deepseek-ai/deepseek-harness/blob/master/packages/shell/tool-bash/README.md)（MIT）。进程组清理使用 Linux [`setsid`](https://man7.org/linux/man-pages/man1/setsid.1.html) 与 Windows [Job Objects](https://learn.microsoft.com/en-us/windows/win32/procthread/job-objects)。
