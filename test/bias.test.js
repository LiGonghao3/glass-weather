// node test/bias.test.js — local bias correction: bins, shrink, learning, gate, dedup, prune, apply (no network)
const assert = require('node:assert/strict');
const bias = require('../src/core/fusion/bias');
const P = require('../src/core/fusion/priors.json');

const B = P.bias;
const H = 3600e3;
const DAY = 24 * H;
const TRUTH = 10;
const SRC = 'om_test';
const STATION = { id: 'TEST', lat: 0, lon: 0, elev: 0 };   // lon 0 -> solar time = UTC
const MAX_LEAD = Math.max(...B.leadHours);

let passed = 0;
const t = (name, fn) => { fn(); passed++; console.log('ok -', name); };

const model = (hourly, extra = {}) => ({
  source: SRC, label: SRC, current: null, hourly, daily: [], ...extra,
});

// a station-position forecast series at a constant error, covering every configured lead
function series(now, error, source = SRC) {
  const hourly = [];
  for (let h = 0; h <= MAX_LEAD + 1; h++) hourly.push({ t: now + h * H, temp: TRUTH + error });
  return model(hourly, { source });
}

function learnedState(b, n = 1000, source = SRC) {
  const state = bias.createState(STATION);
  const segs = 24 / B.segmentHours;
  for (const lead of B.leadHours) {
    for (let seg = 0; seg < segs; seg++) {
      state.table[`${source}|temp|${lead}|${seg}`] = { num: b, den: 1, n };
    }
    state.gate[lead] = { rawN: 1, bcN: 0, den: 1, n: Math.max(n, B.gate.minSamples), raw: 1, bc: 0 };
  }
  return state;
}

// deterministic pseudo-random ±3 with a fixed seed (mean 0)
function mulberry32(seed) {
  let a = seed >>> 0;
  return () => {
    a = (a + 0x6D2B79F5) >>> 0;
    let x = a;
    x = Math.imul(x ^ (x >>> 15), x | 1);
    x ^= x + Math.imul(x ^ (x >>> 7), x | 61);
    return ((x ^ (x >>> 14)) >>> 0) / 4294967296;
  };
}

// 40/30 days hour by hour, with a chosen forecast error per valid hour; returns the store and the last hour
function simulate(days, errorAt) {
  const state = bias.createState(STATION);
  const start = Date.UTC(2026, 0, 1);
  let now = start;
  for (let i = 0; i < days * 24; i++, now += H) {
    const hourly = [];
    for (let h = 0; h <= MAX_LEAD + 1; h++) {
      const t = now + h * H;
      hourly.push({ t, temp: TRUTH + errorAt(t) });
    }
    bias.record(state, [model(hourly)], now);
    bias.addObs(state, { t: now, temp: TRUTH });
    bias.update(state);
    bias.prune(state, now);
  }
  return { state, now };
}

// ------------------------------------------------------------------ 1
t('leadBin: largest configured lead not above the hours ahead', () => {
  const L = B.leadHours;
  assert.equal(bias.leadBin(-100), L[0], 'below the first lead -> first');
  assert.equal(bias.leadBin(L[0] - 1e-6), L[0]);
  assert.equal(bias.leadBin(L[0]), L[0]);
  for (let i = 0; i < L.length - 1; i++) {
    const mid = (L[i] + L[i + 1]) / 2;
    assert.equal(bias.leadBin(mid), L[i], `between ${L[i]} and ${L[i + 1]}`);
    assert.equal(bias.leadBin(L[i + 1]), L[i + 1]);
  }
  assert.equal(bias.leadBin(L[L.length - 1] + 100), L[L.length - 1], 'above the last -> last');
});

// ------------------------------------------------------------------ 2
t('segment: 4 solar-time segments; 00:00/05:59/06:00/23:59 UTC and lon 90', () => {
  const day = Date.UTC(2026, 0, 1);
  const at = (h, m) => day + h * H + m * 60e3;
  const seg = (hours) => Math.floor(hours / B.segmentHours);
  assert.equal(bias.segment(at(0, 0), 0), seg(0));
  assert.equal(bias.segment(at(5, 59), 0), seg(5 + 59 / 60));
  assert.equal(bias.segment(at(6, 0), 0), seg(6));
  assert.equal(bias.segment(at(23, 59), 0), seg(23 + 59 / 60));
  assert.equal(bias.segment(at(0, 0), 90), seg(6), 'lon 90 -> 06:00 solar');
});

