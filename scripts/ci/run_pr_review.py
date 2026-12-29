#!/usr/bin/env python3
"""Run an adversarial PR review using the verified Antigravity CLI (agy).

Two-stage deterministic orchestration (free-tier & Ultra friendly):
  1. Loads prior review state from the single rolling PR comment on GitHub.
  2. Executes risk-ordered, token-budgeted chunk workers from pr-manifest.json
     with scoped suspect hunks, transient 429/503 retry+backoff, optional
     pacing (--chunk-delay), and optional parallelism (--concurrency).
  3. Runs a compact JSON-only Cross-Cutting Synthesis pass when multiple code
     domains or asset-lock/CI files changed together (disable via --no-synthesis).
  4. Merges/deduplicates work packages by fingerprint, preserves honest partial
     coverage if any chunk fails or is deferred, updates the rolling PR comment,
     and appends a summary table to $GITHUB_STEP_SUMMARY.

Uses only the Python 3 standard library.
"""

from __future__ import annotations

import argparse
import base64
import concurrent.futures
import json
import os
import random
import re
import shutil
import subprocess
import sys
import time
from pathlib import Path
from typing import Any

COMMENT_MARKER = "<!-- adversarial-review:rolling-comment -->"
STATE_BEGIN = "<!-- adversarial-review:state:"
STATE_END = ":end-state -->"
STATE_RE = re.compile(re.escape(STATE_BEGIN) + r"([A-Za-z0-9+/=]+)" + re.escape(STATE_END))
PRIORITY_ORDER = {"P0-blocker": 0, "P1-high": 1, "P2-medium": 2, "P3-low": 3}
MAX_EMBEDDED_STATE_BYTES = 40_000
MAX_SUSPECTS_IN_CHUNK_PROMPT = 30
DOMAIN_ID_PREFIX = {
    "core": "CORE",
    "rust-cuda-dsp": "DSP",
    "csharp-gui": "GUI",
    "tests": "TEST",
    "build-ci": "CI",
    "cross-cutting": "ARCH",
}
TRANSIENT_ERROR_RE = re.compile(
    r"(429|503|UNAVAILABLE|RESOURCE_EXHAUSTED|DEADLINE_EXCEEDED|rate limit|high demand|overloaded|timed out)",
    re.IGNORECASE,
)
DAILY_QUOTA_ERROR_RE = re.compile(
    r"(GenerateRequestsPerDay|requests per day limit exceeded|PerDayPerProject)",
    re.IGNORECASE,
)
RETRY_DELAY_RE = re.compile(r'retryDelay["\']?\s*[:=]\s*["\']?(\d+)(?:\.\d+)?s', re.IGNORECASE)
PRINT_TIMEOUT_RE = re.compile(
    r"(print timeout|reason[\"']?\s*[:=]\s*[\"']?print_timeout|agy timed out after)",
    re.IGNORECASE,
)
MAX_TRANSIENT_RETRY_DELAY_SEC = 120
READ_ONLY_PERMISSIONS: dict[str, list[str]] = {
    "allow": [
        "read_file(*)",
        "command(git)",
        "command(cat)",
        "command(head)",
        "command(tail)",
        "command(sed)",
        "command(awk)",
        "command(nl)",
        "command(wc)",
        "command(ls)",
        "command(find)",
        "command(grep)",
        "command(rg)",
        "command(cut)",
        "command(sort)",
        "command(uniq)",
        "command(diff)",
        "command(tr)",
        "command(echo)",
        "command(printf)",
        "command(pwd)",
        "command(dirname)",
        "command(basename)",
        "command(test)",
        "command(true)",
        "command(python3)",
    ],
    "deny": [
        "write_file(*)",
        "edit_file(*)",
        "command(rm)",
        "command(mv)",
        "command(cp)",
        "command(chmod)",
        "command(chown)",
        "command(sudo)",
        "command(curl)",
        "command(wget)",
        "command(git push)",
        "command(git commit)",
        "command(git reset)",
        "command(git checkout)",
        "command(git clean)",
        "command(git restore)",
    ],
}


READ_ONLY_FILES_ONLY_PERMISSIONS: dict[str, list[str]] = {
    "allow": ["read_file(*)"],
    "deny": [
        "write_file(*)",
        "edit_file(*)",
    ],
}


def build_agy_settings(read_only_files_only: bool = False) -> dict[str, Any]:
    permissions = READ_ONLY_FILES_ONLY_PERMISSIONS if read_only_files_only else READ_ONLY_PERMISSIONS
    settings: dict[str, Any] = {"permissions": permissions}
    if os.environ.get("GEMINI_API_KEY"):
        settings["modelProvider"] = "gemini"
    return settings


class MissingStructuredOutputError(RuntimeError):
    """Raised when agy returned exit 0 without structured_output; preserves usage & summary."""

    def __init__(self, message: str, short_reason: str, usage: dict[str, Any]) -> None:
        super().__init__(message)
        self.short_reason = short_reason
        self.usage = usage


class DailyQuotaExhaustedError(RuntimeError):
    """Raised when the provider reports a hard daily quota limit (fail-fast)."""


def is_daily_quota_error(err: str) -> bool:
    if DAILY_QUOTA_ERROR_RE.search(err):
        return True
    m = RETRY_DELAY_RE.search(err)
    return bool(m and int(m.group(1)) > MAX_TRANSIENT_RETRY_DELAY_SEC)


def is_print_timeout_error(err: str) -> bool:
    return bool(PRINT_TIMEOUT_RE.search(err))


def run_cmd(
    cmd: list[str],
    cwd: Path,
    input_text: str | None = None,
    timeout: int | None = None,
) -> subprocess.CompletedProcess[str]:
    return subprocess.run(
        cmd,
        cwd=str(cwd),
        input=input_text,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
        check=False,
    )


def find_agy_binary(explicit: str) -> str:
    if explicit:
        return explicit
    found = shutil.which("agy") or shutil.which("agy.exe")
    if found:
        return found
    local_win = Path(os.environ.get("LOCALAPPDATA", "")) / "agy" / "bin" / "agy.exe"
    if local_win.exists():
        return str(local_win)
    raise FileNotFoundError(
        "Antigravity CLI ('agy') not found. Install via:\n"
        "  Windows: irm https://antigravity.google/cli/install.ps1 | iex\n"
        "  Linux/macOS: curl -fsSL https://antigravity.google/cli/install.sh | bash"
    )


def log_available_models(agy_bin: str, repo_root: Path) -> None:
    cmd = [agy_bin]
    if os.environ.get("GEMINI_API_KEY"):
        cmd.extend(["--settings", json.dumps({"modelProvider": "gemini"})])
    cmd.append("models")
    try:
        proc = run_cmd(cmd, cwd=repo_root, timeout=30)
        print("=== agy models (live provider list) ===")
        output = (proc.stdout or proc.stderr or "").strip()
        print(output[:3000] if output else f"(empty output, rc={proc.returncode})")
        print("=== end agy models ===")
    except Exception as exc:
        print(f"[warn] could not list agy models: {exc}")


def load_rolling_comment(repo: str, pr_number: int) -> tuple[int | None, dict[str, Any] | None]:
    proc = run_cmd(
        ["gh", "api", f"repos/{repo}/issues/{pr_number}/comments", "--paginate"],
        cwd=Path.cwd(),
    )
    if proc.returncode != 0:
        raise RuntimeError(f"Failed to list PR comments via gh api: {proc.stderr.strip()}")
    comments = json.loads(proc.stdout or "[]")
    for comment in comments:
        body = comment.get("body") or ""
        if COMMENT_MARKER in body:
            match = STATE_RE.search(body)
            state: dict[str, Any] | None = None
            if match:
                try:
                    raw = base64.b64decode(match.group(1)).decode("utf-8")
                    state = json.loads(raw)
                except Exception:
                    state = None
            return int(comment["id"]), state
    return None, None


