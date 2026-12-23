// node test/fusion.test.js — robustness checks for the fusion engine (no network, no Electron)
const assert = require('node:assert');
const { fuse, fuseNumber, staleFactor, fuseCategory, fuseDetail } = require('../src/core/fusion/fuse');
const { applyNowcast } = require('../src/core/fusion/nowcast');
const { restOfToday } = require('../src/core/fusion/today');
const P = require('../src/core/fusion/priors.json');

let passed = 0;
const t = (name, fn) => { fn(); passed++; console.log('ok -', name); };

// QWeather "now" has no published station position, so it is one model-like vote; the others are models around 21°
const NOW = Date.UTC(2026, 10, 19, 6);
const models = [['om_best', 21.3], ['om_cma', 20.0], ['om_ecmwf', 21.3], ['om_gfs', 22.3], ['om_icon', 19.5], ['om_jma', 21.4]];
const src = (source, temp, extra = {}) => {
  const { current: cx, ...rest } = extra;
  return { source, label: source, current: { time: NOW, temp, humidity: 70, wind: 10, windDeg: 90, cat: 'cloudy', ...cx }, hourly: [], daily: [], ...rest };
};
const run = (qw, opts = {}) => fuse([...models.map(([s, v]) => src(s, v)), ...(qw === undefined ? [] : [src('qw', qw, { observed: true, ...opts.qwExtra })])], { now: NOW, tzOffset: 8 * 3600, ...opts.fuse });
const obsSrc = (source, temp, obs, extra = {}) => src(source, temp, { observed: true, obs, ...extra });

t('normal: QWeather close to models is kept and pulls the result', () => {
  const r = run(20.4);
  assert.ok(Math.abs(r.current.temp - 20.75) < 0.5, r.current.temp);
  assert.equal(r.sources.find(s => s.source === 'qw').status, 'ok');
});

t('broken dominant source (35°) is rejected, result stays near the models', () => {
  const r = run(35);
  assert.ok(r.current.temp > 20 && r.current.temp < 22, `got ${r.current.temp}`);
  assert.equal(r.sources.find(s => s.source === 'qw').status, 'rejected');
});

t('two models agreeing with each other are a real second opinion, not outliers', () => {
  const r = fuseNumber([['om_cma', 4.3], ['om_ecmwf', 4.9], ['om_gfs', 4.6], ['om_best', 4.9], ['om_icon', 0.5], ['om_jma', 0.6]].map(([s, v]) => ({ v, w: 1, s })), 'temp');
  assert.deepEqual(r.rejected, []); assert.equal(r.n, 6); assert.ok(r.spread > 1.5, `spread ${r.spread}`);
});

t('impossible value (999°) is rejected by the sanity range even with only 2 sources', () => {
  const r = fuseNumber([{ v: 999, w: 6, s: 'qw' }, { v: 21, w: 1, s: 'om_best' }], 'temp');
  assert.equal(r.value, 21); assert.deepEqual(r.rejected, ['qw']);
});

t('missing dominant source: result barely moves', () => {
  const a = run(20.4).current.temp, b = run(undefined).current.temp;
  assert.ok(Math.abs(a - b) < 0.6, `${a} vs ${b}`);
});

t('failed source is reported as failed, not-applicable as na', () => {
  const r = fuse([src('om_best', 21), src('om_gfs', 22), { source: 'qw', label: '和风', error: 'HTTP 500' }, { source: 'om_cma', label: 'CMA', na: true, reason: 'x' }]);
  assert.equal(r.sources.find(s => s.source === 'qw').status, 'failed');
  assert.equal(r.sources.find(s => s.source === 'om_cma').status, 'na');
});

