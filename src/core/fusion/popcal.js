// Local calibration of hourly precipitation probability (docs/backtest-3.md section 9). Every source's pop is too high
// almost everywhere; each place learns at its learning airport how often it actually rained when a source said p %,
// and moves the source's p accordingly. Parameters: priors.json `popCal`.
//
// The state lives in the same per-airport store as the temperature bias (bias.js createState): `popPending`,
// `popTable`, `popGate`, and `obs[hour].wet` (0/1, from all reports within (hour − 55 min, hour + 5 min]).
//
// Keys: source × lead (bias.leadHours bins) × probability bin (popCal.binEdges, in %: [0], (0, 10], (10, 20] … (90, 100]).
// One table for the whole day (no time-of-day segments: backtest #3 found them worse for rain).
// Learning: decaying average of e = p/100 − wet, decaying with TIME, not with samples (high-probability bins see few
// samples; per-sample decay would make their memory months long):
//     before adding a sample at valid time s: num, den ×= (1−α)^((s − t)/1 h), t = s;  then num += α·e, den += α
//     (a sample older than t is added with weight α·(1−α)^((t − s)/1 h) instead)
//     α = 1/(memoryDays·24);  n = den(now)/α  (the decayed number of samples)
// Applied: p' = clamp(p − k·100·(num/den)·n/(n+n0)·freshness, 0, 100), k = popCal.k0 within maxStationKm (no distance
// or height decay: the bias is the model's, not the airport's). Gate per lead, like bias.js: the decaying Brier score
// of the equal-weight mean of the sources that have a weight, raw vs corrected-as-issued; the correction is used only
// while it is better.
// Learning changes how likely precipitation is, never whether a source mentions it: an hour for which no weighted source gives a
// probability above bin 0 or a precipitation category keeps its 0 % (backtest #11 part B, docs/backtest-11.md).
const P = require('./priors.json');
const { CATEGORIES } = require('../codes');
const { freshness, leadBin, recordHours, used } = require('./bias');

const C = P.popCal;
const H = 3600e3;
const ALPHA = 1 / (C.memoryDays * 24);
const GATE_ALPHA = 1 / (C.gate.memoryDays * 24);

const hourOf = t => Math.round(t / H) * H;
const clamp = v => Math.max(0, Math.min(100, v));
const key = (src, lead, bin) => `${src}|pop|${lead}|${bin}`;

// probability bin of p (%): the number of bin edges below it ([0] → 0, (0, 10] → 1, … (90, 100] → 10)
function popBin(p) {
  let b = 0;
  for (const e of C.binEdges) if (p > e) b++;
  return b;
}

function ensure(state) {
  if (!state.popPending) state.popPending = [];
  if (!state.popTable) state.popTable = {};
  if (!state.popGate) state.popGate = {};
  return state;
}

// decayed weight sum of a cell at `now` (its own clock when now is missing)
function cellDen(c, now) {
  if (!c) return 0;
  const hours = now == null || !Number.isFinite(now) ? 0 : Math.max(0, (now - c.t) / H);
  return c.den * (1 - ALPHA) ** hours;
}

// Learned shift of one key, in probability points (p − shift is the calibrated value; 0 when nothing is learned):
// 100·bias·n/(n+n0)·freshness, with n the decayed number of samples at `now`.
function stateShift(state, src, lead, bin, now) {
  const c = state.popTable && state.popTable[key(src, lead, bin)];
  if (!c || !(c.den > 0)) return { shift: 0, n: 0 };
  const n = cellDen(c, now) / ALPHA;
  const fresh = freshness(c, now, C.memoryDays);
  return { shift: 100 * (c.num / c.den) * (n / (n + C.n0)) * fresh, n };
}

function gateOpen(state, lead) {
  const g = state.popGate && state.popGate[lead];
  return !!g && g.n >= C.gate.minSamples && g.bc < g.raw;
}

