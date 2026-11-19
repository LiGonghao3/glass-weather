const $ = (s) => document.querySelector(s);
const $$ = (s) => [...document.querySelectorAll(s)];
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
let cfg, weather = [], providers = [], renaming = null;

const SOURCE_LABELS = {
  qw: '和风天气', hko: '香港天文台', nws: '美国国家气象局 NWS', dwd: '德国气象局 DWD（Bright Sky）', metar: '机场实况（METAR）',
  om_best: 'Open-Meteo 最优匹配（重复意见，默认不计票）', om_ecmwf: 'ECMWF IFS', om_gfs: 'NOAA GFS / HRRR', om_icon: 'DWD ICON',
  om_jma: '日本气象厅 JMA', om_ukmo: '英国气象局 UKMO', om_mf: '法国气象局 ARPEGE/AROME', om_gem: '加拿大环境部 GEM',
  om_cma: '中国气象局 GRAPES（仅大陆）', om_knmi: '荷兰 KNMI HARMONIE（欧洲）', om_dmi: '丹麦 DMI HARMONIE（欧洲）',
  om_metno: '挪威 MET Nordic（北欧）', om_ch: '瑞士 ICON-CH（阿尔卑斯）', om_it: '意大利 ICON-2I（意大利）',
};
const GLASS = [
  ['blur', '模糊强度', 0, 14, 0.5, 4],
  ['refraction', '边缘折射', 0, 2, 0.05, 1],
  ['dispersion', '色散', 0, 0.4, 0.01, 0.14],
  ['tint', '白色着色', 0, 0.3, 0.01, 0.07],
  ['dark', '亮背景压暗', 0, 0.8, 0.01, 0.35],
];

async function save(patch) { cfg = await window.gw.saveSettings(patch); renderAll(); }

// ------------------------------------------------------------------ locations
const homeId = () => (cfg.locations.some((l) => l.id === cfg.homeId) ? cfg.homeId : cfg.locations[0]?.id);
const newId = () => 'l' + Date.now().toString(36) + Math.random().toString(36).slice(2, 5);

function addLocation(loc) {
  const locations = [...cfg.locations, { id: newId(), ...loc }];
  const patch = { locations };
  if (!cfg.locations.length) patch.homeId = locations[0].id;   // first one becomes the starred location
  return save(patch);
}

function renderLocations() {
  const list = cfg.locations || [], hid = homeId();
  $('#locList').innerHTML = list.length ? list.map((l, i) => `
    <div class="item" data-id="${esc(l.id)}">
      <button class="star ${l.id === hid ? 'on' : ''}" data-act="star" title="${l.id === hid ? '常用地点' : '设为常用地点'}">${l.id === hid ? '★' : '☆'}</button>
      <div class="main">
        ${renaming === l.id ? `<input class="rename" value="${esc(l.name)}" maxlength="24">` : `<b>${esc(l.name)}</b>`}
        <small>${esc(l.desc || '')}${l.desc ? ' · ' : ''}${Coords.toDms(l.lat, 'lat')} ${Coords.toDms(l.lon, 'lon')} · ${l.region === 'CN' ? '大陆' : '其他'}</small>
      </div>
      <span class="kind">${l.kind === 'coord' ? '坐标' : '搜索'}</span>
      <button class="small" data-act="rename">${renaming === l.id ? '确定' : '改名'}</button>
      <button class="small" data-act="up" ${i === 0 ? 'disabled' : ''}>↑</button>
      <button class="small" data-act="down" ${i === list.length - 1 ? 'disabled' : ''}>↓</button>
      <button class="small" data-act="del">删除</button>
    </div>`).join('') : '<div class="empty">还没有添加地点。用下面的搜索或坐标添加，第一个添加的地点会成为常用地点。</div>';
  const input = $('#locList input.rename');
  if (input) { input.focus(); input.select(); input.onkeydown = (e) => { if (e.key === 'Enter') commitRename(); if (e.key === 'Escape') { renaming = null; renderLocations(); } }; }
}

function commitRename() {
  const input = $('#locList input.rename');
  const id = renaming; renaming = null;
  const name = input?.value.trim();
  if (!name) { renderLocations(); return; }
  save({ locations: cfg.locations.map((l) => (l.id === id ? { ...l, name } : l)) });
}