t('stale source weight decays with age and is reported as stale', () => {
  assert.equal(staleFactor(0, 'current'), 1);
  assert.ok(Math.abs(staleFactor(45 * 60e3, 'current') - 0.5) < 1e-9);
  assert.equal(staleFactor(3 * 3600e3, 'current'), 0);
  // a stale observation keeps its old measurement time, so its weight falls through the age term
  const qwObs = { obs: { station: 'ZSPD', distKm: 10 } };
  const fresh = run(20.4, { qwExtra: qwObs, fuse: { obsWeighting: 'variance' } }).sources.find(s => s.source === 'qw');
  const r = run(20.4, { qwExtra: { ...qwObs, staleAgeMs: 45 * 60e3, current: { time: NOW - 45 * 60e3 } }, fuse: { obsWeighting: 'variance' } });
  const q = r.sources.find(s => s.source === 'qw');
  assert.equal(q.status, 'stale'); assert.equal(q.ageMin, 45); assert.equal(q.obs.ageMin, 45);
  assert.ok(q.weight < fresh.weight, `${q.weight} < ${fresh.weight}`);
  // a stale MODEL still decays linearly (its "now" is re-read from the stored hourly series)
  const m = fuse([src('om_ecmwf', 20), src('om_gfs', 22, { staleAgeMs: 45 * 60e3 })], { now: NOW });
  assert.equal(m.sources.find(s => s.source === 'om_gfs').weight, 0.5);
});

t('observation weight: a near, fresh station outweighs the models; a far or old one gives way', () => {
  const ms = [['om_ecmwf', 20], ['om_gfs', 20], ['om_icon', 20], ['om_jma', 20], ['om_ukmo', 20], ['om_gem', 20], ['om_mf', 20], ['om_cma', 20]];
  // Inverse-variance shares (priors.js header). 7 models have weight (om_cma is 0):
  //   σm² = 3.25·(0.55 + 0.45/7) = 1.99643
  //   σo² = 0.40 + 0.89·√d + 0.02·age
  //   c   = 0.51·√(σm²·σo²)          (current.obsModelCorr)
  //   share = (σm²−c)/(σm²+σo²−2c)
  // near 2 km:      c = 0.92806 → share ≈ 0.59388
  // 10 km / 20 min: c = 1.36999 → share ≈ 0.21821
  // 40 km / 20 min: c = 1.82711 → share ≈ 0.03549
  // 10 km / 150 min: c = 1.79638 → share ≈ 0.04332
  const expected = (distKm, ageMin) => {
    const sm2 = 3.25 * (0.55 + 0.45 / 7);
    const so2 = 0.40 + 0.89 * Math.sqrt(distKm) + 0.02 * ageMin;
    const c = 0.51 * Math.sqrt(sm2 * so2);
    return (sm2 - c) / (sm2 + so2 - 2 * c);
  };
  const share = (obs, ageMin = 0) => {
    const S = [...ms.map(([s, v]) => src(s, v)), obsSrc('metar', 22, obs, { current: { time: NOW - ageMin * 60e3 } })];
    return fuse(S, { now: NOW, obsWeighting: 'variance' }).sources.find(s => s.source === 'metar').share;
  };
  const near = share({ distKm: 2 }), mid = share({ distKm: 10 }, 20), far = share({ distKm: 40 }, 20), old = share({ distKm: 10 }, 150);
  assert.ok(Math.abs(near - expected(2, 0)) < 1e-12, `near ${near}`);
  assert.ok(Math.abs(mid - expected(10, 20)) < 1e-12, `10 km/20 min ${mid}`);
  assert.ok(Math.abs(far - expected(40, 20)) < 1e-12, `far ${far}`);
  assert.ok(Math.abs(old - expected(10, 150)) < 1e-12, `old ${old}`);
  assert.ok(far < mid && old < mid, `${far} ${old}`);
  assert.equal(share({ distKm: 2 }, 200), 0);                  // older than 3 h: dropped
});

