#!/usr/bin/env python3
"""Build a compact PR review manifest (.review-artifacts/pr-manifest.json).

Collects changed files, excludes generated SidFont data packs from raw diff
scanning (summarized separately), computes per-file change sizes and risk
scores, plans token-budgeted domain chunks, and attaches suspect hunks,
related tests, and optional CI gate JSONs.

Uses only the Python 3 standard library.
"""

from __future__ import annotations

import argparse
import json
import os
import re
import subprocess
import sys
from collections.abc import Callable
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

HIGH_RISK_PATH_RE = re.compile(
    r"(loss\.rs|loss/|resid_fp_loss\.cu|resid_fp_types\.h|cuda_backend\.rs|"
    r"FilterSovereignty|ChannelAllocator|SidFontCascadeSync|SidFontArchive|"
    r"scripts/pack-sidfonts\.ps1|\.github/workflows/)",
    re.IGNORECASE,
)

EXCLUDED_DIFF_PREFIXES = ("sidfonts-src/",)
DEFAULT_MAX_FILES_PER_CHUNK = 20
DEFAULT_MAX_CHUNK_LINES = 6000
MAX_SUSPECTS_PER_FILE = 12
SKIP_LLM_DOMAINS = {"locales", "sidfont-data"}

LINKED_ISSUE_RE = re.compile(
    r"(?i)\b(?:close[sd]?|fix(?:e[sd])?|resolve[sd]?)\s*:?\s*#(\d+)\b"
)
MAX_ISSUE_BODY_CHARS = 2500
MAX_TOTAL_ISSUE_CHARS = 8000
MAX_LINKED_ISSUES = 10
TRUNCATION_SUFFIX = "\n...[truncated]"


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
    if norm.startswith(EXCLUDED_DIFF_PREFIXES):
        return "sidfont-data"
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


def parse_diff_hunks_and_suspects(
    diff_text: str,
) -> tuple[dict[str, list[dict[str, Any]]], dict[str, dict[str, int]], list[dict[str, Any]]]:
    file_hunks: dict[str, list[dict[str, Any]]] = {}
    file_stats: dict[str, dict[str, int]] = {}
    suspects: list[dict[str, Any]] = []

    current_file: str | None = None
    new_line = 0
    old_line = 0

    for line in diff_text.splitlines():
        if line.startswith("+++ b/"):
            current_file = line[6:].replace("\\", "/")
            file_hunks.setdefault(current_file, [])
            file_stats.setdefault(current_file, {"added": 0, "removed": 0})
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
            file_stats[current_file]["added"] += 1
            _scan_suspect_line(suspects, current_file, new_line, "added", line[1:])
            new_line += 1
        elif line.startswith("-") and not line.startswith("---"):
            file_stats[current_file]["removed"] += 1
            _scan_suspect_line(suspects, current_file, old_line, "removed", line[1:])
            old_line += 1
        elif line.startswith(" "):
            new_line += 1
            old_line += 1

    return file_hunks, file_stats, suspects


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
    if rel_path.startswith("src/ChipForge.Gui/Locales/") or rel_path.startswith(EXCLUDED_DIFF_PREFIXES):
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
        if path.startswith("tests/") or path.startswith(EXCLUDED_DIFF_PREFIXES):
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


def build_data_summary(data_entries: list[dict[str, str]]) -> dict[str, Any]:
    by_pack: dict[str, int] = {}
    meta_files: list[str] = []
    for entry in data_entries:
        path = entry["path"]
        parts = path.split("/")
        pack = parts[1] if len(parts) >= 2 else "(root)"
        by_pack[pack] = by_pack.get(pack, 0) + 1
        if path.endswith(("/manifest.json", "/visuals.lock.json")):
            meta_files.append(path)
    return {
        "total_files": len(data_entries),
        "by_pack": dict(sorted(by_pack.items())),
        "meta_files_changed": sorted(meta_files),
    }