// ------------------------------------------------------------------ 3
t('shrink: k0 factor, no distance term when distanceKm is null, 0 beyond maxStationKm, exp height term', () => {
  assert.equal(B.distanceKm, null, 'this priors file has no distance decay');
  const hm = B.heightM;
  assert.equal(bias.shrink(0, 0), B.k0);
  // distanceKm null: the value does not change with distance for an equal height difference
  assert.equal(bias.shrink(1, 100), bias.shrink(199, 100));
  assert.equal(bias.shrink(0, 0), bias.shrink(B.maxStationKm, 0));
  // k0·exp(−|dz|/heightM), independent of distance within maxStationKm
  for (const d of [0, 10, B.maxStationKm / 2, B.maxStationKm]) {
    for (const dz of [0, 100, -250, 500]) {
      const expected = B.k0 * Math.exp(-Math.abs(dz) / hm);
      assert.ok(Math.abs(bias.shrink(d, dz) - expected) < 1e-12, `shrink(${d}, ${dz})`);
    }
  }
  // an unknown height difference is not 0 m: no correction (backtest #7)
  for (const dz of [null, undefined, NaN]) assert.equal(bias.shrink(10, dz), 0, `unknown dz ${dz}`);
  // the height term always decays, with or without a distance term
  for (let i = 1; i < 4; i++) assert.ok(bias.shrink(1, i * hm / 4) < bias.shrink(1, (i - 1) * hm / 4), `dz ${i}`);
  assert.equal(bias.shrink(B.maxStationKm * 2, 0), 0);
  assert.equal(bias.shrink(B.maxStationKm + 0.001, 0), 0);
  // optional distance term: temporarily give the loaded priors a decay length, then restore it
  const saved = B.distanceKm;
  try {
    B.distanceKm = 100;
    assert.equal(bias.shrink(0, 0), B.k0);
    assert.ok(Math.abs(bias.shrink(100, 0) - B.k0 * Math.exp(-1)) < 1e-12);
    for (let i = 1; i < 4; i++) assert.ok(bias.shrink(i * 10, 0) < bias.shrink((i - 1) * 10, 0), `distance ${i}`);
  } finally {
    B.distanceKm = saved;
  }
  assert.equal(B.distanceKm, null);
});

// ------------------------------------------------------------------ 4
t('convergence: a constant +2 °C error is learned for every lead and segment', () => {
  const { state, now } = simulate(40, () => 2);
  const segs = 24 / B.segmentHours;
  for (const lead of B.leadHours) {
    for (let seg = 0; seg < segs; seg++) {
      const got = bias.stateBias(state, SRC, 'temp', lead, seg);
      const expected = 2 * got.n / (got.n + B.n0);
      assert.ok(got.n > 100, `lead ${lead} seg ${seg} n=${got.n}`);
      assert.ok(Math.abs(got.bias - expected) < 0.05, `lead ${lead} seg ${seg}: ${got.bias} vs ${expected}`);
    }
  }
  const at = now + 6 * H;
  const c = bias.correctionFor([{ state, k: 1 }], SRC, 'temp', at, 6, 0);
  const sb = bias.stateBias(state, SRC, 'temp', 6, bias.segment(at, 0));
  assert.equal(c.status, 'active');
  assert.ok(Math.abs(c.value - 2 * sb.n / (sb.n + B.n0)) < 1e-12, `correction ${c.value}`);
  assert.ok(Math.abs(c.value - 2) < 0.1, `correction ${c.value}`);
});

// ------------------------------------------------------------------ 5
t('start-up shrinkage: first scored sample gives e * 1/(1+n0)', () => {
  const state = bias.createState(STATION);
  const now = Date.UTC(2026, 0, 1, 5);
  const lead = B.leadHours[0];
  const at = now + lead * H;
  const e = 3;
  bias.record(state, [model([{ t: at, temp: TRUTH + e }])], now);
  bias.addObs(state, { t: at, temp: TRUTH });
  bias.update(state);
  const got = bias.stateBias(state, SRC, 'temp', lead, bias.segment(at, 0));
  assert.equal(got.n, 1);
  assert.ok(Math.abs(got.bias - e / (1 + B.n0)) < 1e-12, `bias ${got.bias}`);
  // the gate still holds it back until gate.minSamples; with the gate open it is the applied correction
  assert.equal(bias.correctionFor([{ state, k: 1 }], SRC, 'temp', at, lead, 0).status, 'learning');
  state.gate[lead] = { rawN: 1, bcN: 0, den: 1, n: B.gate.minSamples, raw: 1, bc: 0 };
  const c = bias.correctionFor([{ state, k: 1 }], SRC, 'temp', at, lead, 0);
  assert.equal(c.status, 'active');
  assert.ok(Math.abs(c.value - e / (1 + B.n0)) < 1e-12, `applied ${c.value}`);
});

