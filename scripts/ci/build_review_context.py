#!/usr/bin/env python3
"""Build a compact PR review manifest (.review-artifacts/pr-manifest.json).

Collects changed files, domain shard routing, hunk line ranges, deterministic
red-flag suspect hunks, heuristic related tests, and optional CI gate JSONs.
Uses only the Python 3 standard library.
"""

from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys
from pathlib import Path
from typing import Any

HUNK_HEADER_RE = re.compile(r"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@(.*)$")

SUSPECT_PATTERNS: list[tuple[str, str, re.Pattern[str]]] = [
    ("deleted_branch_or_guard", "removed", re.compile(r"\b(if|else|match|switch|throw|return\s+Err|catch)\b")),
    ("hidden_fallback", "added", re.compile(r"(catch\s*\{\s*\}|unwrap_or_default\s*\(|unwrap_or\s*\(|\?\?\s*(?:0|\"\"|Array\.Empty|new\s|\[\])|legacy|fallback|compat|shim)", re.IGNORECASE)),
    ("warning_suppression", "added", re.compile(r"(#pragma\s+warning\s+disable|\[SuppressMessage|#\[allow\(|noqa:)")),
    ("test_skip_or_tautology", "added", re.compile(r"(\[Skip|#\[ignore|Fact\s*\(\s*Skip|Theory\s*\(\s*Skip|Task\.Delay\s*\(|Assert\.NotNull\s*\()")),
    ("tolerance_or_cutoff", "changed", re.compile(r"\b(epsilon|tol|tolerance|threshold|max_loss_diff|pearson_r|cutoff|clamp|VITALITY)\b", re.IGNORECASE)),
    ("unsafe_or_ffi", "added", re.compile(r"\b(unsafe|fixed\s*\(|DllImport|LibraryImport|extern\s+\"C\")\b")),
]

TEST_FILE_HINT_RE = re.compile(r"(Tests?\.cs|_test\.rs|tests/)", re.IGNORECASE)


def run_git(args: list[str], cwd: Path) -> str:
    result = subprocess.run(
        ["git", *args],
        cwd=str(cwd),
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )
    if result.returncode != 0:
        raise RuntimeError(f"git {' '.join(args)} failed ({result.returncode}): {result.stderr.strip()}")
    return result.stdout


def classify_domain(rel_path: str) -> str:
    norm = rel_path.replace("\\", "/")
    if norm.startswith("native/chipforge_dsp/") or norm.endswith(".cu") or norm.endswith(".cuh"):
        return "rust-cuda-dsp"
    if norm.startswith("src/ChipForge.Gui/Locales/") and norm.endswith(".json"):
        return "locales"
    if norm.startswith("tests/"):
        return "tests"
    if norm.startswith("src/ChipForge.Gui/"):
        return "csharp-gui"
    if norm.startswith("src/ChipForge.Core/") or norm.startswith("tools/"):
        return "core"
    if norm.startswith(".github/") or norm.startswith("scripts/ci/"):
        return "build-ci"
    return "cross-cutting"


def parse_name_status(output: str) -> list[dict[str, str]]:
    files: list[dict[str, str]] = []
    for raw in output.splitlines():
        line = raw.strip()
        if not line:
            continue
        parts = line.split("\t")
        status = parts[0]
        if status.startswith(("R", "C")) and len(parts) >= 3:
            files.append({"status": status, "path": parts[2].replace("\\", "/"), "old_path": parts[1].replace("\\", "/")})
        elif len(parts) >= 2:
            files.append({"status": status, "path": parts[1].replace("\\", "/")})
    return files