def get_delta_changed_files(repo_root: Path, base_sha: str, head_sha: str) -> set[str] | None:
    """Return paths changed between base_sha and head_sha, or None if base_sha is unavailable."""
    check = run_cmd(["git", "cat-file", "-e", f"{base_sha}^{{commit}}"], cwd=repo_root)
    if check.returncode != 0:
        return None
    diff = run_cmd(["git", "diff", "--name-only", f"{base_sha}..{head_sha}"], cwd=repo_root)
    if diff.returncode != 0:
        return None
    return {
        line.strip().replace("\\", "/")
        for line in diff.stdout.splitlines()
        if line.strip()
    }


def filter_chunks_for_delta(
    all_chunks: list[dict[str, Any]],
    delta_files: set[str],
    open_packages: list[dict[str, Any]],
    prior_unreviewed: set[str] | None = None,
) -> tuple[list[dict[str, Any]], int]:
    """Keep chunks touching delta_files, prior_unreviewed files, or open/needs-verification packages.

    If an open package references only files that no longer appear in all_chunks
    (e.g., deleted or reverted to origin/main), attach a synthetic re-audit chunk
    so the package can still be evaluated and resolved instead of staying orphaned.
    """
    open_files: set[str] = {
        str(loc.get("file", "")).replace("\\", "/")
        for pkg in open_packages
        for loc in (pkg.get("locations") or [])
        if loc.get("file")
    }
    target_files = delta_files | open_files | (prior_unreviewed or set())
    all_chunk_files: set[str] = {
        f.replace("\\", "/")
        for chunk in all_chunks
        for f in chunk.get("files", [])
    }
    kept: list[dict[str, Any]] = []
    skipped = 0
    for chunk in all_chunks:
        scoped_files = [f for f in chunk.get("files", []) if f.replace("\\", "/") in target_files]
        if scoped_files:
            delta_chunk = dict(chunk)
            delta_chunk["files"] = scoped_files
            kept.append(delta_chunk)
        else:
            skipped += 1

    orphaned_packages: list[dict[str, Any]] = []
    orphan_files: set[str] = set()
    for pkg in open_packages:
        pkg_files = [
            str(loc.get("file", "")).replace("\\", "/")
            for loc in (pkg.get("locations") or [])
            if loc.get("file")
        ]
        if not pkg_files or not any(f in all_chunk_files for f in pkg_files):
            orphaned_packages.append(pkg)
            orphan_files.update(pkg_files)

    if orphaned_packages:
        kept.append(
            {
                "id": "orphaned-open-packages",
                "domain": "cross-cutting",
                "files": sorted(orphan_files),
                "risk_score": 100,
                "changed_lines": 0,
                "related_tests": [],
                "orphaned_packages": orphaned_packages,
            }
        )
    return kept, skipped


def write_chunk_diff_file(
    repo_root: Path,
    diff_dir: Path,
    chunk: dict[str, Any],
    base_ref: str,
    head_ref: str,
    delta_mode: bool = False,
    max_bytes: int = 120_000,
) -> str | None:
    """Pre-generate a unified diff file for a chunk so the reviewer can use read_file without Bash."""
    files = [str(f) for f in (chunk.get("files") or []) if f]
    if not files or not base_ref or not head_ref:
        return None
    range_expr = f"{base_ref}..{head_ref}" if delta_mode else f"{base_ref}...{head_ref}"
    try:
        proc = run_cmd(
            ["git", "diff", "--unified=3", range_expr, "--", *files],
            cwd=repo_root,
            timeout=30,
        )
    except Exception as exc:
        print(f"[warn] could not generate chunk diff for {chunk.get('id')}: {exc}")
        return None
    if proc.returncode != 0:
        print(f"[warn] git diff failed for chunk {chunk.get('id')} ({proc.returncode}): {proc.stderr.strip()[:200]}")
        return None
    diff_text = proc.stdout or ""
    if not diff_text.strip():
        return None
    raw_bytes = diff_text.encode("utf-8", errors="replace")
    if len(raw_bytes) > max_bytes:
        truncated = raw_bytes[:max_bytes].decode("utf-8", errors="ignore")
        diff_text = (
            truncated
            + f"\n\n... [diff truncated at {max_bytes} bytes; inspect remaining files via read_file] ...\n"
        )
    safe_id = re.sub(r"[^A-Za-z0-9._-]+", "_", str(chunk.get("id") or "chunk"))
    diff_dir.mkdir(parents=True, exist_ok=True)
    out_path = diff_dir / f"{safe_id}.diff"
    out_path.write_text(diff_text, encoding="utf-8")
    try:
        return out_path.resolve().relative_to(repo_root.resolve()).as_posix()
    except ValueError:
        return out_path.as_posix()


def resolve_diff_base_ref(
    manifest: dict[str, Any],
    delta_mode: bool,
    delta_base_sha: str | None,
) -> str:
    if delta_mode and delta_base_sha:
        return delta_base_sha
    return str(manifest.get("base_ref") or "")


