// Place search on OpenStreetMap data: Nominatim (primary) and Photon (fallback).
// Both cover streets, neighbourhoods and POIs in China and return WGS-84 coordinates.
// Nominatim usage policy: identify the app via User-Agent, at most 1 request/second, no autocomplete.
const http = require('../http');
const UA = 'GlassWeather/0.1 (desktop weather widget)';

const NON_MAINLAND = /香港|澳门|澳門|台湾|臺灣|Hong Kong|Macao|Macau|Taiwan/i;
let lastNominatim = 0;

async function getJson(url, timeoutMs) {
  const r = await http.getJson(url, { headers: { 'User-Agent': UA }, timeoutMs });
  if (!r.ok) throw new Error(`HTTP ${r.status}`);
  return r.body;
}

const uniq = (arr) => arr.filter((x, i) => x && arr.indexOf(x) === i);

async function nominatim(q) {
  const wait = lastNominatim + 1100 - Date.now();
  if (wait > 0) await new Promise((r) => setTimeout(r, wait));
  lastNominatim = Date.now();
  const p = new URLSearchParams({ q, format: 'jsonv2', limit: '8', addressdetails: '1', 'accept-language': 'zh-CN,zh,en' });
  const list = await getJson(`https://nominatim.openstreetmap.org/search?${p}`, 6000);
  return list.map((r) => {
    const a = r.address || {};
    const name = r.name || String(r.display_name || '').split(',')[0];
    const desc = uniq([a.road, a.suburb || a.neighbourhood || a.quarter, a.city_district || a.district || a.county,
      a.city || a.town || a.village, a.state, a.country]).filter((x) => x !== name).join(' · ');
    return {
      name, desc, lat: Number(r.lat), lon: Number(r.lon), source: 'OSM',
      region: a.country_code === 'cn' && !NON_MAINLAND.test(`${a.state || ''}${a.city || ''}`) ? 'CN' : 'OTHER',
    };
  });
}

async function photon(q) {
  const p = new URLSearchParams({ q, limit: '8' });
  const j = await getJson(`https://photon.komoot.io/api/?${p}`, 8000);
  return (j.features || []).map((f) => {
    const a = f.properties || {};
    const [lon, lat] = f.geometry?.coordinates || [];
    const name = a.name || a.street || a.city || '';
    return {
      name, lat, lon, source: 'OSM',
      desc: uniq([a.street, a.district, a.city, a.state, a.country]).filter((x) => x !== name).join(' · '),
      region: a.countrycode === 'CN' && !NON_MAINLAND.test(`${a.state || ''}${a.city || ''}`) ? 'CN' : 'OTHER',
    };
  }).filter((x) => Number.isFinite(x.lat) && Number.isFinite(x.lon) && x.name);
}

// Query both in parallel (Nominatim is unreachable without a proxy in mainland China); prefer Nominatim.
async function searchOsm(q) {
  const [n, p] = await Promise.allSettled([nominatim(q), photon(q)]);
  if (n.status === 'fulfilled' && n.value.length) return n.value;
  if (p.status === 'fulfilled') return p.value;
  throw new Error('OpenStreetMap 搜索不可用');
}

// drop results that are within ~300 m of an earlier one
function dedupe(list) {
  const out = [];
  for (const x of list) {
    if (!out.some((y) => Math.abs(y.lat - x.lat) < 0.003 && Math.abs(y.lon - x.lon) < 0.003)) out.push(x);
  }
  return out;
}

module.exports = { searchOsm, dedupe };
