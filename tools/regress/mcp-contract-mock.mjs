// MCP 全链路离线契约测试：严格对齐真实 C# 回包结构（/shop_state 无 internal、/item_info 返回 type）。
// 用法：node tools/regress/mcp-contract-mock.mjs
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { Client } from '../../integrations/ag-terrabind-mcp/node_modules/@modelcontextprotocol/sdk/dist/esm/client/index.js';
import { StdioClientTransport } from '../../integrations/ag-terrabind-mcp/node_modules/@modelcontextprotocol/sdk/dist/esm/client/stdio.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const ROOT = path.resolve(__dirname, '../..');

const recorded = [];
let seq = 10;
let queuedEvents = [];
let shopOpenFail = null;
let shopOpenFailCount = 0;
let shopBuyReply = null;
// 严格对齐 Actions/NpcInteraction.cs 真实回包字段（无 internal 字段）
let mockOffers = [
  { type: 28, name: '弱效治疗药水', stack: 1, price: 300, price_text: '3银' },
  { type: 188, name: '治疗药水', stack: 1, price: 1000, price_text: '10银' },
  { type: 499, name: '强效治疗药水', stack: 1, price: 5000, price_text: '50银' },
  { type: 965, name: '绳', stack: 1, price: 10, price_text: '10铜' },
];
let shopOpen = false;
let catchReason = '';
let mockTeamDoing = 'Boss 克苏鲁之眼 在场';
let mockLunarTowers = { apocalypse: false, towers: [] };

const mockServer = http.createServer((req, res) => {
  let raw = '';
  req.on('data', (c) => { raw += c; });
  req.on('end', () => {
    const u = new URL(req.url, 'http://127.0.0.1');
    const p = u.pathname;
    let body = {};
    try { body = raw ? JSON.parse(raw) : {}; } catch {}
    recorded.push({ path: p, body, query: Object.fromEntries(u.searchParams.entries()) });

    const send = (code, obj) => {
      res.writeHead(code, { 'content-type': 'application/json; charset=utf-8' });
      res.end(JSON.stringify(obj));
    };

    if (p === '/health') return send(200, { ok: true });
    if (p === '/state') {
      return send(200, {
        player: { pos: { x: 1600, y: 800 }, feet: [100, 50], hp: 400, max_hp: 400, on_ground: true },
        town_npcs: [
          { who: 1, type: 17, name: '商人', display_name: '商人', pos: { x: 1616, y: 800 } },
          { who: 2, type: 999, name: '模组商人', display_name: '模组商人', pos: { x: 1616, y: 800 } },
        ],
      });
    }
    if (p === '/team') return send(200, { me: { name: 'HydroNeko', doing: mockTeamDoing }, mates: [] });
    if (p === '/lunar_towers') return send(200, mockLunarTowers);
    if (p === '/events') {
      const since = u.searchParams.get('since');
      if (since == null) return send(200, { ok: true, now_seq: seq, next: seq, count: 0, paused: false, events: [] });
      const batch = queuedEvents.splice(0, queuedEvents.length);
      if (batch.length > 0) seq = batch[batch.length - 1].seq;
      return send(200, { ok: true, now_seq: seq, next: seq, count: batch.length, paused: false, events: batch, highlights: [] });
    }
    if (p === '/nav_recede') return send(200, { ok: true });
    if (p === '/nav_recede_done') return send(200, { done: true, outcome: 'arrived', reason: '' });
    if (p === '/arena_build_status') return send(200, { done: true, running: false, outcome: 'done', reason: 'finished_old' });
    if (p === '/shop_open') {
      if (shopOpenFailCount > 0) {
        shopOpenFailCount--;
        return send(409, shopOpenFail || { error: 'shop_open_failed', detail: { reason: 'out_of_range' } });
      }
      if (shopOpenFailCount === 0 && shopOpenFail) return send(409, shopOpenFail);
      shopOpen = true;
      return send(200, { ok: true, accepted: true });
    }
    if (p === '/shop_state') return send(200, { open: shopOpen, state: 'ok', items: mockOffers });
    if (p === '/shop_buy') {
      if (shopBuyReply) return send(200, shopBuyReply);
      return send(200, { ok: true, accepted: true, bought: body.amount || 1, stored: body.amount || 1 });
    }
    if (p === '/shop_settle') return send(200, { ok: true });
    if (p === '/shop_close') { shopOpen = false; return send(200, { ok: true }); }
    // 严格对齐 RoutesD.cs 真实 /item_info 回包：字段是 type（不是 id）
    if (p === '/item_info') {
      if (body.item === 'HealingPotion') return send(200, { type: 188, name: '治疗药水' });
      if (body.item === '绳索') return send(200, { type: 965, name: '绳' });
      return send(404, { error: 'unknown_item' });
    }
    if (p === '/stash_take' || p === '/stash') return send(200, { ok: true, started: true });
    if (p === '/stash_status') return send(200, { done: true, outcome: 'done', moved: { 铁锭: 5 }, chests: 1, free: 20 });
    if (p === '/harvest_status') return send(200, { done: false, running: true, outcome: 'running', reason: '' });
    if (p === '/chop') return send(200, { ok: true, accepted: true });
    if (p === '/home_stash') return send(200, { ok: true, accepted: true });
    if (p === '/home_stash_status') return send(200, { done: true, outcome: 'done', stash_rounds: 1, from_pet: 0 });
    if (p === '/craft') return send(200, { ok: true, crafted: body.amount || 1, item: body.item_name });
    if (p === '/catch_bait') return send(200, { ok: true });
    if (p === '/catch_bait_status') return send(200, { done: !catchReason, outcome: catchReason ? 'failed' : 'done', reason: catchReason, caught: 1, bait: 5 });
    if (p === '/halt') {
      return send(200, {
        ok: true,
        manual: true,
        combat_paused: true,
        all: !!body.all,
        still_active: body.all ? [] : ['hunt(狩猎开启中,用 /hunt {"on":false} 或 /halt {"all":true} 停止)'],
      });
    }
    if (p === '/manual') return send(200, { ok: true, manual: !!body.on, changed: true });
    if (p === '/give') return send(200, { accepted: true, to: body.to || 'ChonkyWhale' });
    return send(200, { ok: true, echoed_path: p, echoed_body: body });
  });
});