def build_chunk_prompt(
    manifest_path: str,
    agents_md: str,
    skill_md: str,
    reviewer_md: str,
    chunk: dict[str, Any],
    chunk_suspects: list[dict[str, Any]],
    open_packages: list[dict[str, Any]],
    last_reviewed_sha: str | None,
    delta_mode: bool = False,
    chunk_diff_path: str | None = None,
) -> str:
    chunk_id = chunk["id"]
    chunk_files = chunk["files"]
    if last_reviewed_sha and delta_mode:
        if chunk_diff_path:
            scope_hint = (
                f"Der vorgenerierte Delta-Diff liegt in `{chunk_diff_path}` — lies ihn per `read_file` "
                "(bei unveränderten Dateien mit offenen Paketen direkt die genannten Zeilen prüfen). "
            )
        else:
            scope_hint = (
                f"Nutze `git diff {last_reviewed_sha}..HEAD -- <datei>` für Änderungen seit dem letzten Review "
                "(bei unveränderten Dateien mit offenen Paketen direkt die genannten Zeilen prüfen). "
            )
        mode_note = (
            f"DELTA-RE-AUDIT seit Commit {last_reviewed_sha}. "
            f"{scope_hint}"
            "Prüfe (A) jedes relevante offene Paket in `open_packages` und liefere in `re_audit_updates` genau "
            "`resolved`, `still_open` oder `needs-verification` mit Beleg, und (B) prüfe den Diff "
            "auf neue P0/P1-Regressionen."
        )
    elif last_reviewed_sha:
        diff_hint = f" Der vorgenerierte Chunk-Diff liegt in `{chunk_diff_path}` (per `read_file` lesen)." if chunk_diff_path else ""
        mode_note = (
            f"VOLLSTÄNDIGES RE-AUDIT (vorheriger Stand: {last_reviewed_sha}).{diff_hint} "
            "Prüfe (A) jedes relevante offene Paket in `open_packages` und liefere in `re_audit_updates` genau "
            "`resolved`, `still_open` oder `needs-verification` mit Beleg, und (B) prüfe alle Dateien des Chunks vollständig."
        )
    else:
        diff_hint = f" Der vorgenerierte Chunk-Diff liegt in `{chunk_diff_path}` (per `read_file` lesen)." if chunk_diff_path else ""
        mode_note = f"INITIAL-REVIEW. Setze `re_audit_updates` auf [].{diff_hint}"
    lines = [
        f"Du bist der Read-Only Adversarial Reviewer (Chunk: `{chunk_id}`, Domain: `{chunk['domain']}`).",
        f"Lies zuerst `{agents_md}`, `{skill_md}`, `{reviewer_md}` und bei Bedarf nur die betroffenen Stellen aus den Dateien dieses Chunks (Manifest-Referenz: `{manifest_path}`).",
        mode_note,
        f"Dateien in diesem Chunk ({len(chunk_files)}, ~{chunk.get('changed_lines', 0)} geänderte Zeilen, risk={chunk.get('risk_score', 0)}): "
        + ", ".join(chunk_files),
    ]
    if chunk.get("related_tests"):
        lines.append("Relevante Tests: " + ", ".join(chunk["related_tests"]))
    if chunk_suspects:
        lines.append("Deterministische Suspect-Hunks in diesem Chunk (JSON, maximal 30):")
        lines.append(json.dumps(chunk_suspects[:MAX_SUSPECTS_IN_CHUNK_PROMPT], ensure_ascii=False))
    if open_packages:
        orphan_fps = {p.get("fingerprint") for p in (chunk.get("orphaned_packages") or []) if p.get("fingerprint")}
        scoped_open = [
            p for p in open_packages
            if p.get("domain") == chunk["domain"]
            or p.get("fingerprint") in orphan_fps
            or any(loc.get("file") in chunk_files for loc in (p.get("locations") or []))
        ]
        if scoped_open:
            if chunk.get("orphaned_packages"):
                lines.append(
                    "Hinweis: Die folgenden offenen Pakete verweisen auf Dateien, die nicht mehr im aktuellen "
                    "PR-Diff-Manifest liegen (z. B. gelöscht oder auf die Base-Branch zurückgesetzt). "
                    "Prüfe mit `git diff` / `git ls-files`, ob das Problem dadurch behoben ist (`resolved`) "
                    "oder weiterhin besteht (`still_open` / `needs-verification`)."
                )
            lines.append("Relevante offene Arbeitspakete aus dem letzten Run (JSON):")
            lines.append(json.dumps(scoped_open, ensure_ascii=False))
    lines.append(
        "WICHTIG: Dies ist ein reines statisches Code-Audit ohne Build-/Test-Toolchain (`cargo`, `dotnet`, Pipes und verkettete Shell-Befehle sind auf dem Runner blockiert). "
        "Fokussiere dich ausschließlich auf die Dateien dieses Chunks und nutze bevorzugt `read_file` auf der vorgenerierten Diff-Datei und den betroffenen Quelldateien. "
        "Meldepflicht für harte Invarianten aus AGENTS.md: bei Unsicherheit mit konkretem Diff-Beleg "
        "`status = \"needs-verification\"`, `fix_steps = []`, `verification_question` ausfüllen. "
        "Antworte ausschließlich gemäß dem vorgegebenen JSON-Schema."
    )
    return "\n".join(lines)


def should_run_synthesis(
    manifest: dict[str, Any],
    reviewed_domains: set[str],
    quota_exhausted: bool,
    no_synthesis: bool,
) -> bool:
    """Return True when Stage 2 synthesis should run for cross-cutting or linked-issue checks."""
    if quota_exhausted or no_synthesis:
        return False
    if manifest.get("linked_issues"):
        return True
    return bool(manifest.get("cross_cutting_needed") and len(reviewed_domains) >= 2)


def build_synthesis_prompt(
    manifest: dict[str, Any],
    chunk_results: list[tuple[dict[str, Any], dict[str, Any]]],
    open_packages: list[dict[str, Any]],
) -> str:
    compact_summaries = [
        {
            "chunk": chunk["id"],
            "domain": chunk["domain"],
            "files": chunk["files"][:12],
            "verdict": res.get("verdict"),
            "summary": (res.get("pr_summary") or "")[:400],
            "flagged_invariants": [
                inv for inv in (res.get("invariant_checks") or [])
                if inv.get("result") in ("flagged", "needs_verification")
            ],
            "package_titles": [
                {"id": p.get("id"), "priority": p.get("priority"), "domain": p.get("domain"), "title": p.get("title")}
                for p in (res.get("work_packages") or [])
            ],
        }
        for chunk, res in chunk_results
    ]
    data_summary = manifest.get("data_summary") or {}
    linked_issues = manifest.get("linked_issues") or []
    scope_focus = (
        "prüfe übergreifende Zusammenhänge zwischen den Chunks sowie die Vollständigkeit gegenüber den verknüpften GitHub-Issues (`linked_issues`)."
        if linked_issues
        else "prüfe ausschließlich übergreifende Zusammenhänge zwischen den Chunks."
    )
    lines = [
        "Du bist der Cross-Cutting Synthesis Reviewer (Stage 2).",
        f"Keine Raw-Diff-Scans mehr: {scope_focus}",
        "Schwerpunkte: (1) CPU/GPU-Parity (loss.rs <-> resid_fp_loss.cu <-> cuda_backend.rs), "
        "(2) Core/Tools <-> GUI API-Grenzen & Safe-Code-Regel, "
        "(3) visuals.lock.json / manifest.json <-> .github/workflows/release.yml & pack-sidfonts.ps1, "
        "(4) fehlende Tests/Regressionen über Modulgrenzen hinweg"
        + (
            ", (5) Vollständigkeitsprüfung gegenüber `linked_issues`: prüfe für jede Anforderung / jedes Akzeptanzkriterium der verknüpften Issues, ob sie durch den geprüften Diff und die Chunk-Ergebnisse tatsächlich umgesetzt wurde; falls eine ausdrücklich geforderte Anforderung ausgelassen wurde, erstelle ein konkretes Arbeitspaket (mit `category = \"correctness\"` und Issue-/Diff-Beleg; falls unklar, `status = \"needs-verification\"`)."
            if linked_issues
            else "."
        ),
        f"Data-Summary (sidfonts-src): {json.dumps(data_summary, ensure_ascii=False)}",
        "Chunk-Ergebnisse (JSON):",
        json.dumps(compact_summaries, ensure_ascii=False),
    ]
    if linked_issues:
        all_changed_files = [
            f.get("path") for f in (manifest.get("changed_files") or []) if f.get("path")
        ]
        if all_changed_files:
            lines.append(f"Alle geaenderten PR-Dateien: {json.dumps(all_changed_files, ensure_ascii=False)}")
        lines.append("Verknüpfte GitHub-Issues (JSON):")
        lines.append(json.dumps(linked_issues, ensure_ascii=False))
    if open_packages:
        lines.append("Bereits offene Arbeitspakete (nicht duplizieren):")
        lines.append(
            json.dumps(
                [{"fingerprint": p.get("fingerprint"), "title": p.get("title"), "status": p.get("status")} for p in open_packages],
                ensure_ascii=False,
            )
        )
    closing_scope = (
        "Melde nur echte domänenübergreifende Probleme"
        + (", ausgelassene Anforderungen aus verknüpften Issues" if linked_issues else "")
        + " oder Lücken (setze `domain = \"cross-cutting\"` bei neuen Paketen). "
    )
    lines.append(
        closing_scope
        + "Wenn nichts Übergreifendes auffällt, liefere `verdict = \"approve\"`, `work_packages = []`, `re_audit_updates = []`. "
        + "WICHTIG: Nutze KEINE Tools und KEINE Shell-Befehle (`run_command`, `read_file`) — alle Daten stehen vollständig in diesem Prompt. "
        + "Antworte ausschließlich gemäß dem vorgegebenen JSON-Schema."
    )
    return "\n".join(lines)


