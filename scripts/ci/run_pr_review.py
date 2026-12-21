#!/usr/bin/env python3
"""Run an adversarial PR review using the verified Antigravity CLI (agy).

Orchestrates:
  1. Loading prior review state from the single rolling PR comment on GitHub.
  2. Running agy in headless print mode (--output-format json --json-schema).
  3. Deterministically merging/deduplicating work packages by fingerprint and
     updating resolved/still_open status during delta re-audits.
  4. Updating the single rolling PR comment (marked by HTML sentinel) and
     appending a compact summary table to $GITHUB_STEP_SUMMARY.

Uses only the Python 3 standard library.
"""

from __future__ import annotations

import argparse
import base64
import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path
from typing import Any

COMMENT_MARKER = "<!-- adversarial-review:rolling-comment -->"
STATE_BEGIN = "<!-- adversarial-review:state:"
STATE_END = ":end-state -->"
STATE_RE = re.compile(re.escape(STATE_BEGIN) + r"([A-Za-z0-9+/=]+)" + re.escape(STATE_END))
PRIORITY_ORDER = {"P0-blocker": 0, "P1-high": 1, "P2-medium": 2, "P3-low": 3}
MAX_EMBEDDED_STATE_BYTES = 20_000
MAX_FILES_PER_SHARD = 25


def run_cmd(cmd: list[str], cwd: Path, input_text: str | None = None, timeout: int | None = None) -> subprocess.CompletedProcess[str]:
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


def build_prompt(
    manifest_path: str,
    agents_md: str,
    skill_md: str,
    reviewer_md: str,
    shard_name: str,
    shard_files: list[str],
    open_packages: list[dict[str, Any]],
    last_reviewed_sha: str | None,
) -> str:
    mode_note = (
        f"DELTA-RE-AUDIT seit Commit {last_reviewed_sha}. "
        "Pruefe (A) jedes offene Paket in `open_packages` und liefere in `re_audit_updates` genau "
        "`resolved`, `still_open` oder `needs-verification` mit Beleg, und (B) pruefe den neuen Diff "
        "auf neue P0/P1-Regressionen."
        if last_reviewed_sha and open_packages
        else "INITIAL-REVIEW. Setze `re_audit_updates` auf []."
    )
    lines = [
        f"Du bist der Read-Only Adversarial Reviewer (Shard: `{shard_name}`).",
        f"Lies zuerst `{agents_md}`, `{skill_md}`, `{reviewer_md}` und `{manifest_path}` mit `read_file`.",
        mode_note,
        f"Dateien in diesem Shard ({len(shard_files)}): " + ", ".join(shard_files[:MAX_FILES_PER_SHARD]),
    ]
    if len(shard_files) > MAX_FILES_PER_SHARD:
        extra = shard_files[MAX_FILES_PER_SHARD:]
        lines.append(
            f"ACHTUNG: {len(extra)} Dateien ueberschreiten das Shard-Limit; setze `coverage.status = \"partial\"` "
            "und trage sie in `coverage.unreviewed_files` ein."
        )
    if open_packages:
        lines.append("Offene Arbeitspakete aus dem letzten Run (JSON):")
        lines.append(json.dumps(open_packages, ensure_ascii=False))
    lines.append(
        "Meldepflicht fuer harte Invarianten aus AGENTS.md: bei Unsicherheit mit konkretem Diff-Beleg "
        "`status = \"needs-verification\"`, `fix_steps = []`, `verification_question` ausfuellen. "
        "Antworte ausschliesslich gemaess dem vorgegebenen JSON-Schema."
    )
    return "\n".join(lines)