def parse_diff_hunks_and_suspects(diff_text: str) -> tuple[dict[str, list[dict[str, Any]]], list[dict[str, Any]]]:
    file_hunks: dict[str, list[dict[str, Any]]] = {}
    suspects: list[dict[str, Any]] = []

    current_file: str | None = None
    new_line = 0
    old_line = 0

    for line in diff_text.splitlines():
        if line.startswith("+++ b/"):
            current_file = line[6:].replace("\\", "/")
            file_hunks.setdefault(current_file, [])
            continue
        if line.startswith("+++ /dev/null"):
            current_file = None
            continue

        hunk_match = HUNK_HEADER_RE.match(line)
        if hunk_match and current_file is not None:
            old_line = int(hunk_match.group(1))
            old_count = int(hunk_match.group(2) or "1")
            new_line = int(hunk_match.group(3))
            new_count = int(hunk_match.group(4) or "1")
            header_ctx = hunk_match.group(5).strip()
            file_hunks[current_file].append(
                {
                    "old_start": old_line,
                    "old_count": old_count,
                    "new_start": new_line,
                    "new_count": new_count,
                    "context": header_ctx,
                }
            )
            continue

        if current_file is None or line.startswith(("---", "diff --git", "index ", "new file", "deleted file")):
            continue

        if line.startswith("+") and not line.startswith("+++"):
            content = line[1:]
            _scan_suspect_line(suspects, current_file, new_line, "added", content)
            new_line += 1
        elif line.startswith("-") and not line.startswith("---"):
            content = line[1:]
            _scan_suspect_line(suspects, current_file, old_line, "removed", content)
            old_line += 1
        elif line.startswith(" "):
            new_line += 1
            old_line += 1

    return file_hunks, suspects


def _scan_suspect_line(
    suspects: list[dict[str, Any]],
    rel_path: str,
    line_no: int,
    change_kind: str,
    content: str,
) -> None:
    stripped = content.strip()
    if not stripped or stripped.startswith(("//", "#", "/*", "*")):
        return
    if rel_path.startswith("src/ChipForge.Gui/Locales/"):
        return

    for rule_id, applies_to, pattern in SUSPECT_PATTERNS:
        if applies_to != "changed" and applies_to != change_kind:
            continue
        if rule_id == "unsafe_or_ffi" and not rel_path.startswith("src/ChipForge.Gui/"):
            continue
        if rule_id == "test_skip_or_tautology" and not TEST_FILE_HINT_RE.search(rel_path):
            continue
        if pattern.search(stripped):
            suspects.append(
                {
                    "rule": rule_id,
                    "change": change_kind,
                    "file": rel_path,
                    "line": line_no,
                    "snippet": stripped[:180],
                }
            )


def find_related_tests(changed_paths: list[str], repo_root: Path) -> dict[str, list[str]]:
    tests_dir = repo_root / "tests"
    if not tests_dir.exists():
        return {}

    all_test_files = [
        p.relative_to(repo_root).as_posix()
        for p in tests_dir.rglob("*.cs")
        if "obj" not in p.parts and "bin" not in p.parts
    ]

    related: dict[str, list[str]] = {}
    for path in changed_paths:
        if path.startswith("tests/"):
            continue
        stem = Path(path).stem
        if not stem or len(stem) < 3:
            continue
        matches = [t for t in all_test_files if stem.lower() in Path(t).stem.lower()]
        if path.startswith("src/ChipForge.Gui/Locales/"):
            locale_test = "tests/ChipForge.Gui.Tests/Headless/LocaleParityTests.cs"
            if locale_test in all_test_files and locale_test not in matches:
                matches.append(locale_test)
        if matches:
            related[path] = sorted(matches)[:5]
    return related


def load_gate_reports(gates_dir: Path | None) -> list[dict[str, Any]]:
    if gates_dir is None or not gates_dir.exists():
        return []
    reports: list[dict[str, Any]] = []
    for path in sorted(gates_dir.glob("*.json")):
        try:
            payload = json.loads(path.read_text(encoding="utf-8"))
        except Exception as exc:
            payload = {"parse_error": str(exc)}
        reports.append({"file": path.as_posix(), "data": payload})
    return reports


