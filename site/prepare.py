"""Stage the repository's Markdown and public assets for Formlight Folio."""

import argparse
import json
import re
import shutil
from pathlib import Path

# Folio-specific card and sharing metadata, keyed by repository-relative path.
DOCUMENT_METADATA = {
    "README.md": {
        "title": "MiniMcp 快速开始",
        "description": "了解 MiniMcp 的三工具能力、快速准备 v2 配置与本机凭据，启动 Blazor 浏览器控制台或 CLI 连接 MCP 客户端。",
        "category": ["入门"],
        "tags": ["快速开始", "Blazor WebUI", "CLI"],
        "star": True,
        "share_image": "docs/images/overview.png",
    },
    "docs/usage.md": {
        "title": "使用指南",
        "description": "掌握 CLI 与 Blazor 管理页四页操作、实时 Bash 活动与工具调用日志摘要，以及 read_file、bash、apply_patch 完整参数参考。",
        "category": ["核心指南"],
        "tags": ["Blazor WebUI", "CLI", "MCP 工具", "补丁恢复"],
        "star": True,
        "share_image": "docs/images/overview.png",
    },
    "docs/configuration.md": {
        "title": "配置说明",
        "description": "查阅 v2 settings.json 全部字段、Windows 与 Linux 默认目录、local-mcp-token 凭据规则、路径隔离与 Bash 自动定位。",
        "category": ["核心指南"],
        "tags": ["配置", "v2 Schema", "local-mcp-token"],
        "star": True,
        "share_image": "docs/images/settings.png",
    },
    "docs/cloudflare.md": {
        "title": "通过 Cloudflare 远程接入",
        "description": "逐步配置 Cloudflare Zero Trust、Access 自托管应用、Managed OAuth 与受管 Tunnel，安全连接 ChatGPT 网页版等远程客户端。",
        "category": ["远程接入"],
        "tags": ["Cloudflare Access", "Managed OAuth", "Tunnel", "ChatGPT"],
        "star": True,
        "share_image": "docs/images/overview.png",
    },
    "docs/security.md": {
        "title": "安全边界与恢复范围",
        "description": "理解可信执行账号模型、Local 与 CloudflareAccess 认证校验、管理端隔离、日志脱敏边界及补丁恢复上限。",
        "category": ["核心指南"],
        "tags": ["安全边界", "认证", "补丁恢复"],
        "star": False,
        "share_image": "docs/images/recovery.png",
    },
    "docs/windows.md": {
        "title": "Windows 运行",
        "description": "在 Windows x64 安装 ASP.NET Core Runtime 11 与 Git for Windows，部署发布包，配置登录后启动的计划任务并运行验收。",
        "category": ["平台部署"],
        "tags": ["Windows", "发布包", "部署"],
        "star": False,
        "share_image": "docs/images/overview.png",
    },
    "docs/linux.md": {
        "title": "Linux 运行与 systemd",
        "description": "在 Linux x64 准备 setsid 与 Bash 依赖，配置 XDG 目录与 chmod 600 凭据，通过 systemd 用户服务长期托管 MiniMcp。",
        "category": ["平台部署"],
        "tags": ["Linux", "systemd", "发布包", "部署"],
        "star": False,
        "share_image": "docs/images/overview.png",
    },
    "docs/troubleshooting.md": {
        "title": "排错指南",
        "description": "按症状定位配置校验失败、端口占用与残留资源清理、401/403 认证拒绝、Cloudflare 网关异常及补丁恢复冲突。",
        "category": ["排错与测试"],
        "tags": ["排错", "日志", "Cloudflare Access", "补丁恢复"],
        "star": False,
        "share_image": "docs/images/logs.png",
    },
    "tests/README.md": {
        "title": "测试清单",
        "description": "复现全部九组协议与运行时检查、Recommended 静态分析、代码风格校验及五个 Windows Chrome 浏览器验收场景。",
        "category": ["排错与测试"],
        "tags": ["测试", "浏览器验收", "CLI"],
        "star": False,
        "share_image": "docs/images/overview.png",
    },
}


def format_frontmatter(meta):
    lines = ["+++", f"title = {json.dumps(meta['title'], ensure_ascii=False)}"]
    if meta.get("description"):
        lines.append(f"description = {json.dumps(meta['description'], ensure_ascii=False)}")
    if meta.get("category"):
        items = ", ".join(json.dumps(item, ensure_ascii=False) for item in meta["category"])
        lines.append(f"category = [{items}]")
    if meta.get("tags"):
        items = ", ".join(json.dumps(item, ensure_ascii=False) for item in meta["tags"])
        lines.append(f"tags = [{items}]")
    if meta.get("star"):
        lines.append("star = true")
    if meta.get("share_image"):
        lines.append(f"share_image = {json.dumps(meta['share_image'], ensure_ascii=False)}")
    lines.append("+++")
    return "\n".join(lines) + "\n\n"


def upgrade_admonitions(body):
    """Turn single-paragraph warning/note blockquotes into native Folio containers."""
    patterns = [
        (r"^> 重要：(.+)$", "::: warning 重要提示\n\\1\n:::"),
        (r"^> 边界说明：(.+)$", "::: warning 边界说明\n\\1\n:::"),
        (r"^> 注意：(.+)$", "::: warning 注意\n\\1\n:::"),
        (r"^> (不要用 CLI 和浏览器管理页同时占用同一个 MCP 端口.+)$", "::: warning 端口占用提示\n\\1\n:::"),
    ]
    for pattern, replacement in patterns:
        body = re.sub(pattern, replacement, body, flags=re.MULTILINE)
    return body


def stage_document(source, destination, rel_path):
    body = source.read_text(encoding="utf-8")
    heading = body.partition("\n")[0]
    if not heading.startswith("# "):
        raise ValueError(f"Expected a Markdown title on the first line of {source}")
    fallback_title = heading[2:].strip()

    if rel_path == "README.md":
        # Folio renders disclosure blocks with its native Markdown container syntax.
        body = re.sub(r"^<details>\n<summary>([^\n]+)</summary>$", r"::: details \1", body, flags=re.MULTILINE)
        body = re.sub(r"^</details>$", ":::", body, flags=re.MULTILINE)

    body = upgrade_admonitions(body)

    meta = dict(DOCUMENT_METADATA.get(rel_path, {"title": fallback_title}))
    frontmatter = format_frontmatter(meta)
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(frontmatter + body, encoding="utf-8", newline="\n")


def prepare(site):
    config = Path(__file__).resolve().parent
    repo = config.parent
    content = site / "content"
    static = site / "static"

    site.mkdir(parents=True)
    for name in ("folio.toml", "theme.toml"):
        shutil.copyfile(config / name, site / name)

    site_static = config / "static"
    if site_static.is_dir():
        shutil.copytree(site_static, static, dirs_exist_ok=True)
    else:
        static.mkdir(parents=True, exist_ok=True)

    stage_document(repo / "README.md", content / "README.md", "README.md")
    for source in sorted((repo / "docs").rglob("*.md")):
        rel = source.relative_to(repo).as_posix()
        stage_document(source, content / source.relative_to(repo), rel)
    stage_document(repo / "tests/README.md", content / "tests/README.md", "tests/README.md")

    shutil.copytree(repo / "docs/images", static / "docs/images")
    (static / "examples").mkdir(exist_ok=True)
    for example in (repo / "examples").glob("settings.*.json"):
        shutil.copyfile(example, static / "examples" / example.name)
    shutil.copyfile(repo / "LICENSE", static / "LICENSE")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="new directory for the Folio site")
    prepare(parser.parse_args().site)