def compute_file_risk(rel_path: str, changed_lines: int, suspect_count: int) -> int:
    score = suspect_count * 10 + min(changed_lines, 500) // 25
    if HIGH_RISK_PATH_RE.search(rel_path):
        score += 15
    return score


def plan_chunks(
    reviewable_files: list[dict[str, Any]],
    related_tests: dict[str, list[str]],
    max_files_per_chunk: int,
    max_chunk_lines: int,
) -> list[dict[str, Any]]:
    by_domain: dict[str, list[dict[str, Any]]] = {}
    for entry in reviewable_files:
        by_domain.setdefault(entry["domain"], []).append(entry)

    chunks: list[dict[str, Any]] = []
    for domain in sorted(by_domain):
        ranked = sorted(
            by_domain[domain],
            key=lambda e: (-e["risk_score"], -e["changed_lines"], e["path"]),
        )
        domain_buckets: list[list[dict[str, Any]]] = []
        current: list[dict[str, Any]] = []
        current_lines = 0

        for entry in ranked:
            entry_lines = max(entry["changed_lines"], 1)
            would_exceed_files = len(current) >= max_files_per_chunk
            would_exceed_lines = bool(current) and (current_lines + entry_lines > max_chunk_lines)
            if current and (would_exceed_files or would_exceed_lines):
                domain_buckets.append(current)
                current = []
                current_lines = 0
            current.append(entry)
            current_lines += entry_lines

        if current:
            domain_buckets.append(current)

        total_buckets = len(domain_buckets)
        for idx, bucket in enumerate(domain_buckets, 1):
            chunk_id = domain if total_buckets == 1 else f"{domain}-{idx}/{total_buckets}"
            files = [e["path"] for e in bucket]
            chunk_tests = sorted({t for f in files for t in related_tests.get(f, [])})
            chunks.append(
                {
                    "id": chunk_id,
                    "domain": domain,
                    "files": files,
                    "changed_lines": sum(e["changed_lines"] for e in bucket),
                    "risk_score": sum(e["risk_score"] for e in bucket),
                    "suspect_count": sum(e["suspect_count"] for e in bucket),
                    "related_tests": chunk_tests[:10],
                }
            )

    chunks.sort(key=lambda c: (-c["risk_score"], -c["changed_lines"], c["id"]))
    return chunks


def extract_linked_issue_numbers(pr_body: str) -> list[int]:
    """Extract unique GitHub issue numbers referenced by Closes/Fixes/Resolves #N in order."""
    if not pr_body:
        return []
    seen: set[int] = set()
    numbers: list[int] = []
    for match in LINKED_ISSUE_RE.finditer(pr_body):
        num = int(match.group(1))
        if num > 0 and num not in seen:
            seen.add(num)
            numbers.append(num)
    return numbers


def truncate_issue_body(body: str, max_chars: int) -> tuple[str, bool]:
    """Truncate an issue body cleanly to at most max_chars characters."""
    normalized = (body or "").replace("\r\n", "\n").strip()
    if not normalized:
        return "", False
    if max_chars <= 0:
        return "", True
    if len(normalized) <= max_chars:
        return normalized, False

    if max_chars <= len(TRUNCATION_SUFFIX):
        return normalized[:max_chars], True

    cutoff = max_chars - len(TRUNCATION_SUFFIX)
    head = normalized[:cutoff]
    min_keep = int(cutoff * 0.6)
    best_break = max(head.rfind("\n"), head.rfind(" "))
    if best_break >= min_keep:
        head = head[:best_break]
    head = head.rstrip()
    return f"{head}{TRUNCATION_SUFFIX}", True


