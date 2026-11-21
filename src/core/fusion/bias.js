// Local bias correction (docs/plan-b-local.md section 3). Every place learns, from nearby airports' measurements,
// how far each source's forecasts are off there, and subtracts it. Parameters: priors.json `bias` (from backtest #2,
// docs/backtest-2.md). Pure functions over a plain JSON state, so the native engine can mirror them one to one.
//
// One state per learning airport ("station"). The forecasts recorded into it are the forecasts AT THE STATION'S
// position (the caller asks each source for the station's coordinates), never the user's spot: the gap between the
// user's spot and the airport is real local climate, not a model error. The bias learned there is applied at the user's
// spot, shrunk by distance and height difference (k = exp(−d/L − |Δz|/H)).
//
// Keys: source × field × lead (hours ahead, priors.bias.leadHours) × local time segment (4 × 6 h solar time).
// Learning: NBM-style decaying average with start-up normalisation:
//     num ← (1−α)·num + α·e,  den ← (1−α)·den + α,  bias = num/den,  n += 1        (e = forecast − measured)
// Applied correction: bias · n/(n+n0) · k · freshness. A lead stays uncorrected while its own recent (decaying) score
// says the correction does not help there ("gate").
//
// Safety (not fitted, see priors bias.staleDays / maxErrorC):
// - Freshness: the decaying average only moves when new samples arrive, so after weeks without data (PC off, airport
//   silent) an old, possibly out-of-season bias would otherwise stay at full strength. Each key remembers the valid time
//   of its newest sample `t`; staleDays after it the correction (and its skill factor) fades with e-folding memoryDays.
// - Bad data: a measurement outside the physically plausible range is not stored, and a forecast error larger than
//   maxErrorC is not learned (a broken report or a broken model run, not a bias).
const P = require('./priors.json');
const { SANE } = require('./fuse');

const B = P.bias;
const H = 3600e3;
const DAY = 24 * H;
const LEADS = B.leadHours;                     // e.g. [1, 3, 6, 12, 24, 48, 72, 120, 168]
const FIELDS = B.fields;                       // e.g. ['temp']
const ALPHA = 1 / (B.memoryDays * (24 / B.segmentHours));
const GATE_ALPHA = 1 / (B.gate.memoryDays * 24);
const LAPSE = P.current.lapseCPerM;

function createState(station) {
  // station: {id, lat, lon, elev}
  return { v: 1, station, created: null, pending: [], obs: {}, table: {}, gate: {} };
}

const hourOf = t => Math.round(t / H) * H;

// local solar time segment 0..3 of a UTC instant at longitude lon
function segment(t, lon) {
  const h = ((new Date(t).getUTCHours() + new Date(t).getUTCMinutes() / 60 + lon / 15) % 24 + 24) % 24;
  return Math.floor(h / B.segmentHours);
}

// lead bin for a forecast `hoursAhead` hours ahead: the largest configured lead not above it (at least the first)
function leadBin(hoursAhead) {
  let b = LEADS[0];
  for (const L of LEADS) if (L <= hoursAhead + 1e-9) b = L;
  return b;
}

const key = (src, field, lead, seg) => `${src}|${field}|${lead}|${seg}`;

// 1 while a key's newest sample is at most staleDays old, then exp(−(age − staleDays)/memoryDays). Keys without `t`
// (stores written before it existed) and calls without `now` count as fresh.
function freshness(c, now, memoryDays = B.memoryDays) {
  if (!c || c.t == null || now == null || !Number.isFinite(now) || B.staleDays == null) return 1;
  const ageDays = (now - c.t) / DAY;
  return Math.exp(-Math.max(0, ageDays - B.staleDays) / memoryDays);
}

// Shrunk bias of one key in one state (0 when nothing has been learned). Exposed for the report.
function stateBias(state, src, field, lead, seg, now) {
  const c = state.table[key(src, field, lead, seg)];
  if (!c || !(c.den > 0) || !c.n) return { bias: 0, n: 0 };
  return { bias: (c.num / c.den) * (c.n / (c.n + B.n0)) * freshness(c, now), n: c.n };
}

// freshness of one key (1 when it does not exist)
function stateFresh(state, src, field, lead, seg, now) {
  return freshness(state.table[key(src, field, lead, seg)], now);
}