await new Promise((r) => mockServer.listen(0, '127.0.0.1', r));
const port = mockServer.address().port;

const transport = new StdioClientTransport({
  command: process.execPath,
  args: [path.join(ROOT, 'integrations', 'ag-terrabind-mcp', 'server.mjs')],
  env: {
    ...process.env,
    AITERRA_HTTP_PORT: String(port),
    TB_GUARD_IDLE_RESET_MS: '0',
  },
});

const client = new Client({ name: 'contract-test', version: '1.0.0' });
await client.connect(transport);
await client.callTool({ name: 'tb_connect', arguments: { port } });

let pass = 0;
let fail = 0;
async function test(name, fn) {
  recorded.length = 0;
  try {
    await fn();
    pass++;
    console.log(`PASS ${name}`);
  } catch (e) {
    fail++;
    console.log(`FAIL ${name}: ${e.message}`);
  }
}
function assert(cond, msg) { if (!cond) throw new Error(msg); }
async function call(name, args) {
  const res = await client.callTool({ name, arguments: { ...args, port } });
  return (res.content || []).map((c) => c.text || '').join('\n');
}

// 1. tools/list
await test('MCP tools/list exposes all key tools cleanly', async () => {
  const { tools } = await client.listTools();
  const names = new Set(tools.map((t) => t.name));
  for (const k of ['tb_call', 'tb_buy', 'tb_stash', 'tb_stash_take', 'tb_nav', 'tb_wait', 'tb_halt', 'tb_catch_bait', 'tb_craft']) {
    assert(names.has(k), `missing tool ${k}`);
  }
});

