// Multi-source fusion: weighted means with robust outlier rejection for numbers,
// weighted voting for conditions ("better to over-report rain than miss it").
// Design notes: docs/README.md (the engine on one page). Test evidence: docs/backtest-2026-11-19.md.
const { CATEGORIES, DETAIL_ORDER, windDirZh, beaufort } = require('../codes');
const {
  BASE_WEIGHTS, WEIGHTS_ARE_TEST, LAPSE, MAX_OBS_AGE_MIN, forecastWeight, modelMeanVar, obsVar, obsToModelRatio, OBS_WEIGHTING,
} = require('./priors');
const P_DEFAULT_VOTE = require('./priors.json').forecast.default;
// rain/no-rain shares for hours and days (backtest #5); missing → the old 0.4
const PRECIP_CALL = { hourlyWetShare: 0.4, dailyWetShare: 0.4, ...(require('./priors.json').precipCall || {}) };

// physically plausible ranges: anything outside is a broken value, not weather
const SANE = {
  temp: [-90, 60], feels: [-100, 70], max: [-90, 60], min: [-90, 60], humidity: [0, 100],
  wind: [0, 400], pressure: [850, 1100], pop: [0, 100], uv: [0, 20], windDeg: [0, 360],
};
// minimum disagreement before something counts as an outlier (so 3 nearly-equal sources don't reject a 4th at +0.5°)
const TOL = { temp: 3, feels: 4, humidity: 15, wind: 10, pressure: 5, max: 3, min: 3, pop: 40, uv: 3 };

// stale data (a source failed this round, its last good result is reused) loses weight linearly with age
const STALE_MAX = { current: 90 * 60e3, forecast: 6 * 3600e3 };
const staleFactor = (ageMs, kind) => (ageMs > 0 ? Math.max(0, 1 - ageMs / STALE_MAX[kind]) : 1);

const median = (a) => { const s = [...a].sort((x, y) => x - y), m = s.length >> 1; return s.length % 2 ? s[m] : (s[m - 1] + s[m]) / 2; };

// items: [{v, w, s}] -> {value, spread, n, kept: [s], rejected: [s]}
// Outliers are judged against the UNWEIGHTED median: a dominant source gets one vote here, so if it breaks
// (e.g. returns 35° while everyone else says 21°) it is rejected instead of dragging the others out.
function fuseNumber(items, field) {
  const rejected = [];
  const range = SANE[field];
  let xs = items.filter((i) => {
    if (i.v == null || !Number.isFinite(i.v) || !(i.w > 0)) return false;
    if (range && (i.v < range[0] || i.v > range[1])) { if (i.s) rejected.push(i.s); return false; }
    return true;
  });
  if (!xs.length) return { value: null, spread: null, n: 0, kept: [], rejected };
  if (xs.length >= 3) {
    const med = median(xs.map((i) => i.v));
    const mad = median(xs.map((i) => Math.abs(i.v - med))) * 1.4826;
    const tol = TOL[field] ?? Infinity;
    const lim = Math.max(3 * mad, tol);
    // only a LONE value is an outlier: if another source agrees with it, the spread is real disagreement
    // between models (keep both camps and let ±spread show it), not a broken source
    const supported = (i) => xs.some((j) => j !== i && Math.abs(j.v - i.v) <= Math.max(tol / 2, mad));
    const kept = xs.filter((i) => Math.abs(i.v - med) <= lim || supported(i));
    if (kept.length) { for (const i of xs) if (!kept.includes(i) && i.s) rejected.push(i.s); xs = kept; }
  }
  const W = xs.reduce((a, b) => a + b.w, 0);
  const mean = xs.reduce((a, b) => a + b.v * b.w, 0) / W;
  const variance = xs.reduce((a, b) => a + b.w * (b.v - mean) ** 2, 0) / W;
  return { value: mean, spread: Math.sqrt(variance), n: xs.length, kept: xs.map((i) => i.s), rejected };
}

function fuseAngle(items) {
  let x = 0, y = 0;
  for (const i of items) {
    if (i.v == null || !Number.isFinite(i.v) || !(i.w > 0)) continue;
    const r = (i.v * Math.PI) / 180; x += Math.sin(r) * i.w; y += Math.cos(r) * i.w;
  }
  if (!x && !y) return null;
  return ((Math.atan2(x, y) * 180) / Math.PI + 360) % 360;
}