def normalize_linked_issues(
    raw_issues: list[dict[str, Any]],
    max_body_chars: int = MAX_ISSUE_BODY_CHARS,
    max_total_chars: int = MAX_TOTAL_ISSUE_CHARS,
    max_issues: int = MAX_LINKED_ISSUES,
) -> list[dict[str, Any]]:
    """Normalize and bound linked GitHub issue payloads for the review manifest."""
    normalized: list[dict[str, Any]] = []
    remaining_total = max(0, max_total_chars)
    seen_numbers: set[int] = set()

    for raw in raw_issues:
        if len(normalized) >= max_issues:
            break
        if not isinstance(raw, dict):
            continue
        number = raw.get("number")
        if not isinstance(number, int) or number <= 0 or number in seen_numbers:
            continue
        seen_numbers.add(number)

        labels: list[str] = []
        for lbl in raw.get("labels") or []:
            if isinstance(lbl, dict) and lbl.get("name"):
                labels.append(str(lbl["name"]))
            elif isinstance(lbl, str) and lbl:
                labels.append(lbl)

        body_budget = min(max_body_chars, remaining_total)
        body_text, truncated = truncate_issue_body(str(raw.get("body") or ""), body_budget)
        remaining_total = max(0, remaining_total - len(body_text))

        normalized.append(
            {
                "number": number,
                "title": str(raw.get("title") or "").strip(),
                "state": str(raw.get("state") or "").strip(),
                "labels": labels,
                "body": body_text,
                "body_truncated": truncated,
            }
        )
    return normalized


def run_gh_json(args: list[str], cwd: Path, timeout: int = 15) -> Any | None:
    """Run a read-only gh CLI query and return parsed JSON, or None on any failure."""
    try:
        result = subprocess.run(
            ["gh", *args],
            cwd=str(cwd),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=timeout,
            check=False,
        )
    except (FileNotFoundError, OSError, subprocess.TimeoutExpired) as exc:
        print(f"[warn] gh {' '.join(args)} unavailable/failed: {exc}", file=sys.stderr)
        return None
    if result.returncode != 0:
        print(
            f"[warn] gh {' '.join(args)} failed ({result.returncode}): {result.stderr.strip()}",
            file=sys.stderr,
        )
        return None
    try:
        return json.loads(result.stdout or "null")
    except json.JSONDecodeError as exc:
        print(f"[warn] gh {' '.join(args)} invalid JSON: {exc}", file=sys.stderr)
        return None


def fetch_linked_issues(
    repo_root: Path,
    pr_number: int,
    github_repo: str = "",
    gh_runner: Callable[[list[str], Path], Any | None] = run_gh_json,
    max_body_chars: int = MAX_ISSUE_BODY_CHARS,
    max_total_chars: int = MAX_TOTAL_ISSUE_CHARS,
    max_issues: int = MAX_LINKED_ISSUES,
) -> list[dict[str, Any]]:
    """Fetch PR body via gh and resolve linked issues; gracefully degrades to []."""
    if pr_number <= 0:
        return []

    repo_args = ["--repo", github_repo] if github_repo else []
    pr_data = gh_runner(["pr", "view", str(pr_number), *repo_args, "--json", "body"], repo_root)
    if not isinstance(pr_data, dict):
        return []

    issue_numbers = extract_linked_issue_numbers(str(pr_data.get("body") or ""))
    if not issue_numbers:
        return []

    raw_issues: list[dict[str, Any]] = []
    for issue_num in issue_numbers[:max_issues]:
        issue_data = gh_runner(
            ["issue", "view", str(issue_num), *repo_args, "--json", "number,title,state,labels,body"],
            repo_root,
        )
        if isinstance(issue_data, dict):
            raw_issues.append(issue_data)

    return normalize_linked_issues(
        raw_issues,
        max_body_chars=max_body_chars,
        max_total_chars=max_total_chars,
        max_issues=max_issues,
    )