t('a source without its own station position is one model-like vote everywhere', () => {
  const r = fuse([src('om_ecmwf', 20), src('om_gfs', 20), src('qw', 22, { observed: true })], { now: NOW });
  const q = r.sources.find(s => s.source === 'qw');
  assert.equal(q.obs, null);
  assert.equal(q.weight, 1);
  assert.ok(Math.abs(q.share - 1 / 3) < 1e-9, `share ${q.share}`);
});

t('an observed source with a station position is weighed as an observation', () => {
  const r = fuse([src('om_ecmwf', 20), src('om_gfs', 20),
    src('metar', 22, { observed: true, obs: { station: 'XXXX', distKm: 5, elev: 0 } })], { now: NOW, obsWeighting: 'variance' });
  const m = r.sources.find(s => s.source === 'metar');
  assert.ok(m.obs, 'obs block exists');
  assert.equal(m.obs.distKm, 5);
  assert.ok(!('assumed' in m.obs), 'no assumed field');
  assert.ok(m.share > 1 / 3, `share ${m.share}`);   // two models, 5 km: (σm²−c)/(σm²+σo²−2c) ≈ 0.527
});

t('one station reported by two services counts once (NWS KJFK + METAR KJFK)', () => {
  const ms = [src('om_ecmwf', 20), src('om_gfs', 20)];
  const one = fuse([...ms, obsSrc('metar', 22, { station: 'KJFK', distKm: 3 })], { now: NOW });
  const two = fuse([...ms, obsSrc('metar', 22, { station: 'KJFK', distKm: 3 }), obsSrc('nws', 22, { station: 'KJFK', distKm: 3 })], { now: NOW });
  const obsShare = r => r.sources.filter(s => s.obs).reduce((a, s) => a + s.share, 0);
  assert.ok(Math.abs(obsShare(one) - obsShare(two)) < 1e-9, `${obsShare(one)} vs ${obsShare(two)}`);
});

t('an observing station higher up is corrected to the location height (6.5 °C per km)', () => {
  const S = [obsSrc('metar', 10, { distKm: 1, elev: 600 })];
  const r = fuse(S, { now: NOW, elevation: 100 });
  assert.ok(Math.abs(r.current.temp - 13.25) < 1e-9, `got ${r.current.temp}`);
  assert.equal(r.sources[0].obs.dz, 500);
});

t('Open-Meteo best_match duplicates another model and gets no vote', () => {
  const r = fuse([src('om_best', 30), src('om_ecmwf', 20), src('om_gfs', 22)], { now: NOW });
  assert.ok(Math.abs(r.current.temp - 21) < 1e-9, `got ${r.current.temp}`);
  assert.equal(r.sources.find(s => s.source === 'om_best').share, 0);
});

t('sources of one model family split one vote', () => {
  const S = [src('om_ecmwf', 20, { upstream: 'ecmwf' }), src('om_knmi', 23, { upstream: 'harmonie' }), src('om_dmi', 23, { upstream: 'harmonie' }), src('om_metno', 23, { upstream: 'harmonie' })];
  const r = fuse(S, { now: NOW });
  assert.ok(Math.abs(r.current.temp - 21.5) < 1e-9, `got ${r.current.temp}`);   // 1 vote ECMWF + 1 vote HARMONIE
  assert.ok(Math.abs(r.sources.find(s => s.source === 'om_ecmwf').share - 0.5) < 1e-9);
});

t('report is sorted by share, shares of kept sources sum to 1', () => {
  const r = run(20.4, { qwExtra: { obs: { station: 'ZSPD', distKm: 2 } }, fuse: { obsWeighting: 'variance' } });
  const shares = r.sources.map(s => s.share);
  assert.deepEqual(shares, [...shares].sort((a, b) => b - a));
  assert.ok(Math.abs(shares.reduce((a, b) => a + b, 0) - 1) < 1e-9);
  assert.equal(r.sources[0].source, 'qw');
});