// 2. tb_call object/string/whitespace/uppercase nav
await test('tb_call accepts object, string, whitespace body, and case-insensitive /NAV guard', async () => {
  const t1 = await call('tb_call', { path: '/give', body: { item: '木材', count: 5, to: 'A' } });
  assert(recorded.some((r) => r.path === '/give' && r.body.item === '木材' && r.body.count === 5), `object body failed: ${t1}`);

  recorded.length = 0;
  await call('tb_call', { path: '/give', body: '{"item":"石块","count":3}' });
  assert(recorded.some((r) => r.path === '/give' && r.body.item === '石块' && r.body.count === 3), 'string body failed');

  recorded.length = 0;
  await call('tb_call', { path: '/health', body: '   ' });
  assert(recorded.some((r) => r.path === '/health'), 'whitespace body failed');

  const t3 = await call('tb_call', { path: '/NAV', body: { x: 1, y: 2 } });
  assert(t3.includes('没有 /NAV 这个接口'), `nav hint missing: ${t3}`);
});

// 3. tb_nav accepts x/y and rejects null/empty/boolean (no (0,0) coercion)
await test('tb_nav accepts x/y aliases and rejects null/empty/boolean coordinates', async () => {
  const bad1 = await call('tb_nav', { gx: null, gy: null });
  assert(bad1.includes('需要数字目标格坐标') && !recorded.some((r) => r.path === '/nav_recede'), `null coords not rejected: ${bad1}`);
  const bad2 = await call('tb_nav', { x: '', y: false });
  assert(bad2.includes('需要数字目标格坐标') && !recorded.some((r) => r.path === '/nav_recede'), `empty/bool coords not rejected: ${bad2}`);

  await call('tb_nav', { x: 234, y: 567, noWait: true });
  const req = recorded.find((r) => r.path === '/nav_recede');
  assert(req && req.body.gx === 234 && req.body.gy === 567, `nav_recede body=${JSON.stringify(req)}`);
});

// 4. tb_stash_take case-insensitive pick + rejects empty/bool qty + strips noWait + rejects unknown keys
await test('tb_stash_take handles Qty/itemName/no_wait, rejects empty/bool count and unknown keys', async () => {
  const bad1 = await call('tb_stash_take', { item: '铁锭', unknown_foo: 1 });
  assert(bad1.includes('拒绝执行') && !recorded.some((r) => r.path === '/stash_take'), `unknown key not rejected: ${bad1}`);

  const bad2 = await call('tb_stash_take', { name: '铁锭', qty: '' });
  assert(bad2.includes('参数错误') && !recorded.some((r) => r.path === '/stash_take'), `empty qty must not become 0: ${bad2}`);

  const bad3 = await call('tb_stash_take', { name: '铁锭', qty: false });
  assert(bad3.includes('参数错误') && !recorded.some((r) => r.path === '/stash_take'), `bool qty must not become 0: ${bad3}`);

  const ok = await call('tb_stash_take', { itemName: '铁锭', Qty: 7, no_wait: true });
  const req = recorded.find((r) => r.path === '/stash_take');
  assert(req && req.body.name === '铁锭' && req.body.count === 7 && !('noWait' in req.body) && !('no_wait' in req.body), `bad forwarded body: ${JSON.stringify(req)} text=${ok}`);
});

// 5. tb_stash array keep/only
await test('tb_stash accepts array keep and only', async () => {
  await call('tb_stash', { keep: ['铁锭', '凝胶'], only: ['木材'], here: true, noWait: true });
  const req = recorded.find((r) => r.path === '/stash');
  assert(req && req.body.keep === '铁锭,凝胶' && req.body.only === '木材' && !('here' in req.body) && !('noWait' in req.body), `bad stash body: ${JSON.stringify(req)}`);
});