// ------------------------------------------------------------------ 6
t('stateMae: null before a sample, ≈0 after a constant error is learned, ≈1 for alternating ±1', () => {
  const empty = bias.createState(STATION);
  assert.equal(bias.stateMae(empty, SRC, 'temp', B.leadHours[0], 0), null);

  // constant +2: the learned bias removes the error, so the error after correction goes to 0
  const constant = simulate(40, () => 2).state;
  const learned = bias.stateMae(constant, SRC, 'temp', 1, 0);
  assert.ok(learned != null && Math.abs(learned) < 0.01, `constant +2 MAE ${learned}`);

  // errors alternating ±1 day by day in the same key: the bias stays near 0 and the MAE stays near 1
  const start = Date.UTC(2026, 0, 1);
  const alternating = simulate(40, (t) => (Math.floor((t - start) / DAY) % 2 ? 1 : -1)).state;
  const alt = bias.stateMae(alternating, SRC, 'temp', 1, 0);
  assert.ok(alt != null && Math.abs(alt - 1) < 0.05, `alternating ±1 MAE ${alt}`);
});

// ------------------------------------------------------------------ 7
t('distance shrink in correctionFor: k = 0.5 halves the value; k = 0 or [] -> none', () => {
  const state = learnedState(2, 1000);
  const now = Date.UTC(2026, 0, 10, 6);
  const at = now + 6 * H;
  const full = bias.correctionFor([{ state, k: 1, distKm: 30 }], SRC, 'temp', at, 6, 0);
  const half = bias.correctionFor([{ state, k: 0.5, distKm: 30 }], SRC, 'temp', at, 6, 0);
  assert.equal(full.status, 'active');
  assert.equal(half.status, 'active');
  assert.ok(Math.abs(half.value - full.value / 2) < 1e-12, `${half.value} vs ${full.value / 2}`);
  const zero = bias.correctionFor([{ state, k: 0, distKm: 30 }], SRC, 'temp', at, 6, 0);
  assert.deepEqual(zero, { value: 0, n: 0, status: 'none' });
  assert.deepEqual(bias.correctionFor([], SRC, 'temp', at, 6, 0), { value: 0, n: 0, status: 'none' });
});

// ------------------------------------------------------------------ 8
t('correctionFor: beyond maxLeadHours is off even for a fully learned state', () => {
  const state = learnedState(2, 1000);
  const now = Date.UTC(2026, 0, 10, 6);
  const ahead = B.maxLeadHours + 1;
  assert.deepEqual(bias.correctionFor([{ state, k: 1 }], SRC, 'temp', now + ahead * H, ahead, 0),
    { value: 0, n: 0, status: 'off' });
  // exactly at the limit the same learned state still corrects
  const inside = bias.correctionFor([{ state, k: 1 }], SRC, 'temp', now + B.maxLeadHours * H, B.maxLeadHours, 0);
  assert.equal(inside.status, 'active');
});

// ------------------------------------------------------------------ 9
t('two stations combine as (k1*b1 + k2*b2)/(k1+k2) * (k1²+k2²)/(k1+k2)', () => {
  const s1 = learnedState(1.5, 1000);
  const s2 = learnedState(-0.5, 1000);
  const now = Date.UTC(2026, 0, 10, 6);
  const at = now + 6 * H;
  const k1 = 0.8, k2 = 0.3;
  const b1 = bias.stateBias(s1, SRC, 'temp', 6, bias.segment(at, 0)).bias;
  const b2 = bias.stateBias(s2, SRC, 'temp', 6, bias.segment(at, 0)).bias;
  const expected = ((k1 * b1 + k2 * b2) / (k1 + k2)) * ((k1 * k1 + k2 * k2) / (k1 + k2));
  const got = bias.correctionFor([{ state: s1, k: k1 }, { state: s2, k: k2 }], SRC, 'temp', at, 6, 0);
  assert.equal(got.status, 'active');
  assert.ok(Math.abs(got.value - expected) < 1e-12, `${got.value} vs ${expected}`);
});

// ------------------------------------------------------------------ 10
t('gate stays closed when correcting does not help (documented open ⇔ n ≥ minSamples and bc < raw)', () => {
  // errors are random +3 / −3 (fixed seed, mean 0): there is no bias to learn, so the correction is noise
  const start = Date.UTC(2026, 0, 1);
  const rnd = mulberry32(1);
  const sign = new Map();
  const errorAt = (t) => {
    const h = Math.floor((t - start) / H);
    if (!sign.has(h)) sign.set(h, rnd() < 0.5 ? -3 : 3);
    return sign.get(h);
  };
  const { state } = simulate(30, errorAt);
  const min = B.gate.minSamples;
  for (const lead of B.leadHours) {
    const g = state.gate[lead];
    assert.ok(g, `no gate for lead ${lead}`);
    assert.equal(bias.gateOpen(state, lead), g.n >= min && g.bc < g.raw, `rule lead ${lead}`);
  }
  const long = B.leadHours.filter((L) => L >= MAX_LEAD / 2);
  const closed = long.every((L) => !bias.gateOpen(state, L));
  const notLower = long.every((L) => state.gate[L].bc >= state.gate[L].raw);
  assert.ok(closed || notLower, 'gate must stay closed or corrected MAE must not be lower');
});

