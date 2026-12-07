import json
import os
import re
import subprocess
import sys

RED_FLAGS = [
    (
        "Unwanted Backwards Compatibility / Legacy Fallback",
        re.compile(
            r"backward[\s_-]?compat|abw[aä]rtskompat|legacy[\s_-]?fallback|"
            r"compat[\s_-]?shim|keep\s+for\s+old|fallback\s+for\s+old",
            re.IGNORECASE,
        ),
    ),
    (
        "Suppressed Warning / Check Bypass",
        re.compile(
            r"#pragma\s+warning\s+disable|\[SuppressMessage|//\s*noqa\b|"
            r"#\s*type:\s*ignore|@ts-ignore|@ts-nocheck|#!?\[allow\(warnings",
            re.IGNORECASE,
        ),
    ),
]


def extract_path(payload: dict) -> str:
    tool_call = payload.get("toolCall")
    if isinstance(tool_call, dict):
        args = tool_call.get("args")
        if isinstance(args, dict):
            for key in ("Path", "path", "file_path", "target_file", "TargetFile", "filename"):
                value = args.get(key)
                if isinstance(value, str) and value.strip():
                    return value.strip()

    tool_input = payload.get("tool_input") or payload.get("arguments") or payload
    if isinstance(tool_input, dict):
        for key in ("Path", "path", "file_path", "target_file", "TargetFile", "filename"):
            value = tool_input.get(key)
            if isinstance(value, str) and value.strip():
                return value.strip()
    return ""


def main() -> int:
    try:
        payload = json.load(sys.stdin)
    except Exception:
        print("{}")
        return 0

    file_path = extract_path(payload)
    if not file_path:
        print("{}")
        return 0

    repo_root = payload.get("cwd")
    if not isinstance(repo_root, str) or not os.path.isdir(repo_root):
        repo_root = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

    proc = subprocess.run(
        ["git", "diff", "--unified=0", "--", file_path],
        cwd=repo_root,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
    )
    if proc.returncode != 0 or not proc.stdout:
        print("{}")
        return 0

    findings = []
    for line in proc.stdout.splitlines():
        if not line.startswith("+") or line.startswith("+++"):
            continue
        code_line = line[1:]
        for label, pattern in RED_FLAGS:
            if pattern.search(code_line):
                findings.append(f"- [{label}] {code_line.strip()}")

    if findings:
        msg = (
            f"Edit applied, but HOOK WARNING in {file_path} - newly added lines may violate project rules:\n"
            + "\n".join(findings)
            + "\nRemove unnecessary fallbacks or warning suppressions before continuing."
        )
        print(json.dumps({"overwriteResult": msg}))
    else:
        print("{}")

    return 0


if __name__ == "__main__":
    sys.exit(main())
