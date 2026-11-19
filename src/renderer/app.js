import { Glass } from './glass.js';
import { weatherIcon, ui } from './icons.js';

const $ = (s) => document.querySelector(s);
const cardEl = $('#card'), contentEl = $('#content'), video = $('#cap');

let L;                 // layout constants from main
let config, weather = [], display;
let glass;
const S = {
  expanded: false, cardH: 176, targetH: 176,
  opacity: 1, targetOpacity: 1,
  hover: 'none',        // 'none' | 'card' | 'dots'
  dragging: false, drag: null,
  vel: { x: 0, y: 0 }, lastPos: null,
  jelly: { ox: 0, oy: 0, vx: 0, vy: 0, sx: 1, sy: 1, vsx: 0, vsy: 0 },
  dirty: true, newFrame: false, stream: null, fpsMode: null,
  cityIndex: 0,
};

// ------------------------------------------------------------------ helpers
const r0 = (v) => (v == null || !Number.isFinite(v) ? '--' : Math.round(v));
const clamp = (v, a, b) => Math.max(a, Math.min(b, v));
const WEEK = ['周日', '周一', '周二', '周三', '周四', '周五', '周六'];
const esc = (s) => String(s ?? '').replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));

function localHM(t, tz) { const d = new Date(t + tz * 1000); return `${String(d.getUTCHours()).padStart(2, '0')}:${String(d.getUTCMinutes()).padStart(2, '0')}`; }
function localH(t, tz) { return new Date(t + tz * 1000).getUTCHours(); }
function aqiColor(a) {
  if (a == null) return '#999';
  return a <= 50 ? '#4cd964' : a <= 100 ? '#ffd60a' : a <= 150 ? '#ff9f0a' : a <= 200 ? '#ff453a' : a <= 300 ? '#bf5af2' : '#a2324a';
}
function tempColor(t) {
  const stops = [[-10, [94, 92, 230]], [0, [90, 200, 250]], [12, [100, 210, 160]], [20, [255, 214, 10]], [28, [255, 159, 10]], [36, [255, 69, 58]]];
  if (t <= stops[0][0]) return `rgb(${stops[0][1]})`;
  for (let i = 1; i < stops.length; i++) if (t <= stops[i][0]) {
    const [t0, c0] = stops[i - 1], [t1, c1] = stops[i], k = (t - t0) / (t1 - t0);
    return `rgb(${c0.map((c, j) => Math.round(c + (c1[j] - c) * k))})`;
  }
  return `rgb(${stops[stops.length - 1][1]})`;
}
function ago(t) {
  const m = Math.round((Date.now() - t) / 60000);
  return m < 1 ? '刚刚' : m < 60 ? `${m} 分钟前` : `${Math.round(m / 60)} 小时前`;
}

// ------------------------------------------------------------------ rendering
function currentLoc() {
  if (!weather.length) return null;
  S.cityIndex = clamp(S.cityIndex, 0, weather.length - 1);
  return weather[S.cityIndex];
}

function renderEmpty() {
  return `<div class="page"><div class="empty"><div class="t">还没有设置常用地址</div><div class="s">点击这里打开设置</div></div></div>`;
}

const shortLabel = (l) => String(l || '').replace('Open-Meteo ', '').replace('天气', '').replace(/ IFS.*| GRAPES/, '');

// a short tag when sources are missing: failed ones (no data at all) and stale ones (old data, fading out)
function sourceTag(r) {
  const S = r?.sources || [];
  const failed = S.filter((s) => s.status === 'failed'), stale = S.filter((s) => s.status === 'stale');
  const miss = [...failed, ...stale];
  if (!miss.length) return '';
  const text = miss.length === 1 ? `${shortLabel(miss[0].label)}未采集到` : `${miss.length} 个源未采集到`;
  return `<span class="tag warn" title="${esc(miss.map((s) => s.label).join('、'))}">${esc(text)}</span>`;
}