// 6. tb_buy exact match, numeric ID, real /item_info {type} resolution, ambiguous rejection, HTTP 200 ok:false handling, bad amount/npc
await test('tb_buy exact matches 治疗药水 and resolves English/legacy alias via real /item_info {type}', async () => {
  await call('tb_buy', { npc: '商人', item: '治疗药水', qty: 3 });
  assert(recorded.some((r) => r.path === '/shop_buy' && r.body.item === 188 && r.body.amount === 3), 'exact match failed');

  recorded.length = 0;
  await call('tb_buy', { npc: '商人', item: '188', amount: 2 });
  assert(recorded.some((r) => r.path === '/shop_buy' && r.body.item === 188 && r.body.amount === 2), 'numeric id failed');

  recorded.length = 0;
  await call('tb_buy', { npc: '商人', item: 'HealingPotion', count: 4 });
  assert(recorded.some((r) => r.path === '/shop_buy' && r.body.item === 188 && r.body.amount === 4), 'HealingPotion via /item_info {type} failed');

  recorded.length = 0;
  await call('tb_buy', { npc: '商人', item: '绳索', count: 10 });
  assert(recorded.some((r) => r.path === '/shop_buy' && r.body.item === 965 && r.body.amount === 10), 'legacy alias 绳索 via /item_info {type} failed');
});

await test('tb_buy rejects ambiguous substring, invalid amount, empty npc, and detects HTTP 200 payment_failed', async () => {
  const amb = await call('tb_buy', { npc: '商人', item: '药水' });
  assert(amb.includes('命中多个在售商品') && !recorded.some((r) => r.path === '/shop_buy') && !shopOpen, `expected ambiguity rejection & closed shop: ${amb}`);

  recorded.length = 0;
  const badAmt = await call('tb_buy', { npc: '商人', item: '治疗药水', qty: 'abc' });
  assert(badAmt.includes('正整数') && !recorded.some((r) => r.path === '/shop_open'), `bad qty not rejected: ${badAmt}`);

  const badNpc = await call('tb_buy', { npc: '   ', item: '治疗药水' });
  assert(badNpc.includes('缺少 NPC'), `empty npc not rejected: ${badNpc}`);

  shopBuyReply = { ok: false, accepted: false, bought: 0, reason: 'payment_failed' };
  try {
    const failedBuy = await call('tb_buy', { npc: '商人', item: '治疗药水', amount: 5 });
    assert(failedBuy.includes('没买成') && failedBuy.includes('payment_failed') && !shopOpen, `HTTP 200 ok:false misreported: ${failedBuy}`);
  } finally {
    shopBuyReply = null;
  }
});

await test('tb_buy fails fast on mod NPC without 4 wasted retries', async () => {
  shopOpenFail = { error: 'shop_open_failed', detail: { reason: 'mod_npc_custom_shop(模组商人)' } };
  try {
    const txt = await call('tb_buy', { npc: '模组商人', item: '治疗药水' });
    const opens = recorded.filter((r) => r.path === '/shop_open');
    assert(opens.length === 1 && txt.includes('mod_npc_custom_shop'), `expected 1 try, got ${opens.length}: ${txt}`);
  } finally {
    shopOpenFail = null;
  }
});