t('vote: a fresh measurement counts like one model', () => {
  const S = [src('om_ecmwf', 20), src('om_gfs', 20), obsSrc('metar', 23, { station: 'X', distKm: 5 })];
  const r = fuse(S, { now: NOW });
  const m = r.sources.find(s => s.source === 'metar');
  assert.equal(r.current.temp, 21);                 // (20 + 20 + 23) / 3
  assert.equal(m.weight, 1);
  assert.ok(Math.abs(m.share - 1 / 3) < 1e-12, `share ${m.share}`);
});

t('vote: a measurement older than maxObsAgeMin is dropped', () => {
  const ageMs = (P.current.maxObsAgeMin + 1) * 60e3;
  const S = [src('om_ecmwf', 20), src('om_gfs', 20),
    obsSrc('metar', 23, { station: 'X', distKm: 5 }, { current: { time: NOW - ageMs } })];
  const r = fuse(S, { now: NOW });
  const m = r.sources.find(s => s.source === 'metar');
  assert.equal(m.weight, 0);
  assert.equal(m.share, 0);
  assert.equal(r.current.temp, 20);
});

t('vote: one station through two services shares one vote', () => {
  const S = [src('om_ecmwf', 20), src('om_gfs', 20),
    obsSrc('metar', 22, { station: 'JFK', distKm: 5 }),
    obsSrc('nws', 22, { station: 'KJFK', distKm: 5 })];
  const r = fuse(S, { now: NOW });
  const w = source => r.sources.find(s => s.source === source).weight;
  assert.equal(w('metar'), 0.5);
  assert.equal(w('nws'), 0.5);
  assert.ok(Math.abs(r.current.temp - 62 / 3) < 1e-12, `got ${r.current.temp}`);   // one 22° measurement next to two 20° models
  const obsShare = r.sources.filter(s => s.obs).reduce((a, s) => a + s.share, 0);
  assert.ok(Math.abs(obsShare - 1 / 3) < 1e-12, `obs share ${obsShare}`);
});

t('variance: with obsModelCorr the share equals (σm²−c)/(σm²+σo²−2c)', () => {
  const S = [src('om_ecmwf', 20), src('om_gfs', 20), obsSrc('metar', 23, { station: 'X', distKm: 5 })];
  const r = fuse(S, { now: NOW, obsWeighting: 'variance' });
  const m = r.sources.find(s => s.source === 'metar');
  const me = P.current.modelError.temp, oe = P.current.obsError.temp, rho = P.current.obsModelCorr.temp;
  // two models: σm² = 3.25·(0.55 + 0.45/2) = 2.51875
  // 5 km, fresh: σo² = 0.40 + 0.89·√5 = 2.39010
  // c = 0.51·√(2.51875·2.39010) = 1.25133
  // share = (2.51875−1.25133)/(2.51875+2.39010−2·1.25133) ≈ 0.526733
  const sm2 = me.var * (me.rho + (1 - me.rho) / 2);
  const so2 = oe.s0 + oe.c * Math.sqrt(5) + oe.k * 0;
  const c = rho * Math.sqrt(sm2 * so2);
  const expected = (sm2 - c) / (sm2 + so2 - 2 * c);
  assert.ok(Math.abs(m.share - expected) < 1e-12, `share ${m.share} vs ${expected}`);
});

t('om_cma has no weight', () => {
  const r = fuse([src('om_cma', 30), src('om_ecmwf', 20), src('om_gfs', 20)], { now: NOW });
  const m = r.sources.find(s => s.source === 'om_cma');
  assert.equal(r.current.temp, 20);
  assert.equal(m.weight, 0);
  assert.equal(m.share, 0);
});

