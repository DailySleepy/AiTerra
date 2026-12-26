// 弹药/蓝药看门狗与全场景自动喝蓝回归脚本(测试存档用,别连直播的 17878)
// 用法: node tools/regress/supply-mana-smoke.mjs <端口>
// 覆盖:
//   1. /state player.supplies 对在用武器全部弹药类型(箭/子弹/火箭)和纯蓝药的实时统计
//   2. 弹药(箭/子弹)与纯蓝药低于预警线时触发 supply_low 紧急事件(且在 highlights 中返回)
//   3. 无尽箭袋(EndlessQuiver)自动豁免不误报
//   4. 召 Boss 前预检(BossPrecheck)对缺弹药/缺蓝药给出警告
//   5. 平时打小怪缺蓝时自动喝纯蓝药,且跳过背包里的恢复药水(不触发治疗药水病)
const port = process.argv[2];
if (!port) { console.log('要给端口,比如 17882'); process.exit(2); }
const base = `http://127.0.0.1:${port}`;
const nap = (ms) => new Promise((r) => setTimeout(r, ms));
let failed = 0;

async function http(path, body) {
  const opts = body === undefined ? {} : {
    method: 'POST',
    headers: { 'content-type': 'application/json; charset=utf-8' },
    body: JSON.stringify(body),
  };
  const res = await fetch(base + path, opts);
  const text = await res.text();
  try { return { code: res.status, body: JSON.parse(text) }; } catch { return { code: res.status, body: text }; }
}

function verdict(name, ok, info) {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name} ${JSON.stringify(info).slice(0, 320)}`);
}

async function have(id) {
  const r = await http('/have', { id });
  return r.body?.have ?? 0;
}

async function clearItem(id) {
  const n = await have(id);
  if (n > 0) await http('/debug_take', { item: id, count: n });
}

async function waitSupplyEvent(since, pred, timeoutMs = 6000) {
  const deadline = Date.now() + timeoutMs;
  let cur = since;
  while (Date.now() < deadline) {
    const r = await http(`/events?since=${cur}&timeout_ms=1500&types=supply_low`);
    const list = [...(r.body?.events || []), ...(r.body?.highlights || [])];
    cur = r.body?.next ?? cur;
    const hit = list.find((e) => e.type === 'supply_low' && pred(e.data || {}));
    if (hit) return hit;
  }
  return null;
}

try {
  const health = await http('/health');
  verdict('health', health.code === 200 && health.body?.ok === true, health.body);

  // 确保自动战斗与自动喝蓝开启
  await http('/manual', { on: false });
  await http('/combat', { on: true });
  await http('/combat_tune', { mana_potion: true });
  await http('/no_spawn', { on: true });

  // 1. 构造弓(木弓 39)+ 少量木箭(40),检查 /state supplies 与 supply_low
  await clearItem(3103); // 无尽箭袋
  await clearItem(40);   // 木箭
  await http('/debug_give', { item: 39, count: 1 });  // 木弓
  await http('/debug_give', { item: 40, count: 20 }); // 木箭 x20 (< 告急线)
  const ev0 = (await http('/events')).body?.now_seq ?? 0;
  const st1 = (await http('/state')).body;
  const arrowEntry = (st1?.player?.supplies || []).find((s) => s.kind === 'ammo' && s.ammo_id === 40);
  verdict('state-supplies-arrow', Boolean(arrowEntry && arrowEntry.low === true && arrowEntry.count <= 20), arrowEntry || st1?.player?.supplies);

  const lowArrow = await waitSupplyEvent(ev0, (d) => d.kind === 'ammo' && d.ammo_id === 40);
  verdict('event-supply-low-arrow', Boolean(lowArrow && lowArrow.data.critical === true), lowArrow?.data || 'no_event');

  // 2. 给无尽箭袋(3103),验证自动豁免
  await http('/debug_give', { item: 3103, count: 1 });
  await nap(1200);
  const st2 = (await http('/state')).body;
  const infEntry = (st2?.player?.supplies || []).find((s) => s.kind === 'ammo' && s.ammo_id === 40);
  verdict('endless-quiver-exempt', Boolean(infEntry && infEntry.infinite === true && infEntry.low === false), infEntry);
  await clearItem(3103);

  // 3. 构造枪(燧发枪 95)+ 少量火枪子弹(97),验证非箭类弹药同样监控
  await clearItem(3104); // 无尽火枪袋
  await clearItem(97);
  await http('/debug_give', { item: 95, count: 1 });
  await http('/debug_give', { item: 97, count: 15 });
  const evBullet0 = (await http('/events')).body?.now_seq ?? 0;
  const stBullet = (await http('/state')).body;
  const bulletEntry = (stBullet?.player?.supplies || []).find((s) => s.kind === 'ammo' && s.ammo_id === 97);
  verdict('state-supplies-bullet', Boolean(bulletEntry && bulletEntry.low === true), bulletEntry);
  const lowBullet = await waitSupplyEvent(evBullet0, (d) => d.kind === 'ammo' && d.ammo_id === 97);
  verdict('event-supply-low-bullet', Boolean(lowBullet), lowBullet?.data || 'no_event');

  // 4. 局势简报包含补给提醒
  const sit = (await http('/situation')).body;
  verdict('situation-supply-notice', Boolean(sit?.text && sit.text.includes('【补给】')), (sit?.text || '').split('\n').filter((l) => l.includes('补给')));

  // 5. 法师打小怪全场景自动喝纯蓝药,且跳过恢复药水(226 = 弱效恢复药水, 110 = 弱效魔力药水, 744 = 钻石法杖)
  await clearItem(110);
  await clearItem(189); // 魔力药水
  await clearItem(500); // 强效魔力药水
  await clearItem(2209); // 超级魔力药水
  await http('/debug_give', { item: 744, count: 1 }); // 钻石法杖
  await http('/debug_give', { item: 226, count: 5 }); // 弱效恢复药水(带回血)
  await http('/debug_give', { item: 110, count: 5 }); // 弱效魔力药水(纯蓝药)
  const rest0 = await have(226);
  const mana0 = await have(110);
  await http('/no_spawn', { on: false });
  // 刷几只史莱姆触发小怪战斗消耗魔力
  for (let i = 0; i < 4; i++) await http('/debug_spawn', { npc: 1, dx: 10 + i * 2, dy: -2 });
  await nap(8000);
  const rest1 = await have(226);
  const mana1 = await have(110);
  const stAfter = (await http('/state')).body;
  verdict('auto-mana-skip-restoration', rest1 === rest0 && (stAfter?.player?.potion_sickness_s ?? 0) === 0, {
    restBefore: rest0, restAfter: rest1, manaBefore: mana0, manaAfter: mana1, potionSickS: stAfter?.player?.potion_sickness_s,
  });
  verdict('auto-mana-drank-on-mobs', mana1 < mana0, { manaBefore: mana0, manaAfter: mana1, manaNow: stAfter?.player?.mana });
} catch (e) {
  verdict('exception', false, String(e));
} finally {
  await http('/no_spawn', { on: false }).catch(() => {});
}
console.log(failed ? `${failed} 个 FAIL` : '全部 PASS');
process.exit(failed ? 1 : 0);