function renderLoc(loc) {
  const r = loc.result;
  const c = r?.current;
  const tz = r?.tzOffset ?? 28800;
  const dots = weather.length > 1 ? `<div class="dots">${weather.map((w, i) => `<i data-idx="${i}" class="${i === S.cityIndex ? 'on' : ''}" title="${esc(w.name)}"></i>`).join('')}</div>` : '';
  const placeRight = weather.length > 1 ? 12 + weather.length * 14 + 14 : 20;
  const place = `<div class="place" style="right:${placeRight}px">${loc.isHome ? ui.pin : ''}<span class="name">${esc(loc.name)}</span>${r?.failed ? '<span class="tag">离线</span>' : sourceTag(r)}</div>`;
  if (!c) {
    return `<div class="page">${place}${dots}<div class="empty"><div class="t">${loc.loading ? '正在获取天气…' : '暂无数据'}</div><div class="s">${esc(r?.lastError || '')}</div></div></div>`;
  }
  const today = r.daily?.[0];
  let nowcast = '';
  if (r.minutely && r.minutely.summary) {
    const wet = r.minutely.items.some((m) => m.precip > 0);
    nowcast = wet ? `<b>${esc(r.minutely.summary)}</b>` : esc(r.minutely.summary);
  } else {
    const nextRain = (r.hourly || []).slice(1, 13).find((h) => (h.pop ?? 0) >= 50);
    nowcast = nextRain ? `<b>${localH(nextRain.t, tz)} 点前后可能有雨（${r0(nextRain.pop)}%）</b>` : '未来 12 小时降水概率较低';
  }
  if (c.spread != null) nowcast += ` · ${c.n} 个数据源 ±${c.spread.toFixed(1)}°`;
  const air = r.air;
  const metrics = `
    <div class="metrics">
      <div><small>体感</small><b>${r0(c.feels)}°</b></div>
      <div><small>湿度</small><b>${r0(c.humidity)}%</b></div>
      <div><small>${esc(c.windDir || '风')}</small><b>${c.windScale ?? '--'} 级 · ${r0(c.wind)}<span style="font-size:10px;font-weight:400"> km/h</span></b></div>
      <div><small>空气质量</small><b>${air ? `<i class="aqi-dot" style="background:${aqiColor(air.aqi)}"></i>${esc(air.display ?? r0(air.aqi))} ${esc((air.category || '').replace('污染', ''))}` : '--'}</b></div>
    </div>`;
  return `
  <div class="page">
    ${place}${dots}
    <div class="temp">${r0(c.temp)}<sup>°</sup></div>
    <div class="bigicon">${weatherIcon(c.cat, c.isDay)}</div>
    <div class="cond">${esc(c.catZh)}<span>${today ? `${r0(today.max)}° / ${r0(today.min)}°` : ''}</span></div>
    <div class="nowcast">${nowcast}</div>
    ${metrics}
    <div class="expand-hint">${ui.chevron}</div>
    <div class="more">${renderMore(loc)}</div>
  </div>`;
}

