#!/usr/bin/env node
'use strict';

const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const crypto = require('node:crypto');
const assert = require('node:assert/strict');
const { createRequire } = require('node:module');

const root = path.resolve(__dirname, '../../..');
const fixtures = path.join(root, 'test/fixtures');
const fixtureNames = fs.readdirSync(fixtures).sort();
const now = Date.UTC(2026, 10, 19, 6);
class FixedDate extends Date {
  constructor(...args) { super(...(args.length ? args : [now])); }
  static now() { return now; }
}

const modules = {
  'fusion/fuse': ['fuse', 'fuseNumber', 'staleFactor', 'fuseCategory', 'fuseDetail'],
  codes: ['dailyCat', 'restOfDayCat', 'fromWmo', 'detailFromWmo', 'detailFromQWeather', 'fromQWeather'],
  'fusion/nowcast': ['applyNowcast'],
  'fusion/today': ['restOfToday'],
  'providers/hko': ['parseRhrread', 'parseFnd', 'hkoIconToCat', 'psrToPop'],
  'providers/nws': ['parseHourly', 'aggregateDaily', 'parseStations', 'parseLatest', 'compassToDeg',
    'parseWindSpeed', 'shortForecastToCat', 'shortForecastToDetail', 'haversineKm'],
  'providers/brightsky': ['parseCurrent', 'parseWeather', 'aggregateDaily', 'brightskyIconToCat', 'brightskyDetail'],
  'providers/registry': ['localProvidersFor', 'publicInfo'],
  'providers/metar': ['parseMetar', 'metarToCat', 'metarToDetail', 'rhFrom', 'metarWet'],
  'providers/openmeteo': ['modelsFor'],
  'providers/owm': ['owmToCat', 'parseCurrent', 'parseForecast'],
  'providers/tomorrow': ['tomorrowToCat', 'parseForecast'],
  'providers/weatherapi': ['weatherApiToCat', 'parseForecast'],
};
const cases = [];
const testInputFiles = ['test/fusion.test.js', 'test/providers.test.js'];
const fixtureByValue = new Map(fixtureNames.map(name => [JSON.stringify(fixture(name)), name]));

function fixture(name) {
  return JSON.parse(fs.readFileSync(path.join(fixtures, name), 'utf8'));
}

function record(name, test) {
  const calls = [];
  test((operation, args, value) => {
    const inputs = args.map(arg => {
      const file = fixtureByValue.get(JSON.stringify(arg));
      return file ? { fixture: file } : { value: arg === undefined ? null : arg };
    });
    calls.push({ operation, inputs, expected: value });
  });
  assert.ok(calls.length, name + ' made no recorded engine calls');
  cases.push({ name, calls });
}

function core(module) { return require(path.join(root, 'src/core', module)); }

function runNodeTests(file) {
  let capture;
  const run = (name, fn) => record(name, save => {
    capture = save;
    try { fn(); } finally { capture = null; }
  });
  const nativeRequire = createRequire(file);
  function requireForTest(specifier) {
    const match = /^\.\.\/src\/core\/(.+)$/.exec(specifier);
    const target = nativeRequire(specifier);
    const module = match?.[1];
    if (!modules[module]) return target;
    const intercepted = { ...target };
    for (const method of modules[module]) {
      intercepted[method] = (...args) => {
        if (module === 'fusion/fuse' && method === 'fuse') args[1] = { now, ...args[1] };
        const value = target[method](...args);
        if (capture) {
          const expected = method === 'localProvidersFor' ? { use: value.use.map(p => p.id), na: value.na } : value;
          capture(module + '.' + method, args, expected);
        }
        return value;
      };
    }
    return intercepted;
  }

  const source = fs.readFileSync(file, 'utf8');
  const registration = /^const t = .*$/m;
  assert.match(source, registration, 'Node test registration changed: ' + file);
  vm.runInNewContext(source.replace(registration, 'const t = registerGoldenCase;'), {
    __dirname: path.dirname(file), require: requireForTest, registerGoldenCase: run, Date: FixedDate, console: { log() {} },
  }, { filename: file });
}

