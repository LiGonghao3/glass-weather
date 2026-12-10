// WeatherAPI.com (free plan): one forecast.json request gives current, hourly and daily (3 days on the free plan).
// https://www.weatherapi.com/docs/, codes: /docs/weather_conditions.json
const { dailyCat } = require('../codes');
const http = require('../http');

const LABEL = 'WeatherAPI.com';
const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));

function weatherApiToCat(code) {
  const c = Number(code);
  switch (c) {
    case 1000: return ['clear', null];
    case 1003: return ['partly', null];
    case 1006: case 1009: return ['overcast', null];
    case 1012: case 1033: case 1036: case 1039: return ['haze', null];
    case 1042: return ['haze', 'severeHaze'];
    case 1015: case 1045: case 1048: return ['dust', 'floatingDust'];
    case 1018: return ['dust', 'blowingSand'];
    case 1021: case 1024: return ['dust', 'sandstorm'];
    case 1027: return ['dust', 'severeSandstorm'];
    case 1030: return ['fog', 'mist'];
    case 1135: return ['fog', null];
    case 1147: return ['fog', 'freezingFog'];
    case 1063: case 1150: case 1153: case 1180: case 1183: return ['lightRain', null];
    case 1186: case 1189: return ['rain', null];
    case 1192: case 1195: return ['heavyRain', null];
    case 1072: case 1168: case 1171: return ['freezing', 'freezingDrizzle'];
    case 1198: case 1201: return ['freezing', null];
    case 1069: case 1204: case 1207: case 1237: case 1261: case 1264: return ['sleet', null];
    case 1249: case 1252: return ['sleet', 'sleetShower'];
    case 1066: case 1210: case 1213: return ['lightSnow', null];
    case 1114: case 1216: case 1219: return ['snow', null];
    case 1222: case 1225: return ['heavySnow', null];
    case 1117: return ['blizzard', null];
    case 1255: return ['lightSnow', 'snowShower'];
    case 1258: return ['snow', 'snowShower'];
    case 1240: return ['shower', 'lightShower'];
    case 1243: return ['shower', null];
    case 1246: return ['storm', 'heavyShower'];
    case 1087: case 1273: case 1276: case 1279: case 1282: return ['thunder', null];
    default: return [null, null];
  }
}

// "06:48 AM" on a local date → epoch ms
function clock(date, text, tzOffset) {
  const m = /^(\d{1,2}):(\d{2})\s*(AM|PM)$/i.exec(String(text || '').trim());
  if (!m || !date) return null;
  let h = Number(m[1]) % 12;
  if (m[3].toUpperCase() === 'PM') h += 12;
  return Date.parse(`${date}T${String(h).padStart(2, '0')}:${m[2]}:00Z`) - tzOffset * 1000;
}

function parseForecast(j) {
  const loc = j?.location || {};
  // the location's UTC offset: its local clock read as UTC, minus the real instant
  const lt = /^(\d{4}-\d{2}-\d{2}) (\d{1,2}):(\d{2})/.exec(loc.localtime || '');   // "2026-11-19 9:05" (hour not padded)
  const localAsUtc = lt ? Date.parse(`${lt[1]}T${lt[2].padStart(2, '0')}:${lt[3]}:00Z`) : NaN;
  const tzOffset = Number.isFinite(localAsUtc) && loc.localtime_epoch
    ? Math.round((localAsUtc - loc.localtime_epoch * 1000) / 900e3) * 900 : 0;
  const c = j?.current;
  const [cat, detail] = weatherApiToCat(c?.condition?.code);
  const current = c && num(c.temp_c) != null ? {
    time: num(c.last_updated_epoch) * 1000, temp: num(c.temp_c), feels: num(c.feelslike_c), humidity: num(c.humidity),
    wind: num(c.wind_kph), windDeg: num(c.wind_degree), gust: num(c.gust_kph), pressure: num(c.pressure_mb),
    precip: num(c.precip_mm), visibility: num(c.vis_km), uv: num(c.uv), cat, detail, isDay: c.is_day == null ? null : !!c.is_day,
  } : null;
  const days = j?.forecast?.forecastday || [];
  const hourly = days.flatMap(d => (d.hour || []).map(h => {
    const [hc, hd] = weatherApiToCat(h.condition?.code);
    const rain = num(h.chance_of_rain), snow = num(h.chance_of_snow);
    return {
      t: num(h.time_epoch) * 1000, temp: num(h.temp_c), humidity: num(h.humidity), feels: num(h.feelslike_c), cat: hc, detail: hd,
      pop: rain == null && snow == null ? null : Math.max(rain ?? 0, snow ?? 0), precip: num(h.precip_mm), pressure: num(h.pressure_mb),
      wind: num(h.wind_kph), windDeg: num(h.wind_degree), gust: num(h.gust_kph), isDay: h.is_day == null ? null : !!h.is_day,
    };
  })).filter(h => h.temp != null && Number.isFinite(h.t));
  const daily = days.map(d => {
    const day = d.day || {};
    const rain = num(day.daily_chance_of_rain), snow = num(day.daily_chance_of_snow);
    return {
      date: d.date, max: num(day.maxtemp_c), min: num(day.mintemp_c),
      cat: dailyCat(hourly, d.date, tzOffset) ?? weatherApiToCat(day.condition?.code)[0],
      pop: rain == null && snow == null ? null : Math.max(rain ?? 0, snow ?? 0),
      sunrise: clock(d.date, d.astro?.sunrise, tzOffset), sunset: clock(d.date, d.astro?.sunset, tzOffset), uv: num(day.uv),
    };
  }).filter(d => d.max != null);
  return { current, hourly, daily, tzOffset };
}

class WeatherApiError extends Error { constructor(msg, status) { super(msg); this.status = status; } }

async function call(key, q) {
  if (!key) throw new WeatherApiError('未配置 WeatherAPI.com Key', 0);
  const r = await http.getJson(`https://api.weatherapi.com/v1/forecast.json?key=${encodeURIComponent(key)}&q=${q}&days=3&aqi=no&alerts=no`,
    { timeoutMs: 12000 });
  if (!r.ok) throw new WeatherApiError(`WeatherAPI.com 返回 HTTP ${r.status}`, r.status);
  return r.body;
}

async function fetchForecast(key, loc) {
  const { current, hourly, daily } = parseForecast(await call(key, `${loc.lat.toFixed(4)},${loc.lon.toFixed(4)}`));
  return { source: 'wapi', label: LABEL, upstream: 'wapi', current, hourly, daily };
}

async function test(key) {
  const p = parseForecast(await call(key, '51.51,-0.13'));
  return `51.51, -0.13 · ${p.current?.temp ?? '--'}°`;
}

module.exports = { weatherApiToCat, parseForecast, fetchForecast, test, LABEL, WeatherApiError };
