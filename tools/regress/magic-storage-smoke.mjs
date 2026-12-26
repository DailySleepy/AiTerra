// MagicStorage(魔法存储)联机与单机端到端回归脚本
// 用法:
//   node tools/regress/magic-storage-smoke.mjs <port1> [port2]
// 说明:
//   - port1: 主测 AI 客户端 HTTP 端口(如 17882)
//   - port2: 可选,第 2 个 AI 客户端端口(如 17883),用于验证多人同步与并发守恒
//   - 测试世界里需已放置至少 1 个带可用存储单元的 TEStorageHeart 与 1 个关联的 TECraftingAccess
const port1 = process.argv[2];
const port2 = process.argv[3] || '';
if (!port1) {
  console.log('用法: node tools/regress/magic-storage-smoke.mjs <port1> [port2]');
  process.exit(2);
}

const nap = (ms) => new Promise((r) => setTimeout(r, ms));
let failed = 0;

function client(port) {
  const base = `http://127.0.0.1:${port}`;
  async function http(path, body) {
    const opts = body === undefined
      ? {}
      : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: JSON.stringify(body) };
    const res = await fetch(base + path, opts);
    const text = await res.text();
    try { return { code: res.status, body: JSON.parse(text) }; } catch { return { code: res.status, body: text }; }
  }
  async function until(path, limitSec, busy) {
    for (let i = 0; i < limitSec; i++) {
      await nap(500);
      const r = (await http(path)).body;
      if (!busy(r)) return r;
    }
    return null;
  }
  return { port, http, until };
}

function verdict(name, ok, info) {
  if (!ok) failed++;
  const detail = typeof info === 'string' ? info : JSON.stringify(info);
  console.log(`${ok ? 'PASS' : 'FAIL'} ${name} ${detail.slice(0, 320)}`);
}

const c1 = client(port1);
const c2 = port2 ? client(port2) : null;

async function itemCount(c, id) {
  const r = await c.http('/have', { id });
  return { bag: r.body?.have ?? 0, chests: r.body?.in_chests ?? 0 };
}