t('local skill factors scale temperature weights', () => {
  const day = '2026-11-19';   // NOW is 06:00 UTC and tzOffset is 0
  const mk = (source, temp, lw) => ({
    source, label: source,
    current: { time: NOW, temp, ...(lw == null ? {} : { lw }) },
    hourly: [{ t: NOW, temp, ...(lw == null ? {} : { lw }) }],
    daily: [{ date: day, max: temp, min: temp, pop: 0, uv: 0, cat: 'clear', ...(lw == null ? {} : { lwMax: lw, lwMin: lw }) }],
  });
  const r = fuse([mk('om_ecmwf', 10, 3), mk('om_gfs', 20, 1)], { now: NOW, tzOffset: 0 });
  // weights 3 and 1: (10·3 + 20·1)/4 = 12.5
  assert.ok(Math.abs(r.hourly[0].temp - 12.5) < 1e-12, `hourly ${r.hourly[0].temp}`);
  assert.ok(Math.abs(r.daily[0].max - 12.5) < 1e-12, `daily max ${r.daily[0].max}`);
  assert.ok(Math.abs(r.daily[0].min - 12.5) < 1e-12, `daily min ${r.daily[0].min}`);
  assert.ok(Math.abs(r.current.temp - 12.5) < 1e-12, `current ${r.current.temp}`);
  // no lw anywhere: plain (10 + 20)/2 = 15
  const p = fuse([mk('om_ecmwf', 10), mk('om_gfs', 20)], { now: NOW, tzOffset: 0 });
  assert.equal(p.hourly[0].temp, 15);
  assert.equal(p.daily[0].max, 15);
  assert.equal(p.daily[0].min, 15);
  assert.equal(p.current.temp, 15);
});

t('nowcast: rain falling now overrides a dry condition, not a wet one', () => {
  const now = Date.UTC(2026, 10, 19, 6);
  const mins = (arr) => ({ items: arr.map(([dt, precip, type]) => ({ t: now + dt * 60e3, precip, type })) });
  const sunny = { temp: 3, cat: 'clear', catZh: '晴' };
  assert.equal(applyNowcast(sunny, mins([[0, 0], [5, 0], [10, 0]]), now), sunny);
  assert.equal(applyNowcast(sunny, mins([[0, 0.01, 'snow'], [5, 0.02, 'snow']]), now).cat, 'lightSnow');
  assert.equal(applyNowcast({ temp: 15, cat: 'partly' }, mins([[0, 0.3, 'rain']]), now).cat, 'rain');
  assert.equal(applyNowcast({ temp: 15, cat: 'partly' }, mins([[40, 0.3, 'rain']]), now).cat, 'partly');
  const wet = { temp: 15, cat: 'thunder' };
  assert.equal(applyNowcast(wet, mins([[0, 0.1, 'rain']]), now), wet);
});

t('nowcast: minutes and hours call the same fall the same', () => {
  const now = Date.UTC(2026, 10, 19, 6);
  const at = (mmPerHour, type) => applyNowcast({ temp: type === 'snow' ? -5 : 15, cat: 'overcast' },
    { items: [0, 5, 10].map(dt => ({ t: now + dt * 60e3, precip: mmPerHour / 12, type })) }, now).cat;
  // the hourly amounts at which the models' codes change (Open-Meteo): rain 2.5 / 7.6 mm, snow 0.29 / 1.14 mm
  assert.deepEqual([2.4, 2.5, 7.5, 7.6].map(mm => at(mm, 'rain')), ['lightRain', 'rain', 'rain', 'heavyRain']);
  assert.deepEqual([0.28, 0.3, 1.1, 1.2].map(mm => at(mm, 'snow')), ['lightSnow', 'snow', 'snow', 'heavySnow']);
  // one strong 5-minute step does not name the whole shower
  const burst = { items: [[0, 0.7], [5, 0.1], [10, 0.1]].map(([dt, precip]) => ({ t: now + dt * 60e3, precip, type: 'rain' })) };
  assert.equal(applyNowcast({ temp: 15, cat: 'overcast' }, burst, now).cat, 'rain');
});

