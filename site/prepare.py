"""Stage the repository's Markdown and public assets for Formlight Folio."""

import argparse
import json
import re
import shutil
from pathlib import Path

# Folio-specific card and sharing metadata, keyed by repository-relative path.
DOCUMENT_METADATA = {
    "README.md": {
        "title": "快速开始",
        "description": "准备配置与本机凭据，启动服务，连接第一个 MCP 客户端。",
        "category": ["入门"],
        "tags": ["快速开始", "Blazor WebUI", "CLI"],
        "share_image": "docs/images/overview.png",
    },
    "docs/usage.md": {
        "title": "使用指南",
        "description": "用命令行或浏览器管理服务，查看工具参数、调用日志与补丁记录。",
        "category": ["核心指南"],
        "tags": ["Blazor WebUI", "CLI", "MCP 工具", "补丁恢复"],
        "share_image": "docs/images/overview.png",
    },
    "docs/configuration.md": {
        "title": "配置说明",
        "description": "查阅 settings.json 的字段、默认路径、认证方式和 Bash 设置。",
        "category": ["核心指南"],
        "tags": ["配置", "v2 Schema", "local-mcp-token"],
        "share_image": "docs/images/settings.png",
    },
    "docs/cloudflare.md": {
        "title": "Cloudflare 远程接入",
        "description": "用 Cloudflare Access、OAuth 和 Tunnel 连接 ChatGPT 等远程客户端。",
        "category": ["远程接入"],
        "tags": ["Cloudflare Access", "Managed OAuth", "Tunnel", "ChatGPT"],
        "share_image": "docs/images/overview.png",
    },
    "docs/security.md": {
        "title": "安全边界与恢复范围",
        "description": "了解客户端的执行权限、管理端隔离，以及哪些修改可以恢复。",
        "category": ["核心指南"],
        "tags": ["安全边界", "认证", "补丁恢复"],
        "share_image": "docs/images/recovery.png",
    },
    "docs/windows.md": {
        "title": "Windows 运行",
        "description": "安装 .NET 运行时和 Git Bash，设置登录后自动启动。",
        "category": ["平台部署"],
        "tags": ["Windows", "发布包", "部署"],
        "share_image": "docs/images/overview.png",
    },
    "docs/linux.md": {
        "title": "Linux 运行与 systemd",
        "description": "准备 Bash 和 setsid，用 systemd 用户服务托管 MiniMcp。",
        "category": ["平台部署"],
        "tags": ["Linux", "systemd", "发布包", "部署"],
        "share_image": "docs/images/overview.png",
    },
    "docs/troubleshooting.md": {
        "title": "排错指南",
        "description": "从端口占用、认证失败、隧道异常或补丁冲突入手定位问题。",
        "category": ["排错与测试"],
        "tags": ["排错", "日志", "Cloudflare Access", "补丁恢复"],
        "share_image": "docs/images/logs.png",
    },
    "tests/README.md": {
        "title": "测试清单",
        "description": "复现协议、运行时和浏览器测试，检查代码风格与静态分析结果。",
        "category": ["排错与测试"],
        "tags": ["测试", "浏览器验收", "CLI"],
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
    for name in ("folio.toml", "theme.toml", "theme.schema.json"):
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