// Transfer factor from a learning airport to the spot: k0 within maxStationKm, nothing beyond (backtest #3 section 7).
function shrink(distKm) {
  return distKm <= C.maxStationKm ? C.k0 : 0;
}

// Calibrated value of `src`'s p (%) valid at t, issued hoursAhead before, at a spot with learning stations `learn` =
// [{state, k}]. Several stations combine like bias.js (k-weighted mean, scaled by Σk²/Σk). Returns {value: the shift
// subtracted, n, status}: 'active' | 'learning' | 'none' | 'off' (beyond popCal.maxLeadHours).
function correctionFor(learn, src, p, hoursAhead, now) {
  if (!learn || !learn.length || p == null || !Number.isFinite(p)) return { value: 0, n: 0, status: 'none' };
  if (hoursAhead > C.maxLeadHours) return { value: 0, n: 0, status: 'off' };
  const lead = leadBin(hoursAhead), bin = popBin(p);
  let num = 0, ksum = 0, k2 = 0, n = 0, open = false;
  for (const { state, k } of learn) {
    if (!(k > 0)) continue;
    const s = stateShift(state, src, lead, bin, now);
    if (gateOpen(state, lead)) open = true;
    num += k * s.shift; ksum += k; k2 += k * k; n += s.n;
  }
  if (!(ksum > 0)) return { value: 0, n: 0, status: 'none' };
  if (!(n > 0)) return { value: 0, n: 0, status: 'learning' };
  if (!open) return { value: 0, n, status: 'learning' };
  // never move p outside 0–100
  const shift = (num / ksum) * (k2 / ksum);
  return { value: p - clamp(p - shift), n, status: 'active' };
}

// Store the station-position pop forecasts of this refresh (like bias.js: every hour of every lead bin, the latest one
// fetched inside the bin wins). `c` = the shift known at issue time (at the station itself), kept for the gate.
function record(state, sources, now) {
  ensure(state);
  const index = new Map(state.popPending.map(q => [`${q.s}|${q.lead}|${q.t}`, q]));
  const base = Math.floor(now / H) * H;
  for (const s of sources || []) {
    if (!s || s.error || s.na || !s.hourly) continue;
    const at = new Map();
    for (const x of s.hourly) if (!at.has(hourOf(x.t))) at.set(hourOf(x.t), x);
    for (const { h: ahead, lead: L } of recordHours(C.maxLeadHours)) {
      const t = base + ahead * H;
      const h = at.get(t);
      if (!h || h.pop == null || !Number.isFinite(h.pop)) continue;
      const p = clamp(h.pop);
      const c = Math.round(stateShift(state, s.source, L, popBin(p), now).shift * 1e3) / 1e3;
      const id = `${s.source}|${L}|${t}`;
      const old = index.get(id);
      if (old) {
        if (!old.done) { old.p = p; old.c = c; }
        continue;
      }
      const q = { s: s.source, lead: L, t, p, c };
      state.popPending.push(q);
      index.set(id, q);
    }
  }
}

// Store reports at the station: [{t, wet}] (any report time). An hour is wet when any report in (hour − 55 min,
// hour + 5 min] is wet, dry when it has reports and none is wet; later batches can only add wetness.
function addReports(state, reports) {
  for (const r of reports || []) {
    if (!r || !Number.isFinite(r.t) || r.wet == null) continue;
    const h = Math.ceil((r.t - 5 * 60e3) / H) * H;
    const cur = state.obs[h] || (state.obs[h] = {});
    cur.wet = cur.wet || r.wet ? 1 : 0;
  }
}

