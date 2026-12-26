#!/usr/bin/env python3
"""Unit & adversarial bypass tests for play/.agents/file_whitelist.py."""
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
HOOK = ROOT / "play" / ".agents" / "file_whitelist.py"
ARTIFACT_DIR = "C:/Users/test/.gemini/antigravity/brain/conv-1"

CASES = [
    ("allow_read_capabilities", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "play" / "CAPABILITIES.md")}}}, "allow"),
    ("allow_read_manual", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "play" / "MANUAL.md")}}}, "allow"),
    ("allow_read_runner", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "play" / "RUNNER.md")}}}, "allow"),
    ("allow_read_dispatcher_in_play", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "play" / "DISPATCHER.md")}}}, "allow"),
    ("allow_read_play_tips", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "play" / "PLAY_TIPS.md")}}}, "allow"),
    ("allow_read_plugin_skill", {"toolCall": {"name": "read_file", "args": {"Path": "C:/Users/u/.gemini/config/plugins/aiterra-tools/skills/aiterra/SKILL.md"}}}, "allow"),
    ("allow_read_plugin_dispatcher", {"toolCall": {"name": "read_file", "args": {"Path": "C:/Users/u/.gemini/config/plugins/aiterra-tools/skills/aiterra/DISPATCHER.md"}}}, "allow"),
    ("allow_read_checklist", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "play" / "aiterra-任务清单-A.md")}}}, "allow"),
    ("allow_write_checklist", {"toolCall": {"name": "write_file", "args": {"Path": str(ROOT / "play" / "aiterra-任务清单-A.md")}}}, "allow"),
    ("allow_read_mcp_schema", {"toolCall": {"name": "read_file", "args": {"Path": "C:/Users/u/.gemini/antigravity/mcp/aiterra/tb_nav.json"}}}, "allow"),
    ("allow_artifact_write", {"artifactDirectoryPath": ARTIFACT_DIR, "toolCall": {"name": "write_file", "args": {"Path": ARTIFACT_DIR + "/plan.md"}}}, "allow"),
    ("deny_write_plugin_dispatcher", {"toolCall": {"name": "edit_file", "args": {"Path": "C:/Users/u/.gemini/config/plugins/aiterra-tools/skills/aiterra/DISPATCHER.md"}}}, "deny"),
    ("deny_read_plugin_non_doc", {"toolCall": {"name": "read_file", "args": {"Path": "C:/Users/u/.gemini/config/plugins/aiterra-tools/mcp_config.json"}}}, "deny"),
    ("deny_plugin_traversal", {"toolCall": {"name": "read_file", "args": {"Path": "C:/Users/u/.gemini/config/plugins/aiterra-tools/skills/aiterra/../../../../Actions/GiveJob.cs"}}}, "deny"),
    ("deny_read_cs_source", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "Actions" / "GiveJob.cs")}}}, "deny"),
    ("deny_read_js_source", {"toolCall": {"name": "view_file", "args": {"Path": str(ROOT / "integrations" / "dsh-terrabind-tools" / "lib" / "index.js")}}}, "deny"),
    ("deny_read_session_log", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "integrations" / "ag-terrabind-mcp" / "sessions" / "a.log.md")}}}, "deny"),
    ("deny_write_capabilities", {"toolCall": {"name": "edit_file", "args": {"Path": str(ROOT / "play" / "CAPABILITIES.md")}}}, "deny"),
    ("deny_find_file", {"toolCall": {"name": "find_file", "args": {"Path": str(ROOT)}}}, "deny"),
    ("deny_grep_search", {"toolCall": {"name": "grep_search", "args": {"Query": "GiveJob"}}}, "deny"),
    ("deny_run_command", {"toolCall": {"name": "run_command", "args": {"CommandLine": "type ..\\Actions\\GiveJob.cs"}}}, "deny"),
    ("deny_bash", {"toolCall": {"name": "bash", "args": {"command": "cat Actions/GiveJob.cs"}}}, "deny"),
    # Adversarial bypass cases caught by QA audit
    ("deny_artifact_traversal_read", {"artifactDirectoryPath": ARTIFACT_DIR, "toolCall": {"name": "read_file", "args": {"Path": ARTIFACT_DIR + "/../../../../Actions/GiveJob.cs"}}}, "deny"),
    ("deny_artifact_traversal_write", {"artifactDirectoryPath": ARTIFACT_DIR, "toolCall": {"name": "write_file", "args": {"Path": ARTIFACT_DIR + "/../../file_whitelist.py"}}}, "deny"),
    ("deny_mcp_traversal", {"toolCall": {"name": "read_file", "args": {"Path": "C:/Users/u/.gemini/antigravity/mcp/../../../play/.agents/hooks.json"}}}, "deny"),
    ("deny_write_checklist_outside_play", {"toolCall": {"name": "write_file", "args": {"Path": str(ROOT / "Actions" / "aiterra-hack.md")}}}, "deny"),
    ("deny_read_manual_outside_play", {"toolCall": {"name": "read_file", "args": {"Path": str(ROOT / "integrations" / "dsh-terrabind-tools" / "MANUAL.md")}}}, "deny"),
    ("deny_relative_sessions", {"toolCall": {"name": "read_file", "args": {"Path": "sessions/aiterra-1.md"}}}, "deny"),
    ("deny_replace_file_content_source", {"toolCall": {"name": "replace_file_content", "args": {"TargetFile": str(ROOT / "Actions" / "GiveJob.cs")}}}, "deny"),
    ("deny_unknown_tool_fail_closed", {"toolCall": {"name": "mystery_tool", "args": {}}}, "deny"),
]

failed = 0
for name, payload, expect in CASES:
    p = subprocess.run(
        [sys.executable, str(HOOK)],
        input=json.dumps(payload),
        text=True,
        capture_output=True,
        check=True,
    )
    out = json.loads(p.stdout.strip())
    got = out.get("decision")
    ok = got == expect
    if not ok:
        failed += 1
    print(f"{'PASS' if ok else 'FAIL'} {name}: got={got} expect={expect} reason={out.get('reason', '')}")

# Also test malformed JSON fail-closed
p_bad = subprocess.run([sys.executable, str(HOOK)], input="{bad json", text=True, capture_output=True, check=True)
got_bad = json.loads(p_bad.stdout.strip()).get("decision")
if got_bad != "deny":
    failed += 1
print(f"{'PASS' if got_bad == 'deny' else 'FAIL'} deny_malformed_json_fail_closed: got={got_bad} expect=deny")

print(f"file_whitelist tests: total={len(CASES) + 1} failed={failed}")
sys.exit(1 if failed else 0)
