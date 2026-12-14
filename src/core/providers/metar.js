// Nearest-airport observations (METAR) from the official aviationweather.gov Data API: free, no key, worldwide.
// Observation only (no forecast). How much it counts depends on how far the airport is and how old the report is;
// see priors.js obsWeight() and docs/current-weights.md.
const http = require('../http');

const UA = 'GlassWeather/0.2 (desktop weather widget)';
const API = 'https://aviationweather.gov/api/data';
const MAX_KM = 60;            // farther airports say too little about your spot (calibration: docs/current-weights.md)
const MAX_AGE_MS = 3 * 3600e3;
const STATION_TTL = 7 * 86400e3;

const num = v => (v == null || v === '' || Number.isNaN(Number(v)) ? null : Number(v));

function haversineKm(a, b) {
  const r = Math.PI / 180;
  const x = Math.sin((b.lat - a.lat) * r / 2) ** 2
    + Math.cos(a.lat * r) * Math.cos(b.lat * r) * Math.sin((b.lon - a.lon) * r / 2) ** 2;
  return 2 * 6371 * Math.asin(Math.sqrt(x));
}

// relative humidity from temperature and dew point (Magnus formula, Bolton constants)
function rhFrom(t, td) {
  if (t == null || td == null) return null;
  const es = x => Math.exp((17.625 * x) / (243.04 + x));
  return Math.max(0, Math.min(100, (100 * es(td)) / es(t)));
}

// METAR present weather + cloud cover -> shared category. Phenomena "in the vicinity" (VC…) are not at the station.
function metarToCat(wx, cover) {
  const groups = String(wx || '').split(/\s+/).filter(g => g && !g.startsWith('VC') && !g.startsWith('RE'));
  const has = re => groups.find(g => re.test(g));
  const heavy = g => g.startsWith('+'), light = g => g.startsWith('-');
  let g;
  if ((g = has(/TS|FC/))) return 'thunder';
  if ((g = has(/FZ(RA|DZ)/))) return 'freezing';
  if ((g = has(/SN|SG/)) && has(/RA|DZ/)) return 'sleet';
  if ((g = has(/SN|SG/))) return heavy(g) ? 'heavySnow' : light(g) ? 'lightSnow' : 'snow';
  if ((g = has(/(PL|GR|GS)/))) return 'sleet';
  if ((g = has(/SHRA|SH$/))) return heavy(g) ? 'heavyRain' : 'shower';
  if ((g = has(/RA/))) return heavy(g) ? 'heavyRain' : light(g) ? 'lightRain' : 'rain';
  if ((g = has(/DZ/))) return 'drizzle';
  if (has(/FG|BR/)) return 'fog';
  if (has(/HZ|FU/)) return 'haze';
  if (has(/DU|SA|DS|SS|PO|VA/)) return 'dust';
  const c = String(cover || '').toUpperCase();
  if (c === 'OVC' || c === 'OVX' || c === 'VV') return 'overcast';
  if (c === 'BKN' || c === 'SCT') return 'partly';
  if (c === 'FEW') return 'few';
  if (['CAVOK', 'SKC', 'CLR', 'NSC', 'NCD'].includes(c)) return 'clear';
  return null;
}

// the finer word, beside metarToCat's category (2026-12-14): FC funnel cloud or tornado (on thunder), GR hail (with TS:
// thunder with hail), FU smoke (on haze), VA volcanic ash (on dust), SQ squall (on the sky category)
function metarToDetail(wx) {
  const groups = String(wx || '').split(/\s+/).filter(g => g && !g.startsWith('VC') && !g.startsWith('RE'));
  const has = re => groups.some(g => re.test(g));
  if (has(/FC/)) return 'tornado';
  if (has(/GR/)) return has(/TS/) ? 'thunderHail' : 'hail';
  if (has(/VA/)) return 'volcanicAsh';
  if (has(/FU/) && !has(/HZ/)) return 'smoke';
  if (has(/SQ/)) return 'squall';
  return null;
}

function parseMetar(m, now = Date.now()) {
  if (!m) return null;
  const temp = num(m.temp);
  if (temp == null) return null;
  const t = num(m.obsTime) != null ? num(m.obsTime) * 1000 : Date.parse(m.reportTime || '');
  if (!Number.isFinite(t) || now - t > MAX_AGE_MS) return null;
  const kt = num(m.wspd);
  const dir = num(m.wdir);   // "VRB" -> null
  return {
    time: t,
    temp,
    dewpoint: num(m.dewp),
    feels: null,
    humidity: rhFrom(temp, num(m.dewp)),
    wind: kt == null ? null : kt * 1.852,
    windDeg: kt && dir != null ? dir : null,
    gust: num(m.wgst) == null ? null : num(m.wgst) * 1.852,
    pressure: num(m.slp) ?? num(m.altim),   // sea-level pressure if reported, else QNH (≈ MSL near sea level)
    precip: null,
    cat: metarToCat(m.wxString, m.cover),
    detail: metarToDetail(m.wxString),
    isDay: null,
  };
}

async function getJson(url, timeoutMs = 12000) {
  let r;
  try {
    r = await http.getJson(url, { headers: { 'User-Agent': UA }, timeoutMs });
  } catch {
    throw new Error('机场气象数据暂时无法连接');
  }
  if (r.status === 204) return [];
  if (!r.ok) throw new Error(`机场气象数据返回 HTTP ${r.status}`);
  return Array.isArray(r.body) ? r.body : [];
}