// ------------------------------------------------------------------ 11
t('gate opens when correcting helps (+2 case)', () => {
  const { state } = simulate(30, () => 2);
  for (const lead of B.leadHours) {
    const g = state.gate[lead];
    assert.ok(g.n >= B.gate.minSamples, `lead ${lead} n=${g.n}`);
    assert.ok(g.bc < g.raw, `lead ${lead} raw=${g.raw} bc=${g.bc}`);
    assert.equal(bias.gateOpen(state, lead), true, `lead ${lead}`);
  }
});

// ------------------------------------------------------------------ 12
t('record: every hour of every lead bin once; 4 refreshes in one hour add nothing more', () => {
  const state = bias.createState(STATION);
  const now = Date.UTC(2026, 0, 1, 5);
  const sources = [series(now, 2), series(now, -1, 'om_other')];
  for (let i = 0; i < 4; i++) bias.record(state, sources, now + i * 15 * 60e3);
  assert.equal(state.pending.length, sources.length * (MAX_LEAD + 1));   // the series reaches MAX_LEAD + 1 hours ahead
  for (const p of state.pending) assert.equal(p.lead, bias.leadBin((p.t - now) / H), `${(p.t - now) / H} h ahead`);
  const ids = new Set(state.pending.map((p) => `${p.s}|${p.lead}|${p.t}`));
  assert.equal(ids.size, state.pending.length);
});

// ------------------------------------------------------------------ 13
t('addObs: 25 min past the hour is ignored; :02 beats :55 in either order', () => {
  const hour = Date.UTC(2026, 0, 1, 5);
  const a = bias.createState(STATION);
  bias.addObs(a, { t: hour + 25 * 60e3, temp: 20 });
  assert.deepEqual(a.obs, {}, 'too far from the hour');

  const late = { t: hour - 5 * 60e3, temp: 11 };   // :55 of the previous hour, 5 min from this one
  const near = { t: hour + 2 * 60e3, temp: 12 };   // :02, 2 min from this one
  const b = bias.createState(STATION);
  bias.addObs(b, late); bias.addObs(b, near);
  assert.equal(b.obs[hour].temp, 12);
  const c = bias.createState(STATION);
  bias.addObs(c, near); bias.addObs(c, late);
  assert.equal(c.obs[hour].temp, 12);
});

// ------------------------------------------------------------------ 14
t('prune: old pending and old observations go, the bias table stays', () => {
  const now = Date.UTC(2026, 2, 1);
  const state = bias.createState(STATION);
  state.pending = [{ t: now - 2 * DAY - 1 }, { t: now - 2 * DAY }, { t: now - DAY }, { t: now - H, done: true }, { t: now + H }];
  state.obs = {
    [now - (B.keepDays + 1) * DAY]: { temp: 1 },
    [now - (B.keepDays - 1) * DAY]: { temp: 2 },
  };
  state.table['om_test|temp|1|0'] = { num: 1, den: 1, n: 5 };
  const out = bias.prune(state, now);
  assert.equal(out, state);
  assert.deepEqual(state.pending.map((p) => p.t), [now - 2 * DAY, now - DAY, now + H]);
  assert.deepEqual(Object.keys(state.obs).map(Number), [now - (B.keepDays - 1) * DAY]);
  assert.deepEqual(state.table['om_test|temp|1|0'], { num: 1, den: 1, n: 5 });
});

