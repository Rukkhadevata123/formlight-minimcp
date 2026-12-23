# 通过 Cloudflare 远程接入

这份指南使用 Cloudflare Access 保护 `mcp.example.com`，用远程管理的 Tunnel 将公网请求转发到运行 MiniMcp 的电脑。请将示例中的域名、团队名和路径替换为你自己的值。建议先创建 Access 应用和允许策略，再添加公网路由。

```mermaid
flowchart TD
    Client["ChatGPT / 远程 MCP 客户端"] -->|"HTTPS + Managed OAuth"| Access["Cloudflare Access 边缘鉴权"]
    Access -->|"附加 Cf-Access-Jwt-Assertion"| Tunnel["Cloudflare Tunnel"]
    Tunnel --> Connector["本机 cloudflared 进程"]
    Connector -->|"转发至 http://127.0.0.1:8000"| Mcp["MiniMcp 源站 (/mcp · 验签 JWT)"]
```

前提条件：一个由 Cloudflare 托管且处于 Active 状态的域名、Zero Trust 团队、可用的身份提供商，以及允许添加自定义 MCP 的客户端账户（例如 ChatGPT）。MiniMcp 本身不调用 OpenAI API，不需要 OpenAI API key。

> 重要：Tunnel 的公网路由只能指向 MiniMcp 的 **MCP 监听端口**（例如 `127.0.0.1:8000`），绝不要指向 Blazor 管理页端口（默认 `8765`）。管理端只面向本机回环地址，并会直接拒绝带有 Cloudflare 代理头的请求。

## 1. 配置团队与登录方式