function renderMore(loc) {
  const r = loc.result, c = r.current, tz = r.tzOffset ?? 28800;
  let html = '';
  // minute precipitation
  const mi = r.minutely;
  if (mi && mi.items?.length) {
    const max = Math.max(0.3, ...mi.items.map((m) => m.precip));
    html += `<div class="block minute"><h4>降水预报<span>两小时 · 1km</span></h4>
      <div class="bars">${mi.items.map((m) => `<i class="${m.precip > 0 ? '' : 'zero'}" style="height:${m.precip > 0 ? clamp((m.precip / max) * 100, 8, 100) : 6}%"></i>`).join('')}</div>
      <div class="axis"><span>现在</span><span>30分</span><span>1小时</span><span>90分</span><span>2小时</span></div></div>`;
  }
  // hourly
  const hrs = (r.hourly || []).slice(0, 25);
  if (hrs.length) {
    html += `<div class="block hourly"><h4>逐小时预报<span>滚轮横向滑动</span></h4><div class="row">${hrs.map((h, i) => `
      <div class="h"><small>${i === 0 ? '现在' : localH(h.t, tz) + '时'}</small>
        <div class="ic">${weatherIcon(i === 0 ? c.cat : h.cat, i === 0 ? c.isDay : h.isDay)}</div>
        <b>${r0(i === 0 ? c.temp : h.temp)}°</b><em>${h.pop >= 20 ? r0(h.pop) + '%' : ''}</em></div>`).join('')}</div></div>`;
  }
  // daily
  const days = r.daily || [];
  if (days.length) {
    const lo = Math.min(...days.map((d) => d.min)), hi = Math.max(...days.map((d) => d.max));
    const span = Math.max(1, hi - lo);
    html += `<div class="block daily"><h4>7 日预报</h4>${days.map((d, i) => {
      const a = ((d.min - lo) / span) * 100, b = ((d.max - lo) / span) * 100;
      const wd = i === 0 ? '今天' : WEEK[new Date(d.date + 'T00:00:00Z').getUTCDay()];
      const dot = i === 0 && c.temp != null ? `<b style="left:${clamp(((c.temp - lo) / span) * 100, 0, 100)}%"></b>` : '';
      return `<div class="d"><span>${wd}</span><div class="ic">${weatherIcon(d.cat, true)}</div><em>${d.pop >= 20 ? r0(d.pop) + '%' : ''}</em>
        <span class="lo">${r0(d.min)}°</span>
        <div class="track"><i style="left:${a}%;width:${Math.max(4, b - a)}%;background:linear-gradient(90deg,${tempColor(d.min)},${tempColor(d.max)})"></i>${dot}</div>
        <span class="hi">${r0(d.max)}°</span></div>`;
    }).join('')}</div>`;
  }
  // details
  const t0 = days[0];
  const air = r.air;
  html += `<div class="block details">
    <div><small>体感温度</small><b>${r0(c.feels)}°</b><span>${c.feels != null && c.temp != null ? (c.feels < c.temp - 1 ? '比实际更冷' : c.feels > c.temp + 1 ? '比实际更热' : '与实际接近') : ''}</span></div>
    <div><small>湿度</small><b>${r0(c.humidity)}%</b><span>${c.humidity >= 80 ? '潮湿' : c.humidity <= 30 ? '干燥' : '舒适'}</span></div>
    <div><small>气压</small><b>${r0(c.pressure)}</b><span>hPa</span></div>
    <div><small>紫外线</small><b>${c.uv != null ? r0(c.uv) : '--'}</b><span>${c.uv == null ? '' : c.uv <= 2 ? '弱' : c.uv <= 5 ? '中等' : c.uv <= 7 ? '强' : '很强'}</span></div>
    <div><small>空气质量</small><b style="color:${aqiColor(air?.aqi)}">${air ? esc(air.display ?? r0(air.aqi)) : '--'}</b><span>${air ? esc([air.category, air.primary].filter(Boolean).join(' · ')) : ''}${air?.standard === 'US' ? ' (美标)' : ''}</span></div>
    <div><small>日出 / 日落</small><b style="font-size:13px;margin-top:4px">${t0?.sunrise ? localHM(t0.sunrise, tz) : '--'}</b><span>${t0?.sunset ? localHM(t0.sunset, tz) : ''}</span></div>
  </div>`;
  // footer
  const S = r.sources || [];
  const by = (st) => S.filter((s) => s.status === st);
  const used = S.filter((s) => s.share > 0).map((s) => `${shortLabel(s.label)} ${Math.round(s.share * 100)}%`);
  const lines = [`数据源（按权重）：${esc(used.join('、'))}`];
  if (by('stale').length) lines.push(`<span class="err">未采集到，沿用旧数据：${esc(by('stale').map((s) => `${shortLabel(s.label)}（${s.ageMin} 分钟前）`).join('、'))}</span>`);
  if (by('failed').length) lines.push(`<span class="err">未采集到：${esc(by('failed').map((s) => shortLabel(s.label)).join('、'))}</span>`);
  if (by('rejected').length) lines.push(`<span class="err">与其他源偏差过大，已剔除：${esc(by('rejected').map((s) => shortLabel(s.label)).join('、'))}</span>`);
  html += `<div class="foot"><div class="src">${lines.join('<br>')}<br>${r.updatedAt ? ago(r.updatedAt) + '更新' : ''}${r.failed ? ' · <span class="err">刷新失败，显示缓存</span>' : ''}${r.testWeights ? ' · 测试权重' : ''}</div>
    <button class="iconbtn ${loc.loading ? 'spin' : ''}" data-act="refresh" title="刷新">${ui.refresh}</button>
    <button class="iconbtn" data-act="settings" title="设置">${ui.gear}</button></div>`;
  return html;
}

