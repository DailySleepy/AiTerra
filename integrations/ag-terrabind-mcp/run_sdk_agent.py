#!/usr/bin/env python3
"""
Google Antigravity Python SDK runner for AiTerra.

Connects to the local Node.js MCP server (server.mjs), injects MANUAL.md into
system_instructions, persists conversation history in save_dir, and runs an
asyncio event loop that:
  1. Long-polls AiTerra's /events endpoint and wakes the agent immediately when
     idle on urgent events (e.g. player_chat, died, boss_spawned).
  2. Runs a periodic heartbeat when idle to resume the task list.
  3. Accepts interactive terminal input so you can chat with the agent anytime.
  4. Supports multiple AI agents in multiplayer via --port / --name / --session.

Usage:
  # Vertex AI Express Mode (recommended if using Vertex API key)
  Remove-Item Env:GOOGLE_GEMINI_BASE_URL -ErrorAction SilentlyContinue
  python run_sdk_agent.py --vertex --model "gemini-4-hydrogen"

  # Multiplayer AI-2
  python run_sdk_agent.py --vertex --model "gemini-4-hydrogen" --port 17879 --name AI2 --human-names "^(YourName)$"
"""

from __future__ import annotations

import argparse
import asyncio
import json
import os
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from pathlib import Path
from typing import Any

try:
    import msvcrt  # type: ignore[import-not-found]
except ImportError:
    msvcrt = None  # type: ignore[assignment]

try:
    import fcntl  # type: ignore[import-not-found]
except ImportError:
    fcntl = None  # type: ignore[assignment]

SCRIPT_DIR = Path(__file__).resolve().parent
REPO_ROOT = SCRIPT_DIR.parent.parent
PLAY_DIR = REPO_ROOT / "play"
MCP_SERVER_PATH = SCRIPT_DIR / "server.mjs"
SKILL_PATH = SCRIPT_DIR / "SKILL.md"
MANUAL_PATH = SCRIPT_DIR.parent / "dsh-terrabind-tools" / "MANUAL.md"
DEFAULT_SAVE_DIR = SCRIPT_DIR / "sessions"

REPEAT_GUARDED_TOOLS = {
    "tb_wait",
    "tb_grid",
    "tb_observe",
    "tb_events",
    "tb_nav_status",
    "tb_situation",
    "tb_loadout",
    "tb_combat_log",
    "tb_watch",
}

SCAN_PORTS = list(range(17878, 17886))


def load_manual_for_sdk() -> str:
    """Load upstream MANUAL.md (single source of truth) and strip DSH-only 0.7 schedule_create section."""
    if MANUAL_PATH.exists():
        text = MANUAL_PATH.read_text(encoding="utf-8")
        text = re.sub(
            r"\r?\n### 0\.7 .*?(?=\r?\n### 0\.8 |\r?\n---|\Z)",
            "\n",
            text,
            flags=re.S,
        )
        return text.strip()
    if SKILL_PATH.exists():
        text = SKILL_PATH.read_text(encoding="utf-8")
        text = re.sub(r"\A---\r?\n.*?\r?\n---\r?\n*", "", text, flags=re.S)
        text = re.sub(
            r"\r?\n### 0\.7 .*?(?=\r?\n### 0\.9 |\r?\n---|\Z)",
            "\n",
            text,
            flags=re.S,
        )
        return text.strip()
    return ""


def build_system_instructions(
    name: str,
    mention_routing: bool = False,
    persona: str = "",
    persona_file: str = "",
) -> str:
    persona_blocks: list[str] = []
    if persona_file:
        p = Path(persona_file).expanduser().resolve()
        if not p.exists():
            print(f"找不到人设文件：{p}", file=sys.stderr)
            sys.exit(1)
        persona_blocks.append(p.read_text(encoding="utf-8").strip())
    if persona.strip():
        persona_blocks.append(persona.strip())

    manual = load_manual_for_sdk()
    extra = [
        "\n\n---\n## Antigravity Python SDK 运行环境补充",
        "- 你当前运行在 Antigravity Python SDK 宿主循环中，宿主会自动监听 `/events`（含 `player_chat`、`task_done`/`nav_done` 与紧急事件）以及定时心跳并唤醒你，无需自己创建 `schedule` 或后台哨兵脚本。",
    ]
    if mention_routing:
        extra.extend([
            "- **联机公屏规范**：",
            "  1. 找特定队友（AI 或真人）办事/提问时，在公屏必须用 `@角色名` 点名（例如 `@阿强 能送10个铁锭吗`）；全体通知不加 `@`。",
            "  2. 看到公屏消息明显 `@了别人`（没提你）或只是旁听记录时，了解队友动态即可，无需为了礼貌逐条回复；只有确实能帮上忙或想顺口接个梗时才自然搭一句。",
            "  3. 禁止无意义礼貌接龙：看到纯状态播报、或对方已回复“好的/收到”后，不要再回“谢谢/不客气/加油”。",
        ])
    if name:
        extra.append(
            f"- 你的角色/Agent 标识为 `{name}`，请使用工作区根目录的独立清单文件 `aitrra-任务清单-{name}.md` 与独立日记文件 `aitrra-日记-{name}.md`"
            "（不要把 `sessions/*.log.md` 当成清单；`tb_connect` 连上世界后会自动初始化缺失文件；日常只读写清单，新开会话或被压缩后全量读一次日记，有值得记住的事时往日记只追加不删改）。"
        )

    head = ""
    if persona_blocks:
        head = "## 角色性格与人设\n\n" + "\n\n".join(persona_blocks) + "\n\n---\n\n"
    return head + manual + "\n".join(extra)