// a source whose hour h (local, 1–24; 24 = midnight) is given by at(h); whole-day row as the providers make it
const dayOf = (source, at, row = {}) => ({ source, label: source,
  hourly: Array.from({ length: 24 }, (_, i) => ({ t: Date.UTC(2026, 11, 22, 16) + (i + 1) * 3600e3, temp: -10, ...at(i + 1) })),
  daily: [{ date: '2026-12-23', max: -9, min: -19, cat: 'heavySnow', detail: 'snowShower', pop: 100, ...row },
    { date: '2026-12-24', max: -8, min: -18, cat: 'snow', detail: null, pop: 80 }] });
const restAt = (hour, ...sources) => restOfToday(sources, { now: Date.UTC(2026, 11, 22, 16) + hour * 3600e3, tzOffset: 28800 });

t('today: snow or rain that has ended is not in today\'s row (Ürümqi, 2026-12-23)', () => {
  for (const wet of ['snow', 'heavyRain', 'lightRain', 'shower', 'thunder', 'sleet', 'freezing']) {
    const morning = dayOf('om_gfs', h => (h <= 10 ? { cat: wet, precip: 0.6, pop: 100 } : { cat: 'clear', precip: 0, pop: 0 }));
    const [s] = restAt(12.8, morning);
    assert.deepEqual([s.daily[0].cat, s.daily[0].pop, s.daily[0].detail], ['clear', 0, null], wet);
    assert.deepEqual([s.daily[0].max, s.daily[0].min], [-9, -19], 'temperatures stay those of the day');
    assert.equal(s.daily[1], morning.daily[1], 'other days are untouched');
    assert.equal(morning.daily[0].cat, 'heavySnow', 'the raw answer is not changed');
    assert.equal(fuse(restAt(12.8, morning), { now: Date.UTC(2026, 11, 23, 4, 48), tzOffset: 28800 }).daily[0].cat, 'clear');
    assert.notEqual(restAt(8, morning)[0].daily[0].cat, 'clear', 'still falling at 8: ' + wet);
  }
});

t('today: the level is what is still to fall; evening, midnight and sources without hours', () => {
  const steady = dayOf('om_icon', () => ({ cat: 'lightSnow', precip: 0.6, pop: 90 }));
  assert.equal(restAt(0.5, steady)[0].daily[0].cat, 'blizzard');
  assert.equal(restAt(14.5, steady)[0].daily[0].cat, 'heavySnow');   // 10 hours, 6 mm
  assert.equal(restAt(23.5, steady)[0].daily[0].cat, 'lightSnow');   // the hour that ends at midnight still counts
  const evening = dayOf('om_jma', h => ({ cat: h > 18 ? 'clear' : 'overcast', precip: 0, pop: 0 }));
  assert.equal(restAt(16.5, evening)[0].daily[0].cat, 'overcast');
  assert.equal(restAt(19.5, evening)[0].daily[0].cat, 'clear');
  // no amounts (NWS): any wet hour left makes it wet, a past one does not
  const nws = dayOf('nws', h => ({ cat: h === 15 ? 'rain' : 'partly', pop: h === 15 ? 60 : 5 }));
  assert.deepEqual([restAt(12.5, nws)[0].daily[0].cat, restAt(15.5, nws)[0].daily[0].cat], ['rain', 'partly']);
  assert.deepEqual([restAt(12.5, nws)[0].daily[0].pop, restAt(15.5, nws)[0].daily[0].pop], [60, 5]);
  // a source with only a daily text (HKO) keeps its day unless others know the hours
  const text = { ...steady, source: 'hko', hourly: [] };
  assert.equal(restAt(12, text)[0], text);
  assert.deepEqual(restAt(19.5, text, evening).map(s => s.daily[0].cat), [null, 'clear']);
  assert.deepEqual(restAt(12, { source: 'qw', error: 'x' }, steady)[0], { source: 'qw', error: 'x' });
});