function render(dir = 0) {
  const loc = currentLoc();
  const keepScroll = contentEl.querySelector('.more')?.scrollTop || 0;
  const html = loc ? renderLoc(loc) : renderEmpty();
  if (dir && contentEl.firstElementChild) {
    const old = contentEl.firstElementChild;
    old.classList.add(dir > 0 ? 'out-left' : 'out-right');
    setTimeout(() => old.remove(), 300);
    const tmp = document.createElement('div'); tmp.innerHTML = html;
    const page = tmp.firstElementChild;
    page.classList.add(dir > 0 ? 'out-right' : 'out-left');
    contentEl.appendChild(page);
    requestAnimationFrame(() => requestAnimationFrame(() => page.classList.remove('out-left', 'out-right')));
  } else {
    contentEl.innerHTML = html;
    const more = contentEl.querySelector('.more');
    if (more) more.scrollTop = keepScroll;
  }
  cardEl.classList.toggle('collapsed', !S.expanded);
}


// ------------------------------------------------------------------ geometry / hit testing
function cardRect() { return { x: L.PAD, y: L.PAD, w: L.CARD_W, h: S.cardH, r: 28 }; }
function inRoundRect(px, py, { x, y, w, h, r }) {
  if (px < x || py < y || px > x + w || py > y + h) return false;
  const cx = clamp(px, x + r, x + w - r), cy = clamp(py, y + r, y + h - r);
  return (px - cx) ** 2 + (py - cy) ** 2 <= r * r;
}
function padRect(b, p) { return { x: b.left - p, y: b.top - p, w: b.width + 2 * p, h: b.height + 2 * p }; }
const inRect = (x, y, r) => r && x >= r.x && x <= r.x + r.w && y >= r.y && y <= r.y + r.h;
function dotsRect() {
  const d = contentEl.lastElementChild?.querySelector('.dots');
  return d ? padRect(d.getBoundingClientRect(), 2) : null;
}
function hitTest(x, y) {
  if (inRect(x, y, dotsRect())) return 'dots';
  return inRoundRect(x, y, cardRect()) ? 'card' : 'none';
}
// Hover state now comes from the main process, which polls the cursor against the regions reported below and
// switches mouse pass-through itself. (Relying on forwarded mouse events broke once the widget lived on the desktop
// layer: forwarding stopped, the renderer never saw the cursor, and the card could not be clicked any more.)
function updateHover(h) {
  S.hover = h;
  // only an always-on-top card with click-through fades under the pointer (so you can see what's behind it)
  S.targetOpacity = config.layer === 'top' && config.clickThrough && config.glass.fadeLocked && h !== 'none' ? 0.22 : 1;
}
let lastRegions = '';
function reportRegions() {
  const R = (r) => r && { x: Math.round(r.x), y: Math.round(r.y), w: Math.round(r.w), h: Math.round(r.h), r: r.r || 0 };
  const regions = { card: R(cardRect()), dots: R(dotsRect()) };
  const key = JSON.stringify(regions);
  if (key !== lastRegions) { lastRegions = key; window.gw.setRegions(regions); }
}

// ------------------------------------------------------------------ input
document.addEventListener('mousemove', (e) => { if (!S.dragging) updateHover(hitTest(e.clientX, e.clientY)); });
document.addEventListener('mouseleave', () => { if (!S.dragging) updateHover('none'); });
window.gw.onCursorOut(() => { if (!S.dragging) updateHover('none'); });
window.gw.onHover((h) => { if (!S.dragging) updateHover(h); });