function randomCases() {
  let state = 0x5eed2026;
  function random() {
    state = (Math.imul(state, 1664525) + 1013904223) >>> 0;
    return state / 2 ** 32;
  }
  const { fuse } = core('fusion/fuse');
  const { applyNowcast } = core('fusion/nowcast');
  const { restOfToday } = core('fusion/today');
  const ids = ['om_best', 'om_gfs', 'om_ecmwf', 'om_knmi', 'om_dmi', 'qw', 'metar', 'nws'];
  const cats = ['clear', 'partly', 'fog', 'rain', 'snow', 'thunder', null];
  const hour = 3600e3;
  for (let run = 0; run < 10; run++) {
    const options = { now, tzOffset: [-18000, 0, 19800, 28800][run % 4],
      elevation: 75, userWeights: { om_gfs: 0.25, om_knmi: 0, qw: 2 } };
    // half the runs use the inverse-variance observation weighting, half the default (priors current.obsWeighting)
    if (run % 2 === 1) options.obsWeighting = 'variance';
    // some runs carry local skill factors on temperature weights (bias.js applyToSources), values in [0.5, 1.5]
    const withSkill = run % 3 !== 1;
    const skill = () => 0.5 + random();
    const sources = ids.map((source, index) => {
      const cat = cats[Math.floor(random() * cats.length)];
      const temp = random() * 8 + 17;
      if (run % 4 === 0 && index === 3) return { source, label: source, error: 'HTTP 503' };
      if (run % 4 === 1 && index === 3) return { source, label: source, na: true };
      return { source, label: source, upstream: index === 3 || index === 4 ? 'harmonie' : source,
        observed: index >= 5, obs: index >= 6 ? { station: index === 6 ? 'KJFK' : 'JFK', distKm: random() * 60, elev: 120 } : null,
        staleAgeMs: run % 3 === 0 && index === 2 ? 2 * hour : 0,
        current: { temp: index === 1 && run % 3 === 0 ? 999 : temp, feels: temp - 2, humidity: random() * 100,
          wind: 10 * random(), windDeg: index % 2 ? 355 : 5, pressure: 980 + 30 * random(), cat,
          time: now - Math.floor(random() * 105e5), ...(withSkill ? { lw: skill() } : {}) },
        hourly: Array.from({ length: 30 }, (_, i) => ({ t: now + (i - 1 + (index === 4 ? 0.5 : 0)) * hour,
          temp: temp + random(), pop: random() * 100, cat, ...(withSkill ? { lw: skill() } : {}) })),
        daily: Array.from({ length: 8 }, (_, i) => ({ date: new Date(now + i * 24 * hour).toISOString().slice(0, 10),
          max: temp + 4, min: temp - 3, pop: random() * 100, uv: random() * 9, cat,
          ...(withSkill ? { lwMax: skill(), lwMin: skill() } : {}) })),
      };
    });
    const minutely = { items: [{ t: now, precip: random() * 1.5, type: run % 2 ? 'rain' : 'snow' }] };
    record('Seeded fusion/nowcast ' + (run + 1), save => {
      const fused = fuse(sources, options);
      save('fusion/today.restOfToday', [sources, options], restOfToday(sources, options));
      save('fusion/fuse.fuse', [sources, options], fused);
      save('fusion/nowcast.applyNowcast', [fused.current, minutely, now], applyNowcast(fused.current, minutely, now));
    });
  }
}