MENTION_RE = re.compile(r"@([^\s@:：,，。!！?？]+)")
NUMERIC_MENTION_RE = re.compile(r"@(?:ai)?([1-9]\d*)(?=[\s:：,，。!！?？]|$)", re.IGNORECASE)


def port_to_ai_index(port: int) -> int | None:
    if 17878 <= port <= 17885:
        return port - 17877
    return None


def build_ai_index_map(self_port: int = 0, self_name: str = "") -> dict[int, str]:
    mapping: dict[int, str] = {}
    for p, n in scan_online_ports():
        idx = port_to_ai_index(p)
        if idx is not None and n:
            mapping[idx] = n
    self_idx = port_to_ai_index(self_port)
    if self_idx is not None and self_name:
        mapping[self_idx] = self_name
    return mapping


def expand_numeric_mentions(text: str, id_to_name: dict[int, str]) -> str:
    """Replace @1 / @ai1 with @<角色名> using the port->name mapping."""
    if not text or not id_to_name:
        return text

    def _repl(m: re.Match[str]) -> str:
        idx = int(m.group(1))
        name = id_to_name.get(idx)
        return f"@{name}" if name else m.group(0)

    return NUMERIC_MENTION_RE.sub(_repl, text)


def is_addressed_to_other(text: str, my_name: str, my_index: int | None = None) -> bool:
    """Return True if the chat text @mentions someone else and does not @mention me, my index, or @all."""
    if not my_name and my_index is None:
        return False
    mentions = MENTION_RE.findall(text)
    if not mentions:
        return False
    me = my_name.lower()
    my_aliases = {me} if me else set()
    if my_index is not None:
        my_aliases.add(str(my_index))
        my_aliases.add(f"ai{my_index}")
    for m in mentions:
        ml = m.lower()
        if ml in {"all", "所有人", "大家", "全体"} or ml in my_aliases:
            return False
    return True


def fetch_team_sync(base: str, timeout: float = 2.0) -> dict[str, Any] | None:
    url = f"{base.rstrip('/')}/team"
    req = urllib.request.Request(url, method="GET")
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            data = json.loads(resp.read().decode("utf-8"))
            return data if isinstance(data, dict) else None
    except Exception:
        return None


def scan_online_ports() -> list[tuple[int, str]]:
    found: list[tuple[int, str]] = []
    for port in SCAN_PORTS:
        info = fetch_team_sync(f"http://127.0.0.1:{port}", timeout=0.6)
        if info:
            me = info.get("me") or {}
            name = str(me.get("name") or "").strip()
            if name:
                found.append((port, name))
    return found


def resolve_port_and_name(args: argparse.Namespace) -> tuple[str, int, str]:
    """Validate and auto-resolve --port/--base and --name via GET /team."""
    env_port = int(os.environ.get("AITERRA_PORT", "17878"))
    explicit_target = bool(args.base) or (args.port is not None)
    port = args.port if args.port is not None else env_port
    base = (args.base or f"http://127.0.0.1:{port}").rstrip("/")
    name = (args.name or "").strip()

    if explicit_target:
        info = fetch_team_sync(base, timeout=2.0)
        if info:
            me_name = str((info.get("me") or {}).get("name") or "").strip()
            if me_name:
                if not name:
                    name = me_name
                    print(f"[AiTerra SDK] 已从 {base} 自动识别角色名：{name}", flush=True)
                elif name.lower() != me_name.lower():
                    online = scan_online_ports()
                    hint = "；".join(f"{p}={n}" for p, n in online) if online else "无其他在线端口"
                    print(
                        f"[AiTerra SDK] 错误：端口 {base} 当前登录的角色是「{me_name}」，"
                        f"与你指定的 --name \"{name}\" 不一致！\n"
                        f"  当前在线端口：{hint}",
                        file=sys.stderr,
                    )
                    sys.exit(2)
        else:
            print(f"[AiTerra SDK] 提示：暂未连上 {base}，跳过角色名校验，将在游戏就绪后继续连接。", file=sys.stderr, flush=True)
        return base, port, name

    if name:
        online = scan_online_ports()
        for p, n in online:
            if n.lower() == name.lower():
                matched_base = f"http://127.0.0.1:{p}"
                print(f"[AiTerra SDK] 已为角色「{n}」自动匹配端口：{matched_base}", flush=True)
                return matched_base, p, n
        if online:
            hint = "；".join(f"{p}={n}" for p, n in online)
            print(
                f"[AiTerra SDK] 错误：未在 17878~17885 找到角色「{name}」。\n"
                f"  当前在线端口：{hint}",
                file=sys.stderr,
            )
            sys.exit(2)
        print(f"[AiTerra SDK] 提示：暂未扫描到在线游戏端口，先使用默认 {base}。", file=sys.stderr, flush=True)
        return base, port, name

    return base, port, name