// items: [{cat, w}]
// wetShare: the weight share that must say precipitation before precipitation is shown. Backtest #5: 0.5 for hours and
// 0.7 for days (priors precipCall); the default 0.4 stays for current conditions, which were not tested. A small margin
// keeps "3 of 6 equal sources" at exactly 50 %.
function fuseCategory(items, wetShare = 0.4) {
  const xs = items.filter(i => i.cat && CATEGORIES[i.cat] && i.w > 0);
  if (!xs.length) return null;
  const W = xs.reduce((a, b) => a + b.w, 0);
  const pw = xs.filter(i => CATEGORIES[i.cat].precip).reduce((a, b) => a + b.w, 0);
  const pool = pw / W >= wetShare - 1e-9 ? xs.filter(i => CATEGORIES[i.cat].precip) : xs.filter(i => !CATEGORIES[i.cat].precip);
  const score = {};
  for (const i of pool) score[i.cat] = (score[i.cat] || 0) + i.w;
  return Object.keys(score).sort((a, b) => score[b] - score[a] || CATEGORIES[b].sev - CATEGORIES[a].sev)[0];
}

// items: [{cat, detail, w}], cat: the fused category. The finer word (docs/settings-i18n.md 6.1) shown only when most of
// the weight that voted for `cat` also gives that detail; sources without one count as "plain", and plain wins ties, so
// one source alone never adds a stronger claim (大暴雨) to what the others say.
function catAndDetail(items, wetShare) {
  const cat = fuseCategory(items, wetShare);
  return { cat, detail: fuseDetail(items, cat) };
}

function fuseDetail(items, cat) {
  if (!cat) return null;
  const score = new Map([[null, 0]]);
  for (const i of items) if (i.cat === cat && i.w > 0) score.set(i.detail || null, (score.get(i.detail || null) || 0) + i.w);
  let best = null;
  for (const [d, w] of score) {
    if (d === null) continue;
    const b = score.get(best);
    if (w > b + 1e-9 || (best !== null && Math.abs(w - b) <= 1e-9 && DETAIL_ORDER.indexOf(d) > DETAIL_ORDER.indexOf(best))) best = d;
  }
  return best;
}

// which error model a current-conditions field uses (priors.js MODEL_CURRENT / OBS)
const ERR_FIELD = { temp: 'temp', feels: 'temp', humidity: 'humidity', wind: 'wind', windDeg: 'wind', pressure: 'pressure' };

