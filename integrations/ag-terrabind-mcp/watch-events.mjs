#!/usr/bin/env node
// Idle event sentinel for Antigravity APP.
// Run this as a background command when the agent is about to go completely idle.
// Reuses upstream dsh-terrabind-tools WAKE_ALWAYS (34+ event types) and fmtEvents
// folding so event coverage and formatting stay 100% aligned with DSH.

import { register } from 'node:module';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
register(pathToFileURL(path.join(__dirname, 'dsh-shim-loader.mjs')).href);

const upstreamUrl = pathToFileURL(
  path.resolve(__dirname, '../dsh-terrabind-tools/lib/index.js')
).href;
const upstream = await import(upstreamUrl);

const DEFAULT_TYPES = new Set([
  ...(upstream.WAKE_ALWAYS || []),
  'task_done',
  'nav_done',
  'game_resumed',
]);
const RESUME_WAKE_MS = upstream.RESUME_WAKE_MS || 60000;
const SCAN_PORTS = [17878, 17879, 17880, 17881, 17882, 17883, 17884, 17885];

function parseArgs(argv) {
  const opts = {
    base: (process.env.AITERRA_BASE || '').trim(),
    port: null,
    name: '',
    types: new Set(DEFAULT_TYPES),
    maxSeconds: 1800,
    humanNames: '',
  };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--port' && argv[i + 1]) opts.port = Number(argv[++i]);
    else if (a === '--base' && argv[i + 1]) opts.base = argv[++i];
    else if (a === '--name' && argv[i + 1]) opts.name = argv[++i].trim();
    else if (a === '--types' && argv[i + 1]) {
      opts.types = new Set(argv[++i].split(',').map((s) => s.trim()).filter(Boolean));
    } else if (a === '--max-seconds' && argv[i + 1]) {
      opts.maxSeconds = Math.max(10, Number(argv[++i]) || 1800);
    } else if (a === '--human-names' && argv[i + 1]) {
      opts.humanNames = argv[++i];
    }
  }
  return opts;
}

async function resolveBase(opts) {
  if (opts.base) return opts.base.replace(/\/+$/, '');
  if (Number.isInteger(opts.port) && opts.port > 0) return `http://127.0.0.1:${opts.port}`;
  if (opts.name) {
    for (const p of SCAN_PORTS) {
      try {
        const res = await fetch(`http://127.0.0.1:${p}/team`, { signal: AbortSignal.timeout(800) });
        if (!res.ok) continue;
        const data = await res.json();
        const meName = String((data && data.me && data.me.name) || '').trim();
        if (meName && meName.toLowerCase() === opts.name.toLowerCase()) {
          return `http://127.0.0.1:${p}`;
        }
      } catch {}
    }
  }
  const envPort = Number(process.env.AITERRA_PORT) || 17878;
  return `http://127.0.0.1:${envPort}`;
}

async function fetchEvents(base, { since = null, timeoutMs = 0, limit = 100 } = {}) {
  const q = new URLSearchParams();
  if (since !== null && since !== undefined) q.set('since', String(since));
  if (timeoutMs > 0) q.set('timeout_ms', String(Math.min(timeoutMs, 25000)));
  q.set('limit', String(limit));
  const res = await fetch(`${base}/events?${q}`, {
    signal: AbortSignal.timeout((timeoutMs > 0 ? Math.min(timeoutMs, 25000) : 0) + 8000),
  });
  if (!res.ok) throw new Error(`HTTP ${res.status}: ${(await res.text()).slice(0, 160)}`);
  return res.json();
}

async function main() {
  const opts = parseArgs(process.argv.slice(2));
  const base = await resolveBase(opts);
  const humanRe = opts.humanNames ? new RegExp(opts.humanNames) : null;
  const deadline = Date.now() + opts.maxSeconds * 1000;

  let cursor = null;
  let bootId = null;
  try {
    const init = await fetchEvents(base, { limit: 1 });
    cursor = init.now_seq ?? 0;
    bootId = typeof init.boot_id === 'string' && init.boot_id ? init.boot_id : null;
  } catch (err) {
    console.log(`[watch-events] 无法连接游戏接口 (${base}): ${err.message}`);
    process.exit(1);
  }

  let failStreak = 0;
  const overheard = [];
  const isPassive = typeof upstream.isPassiveChat === 'function'
    ? (e) => upstream.isPassiveChat(e, { myName: opts.name })
    : (typeof upstream.isOtherMentionChat === 'function'
      ? (e) => upstream.isOtherMentionChat(e, { myName: opts.name })
      : () => false);

  while (Date.now() < deadline) {
    const remain = deadline - Date.now();
    const waitMs = Math.min(25000, Math.max(1000, remain));
    try {
      const r = await fetchEvents(base, { since: cursor, timeoutMs: waitMs, limit: 100 });
      failStreak = 0;
      const newBoot = typeof r.boot_id === 'string' && r.boot_id ? r.boot_id : null;
      const restarted = Boolean(newBoot && bootId && newBoot !== bootId)
        || (typeof r.now_seq === 'number' && r.now_seq < cursor);
      if (newBoot) bootId = newBoot;
      if (restarted) {
        cursor = r.now_seq ?? 0;
        overheard.length = 0;
        console.error(`[watch-events] 检测到游戏进程重启，已重置事件游标到 ${cursor}`);
        continue;
      }
      const list = Array.isArray(r.events) ? r.events : [];
      if (typeof r.now_seq === 'number' && r.now_seq > cursor) cursor = r.now_seq;
      for (const e of list) {
        if (typeof e.seq === 'number' && e.seq > cursor) cursor = e.seq;
      }

      const hits = [];
      for (const e of list) {
        if (!opts.types.has(e.type)) continue;
        if (e.type === 'game_resumed') {
          if (((e.data && e.data.paused_ms) || 0) >= RESUME_WAKE_MS) hits.push(e);
          continue;
        }
        if (e.type === 'player_chat') {
          if (isPassive(e)) {
            const d = e.data || {};
            const t = e.t ? new Date(e.t).toTimeString().slice(0, 8) : '';
            overheard.push(`· ${t} 队友「${d.from || '?'}」：${String(d.text || '').slice(0, 240)}`);
            if (overheard.length > 15) overheard.splice(0, overheard.length - 15);
            continue;
          }
          if (humanRe && !humanRe.test(String((e.data && e.data.from) || ''))) continue;
        }
        hits.push(e);
      }

      if (hits.length > 0) {
        console.log(`[AiTerra 事件哨兵触发] (${base}) 收到 ${hits.length} 条重要事件：`);
        const formatted = typeof upstream.fmtEvents === 'function' ? upstream.fmtEvents(hits) : '';
        if (formatted) console.log(formatted);
        else for (const h of hits) console.log(JSON.stringify(h));
        if (overheard.length > 0) {
          console.log('\n期间公屏旁听（@了别人，供了解队友动态；无需逐条回复）：');
          for (const line of overheard) console.log(line);
        }
        process.exit(0);
      }
    } catch (err) {
      failStreak++;
      if (failStreak >= 3) {
        console.log(`[watch-events] 连续 ${failStreak} 次请求失败 (${base}): ${err.message}`);
        process.exit(1);
      }
      await new Promise((r) => setTimeout(r, 2000));
    }
  }

  console.log(`[watch-events] 已监听 ${opts.maxSeconds} 秒，未收到目标事件，自动结束。`);
  process.exit(0);
}

main();