function onListClick(e) {
  const b = e.target.closest('button[data-act]'); if (!b) return;
  const id = b.closest('.item').dataset.id;
  const list = [...cfg.locations], i = list.findIndex((l) => l.id === id);
  switch (b.dataset.act) {
    case 'star': save({ homeId: id }); break;
    case 'rename': if (renaming === id) commitRename(); else { renaming = id; renderLocations(); } break;
    case 'up': [list[i - 1], list[i]] = [list[i], list[i - 1]]; save({ locations: list }); break;
    case 'down': [list[i + 1], list[i]] = [list[i], list[i + 1]]; save({ locations: list }); break;
    case 'del': {
      list.splice(i, 1);
      const patch = { locations: list };
      if (id === homeId()) patch.homeId = list[0]?.id || null;
      save(patch); break;
    }
  }
}

// ------------------------------------------------------------------ search tab
async function doSearch() {
  const input = $('#locSearch'), out = $('#locResults');
  const q = input.value.trim();
  if (!q) return;
  out.innerHTML = '<div class="hint">搜索中…</div>';
  const r = await window.gw.search(q);
  if (!r.ok) { out.innerHTML = `<div class="status err">${esc(r.error)}</div>`; return; }
  if (!r.results.length) { out.innerHTML = '<div class="hint">没有找到。换个说法、加上区名试试，或者切到「输入坐标」。</div>'; return; }
  out.innerHTML = r.results.map((x, i) => `<div class="r" data-i="${i}"><b>${esc(x.name)}</b><small>${esc(x.desc)} · ${x.lat.toFixed(4)}, ${x.lon.toFixed(4)}</small>${x.source ? `<span class="src">${esc(x.source)}</span>` : ''}</div>`).join('');
  out.onclick = async (e) => {
    const el = e.target.closest('.r'); if (!el) return;
    const x = r.results[Number(el.dataset.i)];
    await addLocation({ name: x.name, lat: x.lat, lon: x.lon, region: x.region, desc: x.desc, kind: 'search' });
    out.innerHTML = `<div class="status ok">已添加：${esc(x.name)}</div>`; input.value = '';
  };
}

// ------------------------------------------------------------------ coordinate tab
function readCoords() {
  const pair = $('#cPair').value.trim();
  if (pair) return Coords.parsePair(pair);
  const la = $('#cLat').value.trim(), lo = $('#cLon').value.trim();
  if (!la && !lo) return null;
  const a = Coords.parseAngle(la, 'lat'), b = Coords.parseAngle(lo, 'lon');
  if (a.error) return { error: '纬度' + a.error };
  if (b.error) return { error: '经度' + b.error };
  return { lat: a.value, lon: b.value };
}
function preview() {
  const r = readCoords(), el = $('#cPreview');
  if (!r) { el.textContent = ''; el.className = 'status'; return null; }
  if (r.error) { el.textContent = r.error; el.className = 'status err'; return null; }
  el.textContent = `→ ${r.lat.toFixed(6)}, ${r.lon.toFixed(6)}（${Coords.toDms(r.lat, 'lat')} ${Coords.toDms(r.lon, 'lon')}）`;
  el.className = 'status ok';
  // rough mainland-China guess for the region selector (user can override): bounding box minus HK/Macau and Taiwan
  const cn = r.lat > 18 && r.lat < 54 && r.lon > 73 && r.lon < 135
    && !(r.lat < 22.6 && r.lon > 113.5 && r.lon < 114.5) && !(r.lon > 119.3 && r.lon < 122.5 && r.lat > 21.8 && r.lat < 25.5);
  $('#cRegion').value = cn ? 'CN' : 'OTHER';
  return r;
}
async function addCoord() {
  const r = preview(), el = $('#cPreview');
  if (!r) { if (!el.textContent) { el.textContent = '请先输入坐标'; el.className = 'status err'; } return; }
  const name = $('#cName').value.trim() || `坐标 ${r.lat.toFixed(3)}, ${r.lon.toFixed(3)}`;
  await addLocation({ name, lat: r.lat, lon: r.lon, region: $('#cRegion').value, desc: '', kind: 'coord' });
  for (const id of ['#cName', '#cPair', '#cLat', '#cLon']) $(id).value = '';
  el.textContent = `已添加：${name}`; el.className = 'status ok';
}