// sources: [{source, label, current, hourly, daily, staleAgeMs?}]   usable data
//          [{source, label, error}]                                   failed, no usable fallback
//          [{source, label, na: true, reason}]                        not applicable here (never requested)
// A source counts as an observation only when `observed: true` and it carries its own station position
// `obs: {distKm, elev, station}`; otherwise its "now" is one model-like vote. `elevation` is the location's own
// height (from Open-Meteo's DEM). `obsWeighting` overrides priors current.obsWeighting ('vote' | 'variance').
// Items may carry `lw` (hourly, current) / `lwMax`, `lwMin` (daily): local skill factors on temperature weights.
function fuse(sources, { userWeights = {}, now = Date.now(), tzOffset = 0, elevation = null, obsWeighting = OBS_WEIGHTING } = {}) {
  const ok = sources.filter(s => s && !s.error && !s.na);
  const user = s => (userWeights && userWeights[s.source] != null ? Number(userWeights[s.source]) : 1);
  // sources of one model family share one vote: e.g. three HARMONIE runs count like one model, not three
  const famSize = {};
  for (const s of ok) famSize[s.upstream || s.source] = (famSize[s.upstream || s.source] || 0) + 1;
  const fam = s => 1 / (famSize[s.upstream || s.source] || 1);
  const wf = s => forecastWeight(s.source) * user(s) * fam(s) * staleFactor(s.staleAgeMs, 'forecast');
  const localDate = t => new Date(t + tzOffset * 1000).toISOString().slice(0, 10);

  // ---- daily
  const dayMap = new Map();
  for (const s of ok) for (const d of s.daily || []) {
    if (!dayMap.has(d.date)) dayMap.set(d.date, []);
    dayMap.get(d.date).push({ src: s, d });
  }
  const today = localDate(now);
  const daily = [...dayMap.keys()].sort().filter(k => k >= today).slice(0, 7).map(date => {
    const L = dayMap.get(date);
    // `lwMax` / `lwMin`: local skill factors on the temperature weights (bias.js applyToSources), 1 when absent
    const lwOf = (x, f) => (f === 'max' ? x.d.lwMax : f === 'min' ? x.d.lwMin : null) ?? 1;
    const pick = f => L.map(x => ({ v: x.d[f], w: wf(x.src) * lwOf(x, f), s: x.src.source }));
    const om = L.find(x => x.src.source === 'om_best')?.d || L[0].d;
    const qw = L.find(x => x.src.source === 'qw')?.d;
    return {
      date,
      max: fuseNumber(pick('max'), 'max').value,
      min: fuseNumber(pick('min'), 'min').value,
      pop: fuseNumber(pick('pop'), 'pop').value,
      ...catAndDetail(L.map(x => ({ cat: x.d.cat, detail: x.d.detail, w: wf(x.src) })), PRECIP_CALL.dailyWetShare),
      sunrise: qw?.sunrise || om.sunrise, sunset: qw?.sunset || om.sunset,
      uv: fuseNumber(pick('uv'), 'uv').value,
    };
  });
  const sunFor = t => daily.find(d => d.date === localDate(t));
  const isDayAt = t => {
    const d = sunFor(t);
    if (!d || !d.sunrise || !d.sunset) { const h = new Date(t + tzOffset * 1000).getUTCHours(); return h >= 6 && h < 18; }
    return t >= d.sunrise && t < d.sunset;
  };

  // ---- hourly (next 24h starting at the current hour)
  const H = 3600e3;
  const startHour = Math.floor(now / H) * H;
  const hourMap = new Map();
  for (const s of ok) for (const h of s.hourly || []) {
    const k = Math.round(h.t / H) * H;
    if (k < startHour || k >= startHour + 25 * H) continue;
    if (!hourMap.has(k)) hourMap.set(k, []);
    hourMap.get(k).push({ src: s, h });
  }
  const hourly = [...hourMap.keys()].sort((a, b) => a - b).slice(0, 25).map(t => {
    const L = hourMap.get(t);
    return {
      t,
      temp: fuseNumber(L.map(x => ({ v: x.h.temp, w: wf(x.src) * (x.h.lw ?? 1), s: x.src.source })), 'temp').value,
      pop: fuseNumber(L.map(x => ({ v: x.h.pop, w: wf(x.src), s: x.src.source })), 'pop').value,
      ...catAndDetail(L.map(x => ({ cat: x.h.cat, detail: x.h.detail, w: wf(x.src) })), PRECIP_CALL.hourlyWetShare),
      isDay: isDayAt(t),
    };
  });

  // ---- current: models get one vote each; so does a measurement (priors current.obsWeighting, backtest #2)
  const C = ok.filter(s => s.current);
  // only a source that carries its own station position is an observation; every other "now" is one model-like vote
  const isObs = s => !!s.observed && !!s.obs;
  const modelW = s => forecastWeight(s.source) * user(s) * fam(s) * staleFactor(s.staleAgeMs, 'current');
  const models = C.filter(s => !isObs(s) && modelW(s) > 0);
  const W_M = models.reduce((a, s) => a + modelW(s), 0);
  const nFam = new Set(models.map(s => s.upstream || s.source)).size;
  const obsMeta = new Map(C.filter(isObs).map((s) => {
    const meta = s.obs;
    const dz = meta.elev != null && elevation != null ? meta.elev - elevation : 0;
    const ageMin = Math.max(0, (now - (s.current.time || now)) / 60e3);
    return [s, { station: meta.station || null, distKm: meta.distKm ?? 0, dz, ageMin }];
  }));
  // the same station reported through two services (e.g. NWS and METAR both reading KJFK) is one measurement
  const stationKey = s => String(obsMeta.get(s).station || '').toUpperCase().replace(/^K(?=[A-Z0-9]{3}$)/, '') || null;
  const perStation = {};
  for (const s of obsMeta.keys()) { const k = stationKey(s); if (k) perStation[k] = (perStation[k] || 0) + 1; }
  const wcField = (s, f) => {
    const ef = ERR_FIELD[f] || 'temp';
    if (!isObs(s)) return modelW(s) * (ef === 'temp' ? (s.current.lw ?? 1) : 1);   // lw: local skill (bias.js)
    const o = obsMeta.get(s);
    if (o.ageMin > MAX_OBS_AGE_MIN) return 0;
    const dup = perStation[stationKey(s)] || 1;
    // 'vote' (backtest #2): a measurement counts like one more forecast. 'variance': weighed against the models' mean
    // (priors.js header); kept for when local data can support it. No models: inverse variance alone.
    const w = obsWeighting === 'vote' ? P_DEFAULT_VOTE
      : W_M > 0 ? W_M * obsToModelRatio(ef, modelMeanVar(ef, nFam), obsVar(ef, o)) : 1 / obsVar(ef, o);
    return (user(s) * w) / dup;
  };
  const wc = s => wcField(s, 'temp');
  // an observation's temperature is moved to the location's height (station 300 m higher → about 2° colder there)
  const valueAt = (s, f) => {
    const v = s.current[f];
    if (v == null || f !== 'temp' || !isObs(s)) return v;
    return v + LAPSE * obsMeta.get(s).dz;
  };
  const field = f => C.map(s => ({ v: valueAt(s, f), w: wcField(s, f), s: s.source }));
  const temp = fuseNumber(field('temp'), 'temp');
  const wind = fuseNumber(field('wind'), 'wind').value;
  const windDeg = fuseAngle(field('windDeg'));
  const qwc = C.find(s => s.source === 'qw' && !s.staleAgeMs)?.current;
  const tempRejected = new Set(temp.rejected);
  const votes = C.filter(s => !tempRejected.has(s.source)).map(s => ({ cat: s.current.cat, detail: s.current.detail, w: wc(s) }));
  const cat = fuseCategory(votes);
  const detail = fuseDetail(votes, cat);
  const current = C.length ? {
    temp: temp.value, spread: temp.n > 1 ? temp.spread : null, n: temp.n,
    feels: fuseNumber(field('feels'), 'feels').value,
    humidity: fuseNumber(field('humidity'), 'humidity').value,
    pressure: fuseNumber(field('pressure'), 'pressure').value,
    wind, windDeg, windDir: windDirZh(windDeg), windScale: beaufort(wind),
    cat, detail, catZh: cat ? (qwc && qwc.cat === cat && qwc.text ? qwc.text : CATEGORIES[cat].zh) : '',
    uv: qwc?.uv ?? daily[0]?.uv ?? null, visibility: qwc?.visibility ?? null,
    isDay: isDayAt(now),
  } : null;

  // ---- per-source report (for the card footer and the settings "数据源" panel)
  const keptW = C.filter(s => temp.kept.includes(s.source)).reduce((a, s) => a + wc(s), 0);
  // shares per forecast horizon: the mean share each source really has in the fused temperatures, with its local skill
  // factor and after outlier rejection: over the next 48 hours, and over the max and min of days 3–7. A source that
  // stops early (regional models after 2–3 days) has 0 in the hours and days it does not reach.
  const meanShares = (groups) => {
    const sum = new Map();
    let n = 0;
    for (const { items, field } of groups) {
      const { kept } = fuseNumber(items, field);
      const votes = items.filter(i => i.v != null && Number.isFinite(i.v) && i.w > 0 && kept.includes(i.s));
      const total = votes.reduce((a, i) => a + i.w, 0);
      if (!(total > 0)) continue;
      n++;
      for (const i of votes) sum.set(i.s, (sum.get(i.s) || 0) + i.w / total);
    }
    return s => (n ? (sum.get(s.source) || 0) / n : 0);
  };
  const hours48 = new Map();
  for (const s of ok) for (const h of s.hourly || []) {
    const k = Math.round(h.t / H) * H;
    if (!(k >= startHour && k < startHour + 48 * H)) continue;
    if (!hours48.has(k)) hours48.set(k, { field: 'temp', items: [] });
    hours48.get(k).items.push({ v: h.temp, w: wf(s) * (h.lw ?? 1), s: s.source });
  }
  const far = daily.slice(2, 7).flatMap(({ date }) => [['max', 'lwMax'], ['min', 'lwMin']].map(([field, lw]) => ({
    field, items: dayMap.get(date).map(x => ({ v: x.d[field], w: wf(x.src) * (x.d[lw] ?? 1), s: x.src.source })),
  })));
  const shareH48 = meanShares([...hours48.keys()].sort((a, b) => a - b).map(k => hours48.get(k)));
  const shareD37 = meanShares(far);
  const report = sources.filter(Boolean).map((s) => {
    const usable = ok.includes(s);
    const status = s.na ? 'na' : !usable ? 'failed' : tempRejected.has(s.source) ? 'rejected' : s.staleAgeMs ? 'stale' : 'ok';
    const w = usable && s.current ? wc(s) : 0;
    return {
      source: s.source, label: s.label, status, ok: usable,
      error: s.error || (s.na ? s.reason || '此地点不适用' : null) || s.staleError || null,
      temp: usable && s.current ? valueAt(s, 'temp') : null,
      weight: usable ? Math.round(w * 100) / 100 : null,
      obs: usable && s.current && isObs(s) ? (({ station, distKm, dz, ageMin }) => ({
        station, distKm: Math.round(distKm * 10) / 10, dz: Math.round(dz), ageMin: Math.round(ageMin),
      }))(obsMeta.get(s)) : null,
      share: usable && keptW > 0 && temp.kept.includes(s.source) ? w / keptW : 0,
      shares: { h48: usable ? shareH48(s) : 0, d37: usable ? shareD37(s) : 0 },
      ageMin: s.staleAgeMs ? Math.round(s.staleAgeMs / 60e3) : 0,
      bias: s.bias || null,   // local bias correction applied before fusion (bias.js applyToSources)
    };
  }).sort((a, b) => (b.share - a.share) || ((b.weight ?? -1) - (a.weight ?? -1)));

  return { current, hourly, daily, tzOffset, sources: report, testWeights: WEIGHTS_ARE_TEST };
}

module.exports = { fuse, BASE_WEIGHTS, fuseNumber, fuseCategory, fuseDetail, staleFactor, SANE };