def build_manifest(
    repo_root: Path,
    base_ref: str,
    head_ref: str,
    gates_dir: Path | None,
    max_suspects: int,
    max_files_per_chunk: int,
    max_chunk_lines: int,
    pr_number: int = 0,
    github_repo: str = "",
) -> dict[str, Any]:
    diff_range = f"{base_ref}...{head_ref}" if head_ref != "WORKING" else base_ref
    pathspec_excludes = [f":(exclude){prefix.rstrip('/')}" for prefix in EXCLUDED_DIFF_PREFIXES]
    diff_path_args = ["--", ".", *pathspec_excludes]

    if head_ref == "WORKING":
        name_status_out = run_git(["diff", "--name-status", base_ref], repo_root)
        diff_text = run_git(["diff", "-U3", base_ref, *diff_path_args], repo_root)
        head_sha = run_git(["rev-parse", "HEAD"], repo_root).strip()
    else:
        name_status_out = run_git(["diff", "--name-status", diff_range], repo_root)
        diff_text = run_git(["diff", "-U3", diff_range, *diff_path_args], repo_root)
        head_sha = run_git(["rev-parse", head_ref], repo_root).strip()

    changed = parse_name_status(name_status_out)
    file_hunks, file_stats, suspects = parse_diff_hunks_and_suspects(diff_text)

    suspect_counts_by_file: dict[str, int] = {}
    suspects_per_file: dict[str, list[dict[str, Any]]] = {}
    for s in suspects:
        f = s["file"]
        suspect_counts_by_file[f] = suspect_counts_by_file.get(f, 0) + 1
        bucket = suspects_per_file.setdefault(f, [])
        if len(bucket) < MAX_SUSPECTS_PER_FILE:
            bucket.append(s)
    # Round-robin across files (highest suspect count first) so later chunks are never starved
    balanced_suspects: list[dict[str, Any]] = []
    ordered_files = sorted(suspects_per_file, key=lambda f: -suspect_counts_by_file[f])
    for idx in range(MAX_SUSPECTS_PER_FILE):
        for f in ordered_files:
            bucket = suspects_per_file[f]
            if idx < len(bucket):
                balanced_suspects.append(bucket[idx])

    data_entries: list[dict[str, str]] = []
    domain_counts: dict[str, int] = {}
    reviewable_files: list[dict[str, Any]] = []
    locale_files: list[str] = []

    for entry in changed:
        rel_path = entry["path"]
        domain = classify_domain(rel_path)
        domain_counts[domain] = domain_counts.get(domain, 0) + 1
        if domain == "sidfont-data":
            data_entries.append(entry)
            continue
        if domain == "locales":
            locale_files.append(rel_path)
            continue

        stats = file_stats.get(rel_path, {"added": 0, "removed": 0})
        changed_lines = stats["added"] + stats["removed"]
        suspect_count = suspect_counts_by_file.get(rel_path, 0)
        risk_score = compute_file_risk(rel_path, changed_lines, suspect_count)
        reviewable_files.append(
            {
                **entry,
                "domain": domain,
                "added_lines": stats["added"],
                "removed_lines": stats["removed"],
                "changed_lines": changed_lines,
                "suspect_count": suspect_count,
                "risk_score": risk_score,
                "hunks": file_hunks.get(rel_path, []),
            }
        )

    related_tests = find_related_tests([e["path"] for e in reviewable_files], repo_root)
    chunks = plan_chunks(reviewable_files, related_tests, max_files_per_chunk, max_chunk_lines)

    code_domains = sorted({e["domain"] for e in reviewable_files if e["domain"] not in ("build-ci", "cross-cutting")})
    data_summary = build_data_summary(data_entries)
    cross_cutting_needed = len(code_domains) > 1 or bool(
        data_summary["meta_files_changed"] and any(d == "build-ci" for d in domain_counts)
    )

    linked_issues = fetch_linked_issues(repo_root, pr_number, github_repo) if pr_number > 0 else []

    manifest: dict[str, Any] = {
        "base_ref": base_ref,
        "head_ref": head_ref,
        "head_sha": head_sha,
        "linked_issues": linked_issues,
        "total_changed_files": len(changed),
        "reviewable_files_count": len(reviewable_files),
        "domain_counts": dict(sorted(domain_counts.items())),
        "locale_files": sorted(locale_files),
        "data_summary": data_summary,
        "cross_cutting_needed": cross_cutting_needed,
        "planner": {
            "max_files_per_chunk": max_files_per_chunk,
            "max_chunk_lines": max_chunk_lines,
            "total_chunks": len(chunks),
        },
        "chunks": chunks,
        "changed_files": reviewable_files,
        "suspect_hunks_total": len(suspects),
        "suspect_hunks": balanced_suspects[:max_suspects],
        "suspect_hunks_truncated": len(suspects) > max_suspects,
        "related_tests": related_tests,
        "gate_reports": load_gate_reports(gates_dir),
        "references": {
            "agents_md": "AGENTS.md",
            "skill_md": ".agents/skills/adversarial-review/SKILL.md",
            "reviewer_md": ".agents/agents/reviewer.md",
            "schema_json": "scripts/ci/review-response.schema.json",
            "locale_parity_test": "tests/ChipForge.Gui.Tests/Headless/LocaleParityTests.cs",
        },
        "notes": [
            "sidfonts-src/ pack JSONs werden als generierte Daten-Artefakte nicht in LLM-Diff-Chunks geladen; geaenderte manifest.json/visuals.lock.json stehen in data_summary.meta_files_changed.",
            "Locales/*.json Key-/Placeholder-Paritaet wird deterministisch durch LocaleParityTests.cs geprueft.",
            "CUDA-Parity-Tests erfordern eine NVIDIA GPU (lokal auf RTX 4090); auf CPU-only CI-Runnern als not_applicable/extern kennzeichnen, sofern kein GPU-Report vorliegt.",
        ],
    }
    return manifest


