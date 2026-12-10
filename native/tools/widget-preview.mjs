import { mkdir, writeFile } from 'node:fs/promises';

const base = new Date('2026-11-19T06:00:00Z').getTime(), hour = 3600000;
const locations = [
  { id: 'gz', name: '广州 · 天河', lat: 23.13, lon: 113.36, kind: 'coord' },
  { id: 'hk', name: '香港 · 天文台', lat: 22.30, lon: 114.17, kind: 'coord' },
  { id: 'bj', name: '北京 · 海淀', lat: 39.96, lon: 116.30, kind: 'coord' },
];
const dayCats = ['partly', 'shower', 'rain', 'overcast', 'few', 'clear', 'partly'];
const temps = [24, 23, 22, 23, 25, 26, 26];
const weekdays = [18, 17, 17, 18, 18, 19, 19];
const cache = Object.fromEntries(locations.map((location, n) => {
  const temp = 23 - n * 5;
  return [location.id, {
    tzOffset: 28800, lat: location.lat, lon: location.lon, updatedAt: base, failed: false, testWeights: true,
    current: { temp, n: 5, spread: .8, feels: temp + 1, humidity: 73, pressure: 1013, wind: 14, windDeg: 112.5,
      windDir: '东南风', windScale: 3, cat: n === 1 ? 'rain' : 'partly', catZh: n === 1 ? '中雨' : '多云', uv: 3,
      visibility: 14, isDay: true },
    hourly: Array.from({ length: 25 }, (_, i) => ({
      t: base + i * hour, temp: temp + Math.round(2 * Math.cos(i / 3)) - Math.round(i / 9),
      pop: i > 1 && i < 7 ? 27 + i * 5 : 12, cat: i > 1 && i < 7 ? 'shower' : 'partly', isDay: i < 4 || i >= 16,
    })),
    daily: temps.map((max, i) => ({
      date: new Date(base + i * 24 * hour).toISOString().slice(0, 10), max: max - n * 5,
      min: weekdays[i] - n * 5, cat: dayCats[i], pop: [24, 50, 68, 35, 12, 6, 10][i], uv: 3,
      sunrise: base + (i * 24 - 7.2) * hour, sunset: base + (i * 24 + 3.8) * hour,
    })),
    minutely: n === 0 ? { summary: '未来 2 小时有短时小雨', updateTime: base,
      items: Array.from({ length: 24 }, (_, i) => ({
        t: base + i * 5 * 60000, precip: i > 5 && i < 19 ? Math.max(0, .75 - Math.abs(i - 12) * .12) : 0, type: 'rain',
      })) } : null,
    // two warnings in force in Guangzhou, none elsewhere (the card shows the block only while one is in force)
    alerts: n === 0 ? [
      { id: 'demo-1', source: 'cn-cma-xx', sourceName: 'China Meteorological Administration', title: '暴雨橙色预警',
        level: 'orange', event: '暴雨', issuer: '天河区气象台', area: '天河区', sent: base - 2 * hour, expires: base + 10 * hour },
      { id: 'demo-2', source: 'cn-cma-xx', sourceName: 'China Meteorological Administration', title: '雷雨大风黄色预警',
        level: 'yellow', event: '雷雨大风', issuer: '广州市气象台', area: '广州市', sent: base - hour, expires: base + 30 * hour },
    ] : [],
    air: { aqi: 44 + n * 8, category: n === 0 ? '优' : '良', standard: 'US', pm25: 12, pm10: 24, source: 'Open-Meteo (CAMS)' },
    sources: [
      { source: 'om_ecmwf', label: 'ECMWF IFS', status: 'ok', share: .29 },
      { source: 'om_cma', label: '中国气象局 GRAPES', status: 'ok', share: .24 },
      { source: 'om_gfs', label: 'NOAA GFS / HRRR', status: 'ok', share: .20 },
      { source: 'om_jma', label: '日本气象厅 JMA', status: 'ok', share: .16 },
      { source: 'om_icon', label: 'DWD ICON', status: 'stale', share: .11, ageMin: 25 },
    ],
  }];
}));
const data = { now: base + 120000, config: { schemaVersion: 3, locations, homeId: 'gz', cityIndex: 0,
  layer: 'top', expanded: false, positionLocked: false, clickThrough: false, refreshMinutes: 15, trayHintShown: true },
  cache };
const dest = new URL('../src/GlassWeather.Widget/Assets/', import.meta.url);
await mkdir(dest, { recursive: true });
await writeFile(new URL('Preview.json', dest), JSON.stringify(data) + '\n');