// Learn from every recorded pop whose valid hour has a wet/dry truth, oldest first. Idempotent. Returns whether anything
// was scored.
function update(state) {
  ensure(state);
  const groups = new Map();   // lead|t -> {lead, y, raw: [], bc: []}
  const due = state.popPending.filter(q => !q.done && state.obs[q.t] && state.obs[q.t].wet != null)
    .sort((a, b) => a.t - b.t);
  for (const q of due) {
    const o = state.obs[q.t];
    q.done = true;
    const k = key(q.s, q.lead, popBin(q.p));
    const c = state.popTable[k] || (state.popTable[k] = { num: 0, den: 0, t: q.t });
    const e = q.p / 100 - o.wet;
    if (q.t >= c.t) {
      const f = (1 - ALPHA) ** ((q.t - c.t) / H);
      c.num *= f; c.den *= f; c.t = q.t;
      c.num += ALPHA * e; c.den += ALPHA;
    } else {
      const w = ALPHA * (1 - ALPHA) ** ((c.t - q.t) / H);
      c.num += w * e; c.den += w;
    }
    if (!used(q.s)) continue;
    const gk = `${q.lead}|${q.t}`;
    if (!groups.has(gk)) groups.set(gk, { lead: q.lead, y: o.wet, raw: [], bc: [] });
    groups.get(gk).raw.push(q.p / 100); groups.get(gk).bc.push(clamp(q.p - (q.c || 0)) / 100);
  }
  const mean = a => a.reduce((x, y) => x + y, 0) / a.length;
  for (const g of groups.values()) {
    const st = state.popGate[g.lead] || (state.popGate[g.lead] = { rawN: 0, bcN: 0, den: 0, n: 0, raw: 0, bc: 0 });
    st.rawN = (1 - GATE_ALPHA) * st.rawN + GATE_ALPHA * (mean(g.raw) - g.y) ** 2;
    st.bcN = (1 - GATE_ALPHA) * st.bcN + GATE_ALPHA * (mean(g.bc) - g.y) ** 2;
    st.den = (1 - GATE_ALPHA) * st.den + GATE_ALPHA;
    st.n += 1;
    st.raw = st.rawN / st.den; st.bc = st.bcN / st.den;
  }
  return due.length > 0;
}

// a recorded pop is dropped once scored, or 2 days after its hour; the table is kept
function prune(state, now) {
  ensure(state);
  state.popPending = state.popPending.filter(q => !q.done && q.t >= now - 2 * 86400e3);
  return state;
}

// Calibrate every eligible source's hourly pop before fuse(). Measurements and sources without hourly pop are left as
// they are. Each corrected source gets `bias.pop = {status, value, n}`: value = the mean shift (probability points)
// over its next 24 hourly values, status of the next hour.
function applyToSources(sources, learn, { now = Date.now() } = {}) {
  const eligible = s => s && !s.error && !s.na && !(s.observed && s.obs);
  const mentioned = new Set();
  for (const s of sources) if (eligible(s) && used(s.source)) for (const h of s.hourly || []) {
    if (h.pop > C.binEdges[0] || CATEGORIES[h.cat]?.precip) mentioned.add(hourOf(h.t));
  }
  return sources.map((s) => {
    if (!eligible(s) || !(s.hourly || []).some(h => h.pop != null && Number.isFinite(h.pop))) return s;
    const shifts = [];
    let head = null;
    const hourly = s.hourly.map((h) => {
      if (h.pop == null || !Number.isFinite(h.pop)) return h;
      const ahead = Math.max(0, (h.t - now) / H);
      let c = correctionFor(learn, s.source, h.pop, ahead, now);
      if (c.value < 0 && !mentioned.has(hourOf(h.t))) c = { ...c, value: 0 };
      if (h.t > now && !head) head = c;
      if (h.t > now && h.t <= now + 24 * H) shifts.push(c.value);
      return c.value ? { ...h, pop: h.pop - c.value } : h;
    });
    head = head || { status: (learn || []).some(l => l.k > 0) ? 'learning' : 'none', n: 0 };
    const value = shifts.length ? shifts.reduce((a, b) => a + b, 0) / shifts.length : 0;
    const pop = { status: head.status, value: Math.round(value * 10) / 10, n: Math.round(head.n || 0) };
    return { ...s, hourly, bias: { ...(s.bias || {}), pop } };
  });
}

module.exports = { applyToSources, record, addReports, update, prune, correctionFor, shrink, popBin, stateShift, gateOpen };
