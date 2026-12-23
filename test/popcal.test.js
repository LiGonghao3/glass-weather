// node test/popcal.test.js — local precipitation-probability calibration: bins, shrink, reports, learning,
// time decay (not sample decay), convergence, gate, correctionFor, freshness, apply, prune, JSON (no network)
const assert = require('node:assert/strict');
const bias = require('../src/core/fusion/bias');
const popcal = require('../src/core/fusion/popcal');
const P = require('../src/core/fusion/priors.json');

const B = P.bias;
const C = P.popCal;
const H = 3600e3;
const DAY = 24 * H;
const ALPHA = 1 / (C.memoryDays * 24);
const SRC = 'om_test';
const STATION = { id: 'TEST', lat: 0, lon: 0, elev: 0 };
const LEADS = B.leadHours;
const MAX_LEAD = Math.max(...LEADS);

let passed = 0;
const t = (name, fn) => { fn(); passed++; console.log('ok -', name); };

const model = (hourly, extra = {}) => ({ source: SRC, label: SRC, current: null, hourly, daily: [], ...extra });
const key = (src, lead, bin) => `${src}|pop|${lead}|${bin}`;

// a station-position forecast series with the same pop at every hour
function series(now, pop, source = SRC, hours = 6 * 24) {
  const hourly = [];
  for (let h = 0; h <= hours; h++) hourly.push({ t: now + h * H, pop });
  return model(hourly, { source });
}

// one learned cell: bias b = num/den from n samples at valid time `at`
function put(state, lead, bin, b, n, at) {
  const den = n * ALPHA;
  if (!state.popTable) state.popTable = {};
  state.popTable[key(SRC, lead, bin)] = { num: b * den, den, t: at };
}

function openGate(state, lead, n = C.gate.minSamples) {
  if (!state.popGate) state.popGate = {};
  state.popGate[lead] = { rawN: 1, bcN: 0, den: 1, n, raw: 1, bc: 0 };
}

// 40 days hour by hour, like bias.test.js: one source with a constant pop, truth 1 hour in 4
function simulate(pop, days = 40, wetAt = (i) => i % 4 === 0) {
  const state = bias.createState(STATION);
  let now = Date.UTC(2026, 0, 1);
  let last = now;
  for (let i = 0; i < days * 24; i++, now += H) {
    const hourly = [];
    for (let h = 0; h <= MAX_LEAD + 1; h++) hourly.push({ t: now + h * H, pop });
    popcal.record(state, [model(hourly)], now);
    popcal.addReports(state, [{ t: now, wet: wetAt(i) }]);
    popcal.update(state);
    popcal.prune(state, now);
    last = now;
  }
  return { state, now: last };
}

let conv = null;   // test 8's run, reused by test 9(a) and test 15

// ------------------------------------------------------------------ 1
t('popBin: [0] is bin 0, edges are inclusive on the upper side, 100 is the last bin', () => {
  assert.equal(popcal.popBin(0), 0);
  assert.equal(popcal.popBin(0.3), 0, 'not above the first edge');
  assert.equal(popcal.popBin(0.6), 1, 'just above the first edge');
  assert.equal(popcal.popBin(10), 1, 'exactly on an edge stays in the lower bin');
  assert.equal(popcal.popBin(10.01), 2);
  assert.equal(popcal.popBin(50), 5);
  assert.equal(popcal.popBin(90), 9);
  assert.equal(popcal.popBin(90.5), 10);
  assert.equal(popcal.popBin(100), 10);
});

// ------------------------------------------------------------------ 2
t('shrink: k0 within maxStationKm, 0 beyond, and no other argument (no height decay)', () => {
  assert.equal(popcal.shrink.length, 1, 'shrink takes only a distance');
  assert.equal(popcal.shrink(0), C.k0);
  assert.equal(popcal.shrink(C.maxStationKm), C.k0, 'at the edge still k0');
  assert.equal(popcal.shrink(C.maxStationKm + 0.001), 0, 'just beyond the edge is 0');
  assert.equal(popcal.shrink(0, 500), C.k0, 'an extra height argument is ignored');
});

