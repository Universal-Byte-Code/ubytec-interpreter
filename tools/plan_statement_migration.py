#!/usr/bin/env python3
"""Generate a reviewable semicolon-only migration without modifying the checkout."""

import argparse
import difflib
import hashlib
import json
from pathlib import Path
import subprocess
import sys


def insertions(before, after):
    """Require the output to differ only by inserted semicolons on the same line."""
    result = []
    left, right = before.split("\n"), after.split("\n")
    if len(left) != len(right):
        raise ValueError("migration changed the number of source lines")
    for row, (old, new) in enumerate(zip(left, right)):
        positions = []
        i = j = 0
        while j < len(new):
            if i < len(old) and old[i] == new[j]:
                i += 1
                j += 1
            elif new[j] == ";":
                # UTF-16 columns are also the C# parser's coordinate system.
                positions.append(len(old[:i].encode("utf-16-le")) // 2)
                j += 1
            else:
                raise ValueError(f"non-terminator edit on line {row + 1}")
        if i != len(old):
            raise ValueError(f"deleted source text on line {row + 1}")
        if positions:
            result.append([row, positions])
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--compiler", required=True, type=Path)
    parser.add_argument("--output", required=True, type=Path)
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=True)
    paths = sorted(p for directory in ("runtime", "examples", "corpus", "prototypes")
                   for p in Path(directory).rglob("*.ubc"))
    if not paths:
        raise RuntimeError("no UBC sources found")
    manifest = []
    failures = []
    patch = []
    for path in paths:
        before = path.read_bytes().decode("utf-8").replace("\r\n", "\n").replace("\r", "\n")
        process = subprocess.run(
            ["dotnet", str(args.compiler), "--migrate-terminators-stdin"],
            input=before, encoding="utf-8", capture_output=True, timeout=120
        )
        if process.returncode:
            failures.append({"path": path.as_posix(), "error": process.stderr.strip()})
            print(f"MIGRATION_FAILED {path}: {process.stderr.strip()}", flush=True)
            continue
        after = process.stdout.replace("\r\n", "\n").replace("\r", "\n")
        try:
            edits = insertions(before, after)
        except ValueError as error:
            failures.append({"path": path.as_posix(), "error": str(error)})
            continue
        entry = {
            "path": path.as_posix(),
            "before_sha256": hashlib.sha256(before.encode()).hexdigest(),
            "after_sha256": hashlib.sha256(after.encode()).hexdigest(),
            "edits": edits,
        }
        manifest.append(entry)
        if edits:
            patch.extend(difflib.unified_diff(
                before.splitlines(keepends=True), after.splitlines(keepends=True),
                fromfile=f"a/{path.as_posix()}", tofile=f"b/{path.as_posix()}"))
            # Also expose the compact plan in CI logs for clients without ZIP access.
            print("UBC_TERMINATOR_PLAN " + json.dumps(entry, separators=(",", ":")), flush=True)
    (args.output / "manifest.json").write_text(json.dumps(
        {"files": manifest, "failures": failures}, indent=2) + "\n", encoding="utf-8")
    (args.output / "migration.patch").write_text("".join(patch), encoding="utf-8")
    print(f"Migration: {len(manifest)}/{len(paths)} files validated; {len(failures)} failures.", flush=True)
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