def invoke_agy_once(
    agy_bin: str,
    repo_root: Path,
    prompt: str,
    schema_path: Path,
    model: str,
    effort: str,
    timeout_sec: int,
    sandbox: bool,
    max_retries: int,
    retry_base_sec: float,
    read_only_files_only: bool = False,
) -> tuple[dict[str, Any], dict[str, Any]]:
    cmd = [
        agy_bin,
        "-p",
        prompt,
        "--output-format",
        "json",
        "--json-schema",
        str(schema_path),
        "--no-server",
        "--print-timeout",
        f"{timeout_sec}s",
    ]
    if sandbox:
        cmd.append("--sandbox")
    cmd.extend(["--settings", json.dumps(build_agy_settings(read_only_files_only=read_only_files_only))])
    if model:
        cmd.extend(["--model", model])
    if effort:
        cmd.extend(["--effort", effort])

    last_err = ""
    for attempt in range(max_retries + 1):
        try:
            proc = run_cmd(cmd, cwd=repo_root, timeout=timeout_sec + 30)
            if proc.returncode == 0:
                envelope = json.loads(proc.stdout)
                structured = envelope.get("structured_output")
                if not isinstance(structured, dict):
                    usage = envelope.get("usage") or {}
                    denied = envelope.get("denied_actions") or []
                    denied_names = ",".join(
                        str(d.get("display_name") or d.get("action") or d) if isinstance(d, dict) else str(d)
                        for d in denied
                    )
                    if denied:
                        print(f"[warn] denied_actions detail: {json.dumps(denied, ensure_ascii=False)[:400]}")
                    meta = {
                        "keys": sorted(envelope.keys()),
                        "status": envelope.get("status"),
                        "duration_seconds": envelope.get("duration_seconds"),
                        "num_turns": envelope.get("num_turns"),
                        "response_len": len(str(envelope.get("response") or "")),
                        "denied_actions": denied,
                        "usage": usage,
                    }
                    preview = str(envelope.get("response") or "")[:300]
                    tok = int(usage.get("total_tokens", 0) or 0)
                    short_reason = (
                        f"kein `structured_output`"
                        + (f", denied: `{denied_names}`" if denied_names else "")
                        + (f", {tok} tok" if tok else "")
                    )
                    raise MissingStructuredOutputError(
                        "agy output missing structured_output: "
                        f"meta={json.dumps(meta, ensure_ascii=False)} response_preview={preview!r}",
                        short_reason=short_reason,
                        usage=usage,
                    )
                return structured, envelope.get("usage") or {}
            last_err = f"agy failed ({proc.returncode}): {proc.stderr.strip() or proc.stdout.strip()[:400]}"
        except MissingStructuredOutputError:
            raise
        except subprocess.TimeoutExpired:
            last_err = f"agy timed out after {timeout_sec + 30}s"
        except Exception as exc:
            last_err = str(exc)

        if is_daily_quota_error(last_err):
            raise DailyQuotaExhaustedError(last_err)
        if is_print_timeout_error(last_err):
            print(f"[abort-retry] print timeout reached ({last_err[:120]}); skipping retries")
            break
        if attempt < max_retries and TRANSIENT_ERROR_RE.search(last_err):
            delay = retry_base_sec * (2 ** attempt) + random.uniform(0.5, 2.5)
            print(f"[retry {attempt + 1}/{max_retries}] transient error ({last_err[:120]}); sleeping {delay:.1f}s")
            time.sleep(delay)
            continue
        break

    raise RuntimeError(last_err)


def merge_results(
    shard_results: list[dict[str, Any]],
    prior_state: dict[str, Any] | None,
    head_sha: str,
    extra_unreviewed: list[str] | None = None,
) -> dict[str, Any]:
    prior_packages: dict[str, dict[str, Any]] = {}
    if prior_state:
        for pkg in prior_state.get("work_packages", []):
            fp = pkg.get("fingerprint")
            if fp:
                prior_packages[fp] = dict(pkg)

    merged_packages: dict[str, dict[str, Any]] = dict(prior_packages)
    invariant_map: dict[str, dict[str, Any]] = {}
    unreviewed: list[str] = list(extra_unreviewed or [])
    summaries: list[str] = []
    verdicts: list[str] = []

    rank_inv = {"flagged": 3, "needs_verification": 2, "clear": 1, "not_applicable": 0}
    rank_verdict = {"changes_requested": 2, "needs_human_verification": 1, "approve": 0}

    for res in shard_results:
        if res.get("pr_summary"):
            summaries.append(res["pr_summary"])
        verdicts.append(res.get("verdict", "needs_human_verification"))
        cov = res.get("coverage") or {}
        unreviewed.extend(cov.get("unreviewed_files") or [])

        for inv in res.get("invariant_checks") or []:
            cid = inv["check_id"]
            existing = invariant_map.get(cid)
            if existing is None or rank_inv.get(inv["result"], 0) > rank_inv.get(existing["result"], 0):
                invariant_map[cid] = inv

        for upd in res.get("re_audit_updates") or []:
            fp = upd.get("fingerprint")
            if fp and fp in merged_packages:
                if merged_packages[fp].get("status") == "dismissed":
                    continue
                new_status = upd["new_status"]
                if new_status == "resolved":
                    merged_packages[fp]["status"] = "resolved"
                    merged_packages[fp]["resolved_in"] = head_sha[:7]
                    merged_packages[fp]["resolution_evidence"] = upd.get("evidence", "")
                elif new_status == "needs-verification":
                    merged_packages[fp]["status"] = "needs-verification"
                else:
                    merged_packages[fp]["status"] = "open"

        for pkg in res.get("work_packages") or []:
            fp = pkg["fingerprint"]
            if fp in merged_packages and merged_packages[fp].get("status") in ("resolved", "dismissed"):
                continue
            merged_packages[fp] = dict(pkg)

    sorted_packages = sorted(
        merged_packages.values(),
        key=lambda p: (
            0 if p.get("status") in ("open", "needs-verification") else 1,
            PRIORITY_ORDER.get(p.get("priority", "P3-low"), 9),
            p.get("domain", ""),
            p.get("id", ""),
        ),
    )

    # Keep prior IDs stable across delta re-audits; disambiguate duplicate new IDs across parallel chunks.
    used_ids: set[str] = set()
    domain_counters: dict[str, int] = {}
    for p in sorted_packages:
        fp = p.get("fingerprint")
        cur_id = str(p.get("id") or "")
        if fp in prior_packages and prior_packages[fp].get("id"):
            kept = str(prior_packages[fp]["id"])
            p["id"] = kept
            used_ids.add(kept)
            continue
        if cur_id and cur_id not in used_ids:
            used_ids.add(cur_id)
            continue
        prefix = DOMAIN_ID_PREFIX.get(str(p.get("domain") or ""), "WP")
        n = domain_counters.get(prefix, 1)
        while f"WP-{prefix}-{n:03d}" in used_ids:
            n += 1
        new_id = f"WP-{prefix}-{n:03d}"
        domain_counters[prefix] = n + 1
        p["id"] = new_id
        used_ids.add(new_id)

    open_pkgs = [p for p in sorted_packages if p.get("status") == "open"]
    verify_pkgs = [p for p in sorted_packages if p.get("status") == "needs-verification"]
    if open_pkgs:
        final_verdict = "changes_requested"
    elif verify_pkgs:
        final_verdict = "needs_human_verification"
    else:
        final_verdict = max(verdicts, key=lambda v: rank_verdict.get(v, 0)) if verdicts else "approve"

    dedup_unreviewed = sorted(set(unreviewed))
    # Prefer synthesis summary if provided (last shard in list when synthesis succeeded).
    combined_summary = " ".join(reversed(summaries))
    if len(combined_summary) > 1200:
        cut = combined_summary[:1200].rsplit(". ", 1)[0].rstrip()
        combined_summary = (cut + ".") if len(cut) >= 300 else combined_summary[:1200].rstrip() + "..."
    return {
        "last_reviewed_sha": head_sha,
        "pr_summary": combined_summary,
        "verdict": final_verdict,
        "coverage": {
            "status": "partial" if dedup_unreviewed else "complete",
            "unreviewed_files": dedup_unreviewed,
        },
        "invariant_checks": list(invariant_map.values()),
        "work_packages": sorted_packages,
    }