// ------------------------------------------------------------------ 3
t('addReports: hour windows (h−55 min, h+5 min], wet wins in either order, dry never clears wet', () => {
  const hour = Date.UTC(2026, 0, 1, 5);
  const at = (min, ms = 0) => hour + min * 60e3 + ms;
  const expectedHour = (min, ms = 0) => Math.ceil((at(min, ms) - 5 * 60e3) / H) * H;
  const fresh = () => bias.createState(STATION);

  let s = fresh(); popcal.addReports(s, [{ t: at(-54), wet: true }]);
  assert.equal(expectedHour(-54), hour);
  assert.equal(s.obs[hour].wet, 1, 'hour−54 min belongs to the hour');
  s = fresh(); popcal.addReports(s, [{ t: at(0), wet: true }]);
  assert.equal(s.obs[hour].wet, 1, 'the hour itself');
  s = fresh(); popcal.addReports(s, [{ t: at(5), wet: true }]);
  assert.equal(s.obs[hour].wet, 1, 'hour+5 min exactly is still this hour');

  s = fresh(); popcal.addReports(s, [{ t: at(-55), wet: true }]);
  assert.equal(expectedHour(-55), hour - H);
  assert.equal(s.obs[hour], undefined, 'hour−55 min is not this hour');
  assert.equal(s.obs[hour - H].wet, 1, 'hour−55 min exactly belongs to the PREVIOUS hour');

  s = fresh(); popcal.addReports(s, [{ t: at(6), wet: true }]);
  assert.equal(expectedHour(6), hour + H);
  assert.equal(s.obs[hour + H].wet, 1, 'hour+6 min belongs to the next hour');
  assert.equal(s.obs[hour], undefined);

  s = fresh(); popcal.addReports(s, [{ t: at(5, 1), wet: true }]);
  assert.equal(expectedHour(5, 1), hour + H);
  assert.equal(s.obs[hour + H].wet, 1, 'hour+5 min + 1 ms belongs to the next hour');

  // any wet report in the window makes the hour wet, in either order
  s = fresh(); popcal.addReports(s, [{ t: at(1), wet: false }, { t: at(2), wet: true }]);
  assert.equal(s.obs[hour].wet, 1, 'dry then wet');
  s = fresh(); popcal.addReports(s, [{ t: at(2), wet: true }, { t: at(1), wet: false }]);
  assert.equal(s.obs[hour].wet, 1, 'wet then dry');
  // only dry reports -> 0
  s = fresh(); popcal.addReports(s, [{ t: at(1), wet: false }, { t: at(3), wet: 0 }]);
  assert.equal(s.obs[hour].wet, 0, 'only dry reports');
  // a later dry report never turns a wet hour dry
  s = fresh(); popcal.addReports(s, [{ t: at(1), wet: true }]);
  popcal.addReports(s, [{ t: at(4), wet: false }]);
  assert.equal(s.obs[hour].wet, 1, 'later dry does not clear wet');
});

// ------------------------------------------------------------------ 4
t('addReports keeps temperature and addObs keeps wet (either order)', () => {
  const hour = Date.UTC(2026, 0, 1, 5);
  const a = bias.createState(STATION);
  bias.addObs(a, { t: hour, temp: 12 });
  popcal.addReports(a, [{ t: hour, wet: true }]);
  assert.equal(a.obs[hour].temp, 12, 'temperature kept');
  assert.equal(a.obs[hour].wet, 1, 'wet added');

  const b = bias.createState(STATION);
  popcal.addReports(b, [{ t: hour, wet: true }]);
  bias.addObs(b, { t: hour, temp: 12 });
  assert.equal(b.obs[hour].temp, 12, 'temperature added after wet');
  assert.equal(b.obs[hour].wet, 1, 'wet kept by addObs');
});

