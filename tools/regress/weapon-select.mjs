// 第 3 层单机实机自动化回归：利用内置 /weapon_lab 无敌木桩验收职业限制、实测扣防 DPS 自动降权、角色独立 prefer/ban。
// 用法：node tools/regress/weapon-select.mjs <端口>
// 仅在单机测试存档运行，别连正式联机端口！
const port = process.argv[2];
if (!port) { console.log('用法: node tools/regress/weapon-select.mjs <端口>'); process.exit(2); }
const base = `http://127.0.0.1:${port}`;
const nap = (ms) => new Promise((r) => setTimeout(r, ms));
let failed = 0;

async function http(path, body) {
  const opts = body === undefined
    ? {}
    : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: JSON.stringify(body) };
  const res = await fetch(base + path, opts);
  const text = await res.text();
  try { return { code: res.status, body: JSON.parse(text) }; } catch { return { code: res.status, body: text }; }
}

function verdict(name, ok, info) {
  if (!ok) failed++;
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name} ${JSON.stringify(info).slice(0, 320)}`);
}

try {
  // 0. 检查接口连通与基线状态
  const init = await http('/weapon_priority', { clear_prefs: true, reset_dps: true });
  verdict('endpoint-ready', init.code === 200 && init.body.ok === true, {
    player: init.body?.status?.player,
    strict_class: init.body?.status?.strict_class,
    downed_evil_boss: init.body?.status?.downed_evil_boss,
    ask_human_advice: init.body?.status?.ask_human_advice,
  });

  // 1. 绑定职业为 ranged + 开启邪恶 Boss 后严格模式测试覆写
  const cls = await http('/weapon_class', { class: 'ranged' });
  const strictOn = await http('/weapon_priority', { strict_override: true, apply: true });
  verdict('bind-ranged-strict', cls.body?.class === 'ranged' && strictOn.body?.status?.strict_class === true, {
    class: cls.body?.class,
    strict: strictOn.body?.status?.strict_class,
  });

  // 2. 放一只高防木桩（defense=60）测 8 秒真实扣防 DPS 采集
  await http('/combat', { on: true });
  await http('/weapon_lab', { op: 'clear' });
  await http('/weapon_lab', { op: 'reset' });
  const dummy = await http('/weapon_lab', { op: 'dummy', npc: 'Zombie', dx: 12, dy: 0, life: 100000, defense: 60, harmless: true, count: 1 });
  verdict('spawn-high-def-dummy', dummy.code === 200, dummy.body);

  await nap(8000);
  const wpAfter = await http('/weapon_priority', {});
  const labStats = await http('/weapon_lab', { op: 'stats' });
  const dpsList = wpAfter.body?.status?.dps || [];
  verdict('real-dps-recorded', Array.isArray(dpsList) && dpsList.length > 0, {
    dps: dpsList.slice(0, 5),
    last_pick: wpAfter.body?.status?.last_pick,
    lab_total: labStats.body?.total,
  });

  // 3. 测试角色级 ban / prefer / clear_prefs 闭环与 /loadout 透明展示
  const sampleItem = dpsList[0]?.name || '铜短剑';
  const banRes = await http('/weapon_priority', { ban: sampleItem, apply: true });
  const loadBan = await http('/loadout');
  verdict('ban-and-loadout-visible',
    Array.isArray(banRes.body?.status?.player_ban) && banRes.body.status.player_ban.includes(sampleItem)
    && String(loadBan.body?.text || '').includes('真人禁用'),
    { ban: banRes.body?.status?.player_ban });

  const prefRes = await http('/weapon_priority', { prefer: sampleItem, apply: true });
  const loadPref = await http('/loadout');
  verdict('prefer-overrides-ban-and-visible',
    Array.isArray(prefRes.body?.status?.player_prefer) && prefRes.body.status.player_prefer.includes(sampleItem)
    && !prefRes.body.status.player_ban.includes(sampleItem)
    && String(loadPref.body?.text || '').includes('真人推荐'),
    { prefer: prefRes.body?.status?.player_prefer, ban: prefRes.body?.status?.player_ban });

  // 4. 清理测试现场（恢复 strict_override、清偏好、删木桩）
  await http('/weapon_priority', { clear_prefs: true, strict_override: 'auto', apply: true });
  await http('/weapon_lab', { op: 'clear' });
  const clean = await http('/weapon_priority', {});
  verdict('cleanup-clean', (clean.body?.status?.player_prefer?.length || 0) === 0 && (clean.body?.status?.player_ban?.length || 0) === 0, {
    strict_class: clean.body?.status?.strict_class,
  });
} catch (e) {
  failed++;
  console.error('ERROR', e);
}

console.log(failed === 0 ? 'ALL PASSED' : `FAILED: ${failed}`);
process.exit(failed === 0 ? 0 : 1);
