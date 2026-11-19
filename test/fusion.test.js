// node test/fusion.test.js — robustness checks for the fusion engine (no network, no Electron)
const assert = require('node:assert');
const { fuse, fuseNumber, staleFactor } = require('../src/core/fusion/fuse');
const { applyNowcast } = require('../src/core/fusion/nowcast');

let passed = 0;
const t = (name, fn) => { fn(); passed++; console.log('ok -', name); };

// QWeather "now" is an observation (assumed 10 km away in CN) and gets the largest single weight; the others are models around 21°
const NOW = Date.UTC(2026, 10, 19, 6);
const models = [['om_best', 21.3], ['om_cma', 20.0], ['om_ecmwf', 21.3], ['om_gfs', 22.3], ['om_icon', 19.5], ['om_jma', 21.4]];
const src = (source, temp, extra = {}) => {
  const { current: cx, ...rest } = extra;
  return { source, label: source, current: { time: NOW, temp, humidity: 70, wind: 10, windDeg: 90, cat: 'cloudy', ...cx }, hourly: [], daily: [], ...rest };
};
const run = (qw, opts = {}) => fuse([...models.map(([s, v]) => src(s, v)), ...(qw === undefined ? [] : [src('qw', qw, { observed: true, ...opts.qwExtra })])], { region: 'CN', now: NOW, tzOffset: 8 * 3600, ...opts.fuse });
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
  const r = fuse([src('om_best', 21), src('om_gfs', 22), { source: 'qw', label: '和风', error: 'HTTP 500' }, { source: 'om_cma', label: 'CMA', na: true, reason: 'x' }], { region: 'OTHER' });
  assert.equal(r.sources.find(s => s.source === 'qw').status, 'failed');
  assert.equal(r.sources.find(s => s.source === 'om_cma').status, 'na');
});

t('stale source weight decays with age and is reported as stale', () => {
  assert.equal(staleFactor(0, 'current'), 1);
  assert.ok(Math.abs(staleFactor(45 * 60e3, 'current') - 0.5) < 1e-9);
  assert.equal(staleFactor(3 * 3600e3, 'current'), 0);
  // a stale observation keeps its old measurement time, so its weight falls through the age term
  const fresh = run(20.4).sources.find(s => s.source === 'qw');
  const r = run(20.4, { qwExtra: { staleAgeMs: 45 * 60e3, current: { time: NOW - 45 * 60e3 } } });
  const q = r.sources.find(s => s.source === 'qw');
  assert.equal(q.status, 'stale'); assert.equal(q.ageMin, 45); assert.equal(q.obs.ageMin, 45);
  assert.ok(q.weight < fresh.weight, `${q.weight} < ${fresh.weight}`);
  // a stale MODEL still decays linearly (its "now" is re-read from the stored hourly series)
  const m = fuse([src('om_ecmwf', 20), src('om_gfs', 22, { staleAgeMs: 45 * 60e3 })], { now: NOW });
  assert.equal(m.sources.find(s => s.source === 'om_gfs').weight, 0.5);
});

t('observation weight: a near, fresh station outweighs the models; a far or old one gives way', () => {
  const ms = [['om_ecmwf', 20], ['om_gfs', 20], ['om_icon', 20], ['om_jma', 20], ['om_ukmo', 20], ['om_gem', 20], ['om_mf', 20], ['om_cma', 20]];
  const share = (obs, ageMin = 0) => {
    const S = [...ms.map(([s, v]) => src(s, v)), obsSrc('metar', 22, obs, { current: { time: NOW - ageMin * 60e3 } })];
    return fuse(S, { now: NOW }).sources.find(s => s.source === 'metar').share;
  };
  const near = share({ distKm: 2 }), mid = share({ distKm: 10 }, 20), far = share({ distKm: 40 }, 20), old = share({ distKm: 10 }, 150);
  assert.ok(near > 0.5, `near ${near}`);                       // ≈ 54 %
  assert.ok(mid > 0.3 && mid < 0.4, `10 km/20 min ${mid}`);    // ≈ 35 %
  assert.ok(far < mid && old < mid, `${far} ${old}`);
  assert.equal(share({ distKm: 2 }, 200), 0);                  // older than 3 h: dropped
});