// decaying mean absolute error (after correction) of one key, or null before the first sample
function stateMae(state, src, field, lead, seg) {
  const c = state.table[key(src, field, lead, seg)];
  return c && c.den > 0 && c.n ? (c.ad || 0) / c.den : null;
}

function gateOpen(state, lead) {
  const g = state.gate[lead];
  return !!g && g.n >= B.gate.minSamples && g.bc < g.raw;
}

// distance/height shrink factor for applying station-learned bias at a spot: k0 · exp(−d/L − |Δz|/H). Backtest #2:
// k0 ≈ 0.5 (half of an airport's bias is the airport's own), no measurable decay with distance within 200 km
// (distanceKm null), but a steep one with height difference (H ≈ 25 m).
function shrink(distKm, dz) {
  if (!(distKm <= B.maxStationKm)) return 0;
  const L = B.distanceKm == null ? Infinity : B.distanceKm;
  const Hm = B.heightM == null ? Infinity : B.heightM;
  return B.k0 * Math.exp(-distKm / L - Math.abs(dz || 0) / Hm);
}

// Correction to SUBTRACT from `src`'s forecast of `field` valid at `t`, issued `hoursAhead` before, at a spot whose
// learning stations are `learn` = [{state, k}] (k from shrink()). Combines several stations as a k-weighted mean,
// scaled by Σk²/Σk (one station: k·bias). Returns {value, n, status} — status 'active' | 'learning' | 'none' | 'off'
// ('off': beyond maxLeadHours, where backtest #2 found the transferred correction harmful). `now` (for freshness)
// defaults to the issue time t − hoursAhead.
function correctionFor(learn, src, field, t, hoursAhead, lon, now = t - hoursAhead * H) {
  if (!learn || !learn.length) return { value: 0, n: 0, status: 'none' };
  if (hoursAhead > B.maxLeadHours) return { value: 0, n: 0, status: 'off' };   // too far ahead: correcting hurt there
  const lead = leadBin(hoursAhead), seg = segment(t, lon);
  let num = 0, ksum = 0, k2 = 0, n = 0, open = false;
  for (const { state, k } of learn) {
    if (!(k > 0)) continue;
    const b = stateBias(state, src, field, lead, seg, now);
    if (gateOpen(state, lead)) open = true;
    num += k * b.bias; ksum += k; k2 += k * k; n += b.n;
  }
  if (!(ksum > 0)) return { value: 0, n: 0, status: 'none' };
  if (!n) return { value: 0, n: 0, status: 'learning' };
  if (!open) return { value: 0, n, status: 'learning' };
  return { value: (num / ksum) * (k2 / ksum), n, status: 'active' };
}

// Store the station-position forecasts of this refresh. `sources`: fused-source objects ({source, hourly:[{t, temp,
// ...}]}) fetched for the station's coordinates. One entry per source × lead × valid hour (the first one seen wins, so
// refreshing every 15 min does not multiply samples). `c` = the correction known at issue time, kept so the gate can
// later compare corrected vs raw.
function record(state, sources, now) {
  if (state.created == null) state.created = now;
  const seen = new Set(state.pending.map(p => `${p.s}|${p.lead}|${p.t}`));
  const base = Math.floor(now / H) * H;
  const lon = state.station.lon;
  for (const s of sources || []) {
    if (!s || s.error || s.na || !s.hourly) continue;
    for (const L of LEADS) {
      const t = base + L * H;
      const h = s.hourly.find(x => hourOf(x.t) === t);
      if (!h) continue;
      const id = `${s.source}|${L}|${t}`;
      if (seen.has(id)) continue;
      const v = {}, c = {};
      for (const f of FIELDS) {
        if (h[f] == null || !Number.isFinite(h[f])) continue;
        v[f] = h[f];
        // the correction as known at issue time, whether or not the gate lets it through: the gate compares
        // exactly this against raw, so it must be scored even while closed (else it could never open)
        c[f] = stateBias(state, s.source, f, L, segment(t, lon), now).bias;
      }
      if (!Object.keys(v).length) continue;
      state.pending.push({ s: s.source, lead: L, t, v, c });
      seen.add(id);
    }
  }
}