def build_manifest(
    repo_root: Path,
    base_ref: str,
    head_ref: str,
    gates_dir: Path | None,
    max_suspects: int,
) -> dict[str, Any]:
    diff_range = f"{base_ref}...{head_ref}" if head_ref != "WORKING" else base_ref
    if head_ref == "WORKING":
        name_status_out = run_git(["diff", "--name-status", base_ref], repo_root)
        diff_text = run_git(["diff", "-U3", base_ref], repo_root)
        head_sha = run_git(["rev-parse", "HEAD"], repo_root).strip()
    else:
        name_status_out = run_git(["diff", "--name-status", diff_range], repo_root)
        diff_text = run_git(["diff", "-U3", diff_range], repo_root)
        head_sha = run_git(["rev-parse", head_ref], repo_root).strip()

    changed = parse_name_status(name_status_out)
    file_hunks, suspects = parse_diff_hunks_and_suspects(diff_text)

    shards: dict[str, list[str]] = {}
    enriched_files: list[dict[str, Any]] = []
    for entry in changed:
        rel_path = entry["path"]
        domain = classify_domain(rel_path)
        shards.setdefault(domain, []).append(rel_path)
        enriched_files.append(
            {
                **entry,
                "domain": domain,
                "hunks": file_hunks.get(rel_path, []),
            }
        )

    code_domains = [d for d in shards if d not in ("locales", "build-ci", "cross-cutting")]
    manifest: dict[str, Any] = {
        "base_ref": base_ref,
        "head_ref": head_ref,
        "head_sha": head_sha,
        "total_changed_files": len(enriched_files),
        "cross_cutting_needed": len(code_domains) > 1,
        "shards": shards,
        "changed_files": enriched_files,
        "suspect_hunks_total": len(suspects),
        "suspect_hunks": suspects[:max_suspects],
        "suspect_hunks_truncated": len(suspects) > max_suspects,
        "related_tests": find_related_tests([e["path"] for e in enriched_files], repo_root),
        "gate_reports": load_gate_reports(gates_dir),
        "references": {
            "agents_md": "AGENTS.md",
            "skill_md": ".agents/skills/adversarial-review/SKILL.md",
            "reviewer_md": ".agents/agents/reviewer.md",
            "schema_json": "scripts/ci/review-response.schema.json",
            "locale_parity_test": "tests/ChipForge.Gui.Tests/Headless/LocaleParityTests.cs",
        },
        "notes": [
            "Locales/*.json Key-/Placeholder-Paritaet und hardcoded UI-Strings werden deterministisch durch LocaleParityTests.cs geprueft.",
            "CUDA-Parity-Tests erfordern eine NVIDIA GPU (lokal auf RTX 4090); auf CPU-only CI-Runnern als not_applicable/extern kennzeichnen, sofern kein GPU-Report vorliegt.",
        ],
    }
    return manifest


def main() -> int:
    parser = argparse.ArgumentParser(description="Build PR review manifest JSON.")
    parser.add_argument("--repo", default=".", help="Repository root directory.")
    parser.add_argument("--base", default="origin/main", help="Base git ref (e.g. origin/main or HEAD).")
    parser.add_argument("--head", default="HEAD", help="Head git ref, or 'WORKING' for uncommitted working tree.")
    parser.add_argument("--gates-dir", default="", help="Optional directory containing CI gate JSON reports.")
    parser.add_argument("--max-suspects", type=int, default=80, help="Cap suspect hunks stored in manifest.")
    parser.add_argument("--out", default=".review-artifacts/pr-manifest.json", help="Output JSON file path.")
    args = parser.parse_args()

    repo_root = Path(args.repo).resolve()
    gates_dir = Path(args.gates_dir).resolve() if args.gates_dir else None
    manifest = build_manifest(repo_root, args.base, args.head, gates_dir, args.max_suspects)

    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(
        f"Wrote {out_path} ({manifest['total_changed_files']} files, "
        f"{len(manifest['shards'])} shards, {manifest['suspect_hunks_total']} suspect hunks)."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