// ------------------------------------------------------------------ other sections
const normHost = (h) => String(h || '').trim().replace(/^https?:\/\//i, '').split(/[/?#\s]/)[0];

function renderQw() {
  const host = cfg.qweather.host || '', hasKey = cfg.qweather.hasKey;
  $('#qwHost').value = host;
  $('#qwKey').placeholder = hasKey ? '✓ 已保存（留空保持不变，粘贴新的则替换）' : '粘贴 API Key';
  const st = $('#qwState');
  if (host && hasKey) { st.textContent = '✓ 和风已启用'; st.className = 'qw-state ok'; }
  else if (hasKey) { st.textContent = '⚠ Key 已保存，但还缺 API Host，和风目前没有启用'; st.className = 'qw-state warn'; }
  else if (host) { st.textContent = '⚠ Host 已保存，但还缺 API Key，和风目前没有启用'; st.className = 'qw-state warn'; }
  else { st.textContent = '未启用：目前只用免费的 Open-Meteo'; st.className = 'qw-state'; }
}

let srcLocId = null;
const STATUS = {
  ok: ['正常', ''], stale: ['未采集到，沿用旧数据', 'warn'], failed: ['未采集到', 'bad'],
  rejected: ['偏差过大，已剔除', 'warn'], na: ['此地点不适用', 'muted'],
};

const inBbox = (loc, bbox) => (bbox || []).some(([a, b, c, d]) => loc.lat >= a && loc.lat <= b && loc.lon >= c && loc.lon <= d);

function renderProviders() {
  const el = $('#provList');
  if (!el) return;
  el.innerHTML = providers.map((p) => {
    const enabled = cfg.providers?.[p.id]?.enabled !== false;
    const here = (cfg.locations || []).filter((l) => inBbox(l, p.bbox)).map((l) => l.name);
    const applicable = here.length ? `适用于你的地点：${here.join('、')}` : '你目前的地点都不在覆盖范围内';
    return `<div class="p">
      <div class="head"><input type="checkbox" id="prov-${esc(p.id)}" data-prov="${esc(p.id)}" ${enabled ? 'checked' : ''}><b>${esc(p.label)}</b><small class="rec">${esc(p.recommend)}</small></div>
      <div class="meta">覆盖：${esc(p.coverageText)} · 免 Key · <a href="#" data-link="${esc(p.homepage)}">官网</a></div>
      <div class="meta">${esc(applicable)}</div>
    </div>`;
  }).join('');
}

let srcHorizon = 'now';
const HORIZONS = [['now', '现在'], ['h48', '48 小时内'], ['d37', '3–7 天']];

function renderSources() {
  const tabs = $('#srcHorizon');
  tabs.innerHTML = HORIZONS.map(([k, t]) => `<button class="tab ${k === srcHorizon ? 'on' : ''}" data-h="${k}">${t}</button>`).join('');
  tabs.onclick = (e) => { const b = e.target.closest('[data-h]'); if (b) { srcHorizon = b.dataset.h; renderSources(); } };
  const sel = $('#srcLoc');
  if (!weather.some((w) => w.id === srcLocId)) srcLocId = (weather.find((w) => w.isHome) || weather[0])?.id ?? null;
  sel.innerHTML = weather.map((w) => `<option value="${esc(w.id)}" ${w.id === srcLocId ? 'selected' : ''}>${w.isHome ? '★ ' : ''}${esc(w.name)}</option>`).join('');
  sel.onchange = () => { srcLocId = sel.value; renderSources(); };
  const loc = weather.find((w) => w.id === srcLocId);
  const r = loc?.result, src = r?.sources || [];
  if (!src.length) { $('#sources').innerHTML = '<div class="hint">暂无数据</div>'; return; }
  const shareOf = (s) => (srcHorizon === 'now' ? s.share : s.shares?.[srcHorizon]) || 0;
  const shown = src.filter((s) => s.status !== 'na').sort((a, b) => shareOf(b) - shareOf(a));
  const na = src.filter((s) => s.status === 'na');
  const head = srcHorizon === 'now' ? '当前气温' : srcHorizon === 'h48' ? '未来 48 小时（逐小时）' : '第 3–7 天（逐日）';
  $('#sources').innerHTML = `<div class="s head"><span>数据源</span><span>${srcHorizon === 'now' ? '气温' : ''}</span><span>${head}权重</span><span>状态</span></div>` + shown.map((s) => {
    const share = shareOf(s);
    const [txt, cls] = STATUS[s.status] || ['', ''];
    const detail = s.status === 'stale' ? `${s.ageMin} 分钟前` : (s.status === 'failed' || s.status === 'na') ? (s.error || '') : '';
    // observations: where and when it was measured — this is what their weight is computed from
    const o = srcHorizon === 'now' && s.obs ? s.obs : null;
    const obsLine = o ? `<small class="obs">实测${o.station ? ' ' + esc(o.station) : ''} · ${o.assumed ? '约 ' : ''}${o.distKm} km${o.assumed ? '（估计）' : ''}${o.dz ? ` · 高差 ${o.dz > 0 ? '+' : ''}${o.dz} m` : ''} · ${o.ageMin} 分钟前</small>` : '';
    return `<div class="s ${cls}"><span>${esc(s.label)}${obsLine}</span>
      <span>${srcHorizon === 'now' && s.temp != null && s.status !== 'failed' ? s.temp.toFixed(1) + '°' : ''}</span>
      <span class="share"><i style="width:${Math.round(share * 100)}%"></i><em>${share ? Math.round(share * 100) + '%' : (srcHorizon !== 'now' && s.ok ? '无此时段' : '—')}</em></span>
      <span class="st" title="${esc(detail)}">${txt}${detail && s.status === 'stale' ? '（' + esc(detail) + '）' : ''}</span></div>`;
  }).join('')
    + (r.current && srcHorizon === 'now' ? `<div class="s total"><b>融合结果</b><b>${r.current.temp.toFixed(1)}°</b><span>±${(r.current.spread ?? 0).toFixed(1)}°</span><span>${r.current.n} 个源参与</span></div>` : '')
    + (na.length ? `<div class="na-line">此地点不适用：${na.map((s) => esc(s.label)).join('、')}</div>` : '');
}

function slider(container, label, min, max, step, value, onChange) {
  const el = document.createElement('div');
  el.className = 'sl';
  el.innerHTML = `<span>${label}</span><input type="range" min="${min}" max="${max}" step="${step}" value="${value}"><output>${value}</output>`;
  const input = el.querySelector('input'), out = el.querySelector('output');
  let t;
  input.addEventListener('input', () => {
    out.textContent = input.value;
    clearTimeout(t); t = setTimeout(() => onChange(Number(input.value)), 120);
  });
  container.appendChild(el);
}

function renderSliders() {
  const w = $('#weights'); w.innerHTML = '';
  for (const k of Object.keys(SOURCE_LABELS)) slider(w, SOURCE_LABELS[k], 0, 3, 0.1, cfg.weights[k] ?? 1, (v) => save({ weights: { [k]: v } }));
  const g = $('#glassCtl'); g.innerHTML = '';
  for (const [k, label, min, max, step] of GLASS) slider(g, label, min, max, step, cfg.glass[k], (v) => save({ glass: { [k]: v } }));
  $('#fadeLocked').checked = !!cfg.glass.fadeLocked;
  $('#autostart').checked = !!cfg.autostart;
  $('#layer').value = cfg.layer || 'desktop';
  $('#positionLocked').checked = !!cfg.positionLocked;
  $('#clickThrough').checked = !!cfg.clickThrough;
  $('#clickThrough').disabled = (cfg.layer || 'desktop') !== 'top';
  $('#refresh').value = String(cfg.refreshMinutes || 15);
}

function renderShortcuts(sc) {
  $('#scStart').checked = !!sc.startmenu;
  $('#scDesktop').checked = !!sc.desktop;
}

function renderBanner() {
  const b = $('#recoverBanner');
  const msg = cfg.recovered === 'backup' ? '配置文件损坏，已从自动备份恢复。损坏的文件保留在 %APPDATA%\\glass-weather 里。'
    : cfg.recovered === 'defaults' ? '配置文件损坏且没有可用的备份，当前是默认设置。损坏的文件保留在 %APPDATA%\\glass-weather 里（config.json.corrupt-…），可以用「导入配置」恢复之前导出的文件。'
    : '';
  b.hidden = !msg; b.textContent = msg;
}

function renderAll() { renderBanner(); renderLocations(); renderQw(); renderProviders(); renderSources(); }

function wire() {
  $$('.tab').forEach((t) => t.onclick = () => {
    $$('.tab').forEach((x) => x.classList.toggle('on', x === t));
    $$('.tabpane').forEach((p) => { p.hidden = p.dataset.pane !== t.dataset.tab; });
  });
  $('#locList').onclick = onListClick;
  $('#locSearchBtn').onclick = doSearch;
  $('#locSearch').onkeydown = (e) => { if (e.key === 'Enter') doSearch(); };
  for (const id of ['#cPair', '#cLat', '#cLon']) $(id).addEventListener('input', preview);
  $('#cAdd').onclick = addCoord;

  const status = (msg, cls) => { const s = $('#qwStatus'); s.textContent = msg; s.className = 'status ' + (cls || ''); };
  $('#qwTest').onclick = async () => {
    status('测试中…');
    const host = normHost($('#qwHost').value), key = $('#qwKey').value.trim();
    if (!host && !cfg.qweather.host) return status('请先填 API Host', 'err');
    if (!key && !cfg.qweather.hasKey) return status('请先填 API Key', 'err');
    const r = await window.gw.testQWeather({ host, key });
    if (r.ok) status(`连接成功：${r.sample}`, 'ok');
    else status(`失败${r.status ? `（HTTP ${r.status}）` : ''}：${r.error}`, 'err');
  };
  $('#qwSave').onclick = async () => {
    const host = normHost($('#qwHost').value), key = $('#qwKey').value.trim();
    const patch = { qweather: { host } };
    if (key) patch.qweatherKey = key;
    await save(patch);
    $('#qwKey').value = '';
    if (!host || !cfg.qweather.hasKey) return status(`已保存，但还缺 ${!host ? 'API Host' : 'API Key'}，和风暂未启用`, 'err');
    status('已保存，正在测试连接…');
    const r = await window.gw.testQWeather({});
    if (r.ok) status(`已保存并连接成功：${r.sample}。正在刷新天气…`, 'ok');
    else status(`已保存，但连接失败${r.status ? `（HTTP ${r.status}）` : ''}：${r.error}`, 'err');
  };
  $('#qwClear').onclick = async () => { await save({ qweatherKey: '' }); status('已清除 Key'); };

  $('#provList').onchange = (e) => {
    const cb = e.target.closest('input[data-prov]');
    if (!cb) return;
    save({ providers: { [cb.dataset.prov]: { enabled: cb.checked } } });
  };

  $('#fadeLocked').onchange = (e) => save({ glass: { fadeLocked: e.target.checked } });
  $('#autostart').onchange = (e) => save({ autostart: e.target.checked });
  $('#layer').onchange = (e) => { window.gw.setLayer(e.target.value); cfg.layer = e.target.value; $('#clickThrough').disabled = e.target.value !== 'top'; };
  $('#positionLocked').onchange = (e) => save({ positionLocked: e.target.checked });
  $('#clickThrough').onchange = (e) => save({ clickThrough: e.target.checked });
  $('#refresh').onchange = (e) => save({ refreshMinutes: Number(e.target.value) });
  $('#glassReset').onclick = async () => {
    const g = {}; for (const [k, , , , , d] of GLASS) g[k] = d;
    await save({ glass: g }); renderSliders();
  };
  const sc = async (where, on) => {
    const r = await window.gw.setShortcut(where, on);
    renderShortcuts(r.shortcuts);
    const el = $('#scStatus');
    el.textContent = r.ok ? (on ? '已创建快捷方式' : '已删除快捷方式') : `失败：${r.error}`;
    el.className = 'status ' + (r.ok ? 'ok' : 'err');
  };
  const cfgStatus = (msg, cls) => { const s = $('#cfgStatus'); s.textContent = msg; s.className = 'status ' + (cls || ''); };
  $('#cfgExport').onclick = async () => {
    const r = await window.gw.exportConfig();
    if (r.ok) cfgStatus(`已导出到 ${r.file}`, 'ok'); else if (!r.canceled) cfgStatus(`导出失败：${r.error}`, 'err');
  };
  $('#openData').onclick = () => window.gw.openDataDir();
  $('#copyDiag').onclick = async () => {
    const r = await window.gw.copyDiagnostics();
    cfgStatus(r.ok ? '诊断信息已复制到剪贴板（不含 API Key、坐标和地名），可以直接贴到 GitHub issue 里' : '复制失败', r.ok ? 'ok' : 'err');
  };
  $('#cfgImport').onclick = async () => {
    const r = await window.gw.importConfig();
    if (r.ok) { cfg = r.config; renderAll(); renderSliders(); cfgStatus('已导入，正在刷新天气…', 'ok'); }
    else if (!r.canceled) cfgStatus(`导入失败：${r.error}`, 'err');
  };
  $('#scStart').onchange = (e) => sc('startmenu', e.target.checked);
  $('#scDesktop').onchange = (e) => sc('desktop', e.target.checked);
  document.addEventListener('click', (e) => {
    const a = e.target.closest('[data-link]');
    if (a) { e.preventDefault(); window.gw.openExternal(a.dataset.link); }
  });
}

(async () => {
  const s = await window.gw.getSettings();
  cfg = s.config; weather = s.weather; providers = s.providers || [];
  wire(); renderAll(); renderSliders(); renderShortcuts(s.shortcuts);
  window.gw.onWeather((w) => { weather = w; renderSources(); });
  // keep toggles in sync when they are changed from the tray or the widget's right-click menu
  window.gw.onConfig((c) => { cfg = c; renderSliders(); renderBanner(); });
})();