t('every category: agreement is shown as it is, and nothing is shown that no source says', () => {
  const { CATEGORIES } = require('../src/core/codes');
  const now = Date.UTC(2026, 10, 19, 6), cats = Object.keys(CATEGORIES), ids = ['om_gfs', 'om_icon', 'om_jma', 'om_gem', 'qw'];
  const show = list => {
    const f = fuse(list.map((cat, i) => ({ source: ids[i], label: ids[i], current: { temp: 1, cat, time: now },
      hourly: [{ t: now + 3600e3, temp: 1, cat }], daily: [{ date: '2026-11-20', max: 2, min: 0, cat }] })), { now });
    return [f.current.cat, f.hourly[0].cat, f.daily[0].cat];
  };
  for (const c of cats) assert.deepEqual(show(ids.map(() => c)), [c, c, c]);
  for (let i = 0; i < 60; i++) {
    const list = ids.map((_, j) => cats[(i * 7 + j * j * 13 + (i >> j) * 5) % cats.length]);
    for (const c of show(list)) assert.ok(list.includes(c), `${c} from ${list}`);
  }
});

t('per-horizon shares: a short-range model drops out of days 3–7', () => {
  const now = Date.UTC(2026, 10, 19, 0);
  const hours = (n) => Array.from({ length: n }, (_, i) => ({ t: now + i * 3600e3, temp: 10 }));
  const days = (n) => Array.from({ length: n }, (_, i) => ({ date: new Date(now + i * 864e5).toISOString().slice(0, 10), max: 12, min: 5 }));
  const S = [
    { source: 'om_ecmwf', label: 'E', upstream: 'ecmwf', current: { temp: 10 }, hourly: hours(168), daily: days(7) },
    { source: 'om_knmi', label: 'K', upstream: 'harmonie', current: { temp: 10 }, hourly: hours(60), daily: days(2) },
  ];
  const r = fuse(S, { now, tzOffset: 0 });
  const k = r.sources.find(s => s.source === 'om_knmi');
  assert.ok(Math.abs(k.shares.h48 - 0.5) < 1e-9, k.shares.h48);
  assert.equal(k.shares.d37, 0);
  assert.equal(r.sources.find(s => s.source === 'om_ecmwf').shares.d37, 1);
});

t('per-horizon shares: the real temperature weights, with skill factors, rejection and missing days', () => {
  const now = Date.UTC(2026, 10, 19, 0);
  const mk = (source, lw, days, temp = 10) => ({
    source, label: source, upstream: source, current: { temp },
    hourly: Array.from({ length: 60 }, (_, i) => ({ t: now + i * 3600e3, temp, lw: i < 24 ? lw : 1 })),
    daily: Array.from({ length: days }, (_, i) => ({
      date: new Date(now + i * 864e5).toISOString().slice(0, 10), max: temp, min: temp - 5, lwMax: lw, lwMin: 1,
    })),
  });
  const share = (sources, id) => fuse(sources, { now, tzOffset: 0 }).sources.find(s => s.source === id).shares;
  // half the hours 1.5 : 0.5, the other half 1 : 1 → 62.5 %; max 75 %, min 50 % on days 3–7 → 62.5 %
  const two = [mk('om_gfs', 1.5, 7), mk('om_icon', 0.5, 7)];
  assert.ok(Math.abs(share(two, 'om_gfs').h48 - 0.625) < 1e-9, share(two, 'om_gfs').h48);
  assert.ok(Math.abs(share(two, 'om_gfs').d37 - 0.625) < 1e-9, share(two, 'om_gfs').d37);
  // a model that ends after day 4 has half of days 3–4 and nothing on days 5–7
  const short = [mk('om_gfs', 1, 7), mk('om_mf', 1, 4)];
  assert.ok(Math.abs(share(short, 'om_mf').d37 - 0.5 * 2 / 5) < 1e-9, share(short, 'om_mf').d37);
  // a rejected outlier and a source without a weight have no share; the shares sum to 1
  const four = [mk('om_gfs', 1, 7), mk('om_icon', 1, 7), mk('om_jma', 1, 7), mk('om_gem', 1, 7, 40), mk('om_cma', 1, 7)];
  for (const k of ['h48', 'd37']) {
    assert.equal(share(four, 'om_gem')[k], 0);
    assert.equal(share(four, 'om_cma')[k], 0);
    assert.ok(Math.abs(four.reduce((a, s) => a + share(four, s.source)[k], 0) - 1) < 1e-9);
  }
});