// right-click: the widget's own menu (refresh, lock position, layer, settings, hide), like macOS desktop widgets
cardEl.addEventListener('contextmenu', (e) => { e.preventDefault(); window.gw.contextMenu(); });

// Dragging is driven by the main process: it follows the system cursor and the real mouse-button state, so a window
// moving under the pointer can't lose the drag (Chromium dropped pointermoves when the window moved left).
// The renderer only says "pressed here", gets position updates for the jelly effect, and on release learns whether it
// was a drag or a click.
const diag = (...a) => { if (S.diag) console.warn('[diag]', ...a); };
cardEl.addEventListener('pointerdown', (e) => {
  if (e.button !== 0) return;
  if (e.target.closest('button, .dots')) return;
  S.press = { id: e.pointerId, t: performance.now() };
  S.lastPos = { x: window.screenX, y: window.screenY, t: performance.now() };
  window.gw.dragBegin(e.screenX - window.screenX, e.screenY - window.screenY);
});
window.gw.onDragMove(({ x, y }) => {
  if (!S.dragging) { S.dragging = true; setFps(60); }
  const now = performance.now(), lp = S.lastPos, dt = Math.max(1, now - lp.t) / 1000;
  S.vel.x = S.vel.x * 0.6 + ((x - lp.x) / dt) * 0.4; S.vel.y = S.vel.y * 0.6 + ((y - lp.y) / dt) * 0.4;
  S.lastPos = { x, y, t: now };
  S.winOverride = { x, y };
  S.dirty = true;
});
// position locked: a short shake + a hint, so a blocked drag doesn't look like a frozen widget
let toastTimer = null;
function toast(text) {
  let el = document.getElementById('toast');
  if (!el) { el = document.createElement('div'); el.id = 'toast'; cardEl.appendChild(el); }
  el.textContent = text; el.classList.add('on');
  clearTimeout(toastTimer); toastTimer = setTimeout(() => el.classList.remove('on'), 1600);
}
window.gw.onDragBlocked(() => {
  toast('位置已锁定 · 右键可解锁');
  S.vel.x += 900; S.dirty = true; setFps(60);
  setTimeout(() => { S.vel.x -= 1500; S.dirty = true; }, 90);
});
window.gw.onDragEnd(({ moved }) => {
  diag('drag end', moved, 'press', !!S.press, 'released', !!(S.press && S.press.target));
  const press = S.press; S.press = null;
  if (moved) { S.dragging = false; setTimeout(() => { S.winOverride = null; }, 120); }
  else if (press && press.target) onCardClick(press.target);
});
const release = (e) => {
  if (!S.press || e.pointerId !== S.press.id) return;
  S.press.target = { target: e.target, clientY: e.clientY };
  window.gw.dragRelease();   // main answers with drag-end {moved}
};
// only a real pointerup counts: Chromium fires pointercancel when the window moves under the pointer
cardEl.addEventListener('pointerup', release);
cardEl.addEventListener('pointercancel', (e) => diag('pointercancel', e.pointerId));

function onCardClick(e) {
  const act = e.target.closest('[data-act]')?.dataset.act;
  if (act) return;
  if (!weather.length) { window.gw.openSettings(); return; }
  const y = e.clientY - L.PAD;
  if (y < L.CARD_H_COMPACT || !S.expanded) setExpanded(!S.expanded);
}

function switchTo(idx, dir) {
  const n = weather.length;
  if (n < 2) return;
  idx = ((idx % n) + n) % n;
  if (idx === S.cityIndex) return;
  dir = dir || (idx > S.cityIndex ? 1 : -1);
  S.cityIndex = idx;
  window.gw.setCityIndex(idx);
  window.gw.viewCity(weather[idx].id);   // refresh on view if older than 15 min
  render(dir);
}

cardEl.addEventListener('click', (e) => {
  const dot = e.target.closest('.dots i');
  if (dot) { switchTo(Number(dot.dataset.idx)); return; }
  const act = e.target.closest('[data-act]')?.dataset.act;
  if (act === 'refresh') window.gw.refresh();
  if (act === 'settings') window.gw.openSettings();
});