await test('tb_buy uses mode:interact first, switches to stand:true on failure, and forwards optional shop', async () => {
  shopOpenFail = null;
  shopOpenFailCount = 1;
  try {
    const txt = await call('tb_buy', { npc: '商人', item: '治疗药水', qty: 1, shop: 'Potions' });
    const navs = recorded.filter((r) => r.path === '/nav_recede').map((r) => r.body);
    const opens = recorded.filter((r) => r.path === '/shop_open').map((r) => r.body);
    assert(navs.length === 2, `expected 2 nav attempts, got ${navs.length}: ${JSON.stringify(navs)}`);
    assert(navs[0].mode === 'interact' && !navs[0].reach, `first nav should use mode:interact without reach: ${JSON.stringify(navs[0])}`);
    assert(navs[1].stand === true && !navs[1].mode, `second nav should switch to stand:true: ${JSON.stringify(navs[1])}`);
    assert(opens.length === 2 && opens[0].shop === 'Potions' && opens[1].shop === 'Potions', `shop arg not forwarded: ${JSON.stringify(opens)}`);
    assert(txt.includes('治疗药水 x1'), `buy should succeed on 2nd try: ${txt}`);
  } finally {
    shopOpenFail = null;
    shopOpenFailCount = 0;
  }

  recorded.length = 0;
  shopOpenFail = { error: 'shop_open_failed', detail: { reason: 'out_of_range' } };
  try {
    await call('tb_buy', { npc: '商人', item: '治疗药水' });
    const navs = recorded.filter((r) => r.path === '/nav_recede').map((r) => r.body);
    assert(navs.length === 4, `expected 4 nav attempts, got ${navs.length}`);
    assert(navs[0].mode === 'interact', `try1 mismatch: ${JSON.stringify(navs[0])}`);
    assert(navs[1].stand === true, `try2 mismatch: ${JSON.stringify(navs[1])}`);
    assert(!navs[2].mode && !navs[2].stand && !navs[2].reach, `try3 mismatch: ${JSON.stringify(navs[2])}`);
    assert(navs[3].stand === true, `try4 mismatch: ${JSON.stringify(navs[3])}`);
  } finally {
    shopOpenFail = null;
  }
});

// 7. tb_craft alias + rejects bad amount + count schema & conflict guard
await test('tb_craft accepts name/qty and rejects invalid amount', async () => {
  const bad = await call('tb_craft', { name: '工作台', qty: 0 });
  assert(bad.includes('参数错误') && !recorded.some((r) => r.path === '/craft'), `zero qty not rejected: ${bad}`);

  await call('tb_craft', { name: '工作台', qty: 2 });
  const req = recorded.find((r) => r.path === '/craft');
  assert(req && req.body.item_name === '工作台' && req.body.amount === 2, `bad craft body: ${JSON.stringify(req)}`);
});

await test('tb_craft schema exposes count, coerces count string, and rejects conflicting amount/count', async () => {
  const { tools } = await client.listTools();
  const craftTool = tools.find((t) => t.name === 'tb_craft');
  assert(craftTool && craftTool.inputSchema && craftTool.inputSchema.properties && craftTool.inputSchema.properties.count,
    `tb_craft inputSchema.properties missing count: ${JSON.stringify(craftTool && craftTool.inputSchema)}`);

  recorded.length = 0;
  await call('tb_craft', { item: '夜明锭', count: 25 });
  const reqNum = recorded.find((r) => r.path === '/craft');
  assert(reqNum && reqNum.body.item_name === '夜明锭' && reqNum.body.amount === 25,
    `count=25 not forwarded as amount=25: ${JSON.stringify(reqNum)}`);

  recorded.length = 0;
  await call('tb_craft', { item: '夜明锭', count: '25' });
  const reqStr = recorded.find((r) => r.path === '/craft');
  assert(reqStr && reqStr.body.item_name === '夜明锭' && reqStr.body.amount === 25,
    `count="25" not coerced to amount=25: ${JSON.stringify(reqStr)}`);

  recorded.length = 0;
  const conflict = await call('tb_craft', { item: '夜明锭', amount: 2, count: 5 });
  assert(conflict.includes('冲突') && !recorded.some((r) => r.path === '/craft'),
    `conflicting amount/count not rejected: ${conflict}`);
});

// 8. tb_catch_bait
await test('tb_catch_bait forwards only and patrol and shows patrol hint on stuck', async () => {
  catchReason = 'no_route_blocked';
  try {
    const txt = await call('tb_catch_bait', { count: 2, only: '松露虫', patrol: [[100, 200], [160, 200]] });
    const req = recorded.find((r) => r.path === '/catch_bait');
    assert(req && req.body.only === '松露虫' && Array.isArray(req.body.patrol), `bad catch_bait body: ${JSON.stringify(req)}`);
    assert(txt.includes('patrol=[[x1,y1],[x2,y2]]'), `missing wall hint: ${txt}`);
  } finally {
    catchReason = '';
  }
});