def main() -> int:
    parser = argparse.ArgumentParser(description="Build PR review manifest JSON.")
    parser.add_argument("--repo-root", default=".", help="Workspace git repository root directory.")
    parser.add_argument(
        "--repo",
        default=os.environ.get("GITHUB_REPOSITORY", ""),
        help="GitHub owner/repo (e.g. owner/repo) for fetching PR and linked issues via gh.",
    )
    parser.add_argument("--pr", type=int, default=0, help="Optional PR number to fetch linked GitHub issues.")
    parser.add_argument("--base", default="origin/main", help="Base git ref (e.g. origin/main or HEAD).")
    parser.add_argument("--head", default="HEAD", help="Head git ref, or 'WORKING' for uncommitted working tree.")
    parser.add_argument("--gates-dir", default="", help="Optional directory containing CI gate JSON reports.")
    parser.add_argument("--max-suspects", type=int, default=350, help="Cap suspect hunks stored in manifest.")
    parser.add_argument(
        "--max-files-per-chunk",
        type=int,
        default=DEFAULT_MAX_FILES_PER_CHUNK,
        help="Maximum files packed into a single review chunk.",
    )
    parser.add_argument(
        "--max-chunk-lines",
        type=int,
        default=DEFAULT_MAX_CHUNK_LINES,
        help="Soft changed-line budget per review chunk (oversized single files run solo).",
    )
    parser.add_argument("--out", default=".review-artifacts/pr-manifest.json", help="Output JSON file path.")
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    gates_dir = Path(args.gates_dir).resolve() if args.gates_dir else None
    manifest = build_manifest(
        repo_root,
        args.base,
        args.head,
        gates_dir,
        args.max_suspects,
        args.max_files_per_chunk,
        args.max_chunk_lines,
        pr_number=args.pr,
        github_repo=args.repo,
    )

    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(
        f"Wrote {out_path} ({manifest['total_changed_files']} total, "
        f"{manifest['reviewable_files_count']} reviewable, "
        f"{manifest['data_summary']['total_files']} data-skipped, "
        f"{len(manifest['chunks'])} chunks, "
        f"{manifest['suspect_hunks_total']} suspect hunks, "
        f"{len(manifest['linked_issues'])} linked issues)."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