// ------------------------------------------------------------------ 5
t('record: every hour of every lead bin, skips no-pop/error/na, dedups within the hour, clamps pop', () => {
  const now = Date.UTC(2026, 0, 1, 5);
  const state = bias.createState(STATION);
  popcal.record(state, [series(now, 42)], now);
  const HOURS = 6 * 24;   // the series reaches 6 days ahead
  assert.equal(state.popPending.length, HOURS, 'one entry per hour ahead');
  assert.deepEqual([...new Set(state.popPending.map((q) => q.lead))].sort((x, y) => x - y), [...LEADS].sort((x, y) => x - y));
  assert.ok(state.popPending.every((q) => q.p === 42 && q.s === SRC));

  // four refreshes inside the same hour add nothing new
  for (let i = 1; i < 4; i++) popcal.record(state, [series(now, 42)], now + i * 10 * 60e3);
  assert.equal(state.popPending.length, HOURS, 'dedup in the same hour');
  // a later fetch inside the same bin replaces the value (28 h ahead → 25 h ahead, bin 24)
  const late = bias.createState(STATION);
  popcal.record(late, [model([{ t: now + 28 * H, pop: 20 }])], now);
  popcal.record(late, [model([{ t: now + 28 * H, pop: 60 }])], now + 3 * H);
  assert.deepEqual(late.popPending.map((q) => [q.lead, q.p]), [[24, 60]]);

  // a source without pop, a failed source and an `na` source add nothing
  const empty = bias.createState(STATION);
  const noPop = { source: 'nopop', hourly: series(now, 1).hourly.map((h) => ({ t: h.t })) };
  const failed = { source: 'bad', error: 'boom', hourly: series(now, 1).hourly };
  const na = { source: 'na', na: true, hourly: series(now, 1).hourly };
  popcal.record(empty, [noPop, failed, na], now);
  assert.equal(empty.popPending.length, 0, 'nothing learned from those');

  // values outside 0–100 are clamped when stored
  const hi = bias.createState(STATION);
  popcal.record(hi, [series(now, 150, 'over')], now);
  assert.equal(hi.popPending.length, HOURS);
  assert.ok(hi.popPending.every((q) => q.p === 100), '150 -> 100');
  const lo = bias.createState(STATION);
  popcal.record(lo, [series(now, -20, 'under')], now);
  assert.equal(lo.popPending.length, HOURS);
  assert.ok(lo.popPending.every((q) => q.p === 0), '-20 -> 0');
});

// ------------------------------------------------------------------ 6
t('learning from one sample: n = 1, shift = 100·0.8·1/(1+n0), entry done, update idempotent', () => {
  const state = bias.createState(STATION);
  const now = Date.UTC(2026, 0, 1, 5);
  const lead = LEADS[0];
  const valid = now + lead * H;
  popcal.record(state, [model([{ t: valid, pop: 80 }])], now);
  popcal.addReports(state, [{ t: valid, wet: false }]);
  popcal.update(state);
  const got = popcal.stateShift(state, SRC, lead, popcal.popBin(80), valid);
  assert.ok(Math.abs(got.n - 1) < 1e-9, `n ${got.n}`);
  const expected = 100 * 0.8 * 1 / (1 + C.n0);
  assert.ok(Math.abs(got.shift - expected) < 1e-9, `${got.shift} vs ${expected}`);
  assert.equal(state.popPending.length, 1);
  assert.equal(state.popPending[0].done, true, 'pending entry scored');

  const snap = JSON.parse(JSON.stringify({ table: state.popTable, gate: state.popGate, pending: state.popPending }));
  popcal.update(state);
  assert.deepEqual(state.popTable, snap.table, 'table unchanged');
  assert.deepEqual(state.popGate, snap.gate, 'gate unchanged');
  assert.deepEqual(state.popPending, snap.pending, 'pending unchanged');
});

// ------------------------------------------------------------------ 7
t('time decay, not sample decay: an old cell has e^-1 of the n after memoryDays days, same num/den; old samples do not move t', () => {
  const now = Date.UTC(2026, 3, 1, 0);
  const bin = 8;
  const state = bias.createState(STATION);
  put(state, LEADS[0], bin, 0.3, 1, now);                                  // n = 1 now
  put(state, LEADS[1], bin, 0.3, 1, now - 24 * C.memoryDays * H);          // same n, memoryDays days older
  const freshN = popcal.stateShift(state, SRC, LEADS[0], bin, now).n;
  const oldN = popcal.stateShift(state, SRC, LEADS[1], bin, now).n;
  assert.ok(Math.abs(oldN / freshN - Math.exp(-1)) < 0.01, `n ratio ${oldN / freshN}`);   // within 1 %
  assert.equal(state.popTable[key(SRC, LEADS[0], bin)].num / state.popTable[key(SRC, LEADS[0], bin)].den, 0.3);
  assert.equal(state.popTable[key(SRC, LEADS[1], bin)].num / state.popTable[key(SRC, LEADS[1], bin)].den, 0.3, 'bias unchanged');

  // a sample older than the cell clock does not move t
  const s = bias.createState(STATION);
  const lead = LEADS[0];
  const newer = Date.UTC(2026, 0, 2, 5) + lead * H;
  const older = newer - 12 * H;
  popcal.record(s, [model([{ t: newer, pop: 80 }])], newer - lead * H);
  popcal.addReports(s, [{ t: newer, wet: false }]);
  popcal.update(s);
  const cell = s.popTable[key(SRC, lead, popcal.popBin(80))];
  assert.equal(cell.t, newer, 'clock at the newest sample');
  s.popPending.push({ s: SRC, lead, t: older, p: 80, c: 0 });
  popcal.addReports(s, [{ t: older, wet: true }]);
  popcal.update(s);
  assert.equal(cell.t, newer, 'adding an older sample leaves t alone');
});

