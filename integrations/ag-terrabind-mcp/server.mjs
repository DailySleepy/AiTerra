// Antigravity MCP Server adapter for AiTerra.
// Directly reuses ../dsh-terrabind-tools/lib/index.js (all 54 tb_* tools,
// event cursor/folding, compact outputs, tb_wait long-polling, repeat guard,
// and multiplayer scripts) over standard MCP stdio.

// Redirect console.log to stderr BEFORE loading anything so stdout stays pure JSON-RPC.
console.log = (...args) => console.error(...args);

import { register } from 'node:module';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { Server } from '@modelcontextprotocol/sdk/server/index.js';
import { StdioServerTransport } from '@modelcontextprotocol/sdk/server/stdio.js';
import {
  CallToolRequestSchema,
  ListToolsRequestSchema,
} from '@modelcontextprotocol/sdk/types.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
register(pathToFileURL(path.join(__dirname, 'dsh-shim-loader.mjs')).href);

// Import upstream dsh-terrabind-tools unchanged.
const upstreamUrl = pathToFileURL(
  path.resolve(__dirname, '../dsh-terrabind-tools/lib/index.js')
).href;
const upstream = await import(upstreamUrl);

// Collect registered tools and guards via a minimal Cordis-like ctx shim.
const registeredTools = new Map();
const guards = [];
const cleanups = [];

const toolService = {
  register(def) {
    if (!def || !def.name) return;
    registeredTools.set(def.name, def);
  },
  guard(fn) {
    if (typeof fn === 'function') guards.push(fn);
  },
};

// Optional loopback bridge to host runner (e.g. run_sdk_agent.py) so upstream
// pusher() can run natively with a single shared event cursor and full event folding.
const BRIDGE_URL = (process.env.AG_BRIDGE_URL || '').trim().replace(/\/+$/, '');
const BRIDGE_TOKEN = (process.env.AG_BRIDGE_TOKEN || '').trim();
const BRIDGE_PUSH = BRIDGE_URL && process.env.AG_BRIDGE_PUSH !== '0';

const bridgeController = BRIDGE_URL
  ? {
      supportsMeta: true,
      async list(_opts, signal) {
        const headers = BRIDGE_TOKEN ? { authorization: `Bearer ${BRIDGE_TOKEN}` } : {};
        const res = await fetch(`${BRIDGE_URL}/status`, { headers, signal });
        if (!res.ok) throw new Error(`bridge /status HTTP ${res.status}`);
        const data = await res.json();
        return {
          items: [{ sessionId: 'antigravity-default', running: Boolean(data && data.running) }],
        };
      },
      async prompt(payload, signal) {
        const headers = {
          'content-type': 'application/json',
          ...(BRIDGE_TOKEN ? { authorization: `Bearer ${BRIDGE_TOKEN}` } : {}),
        };
        const text = (payload.content || []).map((c) => (c && c.text) || '').join('\n');
        const res = await fetch(`${BRIDGE_URL}/prompt`, {
          method: 'POST',
          headers,
          body: JSON.stringify({
            text,
            mode: payload.mode || 'queue',
            events: Array.isArray(payload._events) ? payload._events : [],
          }),
          signal,
        });
        if (!res.ok) throw new Error(`bridge /prompt HTTP ${res.status}`);
        return res.json().catch(() => ({ ok: true }));
      },
    }
  : null;

const ctx = {
  inject(deps, cb) {
    if (!Array.isArray(deps)) return;
    if (deps.includes('tools')) {
      cb({ tools: toolService });
    }
    if (deps.includes('sessionController') && bridgeController) {
      cb({ sessionController: bridgeController });
    }
    // agents / systemPrompt are DSH-only; skip cleanly.
  },
  effect(fn) {
    try {
      const dispose = fn();
      if (typeof dispose === 'function') cleanups.push(dispose);
    } catch {}
  },
};

// Initialize upstream plugin (manual: false because Antigravity loads MANUAL via Skill/SDK).
const isBridge = Boolean(bridgeController);
upstream.apply(ctx, {
  manual: false,
  push: Boolean(BRIDGE_PUSH),
  defaultSessionId: isBridge ? 'antigravity-default' : undefined,
  maxWaitSec: Number(process.env.AITERRA_MAX_WAIT_SEC) || (isBridge ? 300 : 150),
  supportsPush: Boolean(BRIDGE_PUSH),
  supportsInboxInterrupt: isBridge,
});

// Convert DSH parameter map (which puts `required: true` inside property schemas)
// into standard JSON Schema for MCP inputSchema.
function toJsonSchema(params) {
  const properties = {};
  const required = [];
  if (params && typeof params === 'object') {
    for (const [key, rawSchema] of Object.entries(params)) {
      if (!rawSchema || typeof rawSchema !== 'object') continue;
      const copy = { ...rawSchema };
      if (copy.required === true) {
        required.push(key);
      }
      delete copy.required;
      properties[key] = copy;
    }
  }
  const schema = {
    type: 'object',
    properties,
    additionalProperties: true,
  };
  if (required.length > 0) schema.required = required;
  return schema;
}