def compact_state_for_embed(state: dict[str, Any]) -> dict[str, Any]:
    """Strip verbose prose from the embedded HTML comment state so delta re-audits stay compact."""
    unreviewed_list = sorted(set(state["coverage"].get("unreviewed_files") or []))
    return {
        "last_reviewed_sha": state["last_reviewed_sha"],
        "verdict": state["verdict"],
        "coverage": {
            "status": state["coverage"]["status"],
            "unreviewed_count": len(unreviewed_list),
            "unreviewed_files": unreviewed_list,
        },
        "work_packages": [
            {
                "id": p.get("id"),
                "fingerprint": p.get("fingerprint"),
                "title": p.get("title"),
                "priority": p.get("priority"),
                "domain": p.get("domain"),
                "status": p.get("status"),
                "resolved_in": p.get("resolved_in"),
                "locations": p.get("locations") or [],
            }
            for p in (state.get("work_packages") or [])
        ],
    }


def _render_work_package(lines: list[str], pkg: dict[str, Any], bullet_prefix: str) -> None:
    status = pkg.get("status", "open")
    tag = f"gelöst in `{pkg.get('resolved_in', '?')}`" if status == "resolved" else status
    title = pkg.get("title", "")
    lines.append(f"{bullet_prefix} **`{pkg['id']}`** `{pkg['priority']}` `{pkg['domain']}` — {title} *({tag})*")
    locs = ", ".join(f"`{l['file']}:{l['start_line']}-{l['end_line']}`" for l in pkg.get("locations", []))
    lines.append("  <details><summary>Details & Verifikation</summary>")
    lines.append("")
    if locs:
        lines.append(f"  - **Orte:** {locs}")
    if pkg.get("violated_invariant"):
        lines.append(f"  - **Invariant:** `{pkg['violated_invariant']}`")
    if pkg.get("risk"):
        lines.append(f"  - **Risiko:** {pkg['risk']}")
    if pkg.get("evidence"):
        lines.append(f"  - **Beleg:** {pkg['evidence']}")
    if pkg.get("fix_steps"):
        lines.append("  - **Fix-Schritte:**")
        for step in pkg["fix_steps"]:
            lines.append(f"    1. {step}")
    if pkg.get("verification_question"):
        lines.append(f"  - **Prüffrage:** {pkg['verification_question']}")
    if pkg.get("acceptance_criteria"):
        lines.append(f"  - **Akzeptanz:** {pkg['acceptance_criteria']}")
    if pkg.get("verification_command"):
        lines.append(f"  - **Verify:** `{pkg['verification_command']}`")
    lines.append("  </details>")


def render_markdown_comment(
    state: dict[str, Any],
    usage_rows: list[dict[str, Any]],
    data_summary: dict[str, Any] | None = None,
    chunk_errors: list[str] | None = None,
    progress_note: str | None = None,
    embed_state: bool = True,
    fallback_state: dict[str, Any] | None = None,
) -> str:
    sha_short = state["last_reviewed_sha"][:7]
    verdict = state["verdict"]
    cov = state["coverage"]

    lines: list[str] = [
        COMMENT_MARKER,
        f"## Adversarial PR Review (`{sha_short}`)",
        "",
    ]
    if progress_note:
        lines.extend([f"**Status:** `in_progress` — {progress_note} | **Vorläufiges Verdict:** `{verdict}`", ""])
    else:
        lines.extend([f"**Verdict:** `{verdict}` | **Coverage:** `{cov['status']}`", ""])
    if state.get("review_mode") == "delta" and state.get("delta_base_sha"):
        skipped = int(state.get("skipped_unchanged_chunks", 0) or 0)
        lines.extend([
            f"**Modus:** `delta` seit `{state['delta_base_sha'][:7]}` "
            f"({skipped} unveränderte Chunk(s) übersprungen)",
            "",
        ])
    elif state.get("review_mode") == "full":
        lines.extend(["**Modus:** `full`", ""])
    if state.get("pr_summary"):
        lines.extend([state["pr_summary"], ""])

    if data_summary and data_summary.get("total_files", 0) > 0:
        packs = ", ".join(f"`{k}`: {v}" for k, v in (data_summary.get("by_pack") or {}).items())
        lines.append(f"**Ausgeklammerte Daten-Artefakte (`sidfonts-src/`):** {data_summary['total_files']} Dateien ({packs})")
        lines.append("")

    if chunk_errors:
        lines.append("**Fehlgeschlagene / übersprungene Chunks:**")
        for err in chunk_errors[:15]:
            lines.append(f"- {err}")
        lines.append("")

    if cov.get("unreviewed_files"):
        lines.append(f"**Nicht geprüfte Dateien ({len(cov['unreviewed_files'])}, Coverage partial):**")
        for f in cov["unreviewed_files"][:25]:
            lines.append(f"- `{f}`")
        if len(cov["unreviewed_files"]) > 25:
            lines.append(f"- ... und {len(cov['unreviewed_files']) - 25} weitere (siehe Workflow-Artifact).")
        lines.append("")

    if state.get("invariant_checks"):
        lines.extend(["### Invarianten-Check", "| Check | Ergebnis | Hinweis |", "|---|---|---|"])
        for inv in state["invariant_checks"]:
            note = inv.get("note", "").replace("\n", " ").replace("|", "/")
            lines.append(f"| `{inv['check_id']}` | `{inv['result']}` | {note} |")
        lines.append("")

    packages = state.get("work_packages") or []
    open_pkgs = [p for p in packages if p.get("status", "open") not in ("resolved", "dismissed", "needs-verification")]
    verify_pkgs = [p for p in packages if p.get("status") == "needs-verification"]
    resolved_pkgs = [p for p in packages if p.get("status") in ("resolved", "dismissed")]

    if not packages:
        lines.append("### Offene Arbeitspakete (0)")
        lines.append("Keine offenen Arbeitspakete. `AUDIT BESTANDEN`")
        lines.append("")
    else:
        lines.append(f"### Offene Arbeitspakete ({len(open_pkgs)})")
        if not open_pkgs:
            lines.append("Keine offenen Code-Arbeitspakete.")
        else:
            for pkg in open_pkgs:
                _render_work_package(lines, pkg, "- [ ]")
        lines.append("")

        if verify_pkgs:
            lines.append(f"### Manuelle Verifikation / Rückfragen ({len(verify_pkgs)})")
            for pkg in verify_pkgs:
                _render_work_package(lines, pkg, "- ❔")
            lines.append("")

        if resolved_pkgs:
            lines.append(f"<details><summary>Gelöste Arbeitspakete ({len(resolved_pkgs)})</summary>")
            lines.append("")
            for pkg in resolved_pkgs:
                _render_work_package(lines, pkg, "- [x]")
            lines.append("")
            lines.append("</details>")
            lines.append("")

    if usage_rows:
        lines.extend(["<details><summary>Review-Telemetrie</summary>", "", "| Chunk | Input | Output | Thinking | Total |", "|---|---:|---:|---:|---:|"])
        total_in = total_out = total_think = total_all = 0
        for row in usage_rows:
            u = row["usage"]
            i_tok = int(u.get("input_tokens", 0) or 0)
            o_tok = int(u.get("output_tokens", 0) or 0)
            t_tok = int(u.get("thinking_tokens", 0) or 0)
            a_tok = int(u.get("total_tokens", 0) or 0)
            total_in += i_tok
            total_out += o_tok
            total_think += t_tok
            total_all += a_tok
            lines.append(f"| `{row['shard']}` | {i_tok} | {o_tok} | {t_tok} | {a_tok} |")
        lines.append(f"| **Gesamt** | **{total_in}** | **{total_out}** | **{total_think}** | **{total_all}** |")
        lines.extend(["", "</details>", ""])

    state_to_embed = state if embed_state else fallback_state
    if state_to_embed is not None:
        compact = compact_state_for_embed(state_to_embed)
        state_json = json.dumps(compact, ensure_ascii=False, separators=(",", ":"))
        encoded = base64.b64encode(state_json.encode("utf-8")).decode("ascii")
        if len(encoded) <= MAX_EMBEDDED_STATE_BYTES:
            lines.append(f"{STATE_BEGIN}{encoded}{STATE_END}")
        else:
            lines.append("<!-- adversarial-review:state-omitted-too-large (see workflow artifact) -->")
    if not embed_state:
        lines.append("<!-- adversarial-review:in-progress (prior state preserved until completion) -->")
    return "\n".join(lines) + "\n"