async function recordProvider(name, args, requests, fetch) {
  const http = core('http');
  const original = http.getJson;
  const seen = new Set();
  http.getJson = async url => {
    const match = requests.find(({ contains }) => url.includes(contains));
    assert.ok(match, 'Unexpected fixture request ' + url);
    seen.add(match.contains);
    return { ok: true, status: 200, body: match.fixture ? fixture(match.fixture) : match.body };
  };
  try {
    const expected = await fetch();
    assert.equal(seen.size, requests.length, name + ' request count');
    record(name, save => save('provider.fetch', [name, ...args, requests], expected));
  } finally {
    http.getJson = original;
  }
}

async function main() {
  for (const file of testInputFiles) runNodeTests(path.join(root, file));
  const hk = { lat: 22.30, lon: 114.17 };
  await recordProvider('HKO full fetch', [hk, now], [
    { contains: 'dataType=rhrread', fixture: 'hko-rhrread.json' },
    { contains: 'dataType=fnd', fixture: 'hko-fnd.json' },
  ], () => core('providers/hko').fetch(hk, { now }));
  const nws = core('providers/nws');
  await recordProvider('NWS full fetch', [{ lat: 40.78, lon: -73.97 }, now], [
    { contains: '/points/', fixture: 'nws-points.json' }, { contains: '?units=si', fixture: 'nws-hourly.json' },
    { contains: '/observations/latest', fixture: 'nws-latest.json' }, { contains: '/stations', fixture: 'nws-stations.json' },
  ], () => nws.fetch({ lat: 40.78, lon: -73.97 }, { now }));
  const berlin = { lat: 52.52, lon: 13.4 };
  await recordProvider('Bright Sky full fetch', [berlin, now], [
    { contains: '/current_weather?', fixture: 'brightsky-current.json' },
    { contains: '/weather?', fixture: 'brightsky-weather.json' },
  ], () => core('providers/brightsky').fetch(berlin, { now }));
  const metar = core('providers/metar');
  const airport = { lat: 23.39, lon: 113.3 };
  const metarNow = 1000 * fixture('metar-latest.json')[0].obsTime;
  await recordProvider('METAR full fetch', [airport, metarNow], [
    { contains: '/stationinfo?', fixture: 'metar-stationinfo.json' }, { contains: '/metar?', fixture: 'metar-latest.json' },
  ], () => metar.fetch(airport, { now: metarNow }));
  const openMeteo = core('providers/openmeteo');
  const multiModel = {
    utc_offset_seconds: 19800, elevation: 178.5,
    hourly: {
      time: Array.from({ length: 27 }, (_, i) => new Date(Date.UTC(2026, 10, 19, i)).toISOString().slice(0, 16)),
      temperature_2m_gfs_seamless: Array.from({ length: 27 }, (_, i) => i === 5 ? null : 18 + i / 2),
      temperature_2m: Array(27).fill(21), weather_code: Array(27).fill(2),
      is_day: Array.from({ length: 27 }, (_, i) => i >= 6 && i < 18 ? 1 : 0),
    },
    daily: { time: ['2026-11-19', '2026-11-20'], temperature_2m_max: [29, 28], temperature_2m_min: [16, 15],
      sunrise: ['2026-11-19T06:00', '2026-11-20T06:00'], sunset: ['2026-11-19T18:00', '2026-11-20T18:00'] },
  };
  const keys = ['om_gfs', 'om_ecmwf'];
  await recordProvider('Open-Meteo full fetch', [{ lat: 28.61, lon: 77.21 }, now, keys], [
    { contains: '/v1/forecast?', body: multiModel },
  ], () => openMeteo.fetchModels(keys, { lat: 28.61, lon: 77.21 }, now));
  const qw = core('providers/qweather');
  const cfg = { host: 'fixtures.invalid', key: 'fixture-key' };
  const loc = { lat: 22, lon: 113 };
  await recordProvider('QWeather full forecast', [loc, now, 28800], [
    { contains: '/current/', body: { validTime: '2026-11-19T14:00:00+08:00', temperature: { value: '23' },
      humidity: 0.75, wind: { speed: { value: 2, unit: 'm/s' }, direction: { degree: 90 } }, condition: { code: '305', text: '小雨' } } },
    { contains: '/hourly/', body: { hours: [{ forecastTime: '2026-11-19T15:00:00+08:00', temperature: 24,
      condition: { code: '100' }, precipitation: { probability: 0.15 } }] } },
    { contains: '/daily/', body: { days: [{ forecastStartTime: '2026-11-19T00:00:00+08:00', temperatureMax: 25,
      temperatureMin: 18, daytime: { condition: { code: '104' }, precipitation: { probability: 0.2 } },
      nighttime: { precipitation: { probability: 0.25 } }, astro: { sunrise: '2026-11-19T06:00:00+08:00' } }] } },
  ], () => qw.fetchForecast(cfg, loc, 28800));
  await recordProvider('QWeather minutely', [loc, now], [
    { contains: '/v7/minutely/5m?', body: { code: '200', updateTime: '2026-11-19T14:00:00+08:00', summary: '即将下雨',
      minutely: [{ fxTime: '2026-11-19T14:05:00+08:00', precip: '0.3', type: 'rain' }] } },
  ], () => qw.fetchMinutely(cfg, loc));
  await recordProvider('QWeather air quality', [loc, now], [
    { contains: '/airquality/v1/current/', body: {
      indexes: [{ code: 'us-epa', aqi: 51 }, { code: 'cn-mee', aqi: 37, aqiDisplay: '37', category: '优',
        primaryPollutant: { name: 'PM2.5' }, health: { advice: { generalPopulation: '适合户外活动' } } }],
      pollutants: [{ code: 'pm2p5', concentration: { value: 9.2 } }, { code: 'pm10', concentration: { value: '20' } }],
    } },
  ], () => qw.fetchAir(cfg, loc, 'CN'));
  randomCases();

  const inputFiles = [...testInputFiles, ...fixtureNames.map(f => 'test/fixtures/' + f)];
  function addCore(dir) {
    for (const entry of fs.readdirSync(path.join(root, dir), { withFileTypes: true })) {
      const file = dir + '/' + entry.name;
      if (entry.isDirectory()) addCore(file);
      else if (/\.(js|json)$/.test(file)) inputFiles.push(file);
    }
  }
  addCore('src/core');
  const hash = crypto.createHash('sha256');
  for (const file of inputFiles.sort()) {
    hash.update(file + '\0');
    hash.update(fs.readFileSync(path.join(root, file), 'utf8').replace(/\r\n/g, '\n') + '\0');
  }

  const out = process.argv.find(arg => arg.startsWith('--out='));
  const outputPath = out ? path.resolve(out.slice(6)) : path.join(root, 'native/tests/golden/weather.json');
  const header = { baseline: fs.readFileSync(path.join(__dirname, 'BASELINE'), 'utf8').split(/\s+/)[0],
    inputSha256: hash.digest('hex') };
  // Keep each call on one line so changes to one scenario are easy to locate without expanding repetitive arrays.
  const json = JSON.stringify(header, null, 2).slice(0, -2) + ',\n  "cases": [\n' + cases.map(({ name, calls }) =>
    '    {"name":' + JSON.stringify(name) + ', "calls": [\n' +
    calls.map(c => '      ' + JSON.stringify(c)).join(',\n') + '\n    ]}').join(',\n') + '\n  ]\n}\n';
  if (process.argv.includes('--check')) assert.equal(fs.readFileSync(outputPath, 'utf8').replace(/\r\n/g, '\n'), json, 'Golden data is out of date');
  else {
    fs.mkdirSync(path.dirname(outputPath), { recursive: true });
    fs.writeFileSync(outputPath, json);
  }
  console.log(cases.length + ' scenarios, ' + cases.reduce((sum, test) => sum + test.calls.length, 0) +
    ' calls, input SHA-256 ' + header.inputSha256);
}

main().catch(error => { console.error(error); process.exitCode = 1; });
