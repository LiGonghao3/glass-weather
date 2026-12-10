const { fromWmo, detailFromWmo, dailyCat } = require('../codes');
const http = require('../http');

// `upstream` = which model family the data really comes from. Sources of one family share one vote in the fusion
// (borrowed from MeteoCompare, see docs/prior-art.md). best_match picks one of the others per location, so it is
// a duplicate opinion ("mixed").
// Global models answer for any point. "*_seamless" variants switch to the centre's own high-resolution regional model
// inside its domain (HRRR in the US, ICON-D2 in central Europe, MSM in Japan, UKV in the UK, AROME in France, HRDPS in
// Canada). `regional` models only exist inside their domain: `bbox` ([latMin, latMax, lonMin, lonMax], generous) avoids
// requesting them elsewhere, and a model that still returns no data is reported as "not applicable" rather than failed.
// Checked 2026-11-19; KMA and BOM models returned no data on Open-Meteo at that time, so they are not listed.
const MODELS = {
  om_best:  { model: 'best_match',                 label: 'Open-Meteo 最优匹配',     upstream: 'mixed' },
  om_ecmwf: { model: 'ecmwf_ifs',                  label: 'ECMWF IFS',               upstream: 'ecmwf' },
  om_gfs:   { model: 'gfs_seamless',               label: 'NOAA GFS / HRRR',         upstream: 'ncep' },
  om_icon:  { model: 'icon_seamless',              label: 'DWD ICON',                upstream: 'dwd-icon' },
  om_jma:   { model: 'jma_seamless',               label: '日本气象厅 JMA',           upstream: 'jma' },
  om_ukmo:  { model: 'ukmo_seamless',              label: '英国气象局 UKMO',          upstream: 'ukmo' },
  om_mf:    { model: 'meteofrance_seamless',       label: '法国气象局 ARPEGE/AROME',  upstream: 'meteofrance' },
  om_gem:   { model: 'gem_seamless',               label: '加拿大环境部 GEM',         upstream: 'eccc' },
  om_cma:   { model: 'cma_grapes_global',          label: '中国气象局 GRAPES',        upstream: 'cma' },
  om_knmi:  { model: 'knmi_harmonie_arome_europe', label: '荷兰 KNMI HARMONIE',      upstream: 'harmonie', regional: true, bbox: [[35, 72, -15, 35]] },
  om_dmi:   { model: 'dmi_harmonie_arome_europe',  label: '丹麦 DMI HARMONIE',       upstream: 'harmonie', regional: true, bbox: [[35, 75, -30, 45]] },
  om_metno: { model: 'metno_nordic',               label: '挪威 MET Nordic',         upstream: 'harmonie', regional: true, bbox: [[52, 73, -2, 35]] },
  om_ch:    { model: 'meteoswiss_icon_ch2',        label: '瑞士 MeteoSwiss ICON-CH', upstream: 'meteoswiss', regional: true, bbox: [[42, 50, 0, 17]] },
  om_it:    { model: 'italia_meteo_arpae_icon_2i', label: '意大利 ItaliaMeteo ICON-2I', upstream: 'italiameteo', regional: true, bbox: [[33, 50, 2, 22]] },
};

const inBox = (loc, boxes) => boxes.some(([a, b, c, d]) => loc.lat >= a && loc.lat <= b && loc.lon >= c && loc.lon <= d);

// which models to request for a location; the rest come back as "not applicable" entries
function modelsFor(loc) {
  const keys = [], na = [];
  for (const [k, m] of Object.entries(MODELS)) {
    const ok = !m.bbox || inBox(loc, m.bbox);
    if (ok) keys.push(k);
    else na.push({ source: k, label: m.label, upstream: m.upstream, na: true, reason: '此地点不在该区域模型的覆盖范围' });
  }
  return { keys, na };
}

const HOURLY_VARS = ['temperature_2m', 'relative_humidity_2m', 'apparent_temperature', 'weather_code', 'precipitation_probability',
  'precipitation', 'pressure_msl', 'wind_speed_10m', 'wind_direction_10m', 'wind_gusts_10m', 'is_day'];
const DAILY_VARS = ['weather_code', 'temperature_2m_max', 'temperature_2m_min', 'precipitation_probability_max', 'sunrise', 'sunset', 'uv_index_max'];

async function getJson(url, timeoutMs = 15000) {
  const r = await http.getJson(url, { timeoutMs });
  if (!r.ok) throw new Error((r.body && r.body.reason) || `HTTP ${r.status}`);
  return r.body;
}

const num = v => (v == null || Number.isNaN(Number(v)) ? null : Number(v));
const H = 3600e3;

// Open-Meteo's `current` block is not per-model when several models are requested,
// so each model's "now" is interpolated from its own hourly series.
function currentFromHourly(hourly, now) {
  if (!hourly.length) return null;
  let i = hourly.findIndex(h => h.t > now) - 1;
  if (i < 0) i = hourly[0].t > now ? 0 : hourly.length - 1;
  const a = hourly[i], b = hourly[i + 1] || a;
  if (Math.abs(now - a.t) > 3 * H) return null;
  const f = b === a ? 0 : Math.min(1, Math.max(0, (now - a.t) / (b.t - a.t)));
  const near = f < 0.5 ? a : b;
  const lerp = k => (a[k] == null || b[k] == null ? (near[k] ?? null) : a[k] + (b[k] - a[k]) * f);
  if (lerp('temp') == null) return null;
  return {
    time: now, temp: lerp('temp'), feels: lerp('feels'), humidity: lerp('humidity'), wind: lerp('wind'),
    windDeg: near.windDeg, gust: lerp('gust'), pressure: lerp('pressure'), precip: near.precip,
    cat: near.cat, detail: near.detail, isDay: near.isDay,
  };
}