def upsert_rolling_comment(repo: str, pr_number: int, comment_id: int | None, body: str) -> int | None:
    payload = json.dumps({"body": body})
    if comment_id is not None:
        proc = run_cmd(
            ["gh", "api", "-X", "PATCH", f"repos/{repo}/issues/comments/{comment_id}", "--input", "-"],
            cwd=Path.cwd(),
            input_text=payload,
        )
    else:
        proc = run_cmd(
            ["gh", "api", "-X", "POST", f"repos/{repo}/issues/{pr_number}/comments", "--input", "-"],
            cwd=Path.cwd(),
            input_text=payload,
        )
    if proc.returncode != 0:
        raise RuntimeError(f"Failed to post PR comment via gh api: {proc.stderr.strip()}")
    if comment_id is not None:
        return comment_id
    try:
        return int(json.loads(proc.stdout)["id"])
    except Exception:
        return None


def write_step_summary(state: dict[str, Any], usage_rows: list[dict[str, Any]]) -> None:
    summary_file = os.environ.get("GITHUB_STEP_SUMMARY")
    if not summary_file:
        return
    open_count = sum(1 for p in state["work_packages"] if p.get("status") == "open")
    verify_count = sum(1 for p in state["work_packages"] if p.get("status") == "needs-verification")
    resolved_count = sum(1 for p in state["work_packages"] if p.get("status") == "resolved")
    total_tokens = sum(int(r["usage"].get("total_tokens", 0) or 0) for r in usage_rows)
    lines = [
        "### Adversarial PR Review Summary",
        "",
        "| Verdict | Coverage | Open | Needs Verification | Resolved | Chunks | Total Tokens |",
        "|---|---|---:|---:|---:|---:|---:|",
        f"| `{state['verdict']}` | `{state['coverage']['status']}` | {open_count} | {verify_count} | {resolved_count} | {len(usage_rows)} | {total_tokens} |",
        "",
    ]
    with open(summary_file, "a", encoding="utf-8") as fh:
        fh.write("\n".join(lines))


def run_chunk_with_recovery(
    prompt: str,
    invoke_fn: Callable[[str, bool], tuple[dict[str, Any], dict[str, Any]]],
    chunk_id: str,
    chunk_diff_path: str | None = None,
) -> tuple[dict[str, Any], dict[str, Any]]:
    """Run a chunk once, and on MissingStructuredOutputError retry once in read_file-only mode."""
    try:
        return invoke_fn(prompt, False)
    except MissingStructuredOutputError as first_exc:
        print(f"[retry-readonly] {chunk_id}: {first_exc.short_reason}; retrying once with read_file(*) only")
        diff_note = f" (Diff-Datei: `{chunk_diff_path}`)" if chunk_diff_path else ""
        recovery_prompt = (
            prompt
            + "\n\nRECOVERY-HINWEIS: Der vorherige Lauf wurde ohne gültiges JSON-Schema abgebrochen "
            + f"({first_exc.short_reason}). Shell-/Bash-Befehle sind in diesem Retry komplett deaktiviert — "
            + f"nutze ausschließlich `read_file`{diff_note} und antworte sofort gemäß JSON-Schema."
        )
        return invoke_fn(recovery_prompt, True)