// 9. tb_wait: rejects invalid immediately, accepts uppercase BOSS_END, ignores pending task polling during boss_end
await test('tb_wait rejects invalid event immediately and handles case-insensitive BOSS_END without polling unrelated pending tasks', async () => {
  const bad = await call('tb_wait', { types: 'nonexistent_event_xyz', seconds: 30 });
  assert(bad.includes('不存在的事件/任务名') && !recorded.some((r) => r.path === '/events'), `invalid type should fail before /events: ${bad}`);

  // 登记一个残留 pending 的 arena_build（假状态接口返回 running:false），验证 boss_end 不会去轮询它
  await call('tb_call', { path: '/arena_build', body: { x: 100, y: 50 } });
  recorded.length = 0;
  queuedEvents = [
    { seq: 11, t: Date.now(), tick: 100, type: 'task_done', data: { task: 'arena_build', outcome: 'done', reason: 'ok' } },
    { seq: 12, t: Date.now(), tick: 120, type: 'boss_fight_end', data: { result: 'defeated', names: ['克苏鲁之眼'] } },
  ];
  const txt = await call('tb_wait', { types: 'BOSS_END', seconds: 5 });
  assert(txt.includes('boss_end') && !recorded.some((r) => r.path === '/arena_build_status'), `boss_end polluted by pending task: ${txt}`);
});

// 10. tb_halt
await test('tb_halt stops give by default, keeps hunt in still_active, and supports all:true', async () => {
  const t1 = await call('tb_halt', {});
  assert(t1.includes('在途 /give') && t1.includes('hunt') && !t1.includes('give(运行中'), `unexpected halt text: ${t1}`);

  recorded.length = 0;
  const t2 = await call('tb_halt', { all: true });
  const req = recorded.find((r) => r.path === '/halt');
  assert(req && req.body.all === true && t2.includes('全停'), `all=true failed: ${t2}`);
});

// 11. 结束事件已随前次工具返回后，无 types 的 tb_wait() 不秒退；显式指定仍提示已结束
await test('shown task_done does not short-circuit bare tb_wait() for pylon_go/stash/reforge, explicit types still does', async () => {
  for (const [task, pathName] of [['pylon_go', '/pylon_go'], ['stash', '/stash'], ['reforge', '/reforge']]) {
    await call('tb_call', { path: pathName, body: {} });
    queuedEvents = [
      { seq: ++seq, t: Date.now(), tick: 200, type: 'task_done', data: { task, outcome: 'done', reason: 'ok' } },
    ];
    // 任意工具调用把 task_done 附在「期间事件」中展示给模型
    const carried = await call('tb_call', { path: '/health' });
    assert(carried.includes(task), `expected ${task} task_done in tool result: ${carried}`);

    recorded.length = 0;
    const waited = await call('tb_wait', { seconds: 1 });
    assert(!waited.includes('已经结束了') && recorded.some((r) => r.path === '/events'), `bare tb_wait short-circuited after shown ${task}: ${waited}`);
  }

  // 紧接着显式指定 reforge（最近一个任务），仍应短路提示已结束
  recorded.length = 0;
  const named = await call('tb_wait', { types: 'reforge', seconds: 5 });
  assert(named.includes('你发的 reforge 已经结束了'), `explicit tb_wait(types=reforge) should short-circuit: ${named}`);
});