async function main() {
  // 1. /ms_status 基础检测
  const ms = await c1.http('/ms_status', {});
  verdict('ms_status_loaded', ms.code === 200 && ms.body?.ok === true && ms.body?.loaded === true, ms.body);
  if (!ms.body?.loaded) {
    console.log('未加载 MagicStorage,中止后续测试');
    process.exit(1);
  }
  const hearts = ms.body.hearts || [];
  verdict('ms_has_heart', hearts.length > 0 && hearts[0].capacity > 0, { hearts: hearts.length, first: hearts[0] });
  if (hearts.length === 0) process.exit(1);
  const heart = hearts[0];
  const ca = (heart.crafting_accesses || [])[0] || null;
  verdict('ms_has_crafting_access', ca !== null, { ca });

  // 2. /stash_list 与 /stash_chests 合并展示
  const sl = await c1.http('/stash_list', { radius: 400 });
  verdict('stash_list_includes_ms', sl.code === 200 && Array.isArray(sl.body?.magic_storage) && sl.body.magic_storage.length > 0, {
    live: sl.body?.live,
    ms_count: sl.body?.magic_storage?.length,
  });

  const sc = await c1.http('/stash_chests', {});
  verdict('stash_chests_includes_ms', sc.code === 200 && Array.isArray(sc.body?.magic_storage) && sc.body.magic_storage.length > 0, {
    live: sc.body?.live,
    ms_count: sc.body?.magic_storage?.length,
  });

  // 3. 存入与取出闭环(用背包里已有材料或土块 id=2 / 木材 id=9 测试)
  const probeIds = [9, 2, 3, 22, 8]; // 木材、土块、石块、铁锭、火把
  let testId = 0;
  let beforeBag = 0;
  for (const id of probeIds) {
    const h = await itemCount(c1, id);
    if (h.bag >= 5) { testId = id; beforeBag = h.bag; break; }
  }
  if (testId > 0) {
    const beforeStorage = (await itemCount(c1, testId)).chests;
    const st = await c1.http('/stash', { only: String(testId), radius: 200, sell: false });
    verdict('stash_only_start', st.code === 200 && st.body?.ok === true, st.body);
    const done = await c1.until('/stash_status', 60, (r) => r && r.outcome === 'running');
    verdict('stash_only_via_ms', done?.outcome === 'done' && done?.via_magic_storage === true, done);
    await nap(600);
    const afterStore = await itemCount(c1, testId);
    verdict('stash_only_conservation', afterStore.bag < beforeBag && afterStore.chests >= beforeStorage + (beforeBag - afterStore.bag), {
      testId, beforeBag, afterBag: afterStore.bag, beforeStorage, afterStorage: afterStore.chests,
    });

    // 若有 c2,验证另一个联机客户端立即看到存入
    if (c2) {
      const c2Check = await c2.http('/stash_chests', { name: String(testId) });
      const c2Has = (c2Check.body?.magic_storage || []).some((h) => Object.keys(h.items || {}).length > 0);
      verdict('mp_c2_sees_deposit', c2Check.code === 200 && c2Has, { total: c2Check.body?.total });
    }

    // 取出 5 个回背包
    const tk = await c1.http('/stash_take', { name: String(testId), count: 5, radius: 200 });
    verdict('stash_take_start', tk.code === 200 && tk.body?.ok === true, tk.body);
    const tkDone = await c1.until('/stash_status', 60, (r) => r && r.outcome === 'running');
    verdict('stash_take_via_ms', tkDone?.outcome === 'done' && tkDone?.via_magic_storage === true && tkDone?.taken === 5, tkDone);
    await nap(600);
    const afterTake = await itemCount(c1, testId);
    verdict('stash_take_conservation', afterTake.bag >= afterStore.bag + 5, {
      before: afterStore.bag, after: afterTake.bag,
    });
  } else {
    verdict('stash_roundtrip_skipped', true, '背包里没有 >=5 个的测试材料(9/2/3/22/8),跳过存取闭环');
  }

  // 4. 制作单元工作台放入 / 去重 / 取出(/ms_station)
  if (ca) {
    // 找背包里是否有工作台(id=36 工作台 / id=33 熔炉 / id=35 铁砧)
    const stationCandidates = [36, 33, 35];
    let stId = 0;
    for (const id of stationCandidates) {
      const h = await itemCount(c1, id);
      if (h.bag >= 1 && !(ca.stations || []).some((s) => s.id === id)) { stId = id; break; }
    }
    if (stId > 0) {
      const dep = await c1.http('/ms_station', { op: 'deposit', item: String(stId) });
      verdict('ms_station_deposit_start', dep.code === 200 && dep.body?.ok === true, dep.body);
      const depDone = await c1.until('/ms_station_status', 60, (r) => r && r.running);
      verdict('ms_station_deposit_done', depDone?.outcome === 'done', depDone);

      // 校验 /ms_status 已包含该工作台
      const ms2 = await c1.http('/ms_status', {});
      const hasSt = (ms2.body?.hearts?.[0]?.crafting_accesses?.[0]?.stations || []).some((s) => s.id === stId);
      verdict('ms_station_visible', hasSt, { stId });

      // 若背包还有同类,验证重复放入被拒绝
      const hAfter = await itemCount(c1, stId);
      if (hAfter.bag >= 1) {
        const dup = await c1.http('/ms_station', { op: 'deposit', item: String(stId) });
        verdict('ms_station_reject_dup', dup.body?.ok === false && String(dup.body?.error).includes('already_in_stations'), dup.body);
      }

      // 取出还回背包
      const wdr = await c1.http('/ms_station', { op: 'withdraw', item: String(stId) });
      verdict('ms_station_withdraw_start', wdr.code === 200 && wdr.body?.ok === true, wdr.body);
      const wdrDone = await c1.until('/ms_station_status', 60, (r) => r && r.running);
      verdict('ms_station_withdraw_done', wdrDone?.outcome === 'done', wdrDone);
    } else {
      verdict('ms_station_skipped', true, '背包无未放过的工作台(36/33/35),跳过 /ms_station 增删');
    }

    // 5. 魔法存储合成(/craft):用仓库里的木材(9)合木平台(94)
    const woodInMs = (await c1.http('/stash_chests', { name: '9' })).body?.total;
    const woodCount = Object.values(woodInMs || {}).reduce((a, b) => a + b, 0);
    if (woodCount >= 2) {
      // 先走到制作单元旁
      await c1.http('/nav_recede', { gx: ca.x, gy: ca.y, mode: 'reach' });
      await c1.until('/nav_status', 45, (r) => r && r.active);
      await nap(400);

      // 5a. 默认合到背包
      const crBag = await c1.http('/craft', { item_id: 94, amount: 2, source: 'magic_storage' });
      verdict('ms_craft_to_bag', crBag.code === 200 && crBag.body?.ok === true && crBag.body?.via === 'magic_storage' && crBag.body?.to_storage === false, crBag.body);

      // 5b. to_storage:true 直接合回核心
      const crSto = await c1.http('/craft', { item_id: 94, amount: 2, source: 'magic_storage', to_storage: true });
      verdict('ms_craft_to_storage', crSto.code === 200 && crSto.body?.ok === true && crSto.body?.via === 'magic_storage' && crSto.body?.to_storage === true, crSto.body);
    } else {
      verdict('ms_craft_skipped', true, '魔法存储里木材 < 2,跳过 /craft 合成验证');
    }
  }

  // 6. 双客户端并发抢取守恒测试(若提供 port2 且核心里有木材)
  if (c2) {
    const beforeAll = await c1.http('/stash_chests', { name: '9' });
    const totalWood = Object.values(beforeAll.body?.total || {}).reduce((a, b) => a + b, 0);
    if (totalWood >= 4) {
      const b1 = (await itemCount(c1, 9)).bag;
      const b2 = (await itemCount(c2, 9)).bag;
      const [r1, r2] = await Promise.all([
        c1.http('/stash_take', { name: '9', count: totalWood, radius: 400 }),
        c2.http('/stash_take', { name: '9', count: totalWood, radius: 400 }),
      ]);
      const [d1, d2] = await Promise.all([
        r1.body?.ok ? c1.until('/stash_status', 60, (r) => r && r.outcome === 'running') : Promise.resolve(null),
        r2.body?.ok ? c2.until('/stash_status', 60, (r) => r && r.outcome === 'running') : Promise.resolve(null),
      ]);
      await nap(800);
      const a1 = (await itemCount(c1, 9)).bag;
      const a2 = (await itemCount(c2, 9)).bag;
      const afterAll = await c1.http('/stash_chests', { name: '9' });
      const remWood = Object.values(afterAll.body?.total || {}).reduce((a, b) => a + b, 0);
      const gained = (a1 - b1) + (a2 - b2);
      verdict('mp_concurrent_take_conservation', gained + remWood === totalWood, {
        totalWood, gained, remWood, d1: d1?.taken, d2: d2?.taken,
      });
    } else {
      verdict('mp_concurrent_skipped', true, '仓库木材 < 4,跳过双端并发抢取');
    }
  }

  console.log(failed ? `${failed} 个 FAIL` : '全部 PASS');
  process.exit(failed ? 1 : 0);
}

main().catch((e) => {
  verdict('exception', false, String(e));
  process.exit(1);
});
