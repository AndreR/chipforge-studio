import json
import os
import re
import sys

TEST_PATH_RE = re.compile(
    r"(^|/)(tests?|specs?|__tests__)/"
    r"|(^|/)test_[^/]+$"
    r"|(tests?|spec)\.[^/]+$",
    re.IGNORECASE,
)

GUARDRAIL_PATH_RE = re.compile(
    r"(^|/)\.agents/|(^|/)agents\.md$",
    re.IGNORECASE,
)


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


def emit(decision: str, reason: str = "") -> None:
    out = {"decision": decision}
    if reason:
        out["reason"] = reason
    print(json.dumps(out))


def main() -> int:
    try:
        payload = json.load(sys.stdin)
    except Exception:
        emit("ask")
        return 0

    raw_path = extract_path(payload)
    if not raw_path:
        emit("ask")
        return 0

    norm_path = raw_path.replace("\\", "/")

    if GUARDRAIL_PATH_RE.search(norm_path):
        emit(
            "ask",
            f"Change to agent config ({raw_path}) requires explicit approval.",
        )
        return 0

    if TEST_PATH_RE.search(norm_path):
        agents_dir = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
        lock_file = os.path.join(agents_dir, ".lock-tests")
        if os.path.exists(lock_file):
            emit(
                "deny",
                f"Test lock active (.agents/.lock-tests): {raw_path} cannot be modified during this task.",
            )
        else:
            emit(
                "ask",
                f"Access to test file {raw_path}: verify no existing assertions are weakened.",
            )
        return 0

    emit("ask")
    return 0


if __name__ == "__main__":
    sys.exit(main())