// ------------------------------------------------------------------ 15
t('applyToSources: observations untouched, models corrected, [] -> none, errors untouched', () => {
  const state = learnedState(1.5, 1000);
  const now = Date.UTC(2026, 0, 10, 6);
  const k = 1;
  const b = bias.stateBias(state, SRC, 'temp', B.leadHours[0], bias.segment(now, 0)).bias * k;
  const source = {
    source: SRC, label: SRC,
    current: { time: now, temp: 10, humidity: 50 },
    hourly: [{ t: now, temp: 10 }, { t: now + B.leadHours[0] * H, temp: 11 }, { t: now + B.leadHours[1] * H, temp: 12 }],
    daily: [{ date: '2026-01-10', max: 15, min: 5 }],
  };
  const learn = [{ state, k, distKm: 12.34 }];
  const out = bias.applyToSources([source], learn, { now, lon: 0, tzOffset: 0 })[0];
  assert.ok(Math.abs(out.current.temp - (10 - b)) < 1e-9, `current ${out.current.temp}`);
  for (let i = 0; i < source.hourly.length; i++) {
    assert.ok(Math.abs(out.hourly[i].temp - (source.hourly[i].temp - b)) < 1e-9, `hourly ${i}`);
  }
  assert.ok(Math.abs(out.daily[0].max - (15 - b)) < 1e-9, `max ${out.daily[0].max}`);
  assert.ok(Math.abs(out.daily[0].min - (5 - b)) < 1e-9, `min ${out.daily[0].min}`);
  assert.equal(out.bias.status, 'active');
  assert.equal(out.bias.value, Math.round(b * 100) / 100);
  assert.equal(out.bias.n, 1000);
  assert.equal(out.bias.station, STATION.id);
  assert.equal(out.bias.distKm, 12.3);

  const plain = bias.applyToSources([source], [], { now, lon: 0, tzOffset: 0 })[0];
  // no learning station -> no correction, but the local-skill factor defaults to 1 everywhere
  assert.deepEqual(plain.current, { ...source.current, lw: 1 });
  assert.deepEqual(plain.hourly, source.hourly.map((h) => ({ ...h, lw: 1 })));
  assert.deepEqual(plain.daily, source.daily.map((d) => ({ ...d, lwMax: 1, lwMin: 1 })));
  assert.deepEqual(plain.bias, { status: 'none', value: 0, n: 0 });

  // a station that cannot be used (unknown height difference, k = 0): nothing is corrected, and the report says why
  const noHeight = bias.applyToSources([source], [{ state, k: 0, distKm: 12.34 }], { now, lon: 0, tzOffset: 0 })[0];
  assert.equal(noHeight.current.temp, 10);
  assert.equal(noHeight.bias.status, 'height');

  const observed = { source: 'metar', observed: true, obs: { station: 'X' }, current: { temp: 5 }, hourly: [{ t: now, temp: 5 }], daily: [] };
  assert.equal(bias.applyToSources([observed], learn, { now, lon: 0, tzOffset: 0 })[0], observed);
  const failed = { source: 'x', error: 'boom' };
  const na = { source: 'y', na: true };
  const untouched = bias.applyToSources([failed, na], learn, { now, lon: 0, tzOffset: 0 });
  assert.equal(untouched[0], failed);
  assert.equal(untouched[1], na);
});

// ------------------------------------------------------------------ 16
t('applyToSources: local skill factors lw / lwMax / lwMin from the MAE table', () => {
  const now = Date.UTC(2026, 0, 10, 6);
  const state = bias.createState(STATION);
  const segs = 24 / B.segmentHours;
  const learnMae = (source, mae) => {
    for (const lead of B.leadHours) {
      for (let seg = 0; seg < segs; seg++) {
        state.table[`${source}|temp|${lead}|${seg}`] = { num: 0, den: 1, n: 100, ad: mae };   // ad/den = MAE
      }
    }
  };
  learnMae('a', 0.5); learnMae('b', 1.0);
  const mk = (source, temp) => ({
    source, label: source,
    current: { time: now, temp },
    hourly: [{ t: now, temp }],
    daily: [{ date: '2026-01-10', max: temp, min: temp }],
  });
  const observed = { source: 'metar', observed: true, obs: { station: 'X' }, current: { temp: 5 }, hourly: [], daily: [] };
  const [a, b, c, obs] = bias.applyToSources([mk('a', 10), mk('b', 11), mk('c', 12), observed],
    [{ state, k: 1, distKm: 5 }], { now, lon: 0, tzOffset: 0 });
  // inv = 1/max(MAE, 0.3)²: inv(a) = 4, inv(b) = 1, mean = 2.5
  // full step: lw(a) = ½ + ½·4/2.5 = 1.3; lw(b) = ½ + ½·1/2.5 = 0.7; with n = 100 samples only n/(n+n0) of the step
  const ramp = 100 / (100 + B.n0);
  const la = 1 + ramp * 0.3, lb = 1 - ramp * 0.3;
  assert.ok(Math.abs(a.current.lw - la) < 1e-12, `a current lw ${a.current.lw}`);
  assert.ok(Math.abs(a.hourly[0].lw - la) < 1e-12, `a hourly lw ${a.hourly[0].lw}`);
  assert.ok(Math.abs(a.daily[0].lwMax - la) < 1e-12, `a lwMax ${a.daily[0].lwMax}`);
  assert.ok(Math.abs(a.daily[0].lwMin - la) < 1e-12, `a lwMin ${a.daily[0].lwMin}`);
  assert.ok(Math.abs(b.current.lw - lb) < 1e-12, `b current lw ${b.current.lw}`);
  assert.ok(Math.abs(b.hourly[0].lw - lb) < 1e-12, `b hourly lw ${b.hourly[0].lw}`);
  assert.ok(Math.abs(b.daily[0].lwMax - lb) < 1e-12, `b lwMax ${b.daily[0].lwMax}`);
  assert.ok(Math.abs(b.daily[0].lwMin - lb) < 1e-12, `b lwMin ${b.daily[0].lwMin}`);
  // a source without a score at that instant gets 1
  assert.equal(c.current.lw, 1);
  assert.equal(c.hourly[0].lw, 1);
  assert.equal(c.daily[0].lwMax, 1);
  assert.equal(c.daily[0].lwMin, 1);
  // observed sources are untouched
  assert.equal(obs, observed);
});