// Store a measurement at the station: {t, temp, ...} in the same units as the forecasts. Kept per hour (report within
// ±10 min of the hour; the one closest to the hour wins). Values outside the plausible range (fuse.js SANE) are
// dropped; a report with no usable value is not stored, so it cannot block a good one for the same hour. The hour's
// wet/dry truth (popcal.js addReports) is kept.
function addObs(state, o) {
  if (!o || !Number.isFinite(o.t)) return;
  const h = hourOf(o.t), off = Math.abs(o.t - h);
  if (off > 10 * 60e3) return;
  const cur = state.obs[h];
  if (cur && cur.off <= off) return;
  const rec = { off };
  const sane = (f, v) => !SANE[f] || (v >= SANE[f][0] && v <= SANE[f][1]);
  for (const f of FIELDS) if (o[f] != null && Number.isFinite(o[f]) && sane(f, o[f])) rec[f] = o[f];
  if (!FIELDS.some(f => f in rec)) return;
  if (cur && cur.wet != null) rec.wet = cur.wet;
  state.obs[h] = rec;
}

// Learn from every recorded forecast whose valid hour has a measurement. Call after addObs/record; idempotent.
function update(state) {
  const lon = state.station.lon;
  const groups = new Map();   // lead|t -> [{v, c}] per field, for the gate
  for (const p of state.pending) {
    if (p.done) continue;
    const o = state.obs[p.t];
    if (!o || !FIELDS.some(f => o[f] != null)) continue;   // an hour known only as wet/dry has no temperature yet
    p.done = true;
    const seg = segment(p.t, lon);
    for (const f of FIELDS) {
      if (p.v[f] == null || o[f] == null) continue;
      const e = p.v[f] - o[f];
      if (B.maxErrorC != null && Math.abs(e) > B.maxErrorC) continue;   // a broken report or model run, not a bias
      const k = key(p.s, f, p.lead, seg);
      const c = state.table[k] || (state.table[k] = { num: 0, den: 0, n: 0, ad: 0 });
      const bprev = c.den > 0 ? c.num / c.den : 0;
      c.ad = (1 - ALPHA) * (c.ad || 0) + ALPHA * Math.abs(e - bprev);   // decaying MAE after correction
      c.num = (1 - ALPHA) * c.num + ALPHA * e;
      c.den = (1 - ALPHA) * c.den + ALPHA;
      c.n += 1;
      c.t = Math.max(c.t || 0, p.t);   // newest sample, for freshness
      if (f === FIELDS[0]) {
        const gk = `${p.lead}|${p.t}`;
        if (!groups.has(gk)) groups.set(gk, { lead: p.lead, y: o[f], raw: [], bc: [] });
        groups.get(gk).raw.push(p.v[f]); groups.get(gk).bc.push(p.v[f] - (p.c?.[f] || 0));
      }
    }
  }
  // gate: decaying MAE of the equal-weight mean, raw vs corrected-as-issued, per lead (first field only)
  const mean = a => a.reduce((x, y) => x + y, 0) / a.length;
  for (const g of groups.values()) {
    const st = state.gate[g.lead] || (state.gate[g.lead] = { rawN: 0, bcN: 0, den: 0, n: 0, raw: 0, bc: 0 });
    st.rawN = (1 - GATE_ALPHA) * st.rawN + GATE_ALPHA * Math.abs(mean(g.raw) - g.y);
    st.bcN = (1 - GATE_ALPHA) * st.bcN + GATE_ALPHA * Math.abs(mean(g.bc) - g.y);
    st.den = (1 - GATE_ALPHA) * st.den + GATE_ALPHA;
    st.n += 1;
    st.raw = st.rawN / st.den; st.bc = st.bcN / st.den;
  }
}

// Keep the store small: a recorded forecast is only needed until its valid hour has been scored (a report can come a
// little late, so 2 days of grace); measurements are kept keepDays; the bias table itself is kept.
function prune(state, now) {
  const cut = now - B.keepDays * 86400e3;
  state.pending = state.pending.filter(p => p.t >= now - 2 * 86400e3);
  for (const h of Object.keys(state.obs)) if (Number(h) < cut) delete state.obs[h];
  return state;
}

