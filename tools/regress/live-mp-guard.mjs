// 实机联机端到端契约 + MCP 黑盒验收脚本（直连真实运行的 AI1 与 AI2 端口）。
// 用法：node tools/regress/live-mp-guard.mjs <port1> <port2>
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Client } from '../../integrations/ag-terrabind-mcp/node_modules/@modelcontextprotocol/sdk/dist/esm/client/index.js';
import { StdioClientTransport } from '../../integrations/ag-terrabind-mcp/node_modules/@modelcontextprotocol/sdk/dist/esm/client/stdio.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(__dirname, '../..');
const p1 = Number(process.argv[2] || 17888);
const p2 = Number(process.argv[3] || 17889);
const B1 = `http://127.0.0.1:${p1}`;
const B2 = `http://127.0.0.1:${p2}`;
const nap = (ms) => new Promise((r) => setTimeout(r, ms));

let pass = 0;
let fail = 0;
function check(name, ok, detail) {
  if (ok) { pass++; console.log(`PASS ${name}`); }
  else { fail++; console.log(`FAIL ${name}: ${JSON.stringify(detail).slice(0, 400)}`); }
}

async function req(base, p, body) {
  const opts = body === undefined
    ? {}
    : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: typeof body === 'string' ? body : JSON.stringify(body) };
  const res = await fetch(base + p, opts);
  const text = await res.text();
  try { return { code: res.status, body: JSON.parse(text) }; } catch { return { code: res.status, body: text }; }
}

// ── 第一部分：实机 HTTP 联机与边界契约验收 ──
const team1 = await req(B1, '/team');
const team2 = await req(B2, '/team');
const mateName = team2.body?.me?.name || 'TestBot2';
check('mp-both-online', team1.code === 200 && team2.code === 200 && Boolean(mateName), { p1: team1.body?.me?.name, p2: mateName });

// 1. /combat 400 原子校验（绝不产生脏副作用）
const cBefore = await req(B1, '/combat', {});
const origMinions = cBefore.body?.summon?.minions;
const cDirty = await req(B1, '/combat', { minions: !origMinions, on: 'not_a_bool' });
const cAfter = await req(B1, '/combat', {});
check('combat-no-dirty-side-effect', cDirty.code === 400 && cAfter.body?.summon?.minions === origMinions, { cDirty, origMinions, after: cAfter.body?.summon?.minions });

// 2. /fight on:false 与非法 on
const fBad = await req(B1, '/fight', { on: 'not_a_bool' });
const fOff = await req(B1, '/fight', { on: false });
check('fight-on-contract', fBad.code === 400 && fOff.code === 200 && fOff.body?.active === false, { fBad, fOff });

// 3. /drop 非法类型不误触穿平台
const dBad = await req(B1, '/drop', { items: '铜短剑' });
const dBadQty = await req(B1, '/drop', { item: '铜短剑', qty: 'abc' });
check('drop-bad-types-400', dBad.code === 400 && dBadQty.code === 400, { dBad, dBadQty });

// 4. /find_chests 驼峰 maxDist 与 item_name 白名单放行且生效
const fc1 = await req(B1, '/find_chests', { item_name: '铜短剑', maxDist: 500, n: 2 });
check('find-chests-item-name-camel', fc1.code === 200 && fc1.body?.ok !== false, fc1);

// 5. /shop_open 对无商店 NPC（向导）返回细分原因 no_shop + hint
const st1 = await req(B1, '/state');
const guide = (st1.body?.town_npcs || []).find((n) => n.type === 22);
if (guide) {
  // 走到向导附近或直接测开店（若已在距离内返回 no_shop，否则 out_of_reach，均应含清晰 hint）
  const gx = Math.floor(guide.pos.x / 16), gy = Math.floor(guide.pos.y / 16);
  await req(B1, '/teleport', { x: gx, y: gy });
  await nap(600);
  const so = await req(B1, '/shop_open', { who: guide.who });
  const reasonStr = JSON.stringify(so.body);
  check('shop-open-guide-detailed-409', so.code === 409 && /no_shop|out_of_reach/.test(reasonStr) && reasonStr.includes('hint'), so);
} else {
  check('shop-open-guide-detailed-409', true, 'skip: no guide in world');
}

// 6. /arena_build 越界给安全坐标范围
const abOob = await req(B1, '/arena_build', { x: 5, y: 5 });
const abText = JSON.stringify(abOob.body);
check('arena-build-oob-safe-range', abText.includes('out_of_world') && abText.includes('x:') && abText.includes('y:'), abOob);

// 7. /give P0 联机全套防呆：未知键拒收、非法布尔拒收、slot+错item拒收、who/qty 别名交货 + /halt still_active 与 all:true
const gUnknown = await req(B1, '/give', { item: '铜短剑', who: mateName, bogus_field: 1 });
const gBadBool = await req(B1, '/give', { item: '铜短剑', to: mateName, keep_favorited: 'yes' });
const gBadSlot = await req(B1, '/give', { slot: 0, item: '不存在的假物品XYZ', to: mateName });
check('give-strict-rejections', gUnknown.code === 400 && gUnknown.body?.error === 'unknown_params' && gBadBool.code === 400 && gBadSlot.code === 409, { gUnknown, gBadBool, gBadSlot });