// ------------------------------------------------------------------ 17
t('JSON round trip: the parsed state behaves identically in correctionFor', () => {
  const state = learnedState(1.7, 500);
  const copy = JSON.parse(JSON.stringify(state));
  const now = Date.UTC(2026, 0, 10, 6);
  for (const lead of B.leadHours) {
    const at = now + lead * H;
    const args = [SRC, 'temp', at, lead, 0];
    const a = bias.correctionFor([{ state, k: 0.7 }], ...args);
    const b = bias.correctionFor([{ state: copy, k: 0.7 }], ...args);
    assert.deepEqual(b, a, `lead ${lead}`);
  }
});

// ------------------------------------------------------------------ 18
t('freshness: full strength for staleDays after the newest sample, then e-folding over memoryDays', () => {
  const now = Date.UTC(2026, 0, 30, 6);
  const at = now + 6 * H;
  const seg = bias.segment(at, 0);
  const aged = (days) => {
    const state = learnedState(2, 1000);
    for (const c of Object.values(state.table)) c.t = now - days * DAY;
    return bias.correctionFor([{ state, k: 1 }], SRC, 'temp', at, 6, 0, now);
  };
  const full = bias.stateBias(learnedState(2, 1000), SRC, 'temp', 6, seg).bias;
  assert.ok(Math.abs(aged(0).value - full) < 1e-12, 'fresh');
  assert.ok(Math.abs(aged(B.staleDays).value - full) < 1e-12, 'exactly staleDays old');
  assert.ok(Math.abs(aged(B.staleDays + B.memoryDays).value - full * Math.exp(-1)) < 1e-12, 'one memory later: 1/e');
  assert.ok(aged(B.staleDays + 5 * B.memoryDays).value < full * 0.01, 'long gone');
  assert.equal(aged(B.staleDays + B.memoryDays).status, 'active', 'still active, just weaker');
  // a key without `t` (store from before) and a call without `now` count as fresh
  assert.equal(bias.freshness({ num: 1, den: 1, n: 1 }, now), 1);
  assert.equal(bias.freshness({ t: now - 100 * DAY }, undefined), 1);
  // update() stamps the newest scored valid time
  const { state, now: last } = simulate(2, () => 2);
  const stamped = Object.values(state.table).map((c) => c.t);
  assert.ok(stamped.every((x) => Number.isFinite(x) && x <= last), 'every learned key has t');
});

// ------------------------------------------------------------------ 19
t('freshness: a stale skill factor fades back towards 1', () => {
  const now = Date.UTC(2026, 0, 30, 6);
  const state = bias.createState(STATION);
  const segs = 24 / B.segmentHours;
  const old = now - (B.staleDays + B.memoryDays) * DAY;
  for (const [source, mae] of [['a', 0.5], ['b', 1.0]]) {
    for (const lead of B.leadHours) {
      for (let seg = 0; seg < segs; seg++) state.table[`${source}|temp|${lead}|${seg}`] = { num: 0, den: 1, n: 100, ad: mae, t: old };
    }
  }
  const mk = (source) => ({ source, label: source, current: { time: now, temp: 10 }, hourly: [], daily: [] });
  const [a, b] = bias.applyToSources([mk('a'), mk('b')], [{ state, k: 1, distKm: 5 }], { now, lon: 0, tzOffset: 0 });
  // fresh they would be 1 ± ramp·0.3 (test 16); one memory past staleDays only 1/e of that step is left
  const ramp = 100 / (100 + B.n0);
  assert.ok(Math.abs(a.current.lw - (1 + ramp * 0.3 * Math.exp(-1))) < 1e-12, `a ${a.current.lw}`);
  assert.ok(Math.abs(b.current.lw - (1 - ramp * 0.3 * Math.exp(-1))) < 1e-12, `b ${b.current.lw}`);
});