t('QWeather "now" is an observation only in mainland China; elsewhere it is one model-like vote', () => {
  const S = region => fuse([src('om_ecmwf', 20), src('om_gfs', 20), src('qw', 22, { observed: true })], { now: NOW, region });
  const cn = S('CN').sources.find(s => s.source === 'qw'), other = S('OTHER').sources.find(s => s.source === 'qw');
  assert.ok(cn.obs && cn.obs.assumed && cn.obs.distKm === 10);
  assert.equal(other.obs, null);
  assert.equal(other.weight, 1);
  assert.ok(Math.abs(other.share - 1 / 3) < 1e-9, `share ${other.share}`);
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
  const r = fuse(S, { region: 'OTHER', now: NOW });
  assert.ok(Math.abs(r.current.temp - 21.5) < 1e-9, `got ${r.current.temp}`);   // 1 vote ECMWF + 1 vote HARMONIE
  assert.ok(Math.abs(r.sources.find(s => s.source === 'om_ecmwf').share - 0.5) < 1e-9);
});

t('report is sorted by share, shares of kept sources sum to 1', () => {
  const r = run(20.4);
  const shares = r.sources.map(s => s.share);
  assert.deepEqual(shares, [...shares].sort((a, b) => b - a));
  assert.ok(Math.abs(shares.reduce((a, b) => a + b, 0) - 1) < 1e-9);
  assert.equal(r.sources[0].source, 'qw');
});

t('nowcast: rain falling now overrides a dry condition, not a wet one', () => {
  const now = Date.UTC(2026, 10, 19, 6);
  const mins = (arr) => ({ items: arr.map(([dt, precip, type]) => ({ t: now + dt * 60e3, precip, type })) });
  const sunny = { temp: 3, cat: 'clear', catZh: '晴' };
  assert.equal(applyNowcast(sunny, mins([[0, 0], [5, 0], [10, 0]]), now), sunny);
  assert.equal(applyNowcast(sunny, mins([[0, 0.05, 'snow'], [5, 0.1, 'snow']]), now).cat, 'lightSnow');
  assert.equal(applyNowcast({ temp: 15, cat: 'partly' }, mins([[0, 0.3, 'rain']]), now).cat, 'rain');
  assert.equal(applyNowcast({ temp: 15, cat: 'partly' }, mins([[40, 0.3, 'rain']]), now).cat, 'partly');
  const wet = { temp: 15, cat: 'thunder' };
  assert.equal(applyNowcast(wet, mins([[0, 0.1, 'rain']]), now), wet);
});

t('per-horizon shares: a short-range model drops out of days 3–7', () => {
  const now = Date.UTC(2026, 10, 19, 0);
  const hours = (n) => Array.from({ length: n }, (_, i) => ({ t: now + i * 3600e3, temp: 10 }));
  const days = (n) => Array.from({ length: n }, (_, i) => ({ date: new Date(now + i * 864e5).toISOString().slice(0, 10), max: 12, min: 5 }));
  const S = [
    { source: 'om_ecmwf', label: 'E', upstream: 'ecmwf', current: { temp: 10 }, hourly: hours(168), daily: days(7) },
    { source: 'om_knmi', label: 'K', upstream: 'harmonie', current: { temp: 10 }, hourly: hours(60), daily: days(2) },
  ];
  const r = fuse(S, { region: 'OTHER', now, tzOffset: 0 });
  const k = r.sources.find(s => s.source === 'om_knmi');
  assert.ok(Math.abs(k.shares.h48 - 0.5) < 1e-9, k.shares.h48);
  assert.equal(k.shares.d37, 0);
  assert.equal(r.sources.find(s => s.source === 'om_ecmwf').shares.d37, 1);
});

console.log(`\n${passed} passed`);