// ------------------------------------------------------------------ 8
t('convergence: 40 days of 60 % with rain 1 hour in 4 learns 100·(0.6−0.25)·n/(n+n0)', () => {
  conv = simulate(60);
  const lead = LEADS[0];
  const bin = popcal.popBin(60);
  const got = popcal.stateShift(conv.state, SRC, lead, bin, conv.now);
  const expected = 100 * (0.6 - 0.25) * got.n / (got.n + C.n0);
  assert.ok(got.n > 100, `n ${got.n}`);
  assert.ok(Math.abs(got.shift - expected) < 2, `${got.shift} vs ${expected} (n ${got.n})`);
});

// ------------------------------------------------------------------ 9
t('gate opens when calibration helps, stays closed when it does not', () => {
  // (a) the 60 % run: the correction helped, so the gate is open for every lead with enough samples
  for (const lead of LEADS) {
    const g = conv.state.popGate[lead];
    assert.ok(g, `no gate for lead ${lead}`);
    if (g.n >= C.gate.minSamples) assert.equal(popcal.gateOpen(conv.state, lead), true, `open, lead ${lead} (n ${g.n})`);
  }
  assert.ok(LEADS.every((L) => conv.state.popGate[L].n >= C.gate.minSamples), 'all leads have enough samples');

  // (b) a perfectly calibrated 25 % forecast: the documented gate rule holds and the shift stays small
  const cal = simulate(25);
  for (const lead of LEADS) {
    const g = cal.state.popGate[lead];
    assert.ok(g, `no gate for lead ${lead}`);
    assert.equal(popcal.gateOpen(cal.state, lead), g.n >= C.gate.minSamples && g.bc < g.raw, `rule, lead ${lead}`);
    const got = popcal.stateShift(cal.state, SRC, lead, popcal.popBin(25), cal.now);
    assert.ok(Math.abs(got.shift) < 5, `small shift, lead ${lead}: ${got.shift}`);
  }
});

// ------------------------------------------------------------------ 10
t('correctionFor: none/off/learning/active, k·shift, and the value never pushes p below 0', () => {
  const now = Date.UTC(2026, 0, 10, 6);
  const lead = 6;
  const bin = popcal.popBin(80);
  assert.deepEqual(popcal.correctionFor(null, SRC, 80, lead, now), { value: 0, n: 0, status: 'none' });
  assert.deepEqual(popcal.correctionFor([], SRC, 80, lead, now), { value: 0, n: 0, status: 'none' });

  const state = bias.createState(STATION);
  put(state, lead, bin, 0.3, 1080, now);
  // gate closed -> learning, n > 0, no value
  state.popGate = { [lead]: { rawN: 1, bcN: 1, den: 1, n: 0, raw: 1, bc: 1 } };
  const closed = popcal.correctionFor([{ state, k: 1 }], SRC, 80, lead, now);
  assert.equal(closed.status, 'learning');
  assert.ok(closed.n > 0, `n ${closed.n}`);
  assert.equal(closed.value, 0);

  // beyond maxLeadHours -> off
  assert.deepEqual(popcal.correctionFor([{ state, k: 1 }], SRC, 80, C.maxLeadHours + 1, now),
    { value: 0, n: 0, status: 'off' });

  // gate open -> active, value = k·shift (one station)
  openGate(state, lead);
  const full = popcal.stateShift(state, SRC, lead, bin, now);
  const one = popcal.correctionFor([{ state, k: 1 }], SRC, 80, lead, now);
  assert.equal(one.status, 'active');
  assert.ok(Math.abs(one.value - full.shift) < 1e-12, `${one.value} vs ${full.shift}`);
  const shrunk = popcal.correctionFor([{ state, k: C.k0 }], SRC, 80, lead, now);
  assert.equal(shrunk.status, 'active');
  assert.ok(Math.abs(shrunk.value - C.k0 * full.shift) < 1e-12, `${shrunk.value} vs ${C.k0 * full.shift}`);

  // a learned 20-point shift on p = 5 lowers it only to 0
  const lowState = bias.createState(STATION);
  put(lowState, lead, popcal.popBin(5), 0.8, 1, now);   // n = 1 -> 100·0.8·1/(1+3) = 20
  openGate(lowState, lead);
  const low = popcal.correctionFor([{ state: lowState, k: 1 }], SRC, 5, lead, now);
  assert.equal(low.status, 'active');
  assert.ok(Math.abs(low.value - 5) < 1e-9, `value ${low.value}`);
  assert.ok(Math.abs(5 - low.value) < 1e-9, 'calibrated to 0, never below');
});