def main() -> int:
    parser = argparse.ArgumentParser(description="Run adversarial PR review with agy CLI.")
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY", ""), help="GitHub owner/repo.")
    parser.add_argument("--pr", type=int, default=0, help="PR number.")
    parser.add_argument("--repo-root", default=".", help="Workspace root.")
    parser.add_argument("--manifest", default=".review-artifacts/pr-manifest.json")
    parser.add_argument("--agents-md", default="AGENTS.md")
    parser.add_argument("--skill", default=".agents/skills/adversarial-review/SKILL.md")
    parser.add_argument("--agent-profile", default=".agents/agents/reviewer.md")
    parser.add_argument("--schema", default="scripts/ci/review-response.schema.json")
    parser.add_argument("--agy-bin", default="", help="Optional explicit path to agy executable.")
    parser.add_argument("--model", default="", help="Optional agy --model override.")
    parser.add_argument("--effort", default="", help="Optional agy --effort override.")
    parser.add_argument("--timeout", type=int, default=600, help="Timeout per chunk in seconds.")
    parser.add_argument(
        "--concurrency",
        type=int,
        default=max(1, int(os.environ.get("AGY_REVIEW_CONCURRENCY", "1") or "1")),
        help="Parallel worker calls (or set AGY_REVIEW_CONCURRENCY env; keep 1 on free-tier API).",
    )
    parser.add_argument("--chunk-delay", type=float, default=-1.0, help="Pause between sequential chunks (-1 = 3s with GEMINI_API_KEY else 0).")
    parser.add_argument("--max-chunks", type=int, default=0, help="Optional cap on chunks reviewed (0 = all; skipped chunks mark coverage partial).")
    parser.add_argument("--max-retries", type=int, default=2, help="Retries per chunk on transient 429/503/timeout errors.")
    parser.add_argument("--retry-base-sec", type=float, default=15.0, help="Base exponential backoff delay in seconds.")
    parser.add_argument("--no-synthesis", action="store_true", help="Skip Stage 2 cross-cutting synthesis pass.")
    parser.add_argument("--full", action="store_true", help="Force full PR review even when prior_state has last_reviewed_sha.")
    parser.add_argument("--list-models", action="store_true", help="Print live agy models before reviewing.")
    parser.add_argument("--sandbox", action="store_true", help="Pass --sandbox to agy.")
    parser.add_argument("--out", default=".review-artifacts/review-result.json")
    parser.add_argument("--comment-out", default=".review-artifacts/review-comment.md")
    parser.add_argument("--dry-run", action="store_true", help="Do not read/write GitHub PR comments.")
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    manifest_path = Path(args.manifest).resolve()
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    head_sha = manifest["head_sha"]

    comment_id: int | None = None
    prior_state: dict[str, Any] | None = None
    if not args.dry_run and args.repo and args.pr > 0:
        comment_id, prior_state = load_rolling_comment(args.repo, args.pr)

    open_packages: list[dict[str, Any]] = []
    last_reviewed_sha: str | None = None
    if prior_state:
        last_reviewed_sha = prior_state.get("last_reviewed_sha")
        open_packages = [
            p for p in prior_state.get("work_packages", [])
            if p.get("status") in ("open", "needs-verification")
        ]

    all_chunks: list[dict[str, Any]] = list(manifest.get("chunks") or [])
    extra_unreviewed: list[str] = []
    chunk_errors: list[str] = []
    review_mode = "full"
    delta_mode = False
    delta_base_sha: str | None = None
    skipped_unchanged_chunks = 0

    if not args.full and last_reviewed_sha:
        prior_cov = (prior_state or {}).get("coverage") or {}
        prior_cov_status = str(prior_cov.get("status") or "complete")
        prior_unreviewed: set[str] = {
            str(f).replace("\\", "/")
            for f in (prior_cov.get("unreviewed_files") or [])
            if f
        }
        if prior_cov_status != "complete" and not prior_unreviewed:
            print(
                f"[warn] prior coverage is '{prior_cov_status}' without unreviewed_files list; "
                "falling back to full review"
            )
        else:
            delta_files = get_delta_changed_files(repo_root, last_reviewed_sha, head_sha)
            if delta_files is not None:
                delta_chunks, skipped_unchanged_chunks = filter_chunks_for_delta(
                    all_chunks, delta_files, open_packages, prior_unreviewed
                )
                review_mode = "delta"
                delta_mode = True
                delta_base_sha = last_reviewed_sha
                all_chunks = delta_chunks
                print(
                    f"[mode] delta since {last_reviewed_sha[:7]}: "
                    f"{len(delta_files)} changed file(s), {len(prior_unreviewed)} prior unreviewed file(s), "
                    f"{len(open_packages)} open WP(s) -> "
                    f"{len(all_chunks)} active chunk(s), {skipped_unchanged_chunks} unchanged chunk(s) skipped"
                )
            else:
                print(f"[warn] delta base {last_reviewed_sha[:7]} unavailable locally; falling back to full review")
    else:
        print(f"[mode] full review: {len(all_chunks)} chunk(s)")

    if args.max_chunks > 0 and len(all_chunks) > args.max_chunks:
        active_chunks = all_chunks[:args.max_chunks]
        deferred = all_chunks[args.max_chunks:]
        for c in deferred:
            extra_unreviewed.extend(c["files"])
        chunk_errors.append(
            f"{len(deferred)} Chunk(s) durch `--max-chunks {args.max_chunks}` zurückgestellt "
            f"(die risikoreichsten {len(active_chunks)} wurden zuerst geprüft)."
        )
    else:
        active_chunks = all_chunks

    chunk_delay = args.chunk_delay
    if chunk_delay < 0:
        chunk_delay = 3.0 if os.environ.get("GEMINI_API_KEY") else 0.0

    usage_rows: list[dict[str, Any]] = []
    successful_pairs: list[tuple[dict[str, Any], dict[str, Any]]] = []

    if not active_chunks:
        merged = merge_results([], prior_state, head_sha, extra_unreviewed)
        if delta_mode:
            merged["pr_summary"] = (
                f"Delta-Re-Audit seit `{last_reviewed_sha[:7]}`: keine geaenderten Code-Dateien "
                f"und keine offenen Arbeitspakete in aktiven Chunks."
            )
        else:
            merged["pr_summary"] = "Keine code-relevanten Chunks ausser Locales/*.json und sidfonts-src/ geaendert."
    else:
        agy_bin = find_agy_binary(args.agy_bin)
        if args.list_models or os.environ.get("GITHUB_ACTIONS") == "true":
            log_available_models(agy_bin, repo_root)

        schema_path = Path(args.schema).resolve()
        all_suspects = manifest.get("suspect_hunks") or []

        diff_dir = Path(args.manifest).resolve().parent / "chunks"
        diff_base_ref = resolve_diff_base_ref(manifest, delta_mode, delta_base_sha)

        def _run_chunk(chunk: dict[str, Any]) -> tuple[dict[str, Any], dict[str, Any], dict[str, Any]]:
            file_set = set(chunk["files"])
            chunk_suspects = [s for s in all_suspects if s.get("file") in file_set]
            chunk_diff_path = write_chunk_diff_file(
                repo_root=repo_root,
                diff_dir=diff_dir,
                chunk=chunk,
                base_ref=diff_base_ref,
                head_ref=head_sha,
                delta_mode=delta_mode,
            )
            prompt = build_chunk_prompt(
                manifest_path=args.manifest,
                agents_md=args.agents_md,
                skill_md=args.skill,
                reviewer_md=args.agent_profile,
                chunk=chunk,
                chunk_suspects=chunk_suspects,
                open_packages=open_packages,
                last_reviewed_sha=last_reviewed_sha,
                delta_mode=delta_mode,
                chunk_diff_path=chunk_diff_path,
            )
            res, usage = run_chunk_with_recovery(
                prompt=prompt,
                invoke_fn=lambda p, ro: invoke_agy_once(
                    agy_bin=agy_bin,
                    repo_root=repo_root,
                    prompt=p,
                    schema_path=schema_path,
                    model=args.model,
                    effort=args.effort,
                    timeout_sec=args.timeout,
                    sandbox=args.sandbox,
                    max_retries=args.max_retries,
                    retry_base_sec=args.retry_base_sec,
                    read_only_files_only=ro,
                ),
                chunk_id=chunk["id"],
                chunk_diff_path=chunk_diff_path,
            )
            return chunk, res, usage

        completed_chunks = 0
        total_chunks = len(active_chunks)
        quota_exhausted = False

        def _publish_progress() -> None:
            nonlocal comment_id
            if args.dry_run or not args.repo or args.pr <= 0:
                return
            if not successful_pairs and prior_state:
                return
            try:
                prog_rows = sorted(usage_rows, key=lambda r: r["shard"])
                prog_state = merge_results(
                    [res for _, res in successful_pairs], prior_state, head_sha, extra_unreviewed
                )
                prog_state["review_mode"] = review_mode
                if delta_base_sha:
                    prog_state["delta_base_sha"] = delta_base_sha
                    prog_state["skipped_unchanged_chunks"] = skipped_unchanged_chunks
                prog_body = render_markdown_comment(
                    prog_state,
                    prog_rows,
                    manifest.get("data_summary"),
                    chunk_errors,
                    progress_note=f"Chunk {completed_chunks}/{total_chunks} abgeschlossen",
                    embed_state=False,
                    fallback_state=prior_state,
                )
                comment_id = upsert_rolling_comment(args.repo, args.pr, comment_id, prog_body)
            except Exception as exc:
                print(f"[warn] could not publish progressive PR comment: {exc}")

        if args.concurrency > 1:
            with concurrent.futures.ThreadPoolExecutor(max_workers=args.concurrency) as pool:
                future_map = {pool.submit(_run_chunk, chunk): chunk for chunk in active_chunks}
                seen_ids: set[str] = set()
                for fut in concurrent.futures.as_completed(future_map):
                    chunk = future_map[fut]
                    seen_ids.add(chunk["id"])
                    completed_chunks += 1
                    try:
                        c, res, usage = fut.result()
                        successful_pairs.append((c, res))
                        usage_rows.append({"shard": c["id"], "usage": usage})
                        print(f"[ok] ({completed_chunks}/{total_chunks}) {c['id']} -> {res.get('verdict')} ({usage.get('total_tokens', 0)} tok)")
                    except concurrent.futures.CancelledError:
                        extra_unreviewed.extend(chunk["files"])
                    except DailyQuotaExhaustedError as exc:
                        chunk_errors.append(f"`{chunk['id']}` Tagesquota erschoepft: {str(exc)[:180]}")
                        extra_unreviewed.extend(chunk["files"])
                        print(f"[fail-fast] ({completed_chunks}/{total_chunks}) {chunk['id']}: daily quota exhausted")
                        if not quota_exhausted:
                            quota_exhausted = True
                            for pending_fut in future_map:
                                pending_fut.cancel()
                    except MissingStructuredOutputError as exc:
                        chunk_errors.append(f"`{chunk['id']}` abgebrochen ({exc.short_reason})")
                        if exc.usage:
                            usage_rows.append({"shard": f"{chunk['id']} (aborted)", "usage": exc.usage})
                        extra_unreviewed.extend(chunk["files"])
                        print(f"[fail] ({completed_chunks}/{total_chunks}) {chunk['id']}: {exc}")
                    except Exception as exc:
                        chunk_errors.append(f"`{chunk['id']}` fehlgeschlagen: {str(exc)[:180]}")
                        extra_unreviewed.extend(chunk["files"])
                        print(f"[fail] ({completed_chunks}/{total_chunks}) {chunk['id']}: {exc}")
                    _publish_progress()
                if quota_exhausted:
                    deferred = [c for c in active_chunks if c["id"] not in seen_ids]
                    if deferred:
                        for c in deferred:
                            extra_unreviewed.extend(c["files"])
                        chunk_errors.append(
                            f"Tagesquota erschöpft — verbleibende {len(deferred)} Chunks übersprungen."
                        )
        else:
            for idx, chunk in enumerate(active_chunks):
                if idx > 0 and chunk_delay > 0:
                    time.sleep(chunk_delay)
                completed_chunks += 1
                try:
                    c, res, usage = _run_chunk(chunk)
                    successful_pairs.append((c, res))
                    usage_rows.append({"shard": c["id"], "usage": usage})
                    print(f"[ok] ({completed_chunks}/{total_chunks}) {c['id']} -> {res.get('verdict')} ({usage.get('total_tokens', 0)} tok)")
                except DailyQuotaExhaustedError as exc:
                    quota_exhausted = True
                    chunk_errors.append(f"`{chunk['id']}` Tagesquota erschoepft: {str(exc)[:180]}")
                    extra_unreviewed.extend(chunk["files"])
                    remaining = active_chunks[idx + 1 :]
                    for rem in remaining:
                        extra_unreviewed.extend(rem["files"])
                    if remaining:
                        chunk_errors.append(
                            f"Tagesquota erschöpft — verbleibende {len(remaining)} Chunks übersprungen."
                        )
                    print(
                        f"[fail-fast] ({completed_chunks}/{total_chunks}) {chunk['id']}: "
                        f"daily quota exhausted; skipping {len(remaining)} remaining chunk(s)"
                    )
                    _publish_progress()
                    break
                except MissingStructuredOutputError as exc:
                    chunk_errors.append(f"`{chunk['id']}` abgebrochen ({exc.short_reason})")
                    if exc.usage:
                        usage_rows.append({"shard": f"{chunk['id']} (aborted)", "usage": exc.usage})
                    extra_unreviewed.extend(chunk["files"])
                    print(f"[fail] ({completed_chunks}/{total_chunks}) {chunk['id']}: {exc}")
                except Exception as exc:
                    chunk_errors.append(f"`{chunk['id']}` fehlgeschlagen: {str(exc)[:180]}")
                    extra_unreviewed.extend(chunk["files"])
                    print(f"[fail] ({completed_chunks}/{total_chunks}) {chunk['id']}: {exc}")
                _publish_progress()

        if not successful_pairs:
            raise RuntimeError(f"All {len(active_chunks)} review chunks failed: {chunk_errors}")

        reviewed_domains = {c["domain"] for c, _ in successful_pairs}
        if should_run_synthesis(manifest, reviewed_domains, quota_exhausted, args.no_synthesis):
            if chunk_delay > 0:
                time.sleep(chunk_delay)
            synth_prompt = build_synthesis_prompt(manifest, successful_pairs, open_packages)
            try:
                synth_res, synth_usage = invoke_agy_once(
                    agy_bin=agy_bin,
                    repo_root=repo_root,
                    prompt=synth_prompt,
                    schema_path=schema_path,
                    model=args.model,
                    effort=args.effort,
                    timeout_sec=args.timeout,
                    sandbox=args.sandbox,
                    max_retries=args.max_retries,
                    retry_base_sec=args.retry_base_sec,
                )
                successful_pairs.append(({"id": "synthesis", "domain": "cross-cutting"}, synth_res))
                usage_rows.append({"shard": "synthesis", "usage": synth_usage})
                print(f"[ok] synthesis -> {synth_res.get('verdict')} ({synth_usage.get('total_tokens', 0)} tok)")
            except MissingStructuredOutputError as exc:
                chunk_errors.append(f"`synthesis` abgebrochen ({exc.short_reason})")
                if exc.usage:
                    usage_rows.append({"shard": "synthesis (aborted)", "usage": exc.usage})
                print(f"[warn] synthesis aborted: {exc}")
            except Exception as exc:
                chunk_errors.append(f"`synthesis` fehlgeschlagen: {str(exc)[:180]}")
                print(f"[warn] synthesis failed: {exc}")

        usage_rows.sort(key=lambda r: (1 if r["shard"] == "synthesis" else 0, r["shard"]))
        chunks_dir = Path(args.out).parent / "chunks"
        chunks_dir.mkdir(parents=True, exist_ok=True)
        for chunk_meta, chunk_res in successful_pairs:
            safe_id = re.sub(r"[^A-Za-z0-9._-]+", "_", str(chunk_meta.get("id", "chunk")))
            (chunks_dir / f"{safe_id}.json").write_text(
                json.dumps(chunk_res, indent=2, ensure_ascii=False) + "\n",
                encoding="utf-8",
            )
        merged = merge_results([res for _, res in successful_pairs], prior_state, head_sha, extra_unreviewed)

    merged["review_mode"] = review_mode
    if delta_base_sha:
        merged["delta_base_sha"] = delta_base_sha
        merged["skipped_unchanged_chunks"] = skipped_unchanged_chunks

    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(merged, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    comment_body = render_markdown_comment(merged, usage_rows, manifest.get("data_summary"), chunk_errors)
    comment_path = Path(args.comment_out)
    comment_path.parent.mkdir(parents=True, exist_ok=True)
    comment_path.write_text(comment_body, encoding="utf-8")

    write_step_summary(merged, usage_rows)

    if not args.dry_run and args.repo and args.pr > 0:
        upsert_rolling_comment(args.repo, args.pr, comment_id, comment_body)
        print(f"Updated rolling PR comment on {args.repo}#{args.pr} (verdict={merged['verdict']}, coverage={merged['coverage']['status']}).")
    else:
        print(f"Dry run complete: wrote {out_path} and {comment_path} (verdict={merged['verdict']}, coverage={merged['coverage']['status']}).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
