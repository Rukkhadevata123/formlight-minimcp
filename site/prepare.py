"""Stage the repository's Markdown and public assets for Formlight Folio."""

import argparse
import json
import re
import shutil
from pathlib import Path


def stage_document(source, destination, *, quick_start=False):
    body = source.read_text(encoding="utf-8")
    heading = body.partition("\n")[0]
    if not heading.startswith("# "):
        raise ValueError(f"Expected a Markdown title on the first line of {source}")
    title = heading[2:].strip()

    if quick_start:
        title += " 快速开始"
        # Folio renders disclosure blocks with its native Markdown container syntax.
        body = re.sub(r"^<details>\n<summary>([^\n]+)</summary>$", r"::: details \1", body, flags=re.MULTILINE)
        body = re.sub(r"^</details>$", ":::", body, flags=re.MULTILINE)

    frontmatter = f"+++\ntitle = {json.dumps(title, ensure_ascii=False)}\n+++\n\n"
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

    stage_document(repo / "README.md", content / "README.md", quick_start=True)
    for source in sorted((repo / "docs").rglob("*.md")):
        stage_document(source, content / source.relative_to(repo))
    stage_document(repo / "tests/README.md", content / "tests/README.md")

    shutil.copytree(repo / "docs/images", static / "docs/images")
    (static / "examples").mkdir()
    for example in (repo / "examples").glob("settings.*.json"):
        shutil.copyfile(example, static / "examples" / example.name)
    shutil.copyfile(repo / "LICENSE", static / "LICENSE")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("site", type=Path, help="new directory for the Folio site")
    prepare(parser.parse_args().site)