// ------------------------------------------------------------------ 20
t('bad data: implausible measurements are not stored and cannot block a good report', () => {
  const hour = Date.UTC(2026, 0, 1, 5);
  const state = bias.createState(STATION);
  bias.addObs(state, { t: hour, temp: 99 });            // broken report exactly on the hour
  assert.deepEqual(state.obs, {});
  bias.addObs(state, { t: hour + 5 * 60e3, temp: 12 });  // the good one 5 min later still gets in
  assert.equal(state.obs[hour].temp, 12);
  bias.addObs(state, { t: hour + 2 * 60e3, temp: -120 });
  assert.equal(state.obs[hour].temp, 12, 'an implausible closer report does not replace it');
});

// ------------------------------------------------------------------ 21
t('bad data: a forecast error above maxErrorC is not learned', () => {
  const state = bias.createState(STATION);
  const now = Date.UTC(2026, 0, 1, 5);
  const lead = B.leadHours[0];
  const at = now + lead * H;
  bias.record(state, [model([{ t: at, temp: TRUTH + B.maxErrorC + 1 }]), model([{ t: at, temp: TRUTH + 1 }], { source: 'ok' })], now);
  bias.addObs(state, { t: at, temp: TRUTH });
  bias.update(state);
  const seg = bias.segment(at, 0);
  assert.equal(bias.stateBias(state, SRC, 'temp', lead, seg).n, 0, 'the broken run is skipped');
  assert.equal(bias.stateBias(state, 'ok', 'temp', lead, seg).n, 1, 'the normal one is learned');
  assert.ok(state.pending.every((p) => p.done), 'both are marked scored');
  // the gate only sees the normal forecast
  assert.ok(Math.abs(state.gate[lead].raw - 1) < 1e-12, `gate raw ${state.gate[lead].raw}`);
});

// ------------------------------------------------------------------ 22
t('skill factors start near 1: one lucky sample does not take the weight', () => {
  const now = Date.UTC(2026, 0, 10, 6);
  const state = bias.createState(STATION);
  const segs = 24 / B.segmentHours;
  // a: one sample with a tiny error; b and c: one sample each with a normal error
  for (const [source, mae] of [['a', 0.1], ['b', 1.5], ['c', 1.5]]) {
    for (const lead of B.leadHours) {
      for (let seg = 0; seg < segs; seg++) state.table[`${source}|temp|${lead}|${seg}`] = { num: 0, den: 1, n: 1, ad: mae };
    }
  }
  const mk = (source) => ({ source, label: source, current: { time: now, temp: 10 }, hourly: [], daily: [] });
  const [a, b] = bias.applyToSources([mk('a'), mk('b'), mk('c')], [{ state, k: 1, distKm: 5 }], { now, lon: 0, tzOffset: 0 });
  // full step: inv(a) = 1/0.3² ≈ 11.1, inv(b) = inv(c) = 1/1.5² ≈ 0.44, mean ≈ 4.0 → lw(a) ≈ 1.89, lw(b) ≈ 0.56;
  // after one sample only 1/(1+n0) of that step
  const invA = 1 / 0.09, invB = 1 / 2.25, mean = (invA + 2 * invB) / 3;
  const ramp = 1 / (1 + B.n0);
  assert.ok(Math.abs(a.current.lw - (1 + ramp * (0.5 * invA / mean - 0.5))) < 1e-12, `a ${a.current.lw}`);
  assert.ok(Math.abs(b.current.lw - (1 + ramp * (0.5 * invB / mean - 0.5))) < 1e-12, `b ${b.current.lw}`);
  assert.ok(a.current.lw < 1.1 && b.current.lw > 0.95, `still close to equal: a ${a.current.lw}, b ${b.current.lw}`);
});

// ------------------------------------------------------------------ 23
t('record: the latest forecast inside a bin wins, scored entries stay, hours stop at maxLeadHours', () => {
  const state = bias.createState(STATION);
  const now = Date.UTC(2026, 0, 1, 5);
  const at = now + 30 * H;                                     // bin 24 (24–47 h ahead) at now and 3 h later
  const one = (temp) => [model([{ t: at, temp }])];
  bias.record(state, one(11), now);
  bias.record(state, one(12), now + 3 * H);
  assert.deepEqual(state.pending.map((p) => [p.lead, p.v.temp]), [[24, 12]]);
  bias.record(state, one(13), now + 7 * H);                    // 23 h ahead: the next bin, a new entry
  assert.deepEqual(state.pending.map((p) => [p.lead, p.v.temp]), [[24, 12], [12, 13]]);
  state.pending[1].done = true;
  bias.record(state, one(14), now + 8 * H);
  assert.equal(state.pending[1].v.temp, 13, 'a scored entry is not replaced');
  const far = bias.createState(STATION);
  bias.record(far, [model([{ t: now + (B.maxLeadHours - 1) * H, temp: 1 }, { t: now + B.maxLeadHours * H, temp: 1 }])], now);
  assert.deepEqual(far.pending.map((p) => p.t), [now + (B.maxLeadHours - 1) * H]);
});

