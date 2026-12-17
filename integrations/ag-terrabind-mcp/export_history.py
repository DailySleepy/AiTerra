#!/usr/bin/env python3
"""
Export Antigravity Python SDK session history (.db) to readable Markdown.
Zero token cost (resumes locally without calling agent.chat).

Usage:
  # Auto-pick the most recently modified .db in ./sessions
  python export_history.py

  # Or specify port / name / session / db path
  python export_history.py --port 17878
  python export_history.py --db ./sessions/80515f26-b1f2-5d52-8645-ce091956c416.db --stdout
"""

from __future__ import annotations

import argparse
import asyncio
import json
import sys
import uuid
from pathlib import Path
from typing import Any

SCRIPT_DIR = Path(__file__).resolve().parent
DEFAULT_SAVE_DIR = SCRIPT_DIR / "sessions"


def resolve_session_target(args: argparse.Namespace) -> tuple[Path, str]:
    if args.db:
        db_path = Path(args.db).expanduser().resolve()
        if not db_path.exists():
            print(f"找不到会话文件：{db_path}", file=sys.stderr)
            sys.exit(1)
        return db_path.parent, db_path.stem

    save_dir = Path(args.save_dir).expanduser().resolve()
    if args.session or args.name or args.port:
        raw = args.session or (f"aiterra-{args.name}" if args.name else f"aiterra-{args.port}")
        sid = raw if len(raw) >= 32 else str(uuid.uuid5(uuid.NAMESPACE_DNS, f"aiterra.{raw}"))
        return save_dir, sid

    dbs = sorted(save_dir.glob("*.db"), key=lambda p: p.stat().st_mtime, reverse=True)
    if not dbs:
        print(f"目录 {save_dir} 下没有找到任何 .db 会话文件。", file=sys.stderr)
        sys.exit(1)
    return save_dir, dbs[0].stem


def format_step(step: Any, verbose_tools: bool) -> str:
    d = step.model_dump() if hasattr(step, "model_dump") else vars(step)
    idx = d.get("step_index", "?")
    stype = str(d.get("type", "")).split(".")[-1]
    source = str(d.get("source", "")).split(".")[-1]
    content = (d.get("content") or "").strip()
    tool_calls = d.get("tool_calls") or []
    thought = (d.get("thought") or d.get("thinking") or "").strip()

    lines: list[str] = []
    if source == "USER":
        lines.append(f"## #{idx} 用户 / 事件输入\n")
        if content:
            lines.append(content + "\n")
        return "\n".join(lines)

    if stype == "TOOL_CALL" or tool_calls:
        names = [tc.get("name", "?") for tc in tool_calls if isinstance(tc, dict)]
        header = f"### #{idx} 工具调用：{', '.join(names) or content or 'tool'}"
        lines.append(header)
        for tc in tool_calls:
            if not isinstance(tc, dict):
                continue
            name = tc.get("name", "?")
            targs = tc.get("args")
            arg_str = json.dumps(targs, ensure_ascii=False) if targs is not None else "{}"
            if not verbose_tools and len(arg_str) > 300:
                arg_str = arg_str[:300] + "...(已截断)"
            lines.append(f"- `{name}` 参数：`{arg_str}`")
            resp = tc.get("response") or tc.get("output") or tc.get("result")
            if resp:
                resp_str = resp if isinstance(resp, str) else json.dumps(resp, ensure_ascii=False)
                if not verbose_tools and len(resp_str) > 500:
                    resp_str = resp_str[:500] + "...(已截断)"
                lines.append(f"  - 返回：{resp_str}")
        lines.append("")
        return "\n".join(lines)

    if content or thought:
        lines.append(f"## #{idx} Agent ({source} / {stype})\n")
        if thought and verbose_tools:
            lines.append(f"<details><summary>思考过程</summary>\n\n{thought}\n\n</details>\n")
        if content:
            lines.append(content + "\n")
        return "\n".join(lines)

    return ""


async def export_history(args: argparse.Namespace) -> None:
    try:
        from google.antigravity import Agent, LocalAgentConfig, types
    except ImportError:
        print("未安装 google-antigravity，请先执行: pip install google-antigravity", file=sys.stderr)
        sys.exit(1)

    save_dir, session_id = resolve_session_target(args)
    db_path = save_dir / f"{session_id}.db"
    if not db_path.exists():
        print(f"找不到对应会话文件：{db_path}", file=sys.stderr)
        sys.exit(1)

    cfg = LocalAgentConfig(
        save_dir=str(save_dir),
        conversation_id=session_id,
        session_continuation_mode=types.SessionContinuationMode.RESUME,
    )

    async with Agent(cfg) as agent:
        steps = agent.conversation.history
        usage = getattr(agent.conversation, "total_usage", None)

    parts = [
        f"# AiTerra SDK 会话历史\n",
        f"- **Conversation ID**: `{session_id}`",
        f"- **总步数**: {len(steps)}",
    ]
    if usage:
        parts.append(f"- **累计用量**: `{usage}`")
    parts.append("\n---\n")

    for step in steps:
        block = format_step(step, verbose_tools=args.verbose)
        if block:
            parts.append(block)

    md = "\n".join(parts).strip() + "\n"

    if args.stdout:
        print(md)
        return

    out_path = Path(args.out).expanduser().resolve() if args.out else (save_dir / f"{session_id}.md")
    out_path.write_text(md, encoding="utf-8")
    print(f"已导出 {len(steps)} 条记录到：{out_path}")


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Export Antigravity SDK session .db to Markdown.")
    p.add_argument("--db", type=str, default="", help="直接指定 .db 文件路径")
    p.add_argument("--save-dir", type=str, default=str(DEFAULT_SAVE_DIR), help=f"会话目录，默认 {DEFAULT_SAVE_DIR}")
    p.add_argument("--port", type=int, default=0, help="按端口号查找默认会话（如 17878）")
    p.add_argument("--name", type=str, default="", help="按角色名查找默认会话")
    p.add_argument("--session", type=str, default="", help="按会话 ID 或短名称查找")
    p.add_argument("--out", type=str, default="", help="输出 Markdown 路径（默认同名 .md）")
    p.add_argument("--stdout", action="store_true", help="直接输出到终端，不写文件")
    p.add_argument("--verbose", action="store_true", help="不截断工具参数/返回值，并包含思考过程")
    return p.parse_args()


if __name__ == "__main__":
    asyncio.run(export_history(parse_args()))
