#!/usr/bin/env python3
"""Unit tests for linked GitHub issue extraction, truncation, and prompt integration."""

from __future__ import annotations

import json
import sys
import unittest
from pathlib import Path
from typing import Any
from unittest import mock

CI_DIR = Path(__file__).resolve().parent
if str(CI_DIR) not in sys.path:
    sys.path.insert(0, str(CI_DIR))

import build_review_context as brc  # noqa: E402
import run_pr_review as rpr  # noqa: E402


class ExtractLinkedIssueNumbersTests(unittest.TestCase):
    def test_single_and_multiple_keywords(self) -> None:
        self.assertEqual(brc.extract_linked_issue_numbers("Closes #5"), [5])
        self.assertEqual(
            brc.extract_linked_issue_numbers("Fixes #12, closes #13"),
            [12, 13],
        )
        self.assertEqual(
            brc.extract_linked_issue_numbers("Resolves #42 and closed: #7"),
            [42, 7],
        )

    def test_case_insensitivity_and_deduplication(self) -> None:
        body = (
            "CLOSES #12\n"
            "fixes #5\n"
            "ReSoLvEs #12\n"
            "Fixed #99\n"
            "close #5\n"
        )
        self.assertEqual(brc.extract_linked_issue_numbers(body), [12, 5, 99])

    def test_ignores_non_closing_or_invalid_references(self) -> None:
        body = (
            "See #52 for background.\n"
            "Relates to #10.\n"
            "Closes other/repo#88.\n"
            "prefixfixes #77.\n"
            "Closes #0.\n"
            "Fixes #5abc.\n"
        )
        self.assertEqual(brc.extract_linked_issue_numbers(body), [])
        self.assertEqual(brc.extract_linked_issue_numbers(""), [])


class TruncateAndBoundIssuesTests(unittest.TestCase):
    def test_no_truncation_within_budget(self) -> None:
        text, truncated = brc.truncate_issue_body("Line 1\r\nLine 2  ", 50)
        self.assertEqual(text, "Line 1\nLine 2")
        self.assertFalse(truncated)

        exact, truncated_exact = brc.truncate_issue_body("abcde", 5)
        self.assertEqual(exact, "abcde")
        self.assertFalse(truncated_exact)

    def test_clean_boundary_truncation(self) -> None:
        body = "First requirement sentence.\n" + ("word " * 120)
        text, truncated = brc.truncate_issue_body(body, 100)
        self.assertTrue(truncated)
        self.assertLessEqual(len(text), 100)
        self.assertTrue(text.endswith(brc.TRUNCATION_SUFFIX))

    def test_zero_and_tiny_limits(self) -> None:
        text_zero, trunc_zero = brc.truncate_issue_body("hello world", 0)
        self.assertEqual(text_zero, "")
        self.assertTrue(trunc_zero)

        text_tiny, trunc_tiny = brc.truncate_issue_body("hello world", 4)
        self.assertEqual(text_tiny, "hell")
        self.assertTrue(trunc_tiny)

    def test_normalize_linked_issues_bounds_per_issue_and_total(self) -> None:
        raw = [
            {
                "number": 10,
                "title": "First",
                "state": "OPEN",
                "labels": [{"name": "enhancement"}, {"name": "ci"}],
                "body": "A" * 500,
            },
            {
                "number": 11,
                "title": "Second",
                "state": "OPEN",
                "labels": ["bug"],
                "body": "B" * 500,
            },
            {
                "number": 10,  # duplicate should be ignored
                "title": "Duplicate",
                "state": "OPEN",
                "labels": [],
                "body": "C" * 50,
            },
            {
                "number": 12,
                "title": "Third",
                "state": "OPEN",
                "labels": [],
                "body": "D" * 500,
            },
        ]
        normalized = brc.normalize_linked_issues(
            raw,
            max_body_chars=120,
            max_total_chars=200,
            max_issues=10,
        )
        self.assertEqual([i["number"] for i in normalized], [10, 11, 12])
        self.assertEqual(normalized[0]["labels"], ["enhancement", "ci"])
        self.assertEqual(normalized[1]["labels"], ["bug"])
        for item in normalized:
            self.assertLessEqual(len(item["body"]), 120)
            self.assertTrue(item["body_truncated"])
        total_body_chars = sum(len(item["body"]) for item in normalized)
        self.assertLessEqual(total_body_chars, 200)
        # Third issue retains metadata even after total budget is exhausted.
        self.assertEqual(normalized[2]["title"], "Third")
        self.assertEqual(normalized[2]["body"], "")


