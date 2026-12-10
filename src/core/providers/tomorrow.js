// Tomorrow.io (free plan): one forecast request gives hourly (120 h) and daily steps; "now" is read from the hours, like
// the Open-Meteo models, so a refresh costs one call (free plan: 500 a day, 25 an hour).
// https://docs.tomorrow.io/reference/weather-forecast, codes: /reference/data-layers-weather-codes
const { dailyCat } = require('../codes');
const { currentFromHourly } = require('./openmeteo');
const http = require('../http');

const LABEL = 'Tomorrow.io';
const MIN_INTERVAL_MIN = 30;   // at most one request per location every 30 minutes (quota)
const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));
const kmh = ms => (ms == null ? null : ms * 3.6);

function tomorrowToCat(code) {
  switch (Number(code)) {
    case 1000: return ['clear', null];
    case 1100: return ['few', null];
    case 1101: case 1102: return ['partly', null];
    case 1001: return ['overcast', null];
    case 2000: return ['fog', null];
    case 2100: return ['fog', 'mist'];
    case 4000: case 4200: return ['lightRain', null];
    case 4001: return ['rain', null];
    case 4201: return ['heavyRain', null];
    case 5001: case 5100: return ['lightSnow', null];
    case 5000: return ['snow', null];
    case 5101: return ['heavySnow', null];
    case 6000: return ['freezing', 'freezingDrizzle'];
    case 6001: case 6200: case 6201: return ['freezing', null];
    case 7000: case 7101: case 7102: return ['sleet', null];
    case 8000: return ['thunder', null];
    default: return [null, null];
  }
}

function parseForecast(j, tzOffset = 0, now = Date.now()) {
  const tl = j?.timelines || {};
  const hourly = (tl.hourly || []).map(x => {
    const v = x.values || {};
    const [cat, detail] = tomorrowToCat(v.weatherCode);
    const precip = ['rainIntensity', 'snowIntensity', 'sleetIntensity', 'freezingRainIntensity'].reduce((a, k) => a + (num(v[k]) ?? 0), 0);
    return {
      t: Date.parse(x.time), temp: num(v.temperature), humidity: num(v.humidity), feels: num(v.temperatureApparent),
      cat, detail, pop: num(v.precipitationProbability), precip, pressure: num(v.pressureSeaLevel),
      wind: kmh(num(v.windSpeed)), windDeg: num(v.windDirection), gust: kmh(num(v.windGust)), isDay: null,
    };
  }).filter(h => h.temp != null && Number.isFinite(h.t));
  const localDate = t => new Date(t + tzOffset * 1000).toISOString().slice(0, 10);
  const daily = (tl.daily || []).map(x => {
    const v = x.values || {};
    const date = localDate(Date.parse(x.time));
    const sunrise = v.sunriseTime ? Date.parse(v.sunriseTime) : null;
    const sunset = v.sunsetTime ? Date.parse(v.sunsetTime) : null;
    return {
      date, max: num(v.temperatureMax), min: num(v.temperatureMin),
      cat: dailyCat(hourly, date, tzOffset) ?? tomorrowToCat(v.weatherCodeMax)[0],
      pop: num(v.precipitationProbabilityMax), sunrise, sunset, uv: num(v.uvIndexMax),
    };
  }).filter(d => d.max != null);
  // day or night from the daily sunrise/sunset
  for (const h of hourly) {
    const d = daily.find(x => x.date === localDate(h.t));
    if (d?.sunrise && d?.sunset) h.isDay = h.t >= d.sunrise && h.t < d.sunset;
  }
  return { current: currentFromHourly(hourly, now), hourly, daily };
}

class TomorrowError extends Error { constructor(msg, status) { super(msg); this.status = status; } }

async function call(key, loc) {
  if (!key) throw new TomorrowError('未配置 Tomorrow.io Key', 0);
  const url = 'https://api.tomorrow.io/v4/weather/forecast?location=' + `${loc.lat.toFixed(4)},${loc.lon.toFixed(4)}` +
    `&timesteps=1h,1d&units=metric&apikey=${encodeURIComponent(key)}`;
  const r = await http.getJson(url, { timeoutMs: 12000 });
  if (!r.ok) throw new TomorrowError(`Tomorrow.io 返回 HTTP ${r.status}`, r.status);
  return r.body;
}

async function fetchForecast(key, loc, tzOffset = 0, now = Date.now()) {
  const p = parseForecast(await call(key, loc), tzOffset, now);
  return { source: 'tio', label: LABEL, upstream: 'tio', ...p };
}

async function test(key) {
  const p = parseForecast(await call(key, { lat: 51.51, lon: -0.13 }), 0, Date.now());
  return `51.51, -0.13 · ${p.current ? Math.round(p.current.temp) : '--'}°`;
}

module.exports = { tomorrowToCat, parseForecast, fetchForecast, test, LABEL, MIN_INTERVAL_MIN, TomorrowError };