// 12. addPending('harvest') 清除旧 lastOwnDone 与 lastProgress
await test('addPending(harvest) clears stale lastOwnDone and lastProgress', async () => {
  // 先让旧 harvest 结束事件进入 lastOwnDone（通过 /chop noWait 登记 pending，再用 /health 带回）
  await call('tb_chop', { noWait: true });
  queuedEvents = [
    { seq: ++seq, t: Date.now(), tick: 300, type: 'task_done', data: { task: 'harvest', outcome: 'stopped', reason: 'died' } },
  ];
  const carried = await call('tb_call', { path: '/health' });
  assert(carried.includes('harvest') && carried.includes('died'), `expected stale harvest task_done: ${carried}`);

  // 发出新的 harvest，addPending('harvest') 应清空旧 lastOwnDone 与 lastProgress
  await call('tb_chop', { noWait: true });
  recorded.length = 0;
  const waited = await call('tb_wait', { types: 'harvest', seconds: 1 });
  assert(!waited.includes('已经结束了') && !waited.includes('died') && recorded.some((r) => r.path === '/events'), `new harvest misread stale outcome: ${waited}`);
});

// 13. lunar towers during tb_wait({ types: ['boss_end'] })
await test('tb_wait supports lunar tower boss_end via array types, /team doing, and /lunar_towers fallback', async () => {
  mockTeamDoing = '天界柱 日耀柱 在场';
  mockLunarTowers = { apocalypse: false, towers: [] };
  try {
    queuedEvents = [
      { seq: ++seq, t: Date.now(), tick: 200, type: 'lunar_tower_shield_down', data: { name: '日耀柱', key: 'solar', tile: [500, 200] } },
      { seq: ++seq, t: Date.now(), tick: 220, type: 'lunar_tower_defeated', data: { name: '日耀柱', key: 'solar', tile: [500, 200], towers_left: 3, all_downed: false } },
    ];
    const t1 = await call('tb_wait', { types: ['boss_end'], seconds: 5 });
    assert(t1.includes('天界柱 日耀柱 已击破') && t1.includes('剩余 3 根'), `missing defeat header: ${t1}`);
    assert(t1.includes('护盾破了') && !t1.includes('不在 boss 战里') && !t1.includes('都没看到 boss'), `unexpected boss_end text: ${t1}`);

    // 验证 /team 不含天界柱时通过 /lunar_towers 兜底识别活柱，并验证 pillar_end 别名
    mockTeamDoing = '闲着';
    mockLunarTowers = {
      apocalypse: true,
      towers: [{ key: 'vortex', name: '星旋柱', active: true, dist_tiles: 120 }],
    };
    recorded.length = 0;
    queuedEvents = [
      { seq: ++seq, t: Date.now(), tick: 260, type: 'lunar_tower_defeated', data: { name: '星旋柱', key: 'vortex', tile: [900, 210], towers_left: 0, all_downed: true } },
    ];
    const t2 = await call('tb_wait', { types: ['pillar_end'], seconds: 5 });
    assert(recorded.some((r) => r.path === '/lunar_towers'), `expected /lunar_towers fallback query: ${JSON.stringify(recorded.map((r) => r.path))}`);
    assert(t2.includes('天界柱 星旋柱 已击破') && t2.includes('四柱全部击破') && !t2.includes('不在 boss 战里') && !t2.includes('都没看到 boss'), `fallback failed: ${t2}`);
  } finally {
    mockTeamDoing = 'Boss 克苏鲁之眼 在场';
    mockLunarTowers = { apocalypse: false, towers: [] };
  }
});