ALLOWED_DOC_NAMES = {"capabilities.md", "skill.md", "manual.md"}
CHECKLIST_NAME_RE = re.compile(r"aitr?ra-.+\.md|aiterra-.+\.md", re.IGNORECASE)


WRITE_FILE_TOOLS = {
    "create_file",
    "edit_file",
    "write_file",
    "write_to_file",
    "replace_file_content",
    "multi_replace_file_content",
}
READ_FILE_TOOLS = {"view_file", "read_file"}
FILE_PATH_ARG_KEYS = (
    "TargetFile",
    "AbsolutePath",
    "target_file",
    "absolute_path",
    "file_path",
    "path",
    "Path",
)


def extract_file_path(cargs: dict[str, Any]) -> str:
    for key in FILE_PATH_ARG_KEYS:
        val = cargs.get(key)
        if val:
            return str(val)
    return ""


def is_in_sessions_dir(raw_path: str) -> bool:
    norm = raw_path.replace("\\", "/").lower()
    return "/sessions/" in norm or norm.endswith(".log.md")


def is_allowed_write_path(raw_path: str) -> bool:
    if not raw_path or is_in_sessions_dir(raw_path):
        return False
    fname = Path(raw_path).name
    return bool(CHECKLIST_NAME_RE.fullmatch(fname))


def is_allowed_read_path(raw_path: str) -> bool:
    if not raw_path or is_in_sessions_dir(raw_path):
        return False
    norm = raw_path.replace("\\", "/").lower()
    fname = Path(raw_path).name
    # 1. MCP lazy tool schemas (e.g. .../.gemini/antigravity/brain/<id>/mcp/aiterra-terrabind/*.json)
    if "/mcp/" in norm and (norm.endswith(".json") or norm.endswith(".md")):
        return True
    # 2. Task checklist files
    if CHECKLIST_NAME_RE.fullmatch(fname):
        return True
    # 3. Reference docs
    if fname.lower() in ALLOWED_DOC_NAMES:
        return True
    return False