在 [Cloudflare Dashboard](https://dash.cloudflare.com/) 确认域名状态为 Active。进入 **Zero Trust** 完成团队初始化并记下团队域名，例如 `my-team.cloudflareaccess.com`。在 MiniMcp 的 `authentication.team` 中只填写前缀 `my-team`。

在 **Integrations → Identity providers** 配置已有的登录方式，或添加 [One-time PIN](https://developers.cloudflare.com/cloudflare-one/integrations/identity-providers/one-time-pin/) 邮箱验证码，并确认你自己的邮箱可以完成登录。

## 2. 创建 Access 应用

1. 在 **Zero Trust → Access controls → Applications** 新建应用，选择 **Self-hosted**（自托管应用），填写公开 hostname `mcp.example.com`，Path 留空以保护整个域名。应用名称可填 `Personal MiniMcp`。
2. 创建并关联一条允许策略：Action 选 `Allow`，Include 选 `Emails`，填入允许使用服务的完整邮箱，勾选上一步配置的身份提供商并保存。页面名称如有调整，可参考 [Cloudflare 自托管应用文档](https://developers.cloudflare.com/cloudflare-one/access-controls/applications/http-apps/self-hosted-public-app/) 与 [策略说明](https://developers.cloudflare.com/cloudflare-one/access-controls/policies/)。
3. 打开应用详情或编辑页的 **Additional settings**，复制 **Application Audience (AUD) Tag**。AUD 用于 MiniMcp 在源站校验 Access JWT，不是 Tunnel token；重建 Access 应用后需要重新复制 AUD。

## 3. 启用 Managed OAuth

在应用列表找到该应用，选择 **⋯ → Edit → Advanced settings**，开启 **Managed OAuth** 并保存。Cloudflare 会负责 OAuth 登录并在请求到达源站前附加 `Cf-Access-Jwt-Assertion` 请求头。需要支持 RFC 8707 的 OAuth 客户端，详见 [Cloudflare Managed OAuth 文档](https://developers.cloudflare.com/cloudflare-one/access-controls/applications/http-apps/managed-oauth/)。

在 **Allowed redirect URIs** 中填入客户端连接管理页显示的准确回调地址。例如 ChatGPT 可能使用带连接 ID 的 `https://chatgpt.com/connector/oauth/{callback_id}`，或 `https://chatgpt.com/connector_platform_oauth_redirect`，请以 [OpenAI 回调说明](https://developers.openai.com/plugins/build/auth#redirect-url)及实际页面显示为准。能填精确地址时优先填写精确地址；仅在需要本机 OAuth 调试客户端时再开启 localhost / loopback 回调。

## 4. 创建 Tunnel 并保存 token 文件

在 **Networking → Tunnels** 创建一个远程管理的 Tunnel，连接器选择 `cloudflared`。若复用已有 Tunnel，可打开详情并选择 **Add a replica** 查看安装命令；其中以 `eyJ...` 开头的完整字符串才是 Tunnel token（UUID 仅是 Tunnel ID）。参考 [Tunnel token 说明](https://developers.cloudflare.com/tunnel/reference/tunnel-tokens/)。

将 token 单独保存到项目目录、恢复目录和配置/本机凭据文件之外的私有文件中，文件内容仅包含完整 token，不要将其粘贴到项目仓库、截图或命令历史中：

- **Linux**：

  ```bash
  install -d -m 700 "$HOME/.config/minimcp"
  umask 077
  systemd-ask-password 'Tunnel token:' > "$HOME/.config/minimcp/tunnel-token"
  chmod 600 "$HOME/.config/minimcp/tunnel-token"
  ```

- **Windows**：在 `%LOCALAPPDATA%\MiniMcp\`（或你选定的其他项目外私有目录）创建 `tunnel-token` 文件，用受信任的文本编辑器粘贴 token 并保存，在文件属性的“安全”选项卡中限制其他账户读取。

## 5. 添加公网路由

进入该 Tunnel 的 **Routes → Add route → Published application**，按以下信息配置：

| 字段 | 示例值 |
| --- | --- |
| Public hostname | `mcp.example.com`（Path 留空） |
| Service type | `HTTP` |
| Service URL | `http://127.0.0.1:8000` |

`127.0.0.1` 指运行 `cloudflared` 的电脑，端口必须与 `settings.json` 中的 `port` 一致。Cloudflare 完整托管 DNS 时会自动创建对应记录；其他 DNS 形态可参考 [Cloudflare 路由文档](https://developers.cloudflare.com/cloudflare-one/networks/routes/add-routes/)。不要将 `Local` 模式暴露到公网。

## 6. 配置并启动 MiniMcp

编辑 v3 `settings.json`（也可在浏览器管理页的**设置**页填写，或参考 [examples/settings.cloudflare.json](../examples/settings.cloudflare.json)）：

```json
{
  "schemaVersion": 3,
  "projects": [
    { "id": "default", "workspaces": [{ "id": "main", "root": "/absolute/path/to/my-project" }] }
  ],
  "port": 8000,
  "bashPath": "",
  "authentication": {
    "mode": "CloudflareAccess",
    "publicOrigin": "https://mcp.example.com",
    "team": "my-team",
    "audience": "replace-with-your-access-aud"
  },
  "tunnel": {
    "enabled": true,
    "executablePath": "",
    "tokenFilePath": "/absolute/path/to/tunnel-token"
  },
  "recoveryDirectory": ""
}
```

同一地址下所有项目共用 Access 策略和隧道。仅登记允许这些账号访问的目录，详见[多项目配置](configuration.md)。

- `publicOrigin` 只填 HTTPS 根地址（例如 `https://mcp.example.com`），不要带 `/mcp`、查询参数或凭据。
- `tunnel.enabled` 为 `true` 时，MiniMcp 会在启动 MCP 后自动以 `tokenFilePath` 拉起 `cloudflared`，停服时一并清理。`tunnel.executablePath` 留空时自动从 `PATH` 查找 `cloudflared`。Linux 启用受管隧道需要 `/usr/bin/setsid`。
- 如果你使用系统服务或外部进程独立管理 `cloudflared`，可将 `tunnel.enabled` 设为 `false`，同时保留 `authentication.mode = "CloudflareAccess"`。

启动前先校验配置。下例使用 Windows 自包含版。框架依赖版使用 `.\cli\minimcp.exe`，其他平台的路径见[使用指南](usage.md)。

```powershell
# 从源码运行可替换为 dotnet run --project src/MiniMcp.Cli --no-build --
.\app\minimcp.exe check --config C:\path\to\settings.json
```

`check` 会校验字段格式、项目路径、`bash`、`cloudflared` 以及 token 文件是否可读非空，但不会联网验证 Access 登录或 Tunnel 路由。校验通过后，可通过 CLI 启动：

```powershell
.\app\minimcp.exe run --config C:\path\to\settings.json
```

或启动浏览器管理页 `MiniMcp.Web`，在**概览**页启动服务。管理页支持**独立启停或重试受管隧道**，不会中断正在运行的本机 MCP 监听器；概览页中显示的公网地址会明确标注“待客户端验证”。

受管模式下，在 CLI 终端或管理页的**运行日志**中查找 `cloudflared ·`，即可按本次 `RunId` 查看连接建立、断开、重试和转发失败的摘要。MiniMcp 从连接器的 JSON 输出读取级别，并显示可识别的故障原因，例如 DNS 解析失败、连接超时或源站拒绝连接。已识别的连接编号和协议也会显示。使用支持 JSON 日志的 cloudflared（2025.6.1 或更新版本）可获得上述详情。[Cloudflare 日志说明](https://developers.cloudflare.com/tunnel/observability/)

每个连接器进程按 10 秒窗口合并相同摘要，每个级别最多记录 8 条。地址、请求头、凭据及其他原始输出不会写入 MiniMcp 的日志或导出文件。若需追查摘要以外的细节，可在 Cloudflare Dashboard 的 **Networking → Tunnels → 对应隧道 → Live logs** 查看实时日志。

## 7. 连接 ChatGPT 或其他 MCP 客户端并验证

以 ChatGPT 网页版为例：

1. 在 [ChatGPT Plugins / Connectors](https://chatgpt.com/plugins) 中添加自定义 MCP 服务器，填写名称，Server URL 填 `https://mcp.example.com/mcp`，认证方式选择 **OAuth**。具体入口与权限以 [OpenAI 自定义 MCP 指南](https://developers.openai.com/api/docs/guides/custom-mcp-server)为准。
2. 根据连接页面显示的回调地址补全第 3 步的 **Allowed redirect URIs**，完成 OAuth 授权。在个人或工作区插件列表中安装创建好的插件，然后在对话里选用它。
3. 确认客户端已刷新工具清单，能看到十个工具。调用 `list_projects` 并用返回的项目和工作区 ID 调用 `open_session`。以下调用都要带上 `project_id`、`workspace_id` 和 `session_id`。
   - 调用 `list_skills`。如项目有技能，用 `read_skill` 按名打开正文，确认只返回当前工作区的内容。
   - 用 `find_files` 查找测试文件，调用 `search_text` 搜索已知文本，再用 `read_file` 读取命中行，核对正文与行号。
   - 调用 `bash` 执行简单只读命令（例如列目录或 `git status`），核对 `stdout`、`stderr` 与 `exitCode`。
   - 先以 `dry_run=true` 调用 `apply_patch`，检查完整差异。用同一会话提交原补丁，给 `expected_revision` 传入预演返回的 `data.revision`。随后在本机打开 MiniMcp 网页端的**修改记录**页，查看完整反向预览并按需确认恢复。
4. 调用 `close_session` 结束任务。源站使用已验证的 Access JWT 中的 `sub` 识别调用者。若建立会话时客户端提供了 `_meta["openai/session"]`，续用和关闭时也必须提供相同值。

在运行 MiniMcp 的电脑上可用以下命令辅助定位网关与源站问题：

```bash
curl --fail http://127.0.0.1:8000/healthz
curl -i http://127.0.0.1:8000/mcp
curl -i https://mcp.example.com/.well-known/oauth-authorization-server
```

预期结果：

- `http://127.0.0.1:8000/healthz` 返回 `200 OK` 与 `{"status":"ok"}`。
- 未携带有效 `Cf-Access-Jwt-Assertion` 的本机 `/mcp` 请求返回 `401 Unauthorized`。
- OAuth 发现地址返回 Cloudflare 提供的授权服务器元数据。

受管隧道显示运行中仅表示本机 `cloudflared` 进程存活，不代表公网路由或 OAuth 策略已通畅；排障细节见[排错指南](troubleshooting.md)。