function renderResult(toolDef, args, out) {
  if (out == null) return [{ type: 'text', text: '' }];
  if (typeof out === 'string') return [{ type: 'text', text: out }];
  if (toolDef.output && typeof toolDef.output.render === 'function') {
    try {
      const rendered = toolDef.output.render(args, out);
      if (Array.isArray(rendered)) return rendered;
    } catch {}
  }
  if (typeof out.text === 'string') return [{ type: 'text', text: out.text }];
  return [{ type: 'text', text: JSON.stringify(out) }];
}

const server = new Server(
  { name: 'aiterra-terrabind', version: '0.1.0' },
  { capabilities: { tools: {} } }
);

server.setRequestHandler(ListToolsRequestSchema, async () => {
  const tools = [];
  for (const def of registeredTools.values()) {
    tools.push({
      name: def.name,
      description: def.description || '',
      inputSchema: toJsonSchema(def.parameters),
    });
  }
  return { tools };
});

// Time-decay reset for repeatGuard in MCP-only hosts (Antigravity APP):
// MCP servers cannot observe builtin file/chat turns, so a gap >= 20s since the
// previous tb_* call finished resets the consecutive read-only/wait streak.
// Caller routing lives in upstream lib/index.js (shared across DSH / AG APP / SDK).
const GUARD_IDLE_RESET_MS = Number(process.env.TB_GUARD_IDLE_RESET_MS) || 20000;
const CALLER_META_KEY = 'antigravity.google/conversation_id';

const lastToolFinishedAt = new Map();

function extractCallerId(request, extra) {
  const raw = (request && request.params && request.params._meta && request.params._meta[CALLER_META_KEY])
    || (extra && extra._meta && extra._meta[CALLER_META_KEY]);
  return typeof raw === 'string' && raw.trim() ? raw.trim() : '';
}

server.setRequestHandler(CallToolRequestSchema, async (request, extra) => {
  const { name, arguments: rawArgs } = request.params;
  const def = registeredTools.get(name);
  if (!def) {
    return {
      isError: true,
      content: [{ type: 'text', text: `未知工具: ${name}` }],
    };
  }

  const raw = rawArgs && typeof rawArgs === 'object' ? rawArgs : {};
  const callerId = extractCallerId(request, extra);
  const route = typeof upstream.resolveCallClient === 'function'
    ? upstream.resolveCallClient(name, raw, callerId)
    : {
        targetBase: upstream.getCurrentBase ? upstream.getCurrentBase() : '',
        explicitBase: null,
        sessionId: callerId,
        cleanArgs: raw,
        error: null,
      };

  if (route.error) {
    console.error(`[route] REJECT tool=${name} caller=${callerId ? callerId.slice(0, 8) : '-'} reason=guard`);
    return {
      isError: true,
      content: [{ type: 'text', text: route.error }],
    };
  }

  const targetBase = route.targetBase;
  if (upstream.isMultiMode && upstream.isMultiMode()) {
    console.error(`[route] tool=${name} caller=${callerId ? callerId.slice(0, 8) : '-'} explicit=${route.explicitBase || '-'} target=${targetBase}`);
  }

  const agentKey = callerId || (targetBase ? `client:${targetBase}` : 'antigravity-default');

  const runInContext = (fn) => (
    targetBase && typeof upstream.runWithClient === 'function'
      ? upstream.runWithClient(targetBase, fn)
      : fn()
  );

  return runInContext(async () => {
    const execCtx = {
      name,
      agent: { id: agentKey },
      sessionId: callerId,
      signal: extra && extra.signal,
    };

    const lastDone = lastToolFinishedAt.get(agentKey) || 0;
    if (lastDone > 0 && GUARD_IDLE_RESET_MS > 0 && Date.now() - lastDone >= GUARD_IDLE_RESET_MS) {
      for (const guard of guards) {
        try { guard({ name: '__idle_reset__', agent: execCtx.agent }); } catch {}
      }
    }

    for (const guard of guards) {
      const blocked = guard(execCtx);
      if (typeof blocked === 'string' && blocked) {
        lastToolFinishedAt.set(agentKey, Date.now());
        return {
          content: [{ type: 'text', text: blocked }],
        };
      }
    }

    try {
      const args = route.cleanArgs;
      const out = await def.execute(args, execCtx);
      const content = renderResult(def, args, out);
      return { content };
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      return {
        isError: true,
        content: [{ type: 'text', text: `${name} 执行失败: ${msg}` }],
      };
    } finally {
      lastToolFinishedAt.set(agentKey, Date.now());
    }
  });
});

const cleanup = () => {
  for (const fn of cleanups) {
    try { fn(); } catch {}
  }
};
process.on('SIGINT', () => { cleanup(); process.exit(0); });
process.on('SIGTERM', () => { cleanup(); process.exit(0); });

const transport = new StdioServerTransport();
await server.connect(transport);
console.error(`[ag-terrabind-mcp] ready, registered ${registeredTools.size} tools`);