// 14. DSH sandboxGuard parity with play/.agents/file_whitelist.py
await test('DSH sandboxGuard enforces play/ whitelist, blocks shell/search/traversal, and allows tb_* & skill docs', async () => {
  const { register } = await import('node:module');
  const { pathToFileURL } = await import('node:url');
  register(pathToFileURL(path.join(ROOT, 'integrations', 'ag-terrabind-mcp', 'dsh-shim-loader.mjs')).href);
  const { sandboxGuard } = await import('../../integrations/dsh-terrabind-tools/lib/index.js');
  const playDir = path.join(ROOT, 'play');

  // Allowed calls
  assert(sandboxGuard({ name: 'tb_nav', args: { gx: 100, gy: 200 } }) === undefined, 'tb_* must be allowed');
  assert(sandboxGuard({ name: 'read_file', args: { path: path.join(playDir, 'MANUAL.md') } }) === undefined, 'play/MANUAL.md read must be allowed');
  assert(sandboxGuard({ name: 'read_file', args: { path: path.join(playDir, 'RUNNER.md') } }) === undefined, 'play/RUNNER.md read must be allowed');
  assert(sandboxGuard({ name: 'read_file', args: { path: path.join(playDir, 'DISPATCHER.md') } }) === undefined, 'play/DISPATCHER.md read must be allowed');
  assert(sandboxGuard({ name: 'read_file', args: { path: 'C:/Users/u/.gemini/config/plugins/aiterra-tools/skills/aiterra/SKILL.md' } }) === undefined, 'plugin SKILL.md read must be allowed');
  assert(sandboxGuard({ name: 'read_file', args: { path: 'C:/Users/u/.gemini/config/plugins/aiterra-tools/skills/aiterra/DISPATCHER.md' } }) === undefined, 'plugin DISPATCHER.md read must be allowed');
  assert(sandboxGuard({ name: 'read_file', args: { path: 'C:/Users/u/.gemini/antigravity/mcp/aiterra/tb_nav.json' } }) === undefined, 'mcp schema read must be allowed');
  assert(sandboxGuard({ name: 'write_file', args: { path: path.join(playDir, 'aitrra-任务清单-A.md') } }) === undefined, 'play checklist write must be allowed');
  assert(sandboxGuard({ name: 'edit_file', args: { path: 'aitrra-日记-A.md' } }) === undefined, 'relative checklist write must be allowed');

  // Denied calls
  assert(typeof sandboxGuard({ name: 'run_command', args: { CommandLine: 'dir' } }) === 'string', 'run_command must be denied');
  assert(typeof sandboxGuard({ name: 'bash', args: { command: 'ls' } }) === 'string', 'bash must be denied');
  assert(typeof sandboxGuard({ name: 'grep_search', args: { Query: 'GiveJob' } }) === 'string', 'grep_search must be denied');
  assert(typeof sandboxGuard({ name: 'find_file', args: { Path: ROOT } }) === 'string', 'find_file must be denied');
  assert(typeof sandboxGuard({ name: 'read_file', args: { path: path.join(ROOT, 'Actions', 'GiveJob.cs') } }) === 'string', 'C# source read must be denied');
  assert(typeof sandboxGuard({ name: 'read_file', args: { path: path.join(ROOT, 'integrations', 'dsh-terrabind-tools', 'MANUAL.md') } }) === 'string', 'MANUAL.md outside play/ must be denied');
  assert(typeof sandboxGuard({ name: 'read_file', args: { path: path.join(playDir, '.agents', 'hooks.json') } }) === 'string', 'play/.agents/hooks.json read must be denied');
  assert(typeof sandboxGuard({ name: 'read_file', args: { path: 'C:/Users/u/.gemini/config/plugins/aiterra-tools/mcp_config.json' } }) === 'string', 'plugin non-doc must be denied');
  assert(typeof sandboxGuard({ name: 'read_file', args: { path: 'C:/Users/u/.gemini/config/plugins/aiterra-tools/skills/aiterra/../../../../Actions/GiveJob.cs' } }) === 'string', 'plugin traversal must be denied');
  assert(typeof sandboxGuard({ name: 'write_file', args: { path: path.join(ROOT, 'Actions', 'aiterra-hack.md') } }) === 'string', 'checklist write outside play/ must be denied');
  assert(typeof sandboxGuard({ name: 'write_file', args: { path: path.join(playDir, 'MANUAL.md') } }) === 'string', 'write to MANUAL.md must be denied');
  assert(typeof sandboxGuard({ name: 'write_file', args: {} }) === 'string', 'empty path write must be denied');
});

await client.close();
mockServer.close();
console.log(`MCP contract mock tests: pass=${pass} fail=${fail}`);
process.exit(fail === 0 ? 0 : 1);
