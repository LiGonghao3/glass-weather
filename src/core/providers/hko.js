// Hong Kong Observatory (香港天文台) open data: current readings + 9-day forecast, no key.
const http = require('../http');

const UA = 'GlassWeather/0.2 (desktop weather widget)';
const RHRREAD = 'https://data.weather.gov.hk/weatherAPI/opendata/weather.php?dataType=rhrread&lang=sc';
const FND = 'https://data.weather.gov.hk/weatherAPI/opendata/weather.php?dataType=fnd&lang=sc';

const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));

async function getJson(url, timeoutMs = 15000) {
  let r;
  try {
    r = await http.getJson(url, { headers: { 'User-Agent': UA }, timeoutMs });
  } catch {
    throw new Error('香港天文台暂时无法连接');
  }
  if (!r.ok) throw new Error(`香港天文台返回 HTTP ${r.status}`);
  if (!r.body || typeof r.body !== 'object') throw new Error('香港天文台返回了无法解析的数据');
  return r.body;
}

function median(values) {
  const a = values.filter(Number.isFinite).sort((x, y) => x - y);
  if (!a.length) return null;
  const m = a.length >> 1;
  return a.length % 2 ? a[m] : (a[m - 1] + a[m]) / 2;
}

// Prefer the Observatory's own station; otherwise a median over the reported stations.
function pickValue(data, place) {
  const rows = (data || []).map(d => ({ place: d.place, v: num(d.value) })).filter(d => d.v != null);
  const hit = rows.find(d => d.place === place);
  return hit ? hit.v : median(rows.map(d => d.v));
}

// HKO weather icon codes -> shared categories.
function hkoIconToCat(code) {
  const c = Number(code);
  if (c === 50) return 'clear';
  if (c === 51) return 'few';
  if (c === 52) return 'partly';
  if (c === 53 || c === 54) return 'shower';
  if (c === 60 || c === 61) return 'overcast';
  if (c === 62) return 'lightRain';
  if (c === 63) return 'rain';
  if (c === 64) return 'heavyRain';
  if (c === 65) return 'thunder';
  if (c >= 70 && c <= 77) return 'clear';
  // 80 大风 / 81 干燥 / 82 潮湿 / 90 炎热 / 91 暖 / 92 凉 / 93 寒冷 describe wind, humidity or temperature, not the sky:
  // no category, so the Observatory has no vote on the weather that hour or day (2026-12-14; they used to read as clear
  // or partly cloudy)
  if (c === 83 || c === 84) return 'fog';
  if (c === 85) return 'haze';
  if (c === 80 || c === 81 || c === 82 || (c >= 90 && c <= 93)) return null;
  return 'overcast';
}

const PSR_POP = { 高: 80, 中高: 60, 中: 45, 中低: 25, 低: 10 };
function psrToPop(psr) {
  return PSR_POP[String(psr || '').trim()] ?? null;
}

function parseRhrread(j, now = Date.now()) {
  const temp = pickValue(j?.temperature?.data, '香港天文台');
  if (temp == null) return null;
  const humidity = pickValue(j?.humidity?.data, '香港天文台');
  const icon = Array.isArray(j?.icon) ? j.icon[0] : j?.icon;
  const parsed = Date.parse(j?.updateTime || j?.temperature?.recordTime || '');
  return {
    time: Number.isFinite(parsed) ? parsed : now,
    temp,
    feels: null,
    humidity,
    wind: null,
    windDeg: null,
    gust: null,
    pressure: null,
    precip: null,
    cat: hkoIconToCat(icon),
    isDay: null,
  };
}

function parseFnd(j) {
  return (j?.weatherForecast || []).map((f) => {
    const raw = String(f.forecastDate || '');
    const date = /^\d{8}$/.test(raw) ? `${raw.slice(0, 4)}-${raw.slice(4, 6)}-${raw.slice(6, 8)}` : raw;
    return {
      date,
      max: num(f.forecastMaxtemp?.value),
      min: num(f.forecastMintemp?.value),
      cat: hkoIconToCat(f.ForecastIcon),
      pop: psrToPop(f.PSR),
      sunrise: null,
      sunset: null,
      uv: null,
    };
  }).filter(d => /^\d{4}-\d{2}-\d{2}$/.test(d.date) && d.max != null && d.min != null);
}

async function fetch(loc, { now = Date.now() } = {}) {
  const [rhr, fnd] = await Promise.all([getJson(RHRREAD), getJson(FND)]);
  // the reading used is the Observatory headquarters station (Tsim Sha Tsui, ~32 m), see pickValue()
  const r = Math.PI / 180, hq = { lat: 22.3019, lon: 114.1742 };
  const x = Math.sin((hq.lat - loc.lat) * r / 2) ** 2
    + Math.cos(loc.lat * r) * Math.cos(hq.lat * r) * Math.sin((hq.lon - loc.lon) * r / 2) ** 2;
  return {
    source: 'hko',
    label: '香港天文台',
    upstream: 'hko',
    observed: true,
    obs: { station: '香港天文台', distKm: 2 * 6371 * Math.asin(Math.sqrt(x)), elev: 32 },
    current: parseRhrread(rhr, now),
    hourly: [],
    daily: parseFnd(fnd),
    tzOffset: 28800,
  };
}

module.exports = {
  id: 'hko',
  label: '香港天文台',
  recommend: '香港（当地推荐）',
  coverageText: '香港',
  auth: 'none',
  homepage: 'https://www.hko.gov.hk',
  bbox: [[22.13, 22.58, 113.82, 114.45]],
  fetch,
  parseRhrread,
  parseFnd,
  psrToPop,
  hkoIconToCat,
  median,
};
