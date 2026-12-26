// 实机 HTTP 接口契约防呆回归脚本（不破坏背包与建筑，只测只读/拒绝/契约响应）。
// 用法：node tools/regress/contract-guard.mjs <port>
const port = process.argv[2] || '17878';
const base = `http://127.0.0.1:${port}`;
let pass = 0;
let fail = 0;

async function req(path, body) {
  const opts = body === undefined
    ? {}
    : { method: 'POST', headers: { 'content-type': 'application/json; charset=utf-8' }, body: typeof body === 'string' ? body : JSON.stringify(body) };
  const res = await fetch(base + path, opts);
  const text = await res.text();
  try { return { code: res.status, body: JSON.parse(text) }; } catch { return { code: res.status, body: text }; }
}

function check(name, ok, detail) {
  if (ok) { pass++; console.log(`PASS ${name}`); }
  else { fail++; console.log(`FAIL ${name}: ${JSON.stringify(detail).slice(0, 300)}`); }
}

try {
  // 1. /help 索引、内置规格卡、别名、404
  const h0 = await req('/help');
  check('help-index', h0.code === 200 && Array.isArray(h0.body.ops) && h0.body.ops.includes('give'), h0);
  const h1 = await req('/help?op=give');
  check('help-give', h1.code === 200 && typeof h1.body.spec === 'string' && h1.body.spec.includes('slot'), h1);
  const h2 = await req('/help?op=tb_wait');
  check('help-alias', h2.code === 200 && h2.body.op === 'events', h2);
  const h4 = await req('/help?op=does_not_exist_xyz');
  check('help-404', h4.code === 404 && h4.body.error === 'help_not_found', h4);

  // 2. /combat & /manual {} 必须只读不翻转
  const m0 = await req('/manual', {});
  const m1 = await req('/manual', {});
  check('manual-empty-readonly', m0.code === 200 && m1.code === 200 && m0.body.manual === m1.body.manual && m1.body.changed === false, { m0, m1 });
  const mBad = await req('/manual', { enabled: true });
  check('manual-unknown-key-400', mBad.code === 400 && mBad.body.error === 'unknown_params', mBad);

  const c0 = await req('/combat', {});
  const c1 = await req('/combat', {});
  check('combat-empty-readonly', c0.code === 200 && c1.code === 200 && c0.body.combat === c1.body.combat && c1.body.changed === false, { c0, c1 });
  const cBad = await req('/combat', { enable: true });
  check('combat-unknown-key-400', cBad.code === 400 && cBad.body.error === 'unknown_params', cBad);

  // 3. /give 未知键严格 400 拒收
  const gBad = await req('/give', { item: '木材', bad_param: 1 });
  check('give-unknown-key-400', gBad.code === 400 && gBad.body.error === 'unknown_params' && gBad.body.help === 'GET /help?op=give', gBad);
  const gEmpty = await req('/give', {});
  check('give-missing-item-400', gEmpty.code === 400 && gEmpty.body.error === 'bad_params', gEmpty);

  // 4. /stash_take 未知键严格 400 拒收
  const stBad = await req('/stash_take', { item: '铁锭', bad_qty: 5 });
  check('stash-take-unknown-key-400', stBad.code === 400 && stBad.body.error === 'unknown_params', stBad);
  const stEmpty = await req('/stash_take', {});
  check('stash-take-empty-400', stEmpty.code === 400 && stEmpty.body.error === 'bad_params', stEmpty);

  // 5. /have 俗名别名（丛林蜥蜴电池、绳索、数字ID）与未知物品候选
  const hv1 = await req('/have', { item: '绳索' });
  const hv2 = await req('/have', { name: '丛林蜥蜴电池' });
  const hv3 = await req('/have', { item: '188' });
  check('have-legacy-aliases', hv1.code === 200 && hv1.body.id === 965 && hv2.code === 200 && hv2.body.id === 1293 && hv3.code === 200 && hv3.body.id === 188, { hv1, hv2, hv3 });
  const hvBad = await req('/have', { item: '不存在的神秘武器XYZ' });
  check('have-unknown-candidates', hvBad.code === 400 && hvBad.body.error === 'unknown_item' && Array.isArray(hvBad.body.candidates), hvBad);

  // 6. /open_bags {} 只看不开且返回 inventory_free
  const ob = await req('/open_bags', {});
  check('open-bags-list', ob.code === 200 && ob.body.opened === false && typeof ob.body.inventory_free === 'number', ob);

  // 7. /find_chests 支持 cx/cy 且拒收未知键
  const fcOk = await req('/find_chests', { cx: 1000, cy: 400, n: 3 });
  check('find-chests-cxcy', fcOk.code === 200 && fcOk.body.ok !== false, fcOk);
  const fcBad = await req('/find_chests', { center_x: 1000 });
  check('find-chests-unknown-400', fcBad.code === 400 && fcBad.body.error === 'unknown_params', fcBad);

  // 8. /unequip / /use_item / /reforge 参数校验带 help
  const uqBad = await req('/unequip', {});
  check('unequip-empty-400', uqBad.code === 400 && uqBad.body.help === 'GET /help?op=unequip', uqBad);
  const uiBad = await req('/use_item', { name: '不存在物品XYZ' });
  check('use-item-unknown-candidates', uiBad.code === 400 && uiBad.body.error === 'unknown_item' && Array.isArray(uiBad.body.candidates), uiBad);
  const rfBad = await req('/reforge', {});
  check('reforge-empty-400', rfBad.code === 400 && rfBad.body.detail?.help === 'GET /help?op=reforge', rfBad);
} catch (e) {
  fail++;
  console.log('FATAL:', e.message);
}

console.log(`contract-guard live tests: pass=${pass} fail=${fail}`);
process.exit(fail === 0 ? 0 : 1);