function parseModel(j, key, now) {
  const m = MODELS[key], sfx = '_' + m.model;
  const off = j.utc_offset_seconds || 0;
  const toEpoch = s => Date.parse(s + 'Z') - off * 1000; // local ISO without offset -> epoch
  const h = j.hourly || {}, d = j.daily || {};
  const col = (obj, v) => obj[v + sfx] || obj[v] || [];
  const hv = Object.fromEntries(HOURLY_VARS.map(v => [v, col(h, v)]));
  const hourly = (h.time || []).map((t, i) => ({
    t: toEpoch(t), temp: num(hv.temperature_2m[i]), humidity: num(hv.relative_humidity_2m[i]), feels: num(hv.apparent_temperature[i]),
    cat: hv.weather_code[i] == null ? null : fromWmo(hv.weather_code[i]),
    detail: hv.weather_code[i] == null ? null : detailFromWmo(hv.weather_code[i]),
    pop: num(hv.precipitation_probability[i]), precip: num(hv.precipitation[i]), pressure: num(hv.pressure_msl[i]),
    wind: num(hv.wind_speed_10m[i]), windDeg: num(hv.wind_direction_10m[i]), gust: num(hv.wind_gusts_10m[i]),
    isDay: hv.is_day[i] == null ? null : !!hv.is_day[i],
  })).filter(x => x.temp != null);
  const dv = Object.fromEntries(DAILY_VARS.map(v => [v, col(d, v)]));
  // a model whose hourly run ends mid-day would report a partial day's max/min: keep only fully covered days
  const hoursPerDate = {};
  (h.time || []).forEach((t, i) => { if (hv.temperature_2m[i] != null) hoursPerDate[t.slice(0, 10)] = (hoursPerDate[t.slice(0, 10)] || 0) + 1; });
  const dayOf = (date, i) => {
    const fromHours = dailyCat(hourly, date, off);
    if (fromHours) return { cat: fromHours, detail: null };
    const code = dv.weather_code[i];
    return code == null ? { cat: null, detail: null } : { cat: fromWmo(code), detail: detailFromWmo(code) };
  };
  const daily = (d.time || []).map((date, i) => ({
    date, max: num(dv.temperature_2m_max[i]), min: num(dv.temperature_2m_min[i]),
    // daytime median of this model's own hours (codes.js dailyCat, backtest #4); Open-Meteo's daily code is the day's
    // worst hour and is only the fallback when the hours are missing (and then also gives the detail)
    ...dayOf(date, i),
    pop: num(dv.precipitation_probability_max[i]),
    sunrise: dv.sunrise[i] ? toEpoch(dv.sunrise[i]) : null, sunset: dv.sunset[i] ? toEpoch(dv.sunset[i]) : null,
    uv: num(dv.uv_index_max[i]),
  })).filter(x => x.max != null && (hoursPerDate[x.date] || 0) >= 20);
  if (!hourly.length && !daily.length) {
    return m.bbox
      ? { source: key, label: m.label, upstream: m.upstream, na: true, reason: '此地点不在该区域模型的覆盖范围' }
      : { source: key, label: m.label, upstream: m.upstream, error: '该模型此地点无数据' };
  }
  // `elevation` is the terrain height Open-Meteo used for this point (90 m DEM): the location's own elevation,
  // needed to compare it with an observing station's height
  return { source: key, label: m.label, upstream: m.upstream, current: currentFromHourly(hourly, now), hourly, daily, tzOffset: off, elevation: num(j.elevation) };
}

// One request for all models (avoids "Too many concurrent requests"). Returns one source object per model;
// a model with no data comes back as {error} instead of failing the others.
async function fetchModels(keys, loc, now = Date.now()) {
  const q = new URLSearchParams({
    latitude: loc.lat.toFixed(4), longitude: loc.lon.toFixed(4),
    hourly: HOURLY_VARS.join(','), daily: DAILY_VARS.join(','),
    timezone: 'auto', forecast_days: '7', wind_speed_unit: 'kmh',
    models: keys.map(k => MODELS[k].model).join(','),
  });
  if (Number.isFinite(loc.elev)) q.set('elevation', String(loc.elev));   // airport height, not the model's DEM point
  const j = await getJson(`https://api.open-meteo.com/v1/forecast?${q}`, 20000);
  return keys.map(k => parseModel(j, k, now));
}

async function fetchAir(loc) {
  const q = new URLSearchParams({ latitude: loc.lat.toFixed(3), longitude: loc.lon.toFixed(3), current: 'us_aqi,pm2_5,pm10' });
  const j = await getJson(`https://air-quality-api.open-meteo.com/v1/air-quality?${q}`);
  const c = j.current || {};
  if (c.us_aqi == null) return null;
  return { aqi: Math.round(c.us_aqi), standard: 'US', pm25: num(c.pm2_5), pm10: num(c.pm10), source: 'Open-Meteo (CAMS)' };
}

async function search(name) {
  const q = new URLSearchParams({ name, count: '10', language: 'zh', format: 'json' });
  const j = await getJson(`https://geocoding-api.open-meteo.com/v1/search?${q}`);
  return (j.results || []).map(r => ({
    name: r.name, lat: r.latitude, lon: r.longitude,
    desc: [r.admin2, r.admin1, r.country].filter(Boolean).join(' · '),
  }));
}

module.exports = { MODELS, modelsFor, fetchModels, currentFromHourly, fetchAir, search, getJson };
