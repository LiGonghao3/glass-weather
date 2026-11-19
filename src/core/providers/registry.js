// Local, key-free, official providers. Each is only requested where it actually covers the location.
const hko = require('./hko');
const nws = require('./nws');
const brightsky = require('./brightsky');
const metar = require('./metar');

// metar is worldwide (its bbox is the globe) and decides itself whether an airport is close enough
const LOCAL_PROVIDERS = [hko, nws, brightsky, metar];

const inBox = (loc, boxes) => boxes.some(([latMin, latMax, lonMin, lonMax]) =>
  loc.lat >= latMin && loc.lat <= latMax && loc.lon >= lonMin && loc.lon <= lonMax);

function localProvidersFor(loc, providerCfg) {
  const use = [], na = [];
  for (const p of LOCAL_PROVIDERS) {
    if (providerCfg?.[p.id]?.enabled === false) {
      na.push({ source: p.id, label: p.label, upstream: p.id, na: true, reason: '已在设置中停用' });
    } else if (!inBox(loc, p.bbox)) {
      na.push({ source: p.id, label: p.label, upstream: p.id, na: true, reason: `仅覆盖${p.coverageText}` });
    } else {
      use.push(p);
    }
  }
  return { use, na };
}

function publicInfo(providerCfg) {
  return LOCAL_PROVIDERS.map(p => ({
    id: p.id,
    label: p.label,
    recommend: p.recommend,
    coverageText: p.coverageText,
    auth: p.auth,
    homepage: p.homepage,
    bbox: p.bbox,
    enabled: providerCfg?.[p.id]?.enabled !== false,
  }));
}

module.exports = { LOCAL_PROVIDERS, localProvidersFor, publicInfo };