cardEl.addEventListener('wheel', (e) => {
  const onDots = !!e.target.closest('.dots') || S.hover === 'dots';
  const row = !onDots && e.target.closest('.hourly .row');
  if (row) { e.preventDefault(); row.scrollLeft += e.deltaY; return; }
  if (!onDots && e.target.closest('.more')) return; // vertical scroll of the expanded panel
  if (weather.length < 2) return;
  e.preventDefault();
  const now = performance.now();
  if (now - (S.lastWheel || 0) < 350) return;
  S.lastWheel = now;
  const dir = e.deltaY > 0 ? 1 : -1;
  switchTo(S.cityIndex + dir, dir);
}, { passive: false });

async function setExpanded(v) {
  S.expanded = v;
  S.targetH = v ? L.CARD_H_MAX : L.CARD_H_COMPACT;
  cardEl.classList.toggle('collapsed', !v);
  setFps(60);
  const pos = await window.gw.setExpanded(v, S.targetH);
  if (pos) S.dirty = true;
}

// ------------------------------------------------------------------ capture
async function startCapture() {
  stopCapture();
  try {
    display = await window.gw.display();
    const stream = await navigator.mediaDevices.getDisplayMedia({ video: { frameRate: { ideal: 15, max: 60 } }, audio: false });
    S.stream = stream;
    video.srcObject = stream;
    await video.play();
    glass.setSource(video, display.bounds);
    S.fpsMode = null; setFps(15);
    const onFrame = () => { S.newFrame = true; S.dirty = true; if (S.stream === stream) video.requestVideoFrameCallback(onFrame); };
    video.requestVideoFrameCallback(onFrame);
  } catch (e) {
    console.error('capture failed', e);
    glass.setSource(null, { x: 0, y: 0, width: 1, height: 1 });
    S.dirty = true;
    setTimeout(startCapture, 5000);
  }
}
function stopCapture() {
  if (S.stream) { S.stream.getTracks().forEach((t) => t.stop()); S.stream = null; }
}
function setFps(fps) {
  if (S.fpsMode === fps || !S.stream) return;
  S.fpsMode = fps;
  const track = S.stream.getVideoTracks()[0];
  track?.applyConstraints({ frameRate: { ideal: fps, max: fps } }).catch(() => {});
}

// ------------------------------------------------------------------ animation loop
let last = performance.now();
function frame(now) {
  const dt = Math.min(0.05, (now - last) / 1000); last = now;
  let animating = false;

  // card height (critically damped ease)
  if (Math.abs(S.targetH - S.cardH) > 0.3) {
    S.cardH += (S.targetH - S.cardH) * (1 - Math.exp(-dt * 14));
    animating = true;
  } else S.cardH = S.targetH;
  reportRegions();
  // fade
  if (Math.abs(S.targetOpacity - S.opacity) > 0.005) { S.opacity += (S.targetOpacity - S.opacity) * (1 - Math.exp(-dt * 12)); animating = true; }
  else S.opacity = S.targetOpacity;

  // jelly spring driven by drag velocity
  if (!S.dragging) { S.vel.x *= Math.exp(-dt * 10); S.vel.y *= Math.exp(-dt * 10); }
  const j = S.jelly, k = 220, c = 15;
  const tox = clamp(-S.vel.x * 0.006, -10, 10), toy = clamp(-S.vel.y * 0.006, -10, 10);
  const ax = Math.abs(S.vel.x) / 2500, ay = Math.abs(S.vel.y) / 2500;
  const tsx = 1 + clamp(ax, 0, 1) * 0.05 - clamp(ay, 0, 1) * 0.025;
  const tsy = 1 + clamp(ay, 0, 1) * 0.05 - clamp(ax, 0, 1) * 0.025;
  const spring = (x, v, t) => { const a = k * (t - x) - c * v; v += a * dt; return [x + v * dt, v]; };
  [j.ox, j.vx] = spring(j.ox, j.vx, tox);
  [j.oy, j.vy] = spring(j.oy, j.vy, toy);
  [j.sx, j.vsx] = spring(j.sx, j.vsx, tsx);
  [j.sy, j.vsy] = spring(j.sy, j.vsy, tsy);
  const jellyActive = Math.abs(j.ox) + Math.abs(j.oy) + Math.abs(j.sx - 1) + Math.abs(j.sy - 1) + Math.abs(j.vx) + Math.abs(j.vy) > 0.02;
  if (jellyActive) animating = true;

  if (!animating && !S.dragging) setFps(15);

  if (S.dirty || animating || S.dragging) {
    const h = S.cardH;
    cardEl.style.height = `${h}px`;
    cardEl.style.opacity = S.opacity.toFixed(3);
    cardEl.style.transform = jellyActive ? `translate(${j.ox.toFixed(2)}px, ${j.oy.toFixed(2)}px) scale(${j.sx.toFixed(4)}, ${j.sy.toFixed(4)})` : '';
    const speed = Math.hypot(S.vel.x, S.vel.y);
    glass.render({
      card: { cx: L.PAD + L.CARD_W / 2 + j.ox, cy: L.PAD + h / 2 + j.oy, hw: L.CARD_W / 2, hh: h / 2, r: 28, sx: j.sx, sy: j.sy },
      winPos: S.winOverride || { x: window.screenX, y: window.screenY },
      opacity: S.opacity,
      extraDispersion: clamp(speed / 2200, 0, 1) * 0.35,
      newFrame: S.newFrame,
    });
    S.newFrame = false;
    S.dirty = false;
  }
  requestAnimationFrame(frame);
}