t('fuseDetail: the finer word needs most of the weight behind the fused category; plain wins ties', () => {
  const { fromWmo, detailFromWmo, detailFromQWeather, fromQWeather } = require('../src/core/codes');
  // every detail comes with the category of the same code
  assert.equal(fromWmo(82), 'storm'); assert.equal(detailFromWmo(82), 'heavyShower');
  assert.equal(fromWmo(99), 'thunder'); assert.equal(detailFromWmo(99), 'thunderHail');
  assert.equal(detailFromWmo(61), null); assert.equal(detailFromWmo(53), null);
  assert.equal(fromQWeather(512), 'haze'); assert.equal(detailFromQWeather(512), 'heavyHaze');
  assert.equal(detailFromQWeather(305), null); assert.equal(detailFromQWeather(undefined), null);
  const v = (cat, detail, w = 1) => ({ cat, detail, w });
  assert.equal(fuseDetail([v('thunder', 'thunderHail'), v('thunder', 'thunderHail'), v('thunder', null)], 'thunder'), 'thunderHail');
  assert.equal(fuseDetail([v('thunder', 'thunderHail'), v('thunder', null)], 'thunder'), null, 'one against one: plain');
  assert.equal(fuseDetail([v('thunder', 'thunderHail', 3), v('rain', null, 5)], 'thunder'), 'thunderHail', 'only voters for the category count');
  assert.equal(fuseDetail([v('heavyRain', 'heavyShower'), v('heavyRain', 'extremeRain')], 'heavyRain'), 'extremeRain', 'tie: the more severe word');
  assert.equal(fuseDetail([v('rain', 'x')], null), null);
});

t('fuseCategory: rain needs 50 % of the weight for an hour and 70 % for a day (backtest #5)', () => {
  const PC = require('../src/core/fusion/priors.json').precipCall;
  const votes = (spec) => spec.flatMap(([cat, n]) => Array.from({ length: n }, () => ({ cat, w: 1 })));
  // 7 equal sources: 3 drizzle + 4 overcast → hourly overcast (it was drizzle at 40 %); 4 light rain + 3 overcast → rain
  assert.equal(fuseCategory(votes([['drizzle', 3], ['overcast', 4]]), PC.hourlyWetShare), 'overcast');
  assert.equal(fuseCategory(votes([['drizzle', 3], ['overcast', 4]])), 'drizzle', 'default 0.4 unchanged (current conditions)');
  assert.equal(fuseCategory(votes([['lightRain', 4], ['overcast', 3]]), PC.hourlyWetShare), 'lightRain');
  // 6 equal sources, exactly 50 %: rain (floating-point margin), also at the default
  assert.equal(fuseCategory(votes([['lightRain', 3], ['partly', 3]]), PC.hourlyWetShare), 'lightRain');
  assert.equal(fuseCategory(votes([['lightRain', 3], ['partly', 3]])), 'lightRain');
  // days, 7 equal sources: 5 light rain + 2 clear (71 %) → rain; 4 + 3 (57 %) → clear (it was rain)
  assert.equal(fuseCategory(votes([['lightRain', 5], ['clear', 2]]), PC.dailyWetShare), 'lightRain');
  assert.equal(fuseCategory(votes([['lightRain', 4], ['clear', 3]]), PC.dailyWetShare), 'clear');
  // the share is by weight, not by count: one heavy source can carry it
  assert.equal(fuseCategory([{ cat: 'rain', w: 3 }, { cat: 'clear', w: 1 }, { cat: 'clear', w: 1 }], PC.hourlyWetShare), 'rain');
});

console.log(`\n${passed} passed`);