// ------------------------------------------------------------------ 11
t('two stations combine as (k1·s1 + k2·s2)/(k1+k2) · (k1²+k2²)/(k1+k2)', () => {
  const now = Date.UTC(2026, 0, 10, 6);
  const lead = 6;
  const bin = popcal.popBin(80);
  const s1 = bias.createState(STATION);
  const s2 = bias.createState(STATION);
  put(s1, lead, bin, 0.4, 500, now);
  put(s2, lead, bin, -0.2, 500, now);
  openGate(s1, lead);
  openGate(s2, lead);
  const k1 = 0.8, k2 = 0.3;
  const b1 = popcal.stateShift(s1, SRC, lead, bin, now).shift;
  const b2 = popcal.stateShift(s2, SRC, lead, bin, now).shift;
  const expected = ((k1 * b1 + k2 * b2) / (k1 + k2)) * ((k1 * k1 + k2 * k2) / (k1 + k2));
  const got = popcal.correctionFor([{ state: s1, k: k1 }, { state: s2, k: k2 }], SRC, 80, lead, now);
  assert.equal(got.status, 'active');
  assert.ok(Math.abs(got.value - expected) < 1e-12, `${got.value} vs ${expected}`);
});

// ------------------------------------------------------------------ 12
t('freshness: full shift at staleDays, e^-1 after one more memoryDays; n also decays with time', () => {
  const now = Date.UTC(2026, 3, 1, 6);
  const lead = 6;
  const bin = popcal.popBin(80);
  const b = 0.4;
  const atAge = (ageDays) => {
    const state = bias.createState(STATION);
    put(state, lead, bin, b, 1, now - ageDays * DAY);
    openGate(state, lead);
    return { state, cell: state.popTable[key(SRC, lead, bin)] };
  };
  const nOf = (ageDays) => (1 - ALPHA) ** (ageDays * 24);

  const freshAge = atAge(B.staleDays);
  const n1 = nOf(B.staleDays);
  const expected1 = 100 * b * (n1 / (n1 + C.n0));
  const got1 = popcal.stateShift(freshAge.state, SRC, lead, bin, now);
  assert.ok(Math.abs(got1.shift - expected1) < 1e-9, `staleDays: ${got1.shift} vs ${expected1}`);
  assert.equal(bias.freshness(freshAge.cell, now, C.memoryDays), 1, 'freshness is 1 at exactly staleDays');

  const oldAge = B.staleDays + C.memoryDays;
  const old = atAge(oldAge);
  const n2 = nOf(oldAge);
  const expected2 = 100 * b * (n2 / (n2 + C.n0)) * Math.exp(-1);
  const got2 = popcal.stateShift(old.state, SRC, lead, bin, now);
  assert.ok(Math.abs(got2.shift - expected2) < 1e-9, `stale+memory: ${got2.shift} vs ${expected2}`);
  assert.ok(Math.abs(bias.freshness(old.cell, now, C.memoryDays) - Math.exp(-1)) < 1e-12, 'freshness = e^-1');
});