class SessionLock:
    """OS-level exclusive lock per session_id to prevent accidental duplicate windows."""

    def __init__(self, lock_path: Path, meta: str = "") -> None:
        self.lock_path = lock_path
        self.meta = meta
        self._fp: Any = None

    def acquire(self) -> tuple[bool, str]:
        self.lock_path.parent.mkdir(parents=True, exist_ok=True)
        fp = open(self.lock_path, "a+", encoding="utf-8")
        try:
            if msvcrt is not None:
                fp.seek(0)
                msvcrt.locking(fp.fileno(), msvcrt.LK_NBLCK, 1)
            elif fcntl is not None:
                fcntl.flock(fp.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        except OSError:
            holder = ""
            try:
                fp.seek(1)
                holder = fp.read().strip()
            except OSError:
                pass
            fp.close()
            return False, holder

        self._fp = fp
        try:
            fp.seek(0)
            fp.truncate()
            info = f"pid={os.getpid()} started={time.strftime('%Y-%m-%d %H:%M:%S')} {self.meta}".strip()
            fp.write("\n" + info + "\n")
            fp.flush()
        except OSError:
            pass
        return True, ""

    def release(self) -> None:
        fp = self._fp
        if fp is None:
            return
        self._fp = None
        try:
            if msvcrt is not None:
                fp.seek(0)
                msvcrt.locking(fp.fileno(), msvcrt.LK_UNLCK, 1)
            elif fcntl is not None:
                fcntl.flock(fp.fileno(), fcntl.LOCK_UN)
        except OSError:
            pass
        try:
            fp.close()
        except OSError:
            pass


def format_chat_overheard(e: dict[str, Any], id_to_name: dict[int, str] | None = None) -> str:
    data = e.get("data") or {}
    raw_text = str(data.get("text", ""))
    text = expand_numeric_mentions(raw_text, id_to_name) if id_to_name else raw_text
    return f"[player_chat] 玩家「{data.get('from', '?')}」在游戏聊天里说：{text}"


def extract_tool_name(call: Any) -> str:
    name = str(getattr(call, "name", "") or "")
    cargs = getattr(call, "args", None) or {}
    if name == "call_mcp_tool" and isinstance(cargs, dict) and cargs.get("ToolName"):
        name = str(cargs["ToolName"])
    if "__" in name:
        name = name.rsplit("__", 1)[-1]
    return name


CHAT_INTERRUPT_MARKER = "（被公屏聊天打断"


def extract_tool_result_text(result: Any) -> str:
    if result is None:
        return ""
    if isinstance(result, str):
        return result
    if isinstance(result, dict):
        if isinstance(result.get("text"), str):
            return result["text"]
        if isinstance(result.get("content"), list):
            return "\n".join(extract_tool_result_text(item) for item in result["content"])
        return json.dumps(result, ensure_ascii=False)
    if isinstance(result, list):
        return "\n".join(extract_tool_result_text(item) for item in result)
    text_attr = getattr(result, "text", None)
    if isinstance(text_attr, str):
        return text_attr
    return str(result)


def apply_repeat_guard_pre(
    repeat_streak: dict[str, Any],
    tname: str,
    repeat_max: int,
) -> str | None:
    if not tname:
        return None
    if repeat_streak["name"] == tname:
        if tname in REPEAT_GUARDED_TOOLS and repeat_max > 0 and repeat_streak["n"] >= repeat_max:
            extra_tip = "boss 战里用 tb_wait types=boss_end 一次等到打完。" if tname == "tb_wait" else ""
            return (
                f"{tname} 已经连着调了 {repeat_streak['n']} 次（换参数也算同一个），这次不执行。"
                f"先换一个不同的动作：tb_grid 看周围、tb_nav 换位置、tb_call path=/chat 在游戏里说句话，或者结束这一轮说一句现状；"
                f"调过别的工具后 {tname} 就放行。{extra_tip}"
            )
        repeat_streak["n"] += 1
    else:
        repeat_streak["name"] = tname
        repeat_streak["n"] = 1
        repeat_streak["chat_exempt"] = 0
    return None


def apply_repeat_guard_post(
    repeat_streak: dict[str, Any],
    tname: str,
    result_text: str,
    repeat_max: int,
    has_error: bool = False,
) -> bool:
    """Refund repeat streak when tb_wait was interrupted purely by public player_chat, up to repeat_max * 3."""
    if has_error or tname != "tb_wait" or repeat_max <= 0:
        return False
    if repeat_streak.get("name") != "tb_wait":
        return False
    if CHAT_INTERRUPT_MARKER not in (result_text or ""):
        return False
    max_exempt = repeat_max * 3
    if repeat_streak.get("chat_exempt", 0) >= max_exempt:
        return False
    repeat_streak["chat_exempt"] = repeat_streak.get("chat_exempt", 0) + 1
    if repeat_streak.get("n", 0) > 0:
        repeat_streak["n"] -= 1
    return True


async def start_bridge_server(
    token: str,
    get_busy: Any,
    on_prompt: Any,
) -> tuple[asyncio.AbstractServer, str]:
    """Minimal loopback HTTP server so server.mjs can reuse upstream DSH pusher() natively."""

    async def handle(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        try:
            header_bytes = await asyncio.wait_for(reader.readuntil(b"\r\n\r\n"), timeout=5.0)
            header_text = header_bytes.decode("utf-8", errors="replace")
            lines = header_text.split("\r\n")
            req_line = lines[0].split(" ")
            method = req_line[0].upper() if len(req_line) >= 2 else ""
            path = req_line[1] if len(req_line) >= 2 else ""
            headers: dict[str, str] = {}
            for line in lines[1:]:
                if ":" in line:
                    k, v = line.split(":", 1)
                    headers[k.strip().lower()] = v.strip()

            auth = headers.get("authorization", "")
            if token and auth != f"Bearer {token}":
                body = b'{"error":"unauthorized"}'
                writer.write(
                    b"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\n"
                    + f"Content-Length: {len(body)}\r\nConnection: close\r\n\r\n".encode()
                    + body
                )
                await writer.drain()
                return

            content_len = int(headers.get("content-length", "0") or "0")
            raw_body = await asyncio.wait_for(reader.readexactly(content_len), timeout=5.0) if content_len > 0 else b""

            if method == "GET" and path == "/status":
                resp = json.dumps({"running": bool(get_busy())}).encode("utf-8")
                status_line = b"HTTP/1.1 200 OK"
            elif method == "POST" and path == "/prompt":
                payload = json.loads(raw_body.decode("utf-8")) if raw_body else {}
                result = await on_prompt(payload)
                resp = json.dumps(result or {"ok": True}, ensure_ascii=False).encode("utf-8")
                status_line = b"HTTP/1.1 200 OK"
            else:
                resp = b'{"error":"not_found"}'
                status_line = b"HTTP/1.1 404 Not Found"

            writer.write(
                status_line
                + b"\r\nContent-Type: application/json; charset=utf-8\r\n"
                + f"Content-Length: {len(resp)}\r\nConnection: close\r\n\r\n".encode()
                + resp
            )
            await writer.drain()
        except Exception:
            try:
                body = b'{"error":"bad_request"}'
                writer.write(
                    b"HTTP/1.1 400 Bad Request\r\nContent-Type: application/json\r\n"
                    + f"Content-Length: {len(body)}\r\nConnection: close\r\n\r\n".encode()
                    + body
                )
                await writer.drain()
            except Exception:
                pass
        finally:
            try:
                writer.close()
                await writer.wait_closed()
            except Exception:
                pass

    server = await asyncio.start_server(handle, "127.0.0.1", 0)
    sock = server.sockets[0]
    port = sock.getsockname()[1]
    return server, f"http://127.0.0.1:{port}"


async def run_agent(args: argparse.Namespace) -> None:
    try:
        from google.antigravity import (
            Agent,
            BuiltinTools,
            CapabilitiesConfig,
            CompactionConfig,
            GeminiAPIEndpoint,
            GeminiModelOptions,
            LocalAgentConfig,
            ModelTarget,
            ThinkingLevel,
            VertexEndpoint,
            hooks,
            types,
        )
        from google.antigravity.hooks.hooks import HookResult
    except ImportError:
        print(
            "未安装 google-antigravity SDK。请先执行：\n  pip install google-antigravity",
            file=sys.stderr,
        )
        sys.exit(1)

    if not MCP_SERVER_PATH.exists():
        print(f"找不到 MCP Server：{MCP_SERVER_PATH}", file=sys.stderr)
        sys.exit(1)

    PLAY_DIR.mkdir(parents=True, exist_ok=True)
    base, port, resolved_name = resolve_port_and_name(args)
    checklist_name = f"aitrra-任务清单-{resolved_name}.md" if resolved_name else "aitrra-任务清单.md"
    diary_name = f"aitrra-日记-{resolved_name}.md" if resolved_name else "aitrra-日记.md"

    save_dir = Path(args.save_dir).expanduser().resolve()
    save_dir.mkdir(parents=True, exist_ok=True)

    default_session_key = f"aiterra-{resolved_name}" if resolved_name else f"aiterra-{port}"
    raw_session = args.session or default_session_key
    if args.new_session:
        session_id = str(uuid.uuid4())
        continuation_mode = types.SessionContinuationMode.CREATE_ONLY
    else:
        # LocalAgentConfig requires conversation_id >= 32 chars; map short names deterministically to UUIDv5.
        session_id = raw_session if len(raw_session) >= 32 else str(uuid.uuid5(uuid.NAMESPACE_DNS, f"aiterra.{raw_session}"))
        continuation_mode = types.SessionContinuationMode.CREATE_OR_RESUME

    session_lock = SessionLock(
        save_dir / f"{session_id}.lock",
        meta=f"name={resolved_name or '?'} port={port} session={raw_session}",
    )
    locked, holder = session_lock.acquire()
    if not locked:
        print(
            f"[AiTerra SDK] 错误：会话 `{raw_session}` ({session_id}) 已在另一个窗口运行中！\n"
            f"  当前持有者：{holder or '未知进程'}\n"
            "  为避免重复消耗 Token 与并发写坏会话缓存，已阻止本次重复启动。\n"
            "  如需多开不同角色，请使用不同的 --name / --port 或 --session。",
            file=sys.stderr,
        )
        sys.exit(3)

    prompt_queue: asyncio.Queue[tuple[str, str]] = asyncio.Queue()
    overheard_chats: list[str] = []
    my_ai_index = port_to_ai_index(port)
    ai_index_map: dict[int, str] = build_ai_index_map(port, resolved_name)
    state = {"busy": False, "last_active": time.monotonic(), "last_map_refresh": time.monotonic()}
    repeat_streak: dict[str, Any] = {"name": "", "n": 0, "chat_exempt": 0}
    raw_repeat_max = os.environ.get("TB_REPEAT_MAX")
    repeat_max = int(raw_repeat_max) if raw_repeat_max not in (None, "") else 3
    stop_event = asyncio.Event()
    log_path = save_dir / f"{raw_session}.log.md"

    async def on_bridge_prompt(payload: dict[str, Any]) -> dict[str, Any]:
        text = str(payload.get("text") or "").strip()
        events = payload.get("events") or []
        if not text:
            return {"ok": True, "ignored": True}

        if isinstance(events, list) and events:
            has_numeric = any(
                e.get("type") == "player_chat"
                and NUMERIC_MENTION_RE.search(str((e.get("data") or {}).get("text", "")))
                for e in events
                if isinstance(e, dict)
            )
            if has_numeric and (time.monotonic() - state["last_map_refresh"] > 60):
                ai_index_map.update(await asyncio.to_thread(build_ai_index_map, port, resolved_name))
                state["last_map_refresh"] = time.monotonic()

            if args.mention_routing:
                chat_events = [e for e in events if isinstance(e, dict) and e.get("type") == "player_chat"]
                other_events = [e for e in events if isinstance(e, dict) and e.get("type") != "player_chat"]
                addressed_to_me = []
                for ce in chat_events:
                    raw_chat = str((ce.get("data") or {}).get("text", "")).strip()
                    expanded = expand_numeric_mentions(raw_chat, ai_index_map)
                    if is_addressed_to_other(expanded, resolved_name, my_ai_index):
                        ts_short = time.strftime("%H:%M:%S")
                        overheard_chats.append(f"[{ts_short}] {format_chat_overheard(ce, ai_index_map)}")
                        if len(overheard_chats) > 10:
                            del overheard_chats[:-10]
                    else:
                        addressed_to_me.append(ce)
                if chat_events and not addressed_to_me and not other_events:
                    return {"ok": True, "filtered": True}

        if ai_index_map and NUMERIC_MENTION_RE.search(text):
            text = expand_numeric_mentions(text, ai_index_map)

        await prompt_queue.put(("event", text))
        return {"ok": True}

    bridge_token = uuid.uuid4().hex
    bridge_server, bridge_url = await start_bridge_server(
        token=bridge_token,
        get_busy=lambda: state["busy"],
        on_prompt=on_bridge_prompt,
    )

    mcp_env = {
        "AITERRA_BASE": base,
        "AITERRA_PORT": str(port),
        # Disable MCP-local repeatGuard; Python pre_tool_call_decide handles it globally across all tools & turns.
        "TB_REPEAT_MAX": "0",
        "AG_BRIDGE_URL": bridge_url,
        "AG_BRIDGE_TOKEN": bridge_token,
        "AG_BRIDGE_PUSH": "0" if args.no_push else "1",
    }
    if args.human_names:
        mcp_env["TB_HUMAN_NAMES"] = args.human_names
    if resolved_name:
        mcp_env["AITERRA_EXPECTED_NAME"] = resolved_name

    terrabind_mcp = types.McpStdioServer(
        name="aiterra-terrabind",
        command="node",
        args=[str(MCP_SERVER_PATH)],
        env=mcp_env,
    )

    @hooks.pre_tool_call_decide
    def restrict_file_access(call: Any) -> Any:
        cargs = call.args or {}
        raw_path = extract_file_path(cargs)
        if call.name in WRITE_FILE_TOOLS:
            if not is_allowed_write_path(raw_path):
                return HookResult(
                    allow=False,
                    message=f"安全策略拒绝修改非清单文件：{raw_path}（仅允许创建/编辑工作区根目录的 aitrra-*.md 或 aiterra-*.md）。",
                )
        elif call.name in READ_FILE_TOOLS:
            if not is_allowed_read_path(raw_path):
                return HookResult(
                    allow=False,
                    message=(
                        f"安全策略拒绝读取项目源码或日志文件：{raw_path}"
                        "（仅允许读取任务清单 aitrra-*.md、CAPABILITIES.md/SKILL.md/MANUAL.md 及 MCP 工具 schema，请直接使用 tb_* 工具游玩）。"
                    ),
                )

        # Global repeatGuard (mirrors DSH ctx.tools.guard): any other tool resets the streak.
        tname = extract_tool_name(call)
        blocked_msg = apply_repeat_guard_pre(repeat_streak, tname, repeat_max)
        if blocked_msg:
            return HookResult(allow=False, message=blocked_msg)
        return HookResult(allow=True)

    @hooks.post_tool_call
    def refund_chat_wait_streak(tool_result: Any) -> None:
        tname = extract_tool_name(tool_result)
        has_error = bool(getattr(tool_result, "error", None) or getattr(tool_result, "exception", None))
        result_text = extract_tool_result_text(getattr(tool_result, "result", None))
        apply_repeat_guard_post(repeat_streak, tname, result_text, repeat_max, has_error=has_error)

    capabilities = CapabilitiesConfig(
        enable_subagents=False,
        enabled_tools=[
            BuiltinTools.VIEW_FILE,
            BuiltinTools.CREATE_FILE,
            BuiltinTools.EDIT_FILE,
        ],
    )

    cfg_kwargs: dict[str, Any] = {
        "system_instructions": build_system_instructions(
            resolved_name,
            mention_routing=args.mention_routing,
            persona=args.persona,
            persona_file=args.persona_file,
        ),
        "capabilities": capabilities,
        "hooks": [restrict_file_access, refund_chat_wait_streak],
        "mcp_servers": [terrabind_mcp],
        "workspaces": [str(PLAY_DIR)],
        "save_dir": str(save_dir),
        "conversation_id": session_id,
        "session_continuation_mode": continuation_mode,
    }
    if args.api_key:
        cfg_kwargs["api_key"] = args.api_key
    if args.vertex:
        cfg_kwargs["vertex"] = True
    if args.compact_tokens and args.compact_tokens > 0:
        cfg_kwargs["compaction_config"] = CompactionConfig(token_threshold=args.compact_tokens)

    model_options = None
    if args.thinking:
        model_options = GeminiModelOptions(thinking_level=ThinkingLevel(args.thinking))

    if args.model and (args.api_base or model_options is not None):
        endpoint_cls = VertexEndpoint if args.vertex else GeminiAPIEndpoint
        ep_kwargs: dict[str, Any] = {"api_key": args.api_key or None}
        if args.api_base:
            ep_kwargs["base_url"] = args.api_base
        if model_options is not None:
            ep_kwargs["options"] = model_options
        cfg_kwargs["model"] = ModelTarget(name=args.model, endpoint=endpoint_cls(**ep_kwargs))
    elif args.api_base and not args.vertex:
        os.environ["GOOGLE_GEMINI_BASE_URL"] = args.api_base
    elif args.model:
        cfg_kwargs["model"] = ModelTarget(name=args.model)
    elif model_options is not None:
        endpoint_cls = VertexEndpoint if args.vertex else GeminiAPIEndpoint
        cfg_kwargs["model"] = ModelTarget(endpoint=endpoint_cls(api_key=args.api_key or None, options=model_options))

    config = LocalAgentConfig(**cfg_kwargs)

    def append_log(entry: str) -> None:
        try:
            with log_path.open("a", encoding="utf-8") as f:
                f.write(entry)
        except OSError:
            pass

    async def chat_worker(agent: Any) -> None:
        while not stop_event.is_set():
            source, text = await prompt_queue.get()
            if source == "user":
                repeat_streak["name"] = ""
                repeat_streak["n"] = 0
                repeat_streak["chat_exempt"] = 0
            if overheard_chats:
                notes = "\n".join(f"- {item}" for item in overheard_chats)
                overheard_chats.clear()
                text = f"{text}\n\n（期间公屏旁听，供了解队友动态；无需逐条回复，有需要或想接梗时可顺口搭一句：\n{notes}）"
            state["busy"] = True
            state["last_active"] = time.monotonic()
            ts = time.strftime("%Y-%m-%d %H:%M:%S")
            print(f"\n[{ts[11:]}] >>> ({source}) {text.splitlines()[0][:100]}", flush=True)
            append_log(f"\n## [{ts}] ({source})\n\n{text}\n\n### Agent\n\n")
            reply_chunks: list[str] = []
            try:
                response = await agent.chat(text)
                async for chunk in response.chunks:
                    if isinstance(chunk, types.Text):
                        reply_chunks.append(chunk.text)
                        sys.stdout.write(chunk.text)
                        sys.stdout.flush()
                    elif isinstance(chunk, types.ToolCall):
                        tool_ts = time.strftime("%H:%M:%S")
                        arg_preview = json.dumps(chunk.args or {}, ensure_ascii=False)
                        if len(arg_preview) > 120:
                            arg_preview = arg_preview[:120] + "..."
                        line = f"\n  [{tool_ts}] [工具] {chunk.name}({arg_preview})\n"
                        sys.stdout.write(line)
                        sys.stdout.flush()
                        append_log(f"- `[{tool_ts}]` `[工具]` `{chunk.name}({arg_preview})`\n")
                print("\n", flush=True)
                if reply_chunks:
                    append_log("\n" + "".join(reply_chunks) + "\n")
            except types.AntigravityCancelledError:
                print(f"\n[{ts[11:]}] [已打断当前回合，准备处理新指令]\n", flush=True)
                append_log("".join(reply_chunks) + "\n> [本回合被终端输入打断]\n")
            except Exception as exc:
                print(f"\n[{ts[11:]}] [Agent 错误] {exc}\n", file=sys.stderr, flush=True)
                append_log(f"> [错误] {exc}\n")
            finally:
                state["busy"] = False
                state["last_active"] = time.monotonic()
                prompt_queue.task_done()

    async def heartbeat_loop() -> None:
        if args.heartbeat <= 0:
            return
        while not stop_event.is_set():
            await asyncio.sleep(min(30, args.heartbeat))
            if state["busy"] or not prompt_queue.empty():
                continue
            idle_for = time.monotonic() - state["last_active"]
            if idle_for >= args.heartbeat:
                hb_msg = (
                    f"[定时心跳] 读工作区 `{checklist_name}`，按手册第 0 节规则执行："
                    "若玩家曾让你暂停或等待，则简短确认继续待命，不要违背玩家指令；"
                    "否则有进行中任务就 tb_wait 等它，没有就取顺位最小的待办立刻开干，"
                    "干完同一回合内接着取下一个；清单空就 tb_situation 自己选一个加进清单。"
                )
                await prompt_queue.put(("heartbeat", hb_msg))

    async def stdin_loop(agent: Any) -> None:
        if not sys.stdin:
            return
        while not stop_event.is_set():
            line = await asyncio.to_thread(sys.stdin.readline)
            if not line:
                break
            text = line.strip()
            if not text:
                continue
            if text.lower() in {"exit", "quit"}:
                if state["busy"]:
                    try:
                        await agent.conversation.cancel()
                    except Exception:
                        pass
                stop_event.set()
                break
            await prompt_queue.put(("user", text))
            if state["busy"]:
                print("[终端已收到] 正在打断当前回合，立即转交 Agent...", flush=True)
                try:
                    await agent.conversation.cancel()
                except Exception as exc:
                    print(f"[终端打断提示] cancel 返回: {exc}", file=sys.stderr, flush=True)

    compact_desc = f"{args.compact_tokens}" if args.compact_tokens > 0 else "SDK默认"
    print(
        f"[AiTerra SDK] 启动中... 端口={base}，清单={checklist_name}，日记={diary_name}，"
        f"会话={session_id}，存档目录={save_dir}，心跳={args.heartbeat}s，"
        f"压缩阈值={compact_desc}，点名路由={'开' if args.mention_routing else '关'}",
        flush=True,
    )
    print("[AiTerra SDK] 提示：随时可在终端直接输入指令回车发送，输入 exit 退出。", flush=True)

    try:
        async with Agent(config) as agent:
            if not args.no_init:
                initial = args.initial_prompt or (
                    f"先调用 tb_connect 确认连接，再调用 tb_loadout 盘点状态，然后读取 `{checklist_name}` 与 `{diary_name}`，按第 0 节规则开始自主游玩。"
                )
                await prompt_queue.put(("init", initial))

            tasks = [
                asyncio.create_task(chat_worker(agent), name="chat_worker"),
                asyncio.create_task(heartbeat_loop(), name="heartbeat_loop"),
                asyncio.create_task(stdin_loop(agent), name="stdin_loop"),
            ]

            try:
                await stop_event.wait()
            except asyncio.CancelledError:
                pass
            finally:
                stop_event.set()
                for t in tasks:
                    t.cancel()
                await asyncio.gather(*tasks, return_exceptions=True)
    finally:
        bridge_server.close()
        await bridge_server.wait_closed()
        session_lock.release()


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Run AiTerra agent with Google Antigravity Python SDK.")
    p.add_argument("--port", type=int, default=None, help="AiTerra HTTP 端口（默认读 AITERRA_PORT 或 17878；只传 --name 时自动扫描匹配）")
    p.add_argument("--base", type=str, default=os.environ.get("AITERRA_BASE", ""), help="完整游戏 HTTP 地址，优先于 --port")
    p.add_argument("--name", type=str, default="", help="多 Agent 联机时的角色名（用于独立任务清单与默认会话 ID；只传 --port 时自动识别）")
    p.add_argument("--save-dir", type=str, default=str(DEFAULT_SAVE_DIR), help=f"会话历史持久化目录，默认 {DEFAULT_SAVE_DIR}")
    p.add_argument("--session", type=str, default="", help="会话 ID（默认 aiterra-<name> 或 aiterra-<port>，重启自动续接）")
    p.add_argument("--new-session", action="store_true", help="忽略旧会话，强制新开一个会话")
    p.add_argument("--compact-tokens", type=int, default=70000, help="自动上下文压缩 Token 阈值，默认 70000（设 0 表示用 SDK 默认值 256000）")
    p.add_argument("--api-key", type=str, default=os.environ.get("GEMINI_API_KEY", ""), help="Gemini/Vertex API Key（默认读 GEMINI_API_KEY）")
    p.add_argument("--api-base", type=str, default="", help="自定义 API 网关地址（Vertex 模式一般无需填写）")
    p.add_argument("--model", type=str, default="", help="模型名，例如 gemini-4-hydrogen")
    p.add_argument("--thinking", type=str, default="", choices=["", "minimal", "low", "medium", "high", "xhigh"], help="思考等级：minimal/low/medium/high/xhigh")
    p.add_argument("--vertex", action="store_true", help="启用 Vertex AI Express Mode")
    p.add_argument("--heartbeat", type=int, default=300, help="空闲心跳间隔（秒），0 表示关闭，默认 300")
    p.add_argument("--human-names", type=str, default=os.environ.get("TB_HUMAN_NAMES", ""), help="真人玩家名正则（透传给 MCP 供 Boss 战过滤聊天）")
    p.add_argument("--mention-routing", action="store_true", help="启用 @点名 路由与旁听暂存（需配合 --name 使用，默认关闭）")
    p.add_argument("--no-push", action="store_true", help="关闭 /events 主动推送，仅保留开局、终端输入和心跳")
    p.add_argument("--no-init", action="store_true", help="启动时不自动发送开局指令，等待你输入或游戏事件触发")
    p.add_argument("--persona", type=str, default="", help="额外角色性格/系统提示词文本（拼在手册最前）")
    p.add_argument("--persona-file", type=str, default="", help="额外角色性格/系统提示词文件路径（如 ./personas/xiaoman.md）")
    p.add_argument("--initial-prompt", type=str, default="", help="自定义开局首条指令")
    return p.parse_args()


if __name__ == "__main__":
    try:
        asyncio.run(run_agent(parse_args()))
    except KeyboardInterrupt:
        print("\n[AiTerra SDK] 已手动停止。")
    except Exception as exc:
        if "3221225786" in str(exc):
            print("\n[AiTerra SDK] 已手动停止（Ctrl+C）。")
        else:
            raise
