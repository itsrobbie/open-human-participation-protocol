"""Check local Markdown destinations offline, relative to each source file."""
import re
from pathlib import Path
from urllib.parse import unquote, urlsplit

root = Path.cwd()
errors = []
sources = []
for folder in (root, root / "docs", root / "research"):
    sources.extend(folder.glob("*.md" if folder == root else "**/*.md"))

for source in sorted(sources):
    fence = None
    for number, line in enumerate(source.read_text(encoding="utf8").splitlines(), 1):
        if fence:
            if line.strip().startswith(fence):
                fence = None
            continue
        if match := re.match(r"\s*(`{3,}|~{3,})", line):
            fence = match[1]
            continue
        for match in re.finditer(r'\]\(\s*(<[^>]+>|[^\s)]+)|^\s*\[[^]]+\]:\s*(\S+)', line):
            link = urlsplit((match[1] or match[2]).strip("<>"))
            if link.scheme or link.netloc or not link.path:
                continue
            path = unquote(link.path)
            target = ((root if path.startswith("/") else source.parent) / path.lstrip("/")).resolve()
            if not target.is_relative_to(root) or not target.exists():
                errors.append(f"{source.relative_to(root)}:{number}: missing local path {path}")
if errors:
    raise SystemExit("\n".join(errors))