def invoke_agy_shard(
    agy_bin: str,
    repo_root: Path,
    prompt: str,
    schema_path: Path,
    model: str,
    effort: str,
    timeout_sec: int,
    sandbox: bool,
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
    if os.environ.get("GEMINI_API_KEY"):
        cmd.extend(["--settings", json.dumps({"modelProvider": "gemini"})])
    if model:
        cmd.extend(["--model", model])
    if effort:
        cmd.extend(["--effort", effort])

    proc = run_cmd(cmd, cwd=repo_root, timeout=timeout_sec + 30)
    if proc.returncode != 0:
        raise RuntimeError(f"agy failed ({proc.returncode}): {proc.stderr.strip() or proc.stdout.strip()[:400]}")

    envelope = json.loads(proc.stdout)
    structured = envelope.get("structured_output")
    if not isinstance(structured, dict):
        raise RuntimeError(f"agy output missing structured_output: {str(envelope)[:400]}")
    usage = envelope.get("usage") or {}
    return structured, usage


def merge_results(
    shard_results: list[dict[str, Any]],
    prior_state: dict[str, Any] | None,
    head_sha: str,
) -> dict[str, Any]:
    prior_packages: dict[str, dict[str, Any]] = {}
    if prior_state:
        for pkg in prior_state.get("work_packages", []):
            fp = pkg.get("fingerprint")
            if fp:
                prior_packages[fp] = dict(pkg)

    merged_packages: dict[str, dict[str, Any]] = dict(prior_packages)
    invariant_map: dict[str, dict[str, Any]] = {}
    unreviewed: list[str] = []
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

    open_pkgs = [p for p in sorted_packages if p.get("status") == "open"]
    verify_pkgs = [p for p in sorted_packages if p.get("status") == "needs-verification"]
    if open_pkgs:
        final_verdict = "changes_requested"
    elif verify_pkgs:
        final_verdict = "needs_human_verification"
    else:
        final_verdict = max(verdicts, key=lambda v: rank_verdict.get(v, 0)) if verdicts else "approve"

    dedup_unreviewed = sorted(set(unreviewed))
    return {
        "last_reviewed_sha": head_sha,
        "pr_summary": " ".join(summaries)[:1200],
        "verdict": final_verdict,
        "coverage": {
            "status": "partial" if dedup_unreviewed else "complete",
            "unreviewed_files": dedup_unreviewed,
        },
        "invariant_checks": list(invariant_map.values()),
        "work_packages": sorted_packages,
    }


def render_markdown_comment(state: dict[str, Any], usage_rows: list[dict[str, Any]]) -> str:
    sha_short = state["last_reviewed_sha"][:7]
    verdict = state["verdict"]
    cov = state["coverage"]

    lines: list[str] = [
        COMMENT_MARKER,
        f"## Adversarial PR Review (`{sha_short}`)",
        "",
        f"**Verdict:** `{verdict}` | **Coverage:** `{cov['status']}`",
        "",
    ]
    if state.get("pr_summary"):
        lines.extend([state["pr_summary"], ""])

    if cov.get("unreviewed_files"):
        lines.append("**Nicht gepruefte Dateien (Coverage partial):**")
        for f in cov["unreviewed_files"][:20]:
            lines.append(f"- `{f}`")
        lines.append("")

    if state.get("invariant_checks"):
        lines.extend(["### Invarianten-Check", "| Check | Ergebnis | Hinweis |", "|---|---|---|"])
        for inv in state["invariant_checks"]:
            note = inv.get("note", "").replace("\n", " ").replace("|", "/")
            lines.append(f"| `{inv['check_id']}` | `{inv['result']}` | {note} |")
        lines.append("")

    lines.append("### Arbeitspakete")
    packages = state.get("work_packages") or []
    if not packages:
        lines.append("Keine offenen Arbeitspakete. `AUDIT BESTANDEN`")
    else:
        for pkg in packages:
            status = pkg.get("status", "open")
            checked = "x" if status == "resolved" else " "
            tag = f"gelöst in `{pkg.get('resolved_in', '?')}`" if status == "resolved" else status
            title = pkg.get("title", "")
            lines.append(f"- [{checked}] **`{pkg['id']}`** `{pkg['priority']}` `{pkg['domain']}` — {title} *({tag})*")
            locs = ", ".join(f"`{l['file']}:{l['start_line']}-{l['end_line']}`" for l in pkg.get("locations", []))
            lines.append("  <details><summary>Details & Verifikation</summary>")
            lines.append("")
            lines.append(f"  - **Orte:** {locs}")
            lines.append(f"  - **Invariant:** `{pkg.get('violated_invariant', 'none')}`")
            lines.append(f"  - **Risiko:** {pkg.get('risk', '')}")
            lines.append(f"  - **Beleg:** {pkg.get('evidence', '')}")
            if pkg.get("fix_steps"):
                lines.append("  - **Fix-Schritte:**")
                for step in pkg["fix_steps"]:
                    lines.append(f"    1. {step}")
            if pkg.get("verification_question"):
                lines.append(f"  - **Prueffrage:** {pkg['verification_question']}")
            if pkg.get("acceptance_criteria"):
                lines.append(f"  - **Akzeptanz:** {pkg['acceptance_criteria']}")
            if pkg.get("verification_command"):
                lines.append(f"  - **Verify:** `{pkg['verification_command']}`")
            lines.append("  </details>")
        lines.append("")

    if usage_rows:
        lines.extend(["<details><summary>Review-Telemetrie</summary>", "", "| Shard | Input | Output | Thinking | Total |", "|---|---:|---:|---:|---:|"])
        for row in usage_rows:
            u = row["usage"]
            lines.append(
                f"| `{row['shard']}` | {u.get('input_tokens', 0)} | {u.get('output_tokens', 0)} | "
                f"{u.get('thinking_tokens', 0)} | {u.get('total_tokens', 0)} |"
            )
        lines.extend(["", "</details>", ""])

    state_json = json.dumps(state, ensure_ascii=False, separators=(",", ":"))
    encoded = base64.b64encode(state_json.encode("utf-8")).decode("ascii")
    if len(encoded) <= MAX_EMBEDDED_STATE_BYTES:
        lines.append(f"{STATE_BEGIN}{encoded}{STATE_END}")
    else:
        lines.append("<!-- adversarial-review:state-omitted-too-large (see workflow artifact) -->")
    return "\n".join(lines) + "\n"


def upsert_rolling_comment(repo: str, pr_number: int, comment_id: int | None, body: str) -> None:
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


def write_step_summary(state: dict[str, Any], usage_rows: list[dict[str, Any]]) -> None:
    summary_file = os.environ.get("GITHUB_STEP_SUMMARY")
    if not summary_file:
        return
    open_count = sum(1 for p in state["work_packages"] if p.get("status") == "open")
    verify_count = sum(1 for p in state["work_packages"] if p.get("status") == "needs-verification")
    resolved_count = sum(1 for p in state["work_packages"] if p.get("status") == "resolved")
    total_tokens = sum(r["usage"].get("total_tokens", 0) for r in usage_rows)
    lines = [
        "### Adversarial PR Review Summary",
        "",
        "| Verdict | Open | Needs Verification | Resolved | Shards | Total Tokens |",
        "|---|---:|---:|---:|---:|---:|",
        f"| `{state['verdict']}` | {open_count} | {verify_count} | {resolved_count} | {len(usage_rows)} | {total_tokens} |",
        "",
    ]
    with open(summary_file, "a", encoding="utf-8") as fh:
        fh.write("\n".join(lines))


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
    parser.add_argument("--timeout", type=int, default=300, help="Timeout per shard in seconds.")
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

    # Route shards; skip pure 'locales' JSON shard because LocaleParityTests.cs covers it deterministically.
    shards: dict[str, list[str]] = {
        k: v for k, v in (manifest.get("shards") or {}).items()
        if k != "locales" and v
    }
    if not shards:
        merged = merge_results([], prior_state, head_sha)
        merged["pr_summary"] = "Keine code-relevanten Shards ausser Locales/*.json geaendert (durch LocaleParityTests.cs abgedeckt)."
        usage_rows: list[dict[str, Any]] = []
    else:
        agy_bin = find_agy_binary(args.agy_bin)
        schema_path = Path(args.schema).resolve()
        shard_results: list[dict[str, Any]] = []
        usage_rows = []
        for shard_name, shard_files in sorted(shards.items()):
            prompt = build_prompt(
                manifest_path=args.manifest,
                agents_md=args.agents_md,
                skill_md=args.skill,
                reviewer_md=args.agent_profile,
                shard_name=shard_name,
                shard_files=shard_files,
                open_packages=open_packages,
                last_reviewed_sha=last_reviewed_sha,
            )
            result, usage = invoke_agy_shard(
                agy_bin=agy_bin,
                repo_root=repo_root,
                prompt=prompt,
                schema_path=schema_path,
                model=args.model,
                effort=args.effort,
                timeout_sec=args.timeout,
                sandbox=args.sandbox,
            )
            shard_results.append(result)
            usage_rows.append({"shard": shard_name, "usage": usage})
        merged = merge_results(shard_results, prior_state, head_sha)

    out_path = Path(args.out)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_text(json.dumps(merged, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")

    comment_body = render_markdown_comment(merged, usage_rows)
    comment_path = Path(args.comment_out)
    comment_path.parent.mkdir(parents=True, exist_ok=True)
    comment_path.write_text(comment_body, encoding="utf-8")

    write_step_summary(merged, usage_rows)

    if not args.dry_run and args.repo and args.pr > 0:
        upsert_rolling_comment(args.repo, args.pr, comment_id, comment_body)
        print(f"Updated rolling PR comment on {args.repo}#{args.pr} (verdict={merged['verdict']}).")
    else:
        print(f"Dry run complete: wrote {out_path} and {comment_path} (verdict={merged['verdict']}).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