const stationCache = new Map();   // key -> {at, list}

// METAR-reporting airports within maxKm, nearest first. The default (60 km, 3) keeps the original cache key.
async function nearbyStations(loc, now = Date.now(), { maxKm = MAX_KM, limit = 3 } = {}) {
  const base = `${loc.lat.toFixed(2)},${loc.lon.toFixed(2)}`;
  const key = maxKm === MAX_KM && limit === 3 ? base : `${base}|${maxKm}|${limit}`;
  const hit = stationCache.get(key);
  if (hit && now - hit.at < STATION_TTL) return hit.list;
  const dLat = maxKm / 111, dLon = maxKm / (111 * Math.max(0.2, Math.cos((loc.lat * Math.PI) / 180)));
  const bbox = [loc.lat - dLat, loc.lon - dLon, loc.lat + dLat, loc.lon + dLon].map(v => v.toFixed(3)).join(',');
  const rows = await getJson(`${API}/stationinfo?bbox=${bbox}&format=json`);
  const list = rows
    .filter(s => (s.siteType || []).includes('METAR') && /^[A-Z0-9]{4}$/.test(s.icaoId || '') && num(s.lat) != null)
    .map(s => ({ id: s.icaoId, name: s.site || s.icaoId, lat: num(s.lat), lon: num(s.lon), elev: num(s.elev) }))
    .map(s => ({ ...s, km: haversineKm(loc, s) }))
    .filter(s => s.km <= maxKm)
    .sort((a, b) => a.km - b.km)
    .slice(0, limit);
  stationCache.set(key, { at: now, list });
  return list;
}

// Did this report have precipitation at the station? (docs/backtest-3.md section 2, the truth for the precipitation
// calibration.) Wet when the present weather has DZ RA SN SG PL GR GS UP with any intensity and SH/TS/FZ descriptor,
// when a recent-weather group RE.. had precipitation since the last routine report, or when the hourly amount
// `precip` (inches, North America only) is above 0 (a trace counts). Not wet: VC.. (8–16 km away), TS alone (thunder
// heard), BLSN/DRSN (snow blown up), IC (ice crystals), and anything in the trend (TEMPO/BECMG) or remarks.
const PRECIP_GROUP = /^[+-]?(SH|TS|FZ)?(DZ|RA|SN|SG|PL|GR|GS|UP)+$/;
const RECENT_GROUP = /^RE(SH|TS|FZ)?(DZ|RA|SN|SG|PL|GR|GS|UP)+$/;
function metarWet(m) {
  if (!m) return false;
  const present = String(m.wxString || '').split(/\s+/).filter(Boolean);
  if (present.some(g => PRECIP_GROUP.test(g))) return true;
  // RE groups are in the body of the raw report, before any trend or remarks
  const body = String(m.rawOb || '').split(/\s(?:TEMPO|BECMG|NOSIG|RMK)\b/)[0];
  if (body.split(/\s+/).some(g => RECENT_GROUP.test(g))) return true;
  const p = num(m.precip);
  return p != null && p > 0;
}

// Hourly METAR reports for the learning store. `now` is each report's own time, so the 3-hour freshness
// check in parseMetar() only drops malformed/undated rows, not the history. Every dated report is kept (routine and
// special), with `wet` for the precipitation calibration; temp/dewpoint/wind are null when the report has no temperature.
async function history(ids, hours) {
  if (!ids || !ids.length) return [];
  const rows = await getJson(`${API}/metar?ids=${ids.join(',')}&format=json&hours=${hours}`);
  const out = [];
  for (const m of rows) {
    const rt = num(m.obsTime) != null ? num(m.obsTime) * 1000 : Date.parse(m.reportTime || '');
    if (!Number.isFinite(rt) || !m.icaoId) continue;
    const c = parseMetar(m, rt);
    out.push({ station: m.icaoId, t: rt, temp: c ? c.temp : null, dewpoint: c ? c.dewpoint : null,
      wind: c ? c.wind : null, wet: metarWet(m) });
  }
  return out;
}

const LABEL = '机场实况（METAR）';
const na = reason => ({ source: 'metar', label: LABEL, upstream: 'metar', na: true, reason });

async function fetch(loc, { now = Date.now() } = {}) {
  const stations = await nearbyStations(loc, now);
  if (!stations.length) return na(`${MAX_KM} km 内没有发布报文的机场`);
  const reports = await getJson(`${API}/metar?ids=${stations.map(s => s.id).join(',')}&format=json`);
  // nearest airport with a fresh, usable report
  for (const s of stations) {
    const current = parseMetar(reports.find(m => m.icaoId === s.id), now);
    if (!current) continue;
    return {
      source: 'metar',
      label: LABEL,   // station, distance and age are shown from `obs` (settings → 数据源)
      upstream: 'metar',
      observed: true,
      current,
      hourly: [],
      daily: [],
      obs: { station: s.id, name: s.name, distKm: s.km, elev: s.elev },
    };
  }
  throw new Error('附近机场最近 3 小时没有报文');
}

module.exports = {
  metarToDetail,
  id: 'metar',
  label: LABEL,
  recommend: '全球（机场实测）',
  coverageText: `附近 ${MAX_KM} km 内有机场的地点`,
  auth: 'none',
  homepage: 'https://aviationweather.gov/data/api/',
  bbox: [[-90, 90, -180, 180]],
  fetch,
  parseMetar,
  metarToCat,
  metarWet,
  rhFrom,
  nearbyStations,
  history,
  MAX_KM,
};