class FetchLinkedIssuesTests(unittest.TestCase):
    def test_pr_omitted_skips_gh(self) -> None:
        calls: list[list[str]] = []

        def fake_gh(args: list[str], cwd: Path) -> Any | None:
            calls.append(args)
            return None

        self.assertEqual(brc.fetch_linked_issues(Path("."), 0, "owner/repo", gh_runner=fake_gh), [])
        self.assertEqual(calls, [])

    def test_fetch_and_partial_failure(self) -> None:
        calls: list[list[str]] = []

        def fake_gh(args: list[str], cwd: Path) -> Any | None:
            calls.append(args)
            if args[:2] == ["pr", "view"]:
                return {"body": "Implements feature.\nFixes #52, closes #99"}
            if args[:3] == ["issue", "view", "52"]:
                return {
                    "number": 52,
                    "title": "Linked issue support",
                    "state": "OPEN",
                    "labels": [{"name": "enhancement"}],
                    "body": "Requirement A\nRequirement B",
                }
            return None

        issues = brc.fetch_linked_issues(Path("."), 123, "owner/repo", gh_runner=fake_gh)
        self.assertEqual(len(issues), 1)
        self.assertEqual(issues[0]["number"], 52)
        self.assertEqual(issues[0]["labels"], ["enhancement"])
        self.assertFalse(issues[0]["body_truncated"])
        self.assertEqual(calls[0], ["pr", "view", "123", "--repo", "owner/repo", "--json", "body"])

    def test_run_gh_json_missing_binary_degrades_gracefully(self) -> None:
        with mock.patch("subprocess.run", side_effect=FileNotFoundError("gh not found")):
            self.assertIsNone(brc.run_gh_json(["pr", "view", "52"], Path(".")))