// ------------------------------------------------------------------ boot
function applyConfig(c) {
  config = c;
  glass.setParams(c.glass);
  S.dirty = true;
}

(async () => {
  const init = await window.gw.init();
  L = init.layout; S.diag = !!init.diag;
  document.documentElement.style.setProperty('--pad', `${L.PAD}px`);
  document.documentElement.style.setProperty('--card-w', `${L.CARD_W}px`);
  glass = new Glass($('#glass'), { preserve: init.debug });
  applyConfig(init.config);
  weather = init.weather;
  S.cityIndex = init.config.cityIndex || 0;
  S.expanded = !!init.config.expanded;
  S.cardH = S.targetH = S.expanded ? L.CARD_H_MAX : L.CARD_H_COMPACT;
  render();
  requestAnimationFrame(frame);
  startCapture();

  window.gw.onWeather((w) => { weather = w; render(); });
  window.gw.onConfig((c) => { const reorder = JSON.stringify([c.locations, c.homeId]) !== JSON.stringify([config.locations, config.homeId]); applyConfig(c); if (reorder) render(); });
  window.gw.onDisplayChanged(() => startCapture());
  window.gw.onCapture((on) => (on ? startCapture() : stopCapture()));
  window.gw.onDebug((cmd) => {
    if (cmd === 'expand') setExpanded(true);
    if (cmd === 'drag-sim') {
      // synthetic fast horizontal drag, to check jelly deformation + dispersion
      const x0 = window.screenX, y0 = window.screenY, t0 = performance.now();
      S.dragging = true; S.lastPos = { x: x0, y: y0, t: t0 };
      const step = () => {
        const k = Math.min(1, (performance.now() - t0) / 500);
        const x = x0 + 260 * k, now = performance.now(), dt = Math.max(1, now - S.lastPos.t) / 1000;
        S.vel.x = S.vel.x * 0.6 + ((x - S.lastPos.x) / dt) * 0.4;
        S.lastPos = { x, y: y0, t: now }; S.winOverride = { x, y: y0 };
        window.gw.drag(x, y0);
        if (k < 1) requestAnimationFrame(step); else { S.dragging = false; window.gw.dragEnd(); setTimeout(() => { S.winOverride = null; }, 120); }
      };
      step();
    }
  });
  // re-render relative times ("x 分钟前") once a minute
  setInterval(() => { if (S.expanded) render(); }, 60000);
})();
