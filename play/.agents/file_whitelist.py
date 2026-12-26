#!/usr/bin/env python3
"""Antigravity APP PreToolUse hook: strict file & shell whitelist for AiTerra play workspace."""

from __future__ import annotations

import json
import posixpath
import re
import sys
from pathlib import Path

ALLOWED_DOC_NAMES = {
    "capabilities.md",
    "skill.md",
    "dispatcher.md",
    "manual.md",
    "runner.md",
    "play_tips.md",
}
CHECKLIST_NAME_RE = re.compile(r"aitr?ra-.+\.md|aiterra-.+\.md", re.IGNORECASE)
SEARCH_TOOLS = {"find_file", "list_directory", "list_dir", "search_directory", "grep_search", "find_by_name", "glob"}
SHELL_TOOLS = {"run_command", "execute_command", "bash", "terminal"}
WRITE_TOOLS = {
    "write_file",
    "write_to_file",
    "edit_file",
    "create_file",
    "replace_file_content",
    "multi_replace_file_content",
    "patch_file",
    "apply_patch",
}
READ_TOOLS = {"read_file", "view_file", "view_file_outline", "view_code_item"}
PLAY_ROOT = posixpath.normpath(str(Path(__file__).resolve().parents[1]).replace("\\", "/")).lower()


def norm_path(raw: str) -> str:
    if not raw:
        return ""
    s = raw.replace("\\", "/").strip()
    # Handle Windows drive prefixes (e.g. C:/...) safely with posixpath.normpath
    drive = ""
    if len(s) >= 2 and s[1] == ":" and s[0].isalpha():
        drive = s[:2].lower()
        rest = s[2:] or "/"
        if not rest.startswith("/"):
            rest = "/" + rest
        return drive + posixpath.normpath(rest).lower()
    return posixpath.normpath(s).lower()


def basename_of(normed: str) -> str:
    if not normed:
        return ""
    return posixpath.basename(normed.rstrip("/"))


def has_traversal_escape(raw: str, normed: str) -> bool:
    if not normed:
        return True
    raw_parts = raw.replace("\\", "/").strip().split("/")
    if ".." in raw_parts:
        return True
    parts = normed.split("/")
    return ".." in parts


def is_in_sessions(normed: str) -> bool:
    if not normed:
        return False
    return (
        "/sessions/" in normed
        or normed.startswith("sessions/")
        or normed.endswith("/sessions")
        or normed == "sessions"
        or normed.endswith(".log.md")
    )


def is_under_dir(normed: str, base_dir: str) -> bool:
    if not normed or not base_dir:
        return False
    base = norm_path(base_dir).rstrip("/")
    if not base or has_traversal_escape(base_dir, base):
        return False
    return normed == base or normed.startswith(base + "/")


def is_in_play_root(normed: str) -> bool:
    if not normed:
        return False
    if is_under_dir(normed, PLAY_ROOT):
        rel = normed[len(PLAY_ROOT):].lstrip("/")
        return rel != ".agents" and not rel.startswith(".agents/")
    # Also allow clean relative paths inside play/ (no drive letter, no leading '/', no '..')
    if not normed.startswith("/") and not (len(normed) >= 2 and normed[1] == ":") and ".." not in normed.split("/"):
        return not normed.startswith(".agents/") and normed != ".agents"
    return False


def is_in_mcp_schema_dir(normed: str) -> bool:
    # Restrict to Antigravity mcp schema directory, disallowing any traversal
    if not normed or ".." in normed.split("/"):
        return False
    return "/.gemini/antigravity/mcp/" in normed and (normed.endswith(".json") or normed.endswith(".md"))


def is_in_aiterra_skill_doc(normed: str) -> bool:
    # Allow read-only access to installed aiterra skill docs (e.g. SKILL.md / DISPATCHER.md)
    if not normed or ".." in normed.split("/"):
        return False
    if "/.gemini/config/plugins/aiterra-tools/skills/" not in normed:
        return False
    return basename_of(normed) in ALLOWED_DOC_NAMES


def is_allowed_write(raw_path: str, artifact_dir: str) -> bool:
    normed = norm_path(raw_path)
    if not normed or has_traversal_escape(raw_path, normed) or is_in_sessions(normed):
        return False
    if artifact_dir and is_under_dir(normed, artifact_dir):
        return True
    if not is_in_play_root(normed):
        return False
    fname = basename_of(normed)
    return bool(CHECKLIST_NAME_RE.fullmatch(fname))


def is_allowed_read(raw_path: str, artifact_dir: str) -> bool:
    normed = norm_path(raw_path)
    if not normed or has_traversal_escape(raw_path, normed) or is_in_sessions(normed):
        return False
    if artifact_dir and is_under_dir(normed, artifact_dir):
        return True
    if is_in_mcp_schema_dir(normed):
        return True
    if is_in_aiterra_skill_doc(normed):
        return True
    if not is_in_play_root(normed):
        return False
    fname = basename_of(normed)
    if CHECKLIST_NAME_RE.fullmatch(fname):
        return True
    if fname in ALLOWED_DOC_NAMES:
        return True
    return False


def deny(reason: str) -> None:
    print(json.dumps({"decision": "deny", "reason": reason}, ensure_ascii=False))


def allow() -> None:
    print(json.dumps({"decision": "allow"}))


def main() -> None:
    try:
        payload = json.load(sys.stdin)
    except Exception:
        # Fail-closed on malformed hook input
        deny("安全策略钩子输入解析失败，默认拒绝执行。")
        return

    tool_call = payload.get("toolCall") or {}
    name = str(tool_call.get("name") or "").strip().lower()
    args = tool_call.get("args") or {}
    artifact_dir = str(payload.get("artifactDirectoryPath") or "")

    if name in SEARCH_TOOLS:
        deny("游玩工作区禁用目录/代码搜索工具，请直接使用 tb_* 工具、GET /help?op=<接口名> 或读取 play/ 下的文档与任务清单。")
        return

    if name in SHELL_TOOLS:
        deny("游玩工作区禁用终端/命令执行工具，防止翻阅项目源码；请直接使用 tb_* 工具或 GET /help?op=<接口名>。")
        return

    raw_path = str(
        args.get("Path")
        or args.get("path")
        or args.get("file_path")
        or args.get("TargetFile")
        or args.get("AbsolutePath")
        or ""
    )

    if name in WRITE_TOOLS:
        if is_allowed_write(raw_path, artifact_dir):
            allow()
        else:
            deny(f"安全策略拒绝修改非清单文件：{raw_path}（仅允许编辑 play/ 下的任务清单/日记 aitrra-*.md / aiterra-*.md）。")
        return

    if name in READ_TOOLS:
        if is_allowed_read(raw_path, artifact_dir):
            allow()
        else:
            deny(
                f"安全策略拒绝读取项目源码或日志文件：{raw_path}"
                "（仅允许读取 play/ 下的任务清单/日记、CAPABILITIES.md/SKILL.md/DISPATCHER.md/MANUAL.md/RUNNER.md/PLAY_TIPS.md、"
                "aiterra-tools 技能文档及 MCP schema）。"
            )
        return

    # Fail-closed for any unknown intercepted tool
    deny(f"安全策略拒绝未在白名单中的工具：{name}")


if __name__ == "__main__":
    main()
