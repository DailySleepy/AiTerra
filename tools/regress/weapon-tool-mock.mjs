// 第 1 层离线自检：启动本地 Mock AiTerra HTTP 服务，验证 tb_weapon 工具与 weapon_advice_needed 事件格式化。
// 用法：node tools/regress/weapon-tool-mock.mjs
import http from 'node:http';
import path from 'node:path';
import { register } from 'node:module';
import { fileURLToPath, pathToFileURL } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const repoRoot = path.resolve(__dirname, '../..');
const mcpDir = path.join(repoRoot, 'integrations/ag-terrabind-mcp');
register(pathToFileURL(path.join(mcpDir, 'dsh-shim-loader.mjs')).href);

const state = {
  player: 'HydroNeko',
  cls: '',
  prefer: [],
  ban: [],
  only: 0,
  onlyName: '',
  events: [
    {
      seq: 1,
      ts: Date.now(),
      type: 'weapon_advice_needed',
      data: {
        weak: '发条式突击步枪',
        weak_dps: 42.5,
        strong: '蜂膝弓',
        strong_dps: 138.0,
        boss: true,
        humans: '小满',
      },
    },
  ],
};

const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://127.0.0.1');
  let raw = '';
  for await (const chunk of req) raw += chunk;
  const body = raw ? JSON.parse(raw) : {};
  const send = (obj, code = 200) => {
    res.writeHead(code, { 'content-type': 'application/json; charset=utf-8' });
    res.end(JSON.stringify(obj));
  };

  if (url.pathname === '/events') {
    const since = Number(url.searchParams.get('since') || 0);
    const list = state.events.filter((e) => e.seq > since);
    return send({ ok: true, boot_id: 'mockboot', seq: 1, next: 1, paused: false, events: list });
  }
  if (url.pathname === '/team') {
    return send({ ok: true, me: { name: state.player, feet: [100, 200] }, teammates: [] });
  }
  if (url.pathname === '/state') {
    return send({ ok: true, player: { name: state.player, feet: [100, 200], inventory_free: 20 } });
  }
  if (url.pathname === '/weapon_class') {
    if (body.class !== undefined) state.cls = body.class === '射手' ? 'ranged' : body.class;
    return send({
      ok: true,
      player: state.player,
      class: state.cls,
      class_zh: state.cls === 'ranged' ? '远程' : '未绑定',
      strict_class: Boolean(state.cls),
      downed_evil_boss: true,
      ask_human_advice: true,
      player_prefer: state.prefer,
      player_ban: state.ban,
      weapon_only: state.only,
      weapon_only_name: state.onlyName,
      dps: [],
    });
  }
  if (url.pathname === '/weapon_priority') {
    if (body.clear_prefs) { state.prefer = []; state.ban = []; }
    if (body.prefer) {
      state.ban = state.ban.filter((x) => x !== body.prefer);
      state.prefer = [body.prefer, ...state.prefer.filter((x) => x !== body.prefer)];
    }
    if (body.unprefer) state.prefer = state.prefer.filter((x) => x !== body.unprefer);
    if (body.ban) {
      state.prefer = state.prefer.filter((x) => x !== body.ban);
      if (!state.ban.includes(body.ban)) state.ban.push(body.ban);
    }
    if (body.unban) state.ban = state.ban.filter((x) => x !== body.unban);
    return send({
      ok: true,
      status: {
        ok: true,
        player: state.player,
        class: state.cls,
        class_zh: state.cls === 'ranged' ? '远程' : '未绑定',
        strict_class: Boolean(state.cls),
        downed_evil_boss: true,
        ask_human_advice: true,
        player_prefer: state.prefer,
        player_ban: state.ban,
        weapon_only: state.only,
        weapon_only_name: state.onlyName,
        last_pick: '蜂膝弓2.30',
        dps: [{ id: 2888, name: '蜂膝弓', scope: 'boss', dps: 138, seconds: 12.5, hits: 60, demoted: false }],
      },
      hotbar: ['0:蜂膝弓(第1)', '1:金弓(第5)'],
    });
  }
  if (url.pathname === '/weapon_only') {
    state.only = body.item ? 2888 : 0;
    state.onlyName = body.item ? String(body.item) : '';
    return send({ ok: true, item: state.only, name: state.onlyName, hotbar: '已经在快捷栏 0' });
  }
  return send({ ok: false, error: 'unknown_path:' + url.pathname }, 404);
});

await new Promise((r) => server.listen(0, '127.0.0.1', r));
const port = server.address().port;
process.env.AITERRA_BASE = `http://127.0.0.1:${port}`;
process.env.AITERRA_RELAY = '0';

const upstream = await import(pathToFileURL(path.join(repoRoot, 'integrations/dsh-terrabind-tools/lib/index.js')).href);
const tools = new Map();
const ctx = {
  inject(deps, cb) {
    if (Array.isArray(deps) && deps.includes('tools')) {
      cb({ tools: { register(d) { tools.set(d.name, d); }, guard() {} } });
    }
  },
  effect() {},
};
upstream.apply(ctx, { baseUrl: `http://127.0.0.1:${port}`, push: false });

let failed = 0;
const check = (name, ok, text = '') => {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name}${ok ? '' : ' | ' + String(text).slice(0, 220)}`);
};

try {
  const tbWeapon = tools.get('tb_weapon');
  check('tb_weapon registered', Boolean(tbWeapon));

  const call = async (args) => {
    const out = await tbWeapon.execute(args, {});
    return typeof out === 'string' ? out : (out && out.text) || JSON.stringify(out);
  };

  const r1 = await call({ action: 'set_class', class: '射手' });
  check('set_class binds ranged and shows strict', r1.includes('已绑定职业') && r1.includes('远程') && r1.includes('严格同职业'), r1);

  const r2 = await call({ action: 'ban', item: '金阔剑' });
  check('ban records banned weapon', r2.includes('已拉黑禁用武器：金阔剑') && r2.includes('真人禁用拉黑：金阔剑'), r2);

  const r3 = await call({ action: 'prefer', item: '蜂膝弓' });
  check('prefer records preferred weapon and shows real dps', r3.includes('已置顶真人推荐武器：蜂膝弓') && r3.includes('蜂膝弓[Boss]:138/s'), r3);

  const r4 = await call({ action: 'only', item: '蜂膝弓' });
  check('only locks weapon', r4.includes('已锁定只用武器：蜂膝弓'), r4);

  const r5 = await call({ action: 'unlock' });
  check('unlock restores rotation', r5.includes('已解除单武器锁定'), r5);

  const r6 = await call({ action: 'clear' });
  check('clear resets prefer and ban', r6.includes('已清空当前角色的推荐置顶与拉黑列表') && !r6.includes('真人禁用拉黑：'), r6);

  const rBad = await call({ action: 'ban' });
  check('ban without item returns helpful hint', rBad.includes('需要传 item'), rBad);

  // 验证 weapon_advice_needed 事件格式化（通过 tb_events）
  const tbEvents = tools.get('tb_events');
  const evText = await tbEvents.execute({}, {});
  const evStr = typeof evText === 'string' ? evText : (evText && evText.text) || JSON.stringify(evText);
  check('weapon_advice_needed formatted cleanly', evStr.includes('武器伤害求助') && evStr.includes('发条式突击步枪') && evStr.includes('蜂膝弓') || r1.includes('武器伤害求助'), evStr);
} finally {
  server.close();
}

console.log(failed === 0 ? 'ALL PASSED' : `FAILED: ${failed}`);
process.exit(failed === 0 ? 0 : 1);