t('applyToSources: learning never adds precipitation that no source mentions (Ürümqi, 2026-12-23)', () => {
  const now = Date.UTC(2026, 11, 23, 5);
  const state = bias.createState(STATION);
  state.popTable = {};
  for (const src of ['om_gfs', 'om_icon']) state.popTable[key(src, 3, 0)] = { num: -0.4 * 0.26, den: 0.26, t: now };
  openGate(state, 3);
  const at = (cat, pop, source) => ({ source, label: source, hourly: [{ t: now + 3 * H, cat, pop }], daily: [] });
  const pops = (...s) => popcal.applyToSources(s, [{ state, k: C.k0 }], { now }).map(x => Math.round(x.hourly[0].pop));
  const { CATEGORIES } = require('../src/core/codes');
  for (const [cat, info] of Object.entries(CATEGORIES)) {
    const got = pops(at(cat, 0, 'om_gfs'), at('clear', 0, 'om_icon'));
    if (info.precip) assert.ok(got.every(p => p > 20), cat + ': one source mentions it, so the learned chance counts');
    else assert.deepEqual(got, [0, 0], cat);
  }
  assert.ok(pops(at('clear', 0, 'om_gfs'), at('clear', 30, 'om_icon'))[0] > 20, 'a probability is a mention too');
  assert.deepEqual(pops(at('clear', 0, 'om_gfs'), at('rain', 90, 'om_cma'))[0], 0, 'a source without weight does not count');
});

// ------------------------------------------------------------------ 13
t('applyToSources: calibrated future and past pops, bias.pop summary, untouched sources, no learn', () => {
  const now = Date.UTC(2026, 0, 10, 6);
  const learnState = bias.createState(STATION);
  const bin80 = popcal.popBin(80), bin5 = popcal.popBin(5);
  put(learnState, 1, bin80, 0.25, 800, now);
  put(learnState, 1, bin5, 0.8, 1, now);      // 20-point shift, clamps p = 5 to 0
  put(learnState, 3, bin80, 0.15, 800, now);
  put(learnState, 6, bin80, 0.35, 800, now);
  put(learnState, 12, bin80, 0.45, 800, now);
  put(learnState, 24, bin80, 0.05, 800, now);
  for (const L of [1, 3, 6, 12, 24]) openGate(learnState, L);
  const learn = [{ state: learnState, k: 1 }];

  const hourly = [
    { t: now - 2 * H, pop: 80 },     // past: calibrated with lead 1
    { t: now - H, pop: 80 },
    { t: now, pop: 80 },             // t <= now is calibrated too
    { t: now + 0.5 * H, pop: 80 },   // first future hour
    { t: now + H, pop: 5 },          // clamped to 0
    { t: now + 3 * H, pop: 80 },
    { t: now + 6 * H, pop: 80 },
    { t: now + 23.5 * H, pop: 80 },  // inside the 24 h mean window
    { t: now + 25 * H, pop: 80 },    // outside it
  ];
  const source = {
    source: SRC, label: SRC,
    current: { time: now, temp: 10 },
    hourly,
    daily: [],
    bias: { status: 'active', value: 0.42, n: 7 },
  };
  const corr = (h) => popcal.correctionFor(learn, SRC, h.pop, Math.max(0, (h.t - now) / H), now);
  const out = popcal.applyToSources([source], learn, { now })[0];

  // (a) every value is lowered by the expected amount, never below 0; the past hours too
  for (let i = 0; i < hourly.length; i++) {
    const exp = hourly[i].pop - corr(hourly[i]).value;
    assert.equal(out.hourly[i].pop, exp, `hourly ${i} (${hourly[i].t})`);
    assert.ok(out.hourly[i].pop >= 0, `hourly ${i} never below 0`);
    assert.ok(out.hourly[i].pop <= 100, `hourly ${i} never above 100`);
  }
  for (const i of [0, 1, 2]) assert.ok(out.hourly[i].pop < hourly[i].pop, `past hour ${i} calibrated`);
  assert.equal(out.hourly[4].pop, 0, 'p = 5 with a 20-point shift becomes 0');

  // (b) bias.pop = {status, value, n}: mean shift over (now, now+24 h], status of the first future hour
  const win = hourly.filter((h) => h.t > now && h.t <= now + 24 * H);
  const expMean = win.reduce((a, h) => a + corr(h).value, 0) / win.length;
  const firstFuture = win[0];
  assert.equal(out.bias.pop.status, corr(firstFuture).status, 'status of the first future hour');
  assert.equal(out.bias.pop.status, 'active');
  assert.equal(out.bias.pop.value, Math.round(expMean * 10) / 10, 'mean shift rounded to 0.1');
  assert.equal(out.bias.pop.n, Math.round(corr(firstFuture).n || 0));
  // the existing temperature bias is kept, pop is added next to it
  assert.equal(out.bias.status, 'active');
  assert.equal(out.bias.value, 0.42);
  assert.equal(out.bias.n, 7);

  // (c) observed, failed, na and no-pop sources are the same object
  const observed = { source: 'metar', observed: true, obs: { station: 'X' }, hourly: [{ t: now + H, pop: 80 }] };
  const failed = { source: 'x', error: 'boom' };
  const na = { source: 'y', na: true };
  const noPop = { source: 'z', hourly: [{ t: now + H, temp: 10 }] };
  const same = popcal.applyToSources([observed, failed, na, noPop], learn, { now });
  assert.equal(same[0], observed, 'observed source untouched');
  assert.equal(same[1], failed, 'failed source untouched');
  assert.equal(same[2], na, 'na source untouched');
  assert.equal(same[3], noPop, 'no-pop source untouched');

  // (d) no learn: hourly values unchanged, bias.pop.status = none
  const plain = { source: 'plain', hourly: [{ t: now + H, pop: 80 }, { t: now + 3 * H, pop: 42 }] };
  const flat = popcal.applyToSources([plain], [], { now })[0];
  assert.deepEqual(flat.hourly, plain.hourly, 'hourly unchanged');
  assert.equal(flat.bias.pop.status, 'none');
});

