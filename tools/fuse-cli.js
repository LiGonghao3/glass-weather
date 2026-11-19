#!/usr/bin/env node
// Headless fusion CLI: fetch Open-Meteo (and optional QWeather) for a coordinate and fuse it.
// Plain Node, no Electron. Usage: node tools/fuse-cli.js <lat> <lon> [--region CN|OTHER] [--json]
const { fuse, openmeteo, qweather } = require('../src/core');
const registry = require('../src/core/providers/registry');

const USAGE = `Usage: node tools/fuse-cli.js <lat> <lon> [--region CN|OTHER] [--json]

Fetch all Open-Meteo models applicable to the region, plus QWeather when
QWEATHER_HOST and QWEATHER_KEY are both set in the environment, plus the local
official providers (HKO / NWS / DWD) inside their coverage, and fuse them.

  <lat> <lon>   WGS-84 coordinates (decimal degrees)
  --region      CN or OTHER. Default: CN when 18 <= lat <= 54 and 73 <= lon <= 135,
                otherwise OTHER (a rough default, not a precise border).
  --json        Print the full fused result as JSON instead of a table.

Environment (optional, both required for QWeather):
  QWEATHER_HOST  QWeather API host, e.g. your-project.re.qweatherapi.com
  QWEATHER_KEY   QWeather API key`;

function usageError(message) {
  if (message) console.error(message);
  console.error(USAGE);
  process.exit(2);
}

function parseArgs(argv) {
  const positional = [];
  let region = null;
  let json = false;
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i];
    if (arg === '--json') json = true;
    else if (arg === '--region') {
      if (i + 1 >= argv.length) usageError('--region needs a value');
      region = argv[++i];
    } else if (arg.startsWith('--region=')) region = arg.slice('--region='.length);
    else if (arg === '-h' || arg === '--help') { console.log(USAGE); process.exit(0); }
    else if (arg.startsWith('--')) usageError(`Unknown option: ${arg}`);
    else positional.push(arg);
  }
  if (positional.length !== 2) usageError('Expected exactly two arguments: <lat> <lon>');

  const latText = positional[0].trim();
  const lonText = positional[1].trim();
  const lat = Number(latText);
  const lon = Number(lonText);
  if (!latText || !lonText || !Number.isFinite(lat) || !Number.isFinite(lon) || Math.abs(lat) > 90 || Math.abs(lon) > 180) {
    usageError('Latitude/longitude must be valid numbers (lat -90..90, lon -180..180)');
  }

  if (region == null) region = lat >= 18 && lat <= 54 && lon >= 73 && lon <= 135 ? 'CN' : 'OTHER';
  else region = region.toUpperCase();
  if (region !== 'CN' && region !== 'OTHER') usageError('--region must be CN or OTHER');

  return { lat, lon, region, json };
}

async function fetchSources(loc, region, now) {
  const { keys, na } = openmeteo.modelsFor(loc, region);
  const sources = [...await openmeteo.fetchModels(keys, loc, now), ...na];
  const tzOffset = sources.find((s) => !s.error && !s.na)?.tzOffset ?? 8 * 3600;

  const host = process.env.QWEATHER_HOST;
  const key = process.env.QWEATHER_KEY;
  if (host && key) {
    try {
      sources.push(await qweather.fetchForecast({ host, key }, loc, tzOffset));
    } catch (e) {
      sources.push({ source: 'qw', label: '和风天气', error: String(e.message || e) });
    }
  }

  const { use, na: localNa } = registry.localProvidersFor(loc, {});
  const localResults = await Promise.all(use.map((p) => p.fetch(loc, { now })
    .catch((e) => ({ source: p.id, label: p.label, upstream: p.id, error: String(e.message || e) }))));
  sources.push(...localResults, ...localNa);

  if (!sources.some((s) => s && !s.error && !s.na)) {
    const reasons = sources.filter((s) => s && s.error).map((s) => `${s.label || s.source}: ${s.error}`);
    throw new Error(reasons.join('; ') || 'All weather sources failed');
  }
  return { sources, tzOffset };
}

function displayWidth(text) {
  let width = 0;
  for (const ch of String(text)) {
    width += /[\u1100-\u115f\u2e80-\ua4cf\uac00-\ud7a3\uf900-\ufaff\ufe10-\ufe19\ufe30-\ufe6f\uff00-\uff60\uffe0-\uffe6]/.test(ch) ? 2 : 1;
  }
  return width;
}

function pad(text, width) {
  const s = String(text);
  return s + ' '.repeat(Math.max(0, width - displayWidth(s)));
}

function fmt(value, digits = 1) {
  return value == null || !Number.isFinite(value) ? '—' : value.toFixed(digits);
}

function fmtLocal(epochMs, tzOffset) {
  return new Date(epochMs + tzOffset * 1000).toISOString().slice(0, 16).replace('T', ' ');
}

function printTable(fused) {
  const rows = fused.sources.map((s) => [
    s.label || s.source,
    fmt(s.temp, 1),
    s.status,
    `${(s.share * 100).toFixed(1)}%`,
    s.obs ? `obs ${s.obs.distKm} km${s.obs.assumed ? ' (assumed)' : ''}, Δz ${s.obs.dz} m, ${s.obs.ageMin} min old` : '',
  ]);
  const header = ['Label', 'Temp °C', 'Status', 'Share', 'Observation'];
  const widths = header.map((h, i) => Math.max(displayWidth(h), ...rows.map((r) => displayWidth(r[i]))));
  const line = (cols) => '  ' + cols.map((c, i) => pad(c, widths[i])).join('  ').trimEnd();
  console.log('Sources:');
  console.log(line(header));
  console.log('  ' + widths.map((w) => '-'.repeat(w)).join('  '));
  for (const row of rows) console.log(line(row));

  const c = fused.current;
  console.log('');
  if (!c) {
    console.log('Fused current: no usable current data');
  } else {
    const spread = c.spread == null ? '' : ` ±${fmt(c.spread, 1)}`;
    const wind = `${fmt(c.wind, 1)} km/h${c.windDir ? ' ' + c.windDir : ''}${c.windScale == null ? '' : ` (B${c.windScale})`}`;
    console.log(`Fused current: ${fmt(c.temp, 1)}°C${spread}, humidity ${fmt(c.humidity, 0)}%, wind ${wind}, category ${c.catZh || c.cat || '—'}`);
  }

  console.log('');
  console.log('Next 6 hours:');
  const hourly = fused.hourly.slice(0, 6);
  if (!hourly.length) console.log('  (no hourly data)');
  for (const h of hourly) console.log(`  ${fmtLocal(h.t, fused.tzOffset)}  ${fmt(h.temp, 1)}°C`);

  console.log('');
  console.log('Next 3 days:');
  const daily = fused.daily.slice(0, 3);
  if (!daily.length) console.log('  (no daily data)');
  for (const d of daily) console.log(`  ${d.date}  max ${fmt(d.max, 1)}°C  min ${fmt(d.min, 1)}°C`);
}

async function main() {
  const { lat, lon, region, json } = parseArgs(process.argv.slice(2));
  const loc = { lat, lon };
  const { sources, tzOffset } = await fetchSources(loc, region, Date.now());
  const elevation = sources.find((s) => s && !s.error && !s.na && s.elevation != null)?.elevation ?? null;
  const fused = fuse(sources, { region, tzOffset, now: Date.now(), elevation });
  if (json) console.log(JSON.stringify(fused, null, 2));
  else printTable(fused);
}

main().catch((e) => {
  console.error(e && e.message ? e.message : e);
  process.exitCode = 1;
});