class RunPrReviewSynthesisIntegrationTests(unittest.TestCase):
    def test_synthesis_trigger_and_prompt_with_linked_issues(self) -> None:
        manifest = {
            "cross_cutting_needed": False,
            "data_summary": {"total_files": 0},
            "changed_files": [{"path": "scripts/ci/build_review_context.py"}],
            "linked_issues": [
                {
                    "number": 52,
                    "title": "Include linked GitHub issues",
                    "state": "OPEN",
                    "labels": ["enhancement"],
                    "body": "1. Parse Closes #N\n2. Check acceptance criteria",
                    "body_truncated": False,
                }
            ],
        }
        self.assertTrue(rpr.should_run_synthesis(manifest, {"build-ci"}, False, False))
        self.assertFalse(rpr.should_run_synthesis(manifest, {"build-ci"}, False, True))
        self.assertFalse(rpr.should_run_synthesis(manifest, {"build-ci"}, True, False))

        chunk_results = [
            (
                {"id": "build-ci", "domain": "build-ci", "files": ["scripts/ci/build_review_context.py"]},
                {"verdict": "approve", "pr_summary": "Added PR parser.", "invariant_checks": [], "work_packages": []},
            )
        ]
        prompt = rpr.build_synthesis_prompt(manifest, chunk_results, [])
        self.assertIn("linked_issues", prompt)
        self.assertIn("Include linked GitHub issues", prompt)
        self.assertIn("scripts/ci/build_review_context.py", prompt)
        loaded_json_fragment = json.dumps(manifest["linked_issues"], ensure_ascii=False)
        self.assertIn(loaded_json_fragment, prompt)

    def test_synthesis_skipped_and_prompt_clean_without_linked_issues(self) -> None:
        manifest = {
            "cross_cutting_needed": False,
            "data_summary": {"total_files": 0},
            "changed_files": [{"path": "scripts/ci/build_review_context.py"}],
            "linked_issues": [],
        }
        self.assertFalse(rpr.should_run_synthesis(manifest, {"build-ci"}, False, False))
        manifest_multi = {**manifest, "cross_cutting_needed": True}
        self.assertTrue(rpr.should_run_synthesis(manifest_multi, {"core", "csharp-gui"}, False, False))

        prompt = rpr.build_synthesis_prompt(manifest_multi, [], [])
        self.assertNotIn("Verknüpfte GitHub-Issues", prompt)

    def test_render_markdown_comment_omits_empty_compacted_fields(self) -> None:
        state = {
            "last_reviewed_sha": "44f8c5a000000000000000000000000000000000",
            "verdict": "approve",
            "coverage": {"status": "complete", "unreviewed_files": []},
            "review_mode": "delta",
            "delta_base_sha": "df5cf21000000000000000000000000000000000",
            "skipped_unchanged_chunks": 2,
            "work_packages": [
                {
                    "id": "WP-CORE-001",
                    "priority": "P2-medium",
                    "domain": "core",
                    "title": "Resolved compacted item",
                    "status": "resolved",
                    "resolved_in": "44f8c5a",
                    "locations": [{"file": "src/A.cs", "start_line": 1, "end_line": 2}],
                }
            ],
        }
        md = rpr.render_markdown_comment(state, [], embed_state=False)
        self.assertIn("- **Orte:** `src/A.cs:1-2`", md)
        self.assertNotIn("**Invariant:**", md)
        self.assertNotIn("**Risiko:**", md)
        self.assertNotIn("**Beleg:**", md)
        self.assertIn("### Offene Arbeitspakete (0)", md)
        self.assertIn("<details><summary>Gelöste Arbeitspakete (1)</summary>", md)

    def test_render_markdown_comment_splits_three_sections(self) -> None:
        state = {
            "last_reviewed_sha": "44f8c5a000000000000000000000000000000000",
            "verdict": "changes_requested",
            "coverage": {"status": "complete", "unreviewed_files": []},
            "work_packages": [
                {"id": "WP-1", "priority": "P1-high", "domain": "core", "title": "Open bug", "status": "open", "locations": []},
                {"id": "WP-2", "priority": "P2-medium", "domain": "rust-cuda-dsp", "title": "GPU verify", "status": "needs-verification", "locations": []},
                {"id": "WP-3", "priority": "P3-low", "domain": "build-ci", "title": "Done fix", "status": "resolved", "resolved_in": "44f8c5a", "locations": []},
            ],
        }
        md = rpr.render_markdown_comment(state, [], embed_state=False)
        self.assertIn("### Offene Arbeitspakete (1)", md)
        self.assertIn("- [ ] **`WP-1`**", md)
        self.assertIn("### Manuelle Verifikation / Rückfragen (1)", md)
        self.assertIn("- ❔ **`WP-2`**", md)
        self.assertIn("<details><summary>Gelöste Arbeitspakete (1)</summary>", md)
        self.assertIn("- [x] **`WP-3`**", md)

    def test_read_only_settings_and_chunk_prompt_static_audit(self) -> None:
        ro = rpr.build_agy_settings(read_only_files_only=True)
        self.assertEqual(ro["permissions"]["allow"], ["read_file(*)"])
        full = rpr.build_agy_settings(read_only_files_only=False)
        self.assertIn("command(git)", full["permissions"]["allow"])

        prompt = rpr.build_chunk_prompt(
            manifest_path="m.json",
            agents_md="AGENTS.md",
            skill_md="SKILL.md",
            reviewer_md="reviewer.md",
            chunk={"id": "rust-cuda-dsp", "domain": "rust-cuda-dsp", "files": ["a.rs"], "changed_lines": 5, "risk_score": 2},
            chunk_suspects=[],
            open_packages=[],
            last_reviewed_sha="df5cf21",
            delta_mode=True,
            chunk_diff_path=".review-artifacts/chunks/rust-cuda-dsp.diff",
        )
        self.assertIn(".review-artifacts/chunks/rust-cuda-dsp.diff", prompt)
        self.assertIn("Build-/Test-Toolchain", prompt)

    def test_run_chunk_with_recovery_retries_once_read_only(self) -> None:
        calls: list[tuple[str, bool]] = []

        def fake_invoke(prompt: str, ro: bool) -> tuple[dict[str, object], dict[str, object]]:
            calls.append((prompt, ro))
            if len(calls) == 1:
                raise rpr.MissingStructuredOutputError("aborted", "denied: `Bash`", {"total_tokens": 100})
            return {"verdict": "approve"}, {"total_tokens": 200}

        res, usage = rpr.run_chunk_with_recovery("initial", fake_invoke, "rust-cuda-dsp", "chunks/rust.diff")
        self.assertEqual(res["verdict"], "approve")
        self.assertEqual(usage["total_tokens"], 200)
        self.assertEqual(len(calls), 2)
        self.assertFalse(calls[0][1])
        self.assertTrue(calls[1][1])
        self.assertIn("RECOVERY-HINWEIS", calls[1][0])
        self.assertIn("chunks/rust.diff", calls[1][0])

    def test_resolve_diff_base_ref_uses_manifest_base_ref(self) -> None:
        manifest = {"base_ref": "origin/main", "head_sha": "abc123"}
        self.assertEqual(rpr.resolve_diff_base_ref(manifest, False, None), "origin/main")
        self.assertEqual(rpr.resolve_diff_base_ref(manifest, True, "deadbeef"), "deadbeef")
        self.assertEqual(rpr.resolve_diff_base_ref(manifest, True, None), "origin/main")

    def test_build_chunk_prompt_full_re_audit_keeps_diff_path(self) -> None:
        prompt = rpr.build_chunk_prompt(
            manifest_path="m.json",
            agents_md="AGENTS.md",
            skill_md="SKILL.md",
            reviewer_md="reviewer.md",
            chunk={"id": "core-1", "domain": "core", "files": ["a.cs"], "changed_lines": 5, "risk_score": 2},
            chunk_suspects=[],
            open_packages=[],
            last_reviewed_sha="df5cf21",
            delta_mode=False,
            chunk_diff_path=".review-artifacts/chunks/core-1.diff",
        )
        self.assertIn("VOLLSTÄNDIGES RE-AUDIT", prompt)
        self.assertNotIn("DELTA-RE-AUDIT", prompt)
        self.assertIn(".review-artifacts/chunks/core-1.diff", prompt)

    def test_render_markdown_comment_excludes_dismissed_from_open(self) -> None:
        state = {
            "last_reviewed_sha": "abc1234",
            "verdict": "approve",
            "coverage": {"status": "complete"},
            "pr_summary": "Summary",
            "work_packages": [
                {"id": "WP-OPEN", "title": "Open item", "priority": "P2-medium", "domain": "core", "status": "open"},
                {"id": "WP-DISM", "title": "Dismissed item", "priority": "P3-low", "domain": "core", "status": "dismissed"},
            ],
        }
        md = rpr.render_markdown_comment(state, [])
        self.assertIn("### Offene Arbeitspakete (1)", md)
        open_section = md.split("<details><summary>Gelöste Arbeitspakete")[0]
        self.assertIn("WP-OPEN", open_section)
        self.assertNotIn("WP-DISM", open_section)
        self.assertIn("<details><summary>Gelöste Arbeitspakete (1)</summary>", md)
        self.assertIn("WP-DISM", md.split("<details><summary>Gelöste Arbeitspakete")[1])


if __name__ == "__main__":
    unittest.main()