// ------------------------------------------------------------------ 24
t('sampling: a PC that is on 15:00–03:00 only still learns every time of day at a lead of a day or more', () => {
  const state = bias.createState(STATION);
  const start = Date.UTC(2026, 0, 1);
  for (let i = 0; i < 20 * 24; i++) {
    const now = start + i * H;
    bias.addObs(state, { t: now, temp: TRUTH });
    if ([15, 18, 21, 0, 3].includes(new Date(now).getUTCHours())) bias.record(state, [series(now, 2)], now);
    bias.update(state);
    bias.prune(state, now);
  }
  for (const lead of B.leadHours.filter((L) => L >= 24 && L < MAX_LEAD))
    for (let seg = 0; seg < 4; seg++) assert.ok(bias.stateBias(state, SRC, 'temp', lead, seg).n >= 80, `lead ${lead} seg ${seg}`);
  assert.equal(bias.gateOpen(state, 24), true);
});

// ------------------------------------------------------------------ 25
t('memory: a segment gets segmentHours samples a day, so memoryDays·segmentHours samples are one e-folding', () => {
  const state = bias.createState(STATION);
  const lead = B.leadHours[0], at = Date.UTC(2026, 0, 1, 6);
  bias.record(state, [model([{ t: at, temp: TRUTH + 1 }])], at - lead * H);
  bias.addObs(state, { t: at, temp: TRUTH });
  bias.update(state);
  const alpha = 1 / (B.memoryDays * B.segmentHours);
  assert.ok(Math.abs(state.table[`${SRC}|temp|${lead}|${bias.segment(at, 0)}`].den - alpha) < 1e-15);
});

// ------------------------------------------------------------------ 26
t('gate and skill mean only count sources that have a weight in the fusion', () => {
  assert.equal(bias.used('om_cma'), false);
  assert.equal(bias.used('om_best'), false);
  const state = bias.createState(STATION);
  const lead = B.leadHours[0], now = Date.UTC(2026, 0, 1, 5), at = now + lead * H;
  bias.record(state, [model([{ t: at, temp: TRUTH + 1 }]), model([{ t: at, temp: TRUTH - 9 }], { source: 'om_cma' })], now);
  bias.addObs(state, { t: at, temp: TRUTH });
  bias.update(state);
  assert.ok(Math.abs(state.gate[lead].raw - 1) < 1e-12, `gate raw ${state.gate[lead].raw}`);
  assert.equal(bias.stateBias(state, 'om_cma', 'temp', lead, bias.segment(at, 0)).n, 1, 'still learned (user can read it)');
  // only a source without a weight: no gate score at all
  const none = bias.createState(STATION);
  bias.record(none, [model([{ t: at, temp: TRUTH }], { source: 'om_best' })], now);
  bias.addObs(none, { t: at, temp: TRUTH });
  bias.update(none);
  assert.deepEqual(none.gate, {});

  const s = bias.createState(STATION);
  for (const [source, mae] of [['a', 0.5], ['b', 1.0], ['om_best', 0.3]])
    for (const L of B.leadHours) for (let seg = 0; seg < 4; seg++) s.table[`${source}|temp|${L}|${seg}`] = { num: 0, den: 1, n: 100, ad: mae };
  const mk = (source) => ({ source, label: source, current: { time: now, temp: 10 }, hourly: [], daily: [] });
  const [a] = bias.applyToSources([mk('a'), mk('b'), mk('om_best')], [{ state: s, k: 1, distKm: 5 }], { now, lon: 0, tzOffset: 0 });
  assert.ok(Math.abs(a.current.lw - (1 + (100 / (100 + B.n0)) * 0.3)) < 1e-12, `a ${a.current.lw} (as without om_best)`);
});

// ------------------------------------------------------------------ 27
t('migrate: an old store keeps its table and measurements, its gate scores start over once', () => {
  const state = learnedState(2, 1000);
  state.v = 1; state.popGate = { 1: { n: 99 } }; state.obs = { 0: { temp: 1 } };
  const table = JSON.stringify(state.table);
  bias.migrate(state);
  assert.deepEqual([state.v, state.gate, state.popGate], [2, {}, {}]);
  assert.equal(JSON.stringify(state.table), table);
  state.gate = { 1: { n: 5 } };
  bias.migrate(state);
  assert.deepEqual(state.gate, { 1: { n: 5 } }, 'a v2 store is left alone');
  assert.equal(bias.createState(STATION).v, 2);
});

console.log(`\n${passed} passed`);
