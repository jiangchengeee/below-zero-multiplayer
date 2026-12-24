#!/usr/bin/env python3
"""Check that harness rule IDs are unique and fully indexed."""

from __future__ import annotations

import re
import sys
from pathlib import Path


ROOT = Path(__file__).resolve().parent


def read(name: str) -> str:
    return (ROOT / name).read_text(encoding="utf-8")


def defined_ids(text: str, prefix: str, suffix: str = r"") -> list[str]:
    pattern = re.compile(rf"^\*\*({prefix}-\d+{suffix})\b", re.MULTILINE)
    return pattern.findall(text)


def indexed_ids(text: str, prefix: str, suffix: str = r"") -> list[str]:
    pattern = re.compile(rf"^\|\s*({prefix}-\d+{suffix})\s*\|", re.MULTILINE)
    return pattern.findall(text)


def check_group(
    label: str,
    definition_file: str,
    prefix: str,
    index_text: str,
    suffix: str = r"",
) -> list[str]:
    defined = defined_ids(read(definition_file), prefix, suffix)
    indexed = indexed_ids(index_text, prefix, suffix)
    errors: list[str] = []

    duplicate_defined = sorted({item for item in defined if defined.count(item) > 1})
    duplicate_indexed = sorted({item for item in indexed if indexed.count(item) > 1})
    if duplicate_defined:
        errors.append(f"{label} 定义重复: {', '.join(duplicate_defined)}")
    if duplicate_indexed:
        errors.append(f"{label} INDEX 重复: {', '.join(duplicate_indexed)}")

    missing = sorted(set(defined) - set(indexed))
    orphan = sorted(set(indexed) - set(defined))
    if missing:
        errors.append(f"{label} 未进 INDEX: {', '.join(missing)}")
    if orphan:
        errors.append(f"{label} INDEX 指向不存在的条目: {', '.join(orphan)}")
    return errors


def main() -> int:
    index = read("INDEX.md")
    errors: list[str] = []
    errors.extend(check_group("硬规则", "hard-rules.md", "R", index))
    errors.extend(check_group("踩坑", "pitfalls.md", "P", index, r"[a-z]?"))
    errors.extend(check_group("决策", "decisions.md", "D", index))

    for required in (
        "README.md",
        "INDEX.md",
        "CHANGELOG.md",
        "hard-rules.md",
        "pitfalls.md",
        "decisions.md",
        "commands.md",
        "open-questions.md",
    ):
        if not (ROOT / required).is_file():
            errors.append(f"缺少文件: {required}")
    if not read("CHANGELOG.md").strip():
        errors.append("CHANGELOG.md 为空")

    if errors:
        for error in errors:
            print(f"ERROR: {error}")
        return 1

    counts = {
        "R": len(defined_ids(read("hard-rules.md"), "R")),
        "P": len(defined_ids(read("pitfalls.md"), "P", r"[a-z]?")),
        "D": len(defined_ids(read("decisions.md"), "D")),
    }
    print(
        "harness OK: "
        + " · ".join(f"{prefix}={count}" for prefix, count in counts.items())
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