// ------------------------------------------------------------------ 14
t('prune: pending older than 2 days goes, the table and gate stay', () => {
  const now = Date.UTC(2026, 2, 1);
  const state = bias.createState(STATION);
  state.popPending = [{ t: now - 2 * DAY - 1 }, { t: now - 2 * DAY }, { t: now - DAY }, { t: now - H, done: true }, { t: now + H }];
  state.popTable = { [key(SRC, 1, 8)]: { num: 1, den: 1, t: now } };
  state.popGate = { 1: { rawN: 1, bcN: 0, den: 1, n: 60, raw: 1, bc: 0 } };
  const out = popcal.prune(state, now);
  assert.equal(out, state);
  assert.deepEqual(state.popPending.map((q) => q.t), [now - 2 * DAY, now - DAY, now + H]);
  assert.deepEqual(state.popTable[key(SRC, 1, 8)], { num: 1, den: 1, t: now });
  assert.deepEqual(state.popGate[1], { rawN: 1, bcN: 0, den: 1, n: 60, raw: 1, bc: 0 });
});

// ------------------------------------------------------------------ 15
t('JSON round trip: the parsed store gives the same correctionFor for every lead and several p', () => {
  const copy = JSON.parse(JSON.stringify(conv.state));
  for (const lead of LEADS) {
    for (const p of [0, 25, 60, 80, 95]) {
      const a = popcal.correctionFor([{ state: conv.state, k: 1 }], SRC, p, lead, conv.now);
      const b = popcal.correctionFor([{ state: copy, k: 1 }], SRC, p, lead, conv.now);
      assert.deepEqual(b, a, `lead ${lead}, p ${p}`);
    }
  }
});

// ------------------------------------------------------------------ 16
t('gate: sources without a weight in the fusion do not count', () => {
  const state = bias.createState(STATION);
  const now = Date.UTC(2026, 0, 1, 5), lead = LEADS[0], valid = now + lead * H;
  popcal.record(state, [model([{ t: valid, pop: 50 }]), model([{ t: valid, pop: 100 }], { source: 'om_best' })], now);
  popcal.addReports(state, [{ t: valid, wet: false }]);
  popcal.update(state);
  assert.ok(Math.abs(state.popGate[lead].raw - 0.25) < 1e-12, `gate raw ${state.popGate[lead].raw}`);
  assert.ok(state.popTable[key('om_best', lead, 10)], 'still learned');
});

console.log(`\n${passed} passed`);