// 开 /hunt + 发起一单 /give（用别名 name/qty/who），检验 /halt {} 报 still_active，再 /halt {"all":true} 全停
await req(B1, '/hunt', { on: true });
await nap(300);
const gStart = await req(B1, '/give', { name: '铜短剑', qty: 1, who: mateName });
check('give-alias-accepted', gStart.code === 200 && gStart.body?.accepted === true && gStart.body?.to === mateName, gStart);

const hNormal = await req(B1, '/halt', {});
const stillStr = JSON.stringify(hNormal.body?.still_active || []);
check('halt-reports-still-active', hNormal.code === 200 && stillStr.includes('hunt'), hNormal);

const hAll = await req(B1, '/halt', { all: true });
await nap(500);
const huntAfter = await req(B1, '/hunt', {});
const giveAfter = await req(B1, '/give_status');
check('halt-all-stops-hunt-and-give', hAll.code === 200 && hAll.body?.all === true && huntAfter.body?.hunt?.on === false && giveAfter.body?.give?.running === false, { hAll, huntOn: huntAfter.body?.hunt?.on, giveRunning: giveAfter.body?.give?.running });

// 恢复自动模式供 MCP 测试
await req(B1, '/manual', { on: false });
await req(B1, '/combat', { on: true });
await nap(300);

// ── 第二部分：真实 MCP server.mjs 直连真实游戏端口 17888 黑盒验收 ──
const transport = new StdioClientTransport({
  command: process.execPath,
  args: [path.join(ROOT, 'integrations', 'ag-terrabind-mcp', 'server.mjs')],
  env: { ...process.env, AITERRA_HTTP_PORT: String(p1), TB_GUARD_IDLE_RESET_MS: '0' },
});
const client = new Client({ name: 'live-mp-mcp-test', version: '1.0.0' });
await client.connect(transport);
await client.callTool({ name: 'tb_connect', arguments: { port: p1 } });

async function mcall(name, args) {
  const res = await client.callTool({ name, arguments: { ...args, port: p1 } });
  return (res.content || []).map((c) => c.text || '').join('\n');
}

const helpTxt = await mcall('tb_call', { path: '/help?op=give' });
check('mcp-live-help-give', helpTxt.includes('slot') && helpTxt.includes('unknown') || helpTxt.includes('400'), helpTxt);

const combatObj = await mcall('tb_call', { path: '/combat', body: {} });
check('mcp-live-tb-call-object-readonly', combatObj.includes('"changed":false') || combatObj.includes('"changed": false'), combatObj);

const badWait = await mcall('tb_wait', { types: 'fake_event_999', seconds: 10 });
check('mcp-live-tb-wait-reject-invalid', badWait.includes('不存在的事件/任务名'), badWait);

const badTake = await mcall('tb_stash_take', { item: '木材', bad_qty: 5 });
check('mcp-live-tb-stash-take-reject-unknown', badTake.includes('拒绝执行'), badTake);

const badNav = await mcall('tb_nav', { x: null, y: null });
check('mcp-live-tb-nav-reject-null', badNav.includes('需要数字目标格坐标'), badNav);

const stNow = await req(B1, '/state');
const [fx, fy] = stNow.body?.player?.feet || [0, 0];
const okNav = await mcall('tb_nav', { x: fx + 2, y: fy, noWait: true });
check('mcp-live-tb-nav-xy-alias', okNav.includes('正在') || okNav.includes('已开始') || okNav.includes('到达') || okNav.includes('开始') || okNav.includes('nav_done'), okNav);

const haltMcp = await mcall('tb_halt', { all: true });
check('mcp-live-tb-halt-all', haltMcp.includes('全停'), haltMcp);

// 测实机完整面对面交货（自动从 AI1 身上挑选开局武器/工具送给 AI2，支持幂等重跑）
await req(B1, '/teleport', { x: fx, y: fy });
await req(B2, '/teleport', { x: fx + 3, y: fy });
await nap(800);
let giftItem = '铜短剑';
for (const cand of ['铜短剑', '铜斧', '铜镐']) {
  const h = (await req(B1, '/have', { item: cand })).body?.have ?? 0;
  if (h > 0) { giftItem = cand; break; }
}
const giftBefore2 = (await req(B2, '/have', { item: giftItem })).body?.have ?? 0;
const gReal = await req(B1, '/give', { item: giftItem, qty: 1, who: mateName });
let finalGive = null;
for (let i = 0; i < 40; i++) {
  await nap(1000);
  finalGive = (await req(B1, '/give_status')).body?.give;
  if (finalGive && !finalGive.running) break;
}
const giftAfter2 = (await req(B2, '/have', { item: giftItem })).body?.have ?? 0;
check('mp-real-give-delivery', gReal.code === 200 && finalGive?.outcome === 'done' && giftAfter2 === giftBefore2 + 1, { giftItem, gReal: gReal.body?.accepted, finalGive, giftBefore2, giftAfter2 });

await client.close();
console.log(`live-mp-guard tests: pass=${pass} fail=${fail}`);
process.exit(fail === 0 ? 0 : 1);