// Apply the learned corrections to this refresh's sources at the user's spot, before fuse(). `learn` = [{state, k,
// distKm}] for the spot's learning stations (nearest first). Measurements (observed with a station position) are never
// corrected. Corrects hourly temperatures, daily max/min (at local 14:00 / 05:00 of that day) and a model's "now"
// (first lead bin). Each source gets `bias: {status, value, n, station, distKm}` for the 数据源 panel; value is the
// correction subtracted from its next-hour temperature (status: active | learning | none).
//
// Local skill weights (backtest #2 question 6): each temperature value also gets `lw`, a factor on its fusion weight,
//     lw = ½ + ½ · inv / mean(inv over the sources that have a score at that hour),  inv = 1 / max(MAE, 0.3)²
// with MAE the decaying error after correction at the nearest learning station for that lead and time of day. This is
// the "shrunk halfway to equal weights" rule; a source without a score yet gets 1. Backtest #2 measured this rule after
// 45 days of scores; with only a few, one lucky hour gave a source half the weight. So the step away from 1 is also
// shrunk by the score's own sample count, n/(n+n0) (the same start-up shrinkage as the correction), and a stale score
// fades back towards 1 with the same freshness as the correction:
//     lw = 1 + n/(n+n0) · freshness · (½ + ½ · inv/mean − 1)
function applyToSources(sources, learn, { now = Date.now(), lon = 0, tzOffset = 0 } = {}) {
  const near = (learn || []).find(l => l.k > 0);
  const scoreSt = (learn || [])[0]?.state || null;
  const where = near ? { station: near.state.station.id, distKm: Math.round(near.distKm * 10) / 10 } : {};
  const eligible = s => s && !s.error && !s.na && !(s.observed && s.obs);
  const hoursAhead = t => Math.max(0, (t - now) / H);
  const localT = (date, hh) => Date.parse(`${date}T${String(hh).padStart(2, '0')}:00:00Z`) - tzOffset * 1000;
  const inv = (s, t) => {
    if (!scoreSt) return null;
    const m = stateMae(scoreSt, s.source, 'temp', leadBin(hoursAhead(t)), segment(t, lon));
    return m == null ? null : 1 / Math.max(m, 0.3) ** 2;
  };
  // mean inv per instant over all eligible sources that have a score then
  const meanInv = new Map();
  const meanAt = (t) => {
    if (!meanInv.has(t)) {
      const xs = sources.filter(eligible).map(s => inv(s, t)).filter(v => v != null);
      meanInv.set(t, xs.length ? xs.reduce((a, b) => a + b, 0) / xs.length : null);
    }
    return meanInv.get(t);
  };
  const lw = (s, t) => {
    const v = inv(s, t), m = meanAt(t);
    if (v == null || !(m > 0)) return 1;
    const c = scoreSt.table[key(s.source, 'temp', leadBin(hoursAhead(t)), segment(t, lon))];
    const w = (c.n / (c.n + B.n0)) * freshness(c, now);
    return 1 + w * (0.5 + 0.5 * v / m - 1);
  };
  return sources.map((s) => {
    if (!eligible(s)) return s;
    const corr = t => correctionFor(learn, s.source, 'temp', t, hoursAhead(t), lon, now);
    const head = corr(Math.floor(now / H) * H + H);
    const fix = (v, t) => (v == null || !Number.isFinite(v) ? v : v - corr(t).value);
    return {
      ...s,
      current: s.current ? { ...s.current, temp: fix(s.current.temp, now), lw: lw(s, now) } : s.current,
      hourly: (s.hourly || []).map(h => ({ ...h, temp: fix(h.temp, h.t), lw: lw(s, h.t) })),
      daily: (s.daily || []).map((d) => {
        const tMax = localT(d.date, 14), tMin = localT(d.date, 5);
        return { ...d, max: fix(d.max, tMax), min: fix(d.min, tMin), lwMax: lw(s, tMax), lwMin: lw(s, tMin) };
      }),
      bias: { status: head.status, value: Math.round(head.value * 100) / 100, n: head.n, ...where },
    };
  });
}

module.exports = {
  applyToSources, createState, record, addObs, update, prune, correctionFor, shrink, segment, leadBin, stateBias, stateMae,
  stateFresh, freshness, gateOpen, LAPSE,
};
