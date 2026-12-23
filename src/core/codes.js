// Normalized weather categories shared by all sources.
// sev: severity rank (tie-breaks in voting); precip: counts as precipitation; icon: renderer icon key.
const CATEGORIES = {
  clear:     { zh: '晴',     sev: 0,  precip: false, icon: 'clear' },
  few:       { zh: '少云',   sev: 1,  precip: false, icon: 'few' },
  partly:    { zh: '多云',   sev: 2,  precip: false, icon: 'partly' },
  overcast:  { zh: '阴',     sev: 3,  precip: false, icon: 'overcast' },
  fog:       { zh: '雾',     sev: 4,  precip: false, icon: 'fog' },
  haze:      { zh: '霾',     sev: 4,  precip: false, icon: 'haze' },
  dust:      { zh: '沙尘',   sev: 5,  precip: false, icon: 'dust' },
  drizzle:   { zh: '毛毛雨', sev: 6,  precip: true,  icon: 'drizzle' },
  shower:    { zh: '阵雨',   sev: 7,  precip: true,  icon: 'shower' },
  lightRain: { zh: '小雨',   sev: 7,  precip: true,  icon: 'rain' },
  rain:      { zh: '中雨',   sev: 8,  precip: true,  icon: 'rain' },
  heavyRain: { zh: '大雨',   sev: 9,  precip: true,  icon: 'heavyRain' },
  storm:     { zh: '暴雨',   sev: 10, precip: true,  icon: 'heavyRain' },
  thunder:   { zh: '雷阵雨', sev: 10, precip: true,  icon: 'thunder' },
  freezing:  { zh: '冻雨',   sev: 9,  precip: true,  icon: 'sleet' },
  sleet:     { zh: '雨夹雪', sev: 9,  precip: true,  icon: 'sleet' },
  lightSnow: { zh: '小雪',   sev: 8,  precip: true,  icon: 'snow' },
  snow:      { zh: '中雪',   sev: 9,  precip: true,  icon: 'snow' },
  heavySnow: { zh: '大雪',   sev: 10, precip: true,  icon: 'snow' },
  blizzard:  { zh: '暴雪',   sev: 11, precip: true,  icon: 'snow' },
};

// WMO weather interpretation codes (Open-Meteo)
function fromWmo(code) {
  const c = Number(code);
  if (c === 0) return 'clear';
  if (c === 1) return 'few';
  if (c === 2) return 'partly';
  if (c === 3) return 'overcast';
  if (c === 45 || c === 48) return 'fog';
  // 51/53/55 are the models' "small amount" codes, not a drizzle forecast: when it really rained in those hours it was
  // rain 87 % of the time (backtest #5 section 5), so they are shown as light rain
  if (c >= 51 && c <= 55) return 'lightRain';
  if (c === 56 || c === 57 || c === 66 || c === 67) return 'freezing';
  if (c === 61) return 'lightRain';
  if (c === 63) return 'rain';
  if (c === 65) return 'heavyRain';
  if (c === 71 || c === 77 || c === 85) return 'lightSnow';
  if (c === 73) return 'snow';
  if (c === 75 || c === 86) return 'heavySnow';
  if (c === 80 || c === 81) return 'shower';
  if (c === 82) return 'storm';
  if (c >= 95) return 'thunder';
  return 'overcast';
}

// Finer weather words under the categories (docs/settings-i18n.md 6.1). Display only: fusion votes on `cat` and then
// picks a detail among the sources that voted for the winning category (fuse.js fuseDetail). Each detail is produced
// together with its category from the same source code, so the two always agree. Ordered from mild to severe (tie-breaks).
// windy, smoke, squall, hail, volcanicAsh, tornado (2026-12-14): phenomena some sources name that have no category of
// their own; each rides on the category its source gives (windy on a sky category, smoke on haze, hail on thunder or
// sleet, volcanic ash on dust, a tornado on thunder).
const DETAIL_ORDER = ['windy', 'mist', 'moderateHaze', 'floatingDust', 'lightShower', 'snowGrains', 'freezingDrizzle', 'denseFog',
  'freezingFog', 'heavyHaze', 'smoke', 'blowingSand', 'sleetShower', 'snowShower', 'heavyShower', 'severeFog', 'severeHaze', 'sandstorm',
  'squall', 'heavyThunder', 'hail', 'thunderHail', 'volcanicAsh', 'severeSandstorm', 'heavyStorm', 'severeStorm', 'extremeRain', 'tornado'];

// WMO code → detail (null when the category says it all). 51–55 stay plain light rain (backtest #5).
function detailFromWmo(code) {
  const c = Number(code);
  if (c === 48) return 'freezingFog';
  if (c === 56 || c === 57) return 'freezingDrizzle';
  if (c === 77) return 'snowGrains';
  if (c === 80) return 'lightShower';
  if (c === 82) return 'heavyShower';
  if (c === 85 || c === 86) return 'snowShower';
  if (c === 96 || c === 99) return 'thunderHail';
  return null;
}

// QWeather code → detail. Ranges like 小到中雨 (314–318) are forecaster summaries and stay plain.
const QW_DETAIL = {
  301: 'heavyShower', 351: 'heavyShower', 303: 'heavyThunder', 304: 'thunderHail', 308: 'extremeRain', 311: 'heavyStorm',
  312: 'severeStorm', 406: 'sleetShower', 456: 'sleetShower', 407: 'snowShower', 457: 'snowShower', 500: 'mist',
  509: 'denseFog', 510: 'severeFog', 515: 'severeFog', 511: 'moderateHaze', 512: 'heavyHaze', 513: 'severeHaze',
  503: 'blowingSand', 504: 'floatingDust', 507: 'sandstorm', 508: 'severeSandstorm',
};
function detailFromQWeather(code) {
  const c = Number(code);
  return Number.isFinite(c) ? QW_DETAIL[c] ?? null : null;
}

// QWeather icon/condition codes, with a text fallback. 900 热 / 901 冷 are temperature notes, not the sky: no category
// (the source then has no vote on the weather).
function fromQWeather(code, text) {
  const c = Number(code);
  if (Number.isFinite(c)) {
    if (c === 900 || c === 901) return null;
    if (c === 100 || c === 150) return 'clear';
    if (c === 102 || c === 152) return 'few';
    if (c === 101 || c === 103 || c === 151 || c === 153) return 'partly';
    if (c === 104) return 'overcast';
    if (c === 300 || c === 301 || c === 350 || c === 351) return 'shower';
    if (c >= 302 && c <= 304) return 'thunder';
    if (c === 309) return 'drizzle';
    if (c === 305 || c === 314 || c === 399) return 'lightRain';
    if (c === 306 || c === 315) return 'rain';
    if (c === 307 || c === 316) return 'heavyRain';
    if (c === 308 || (c >= 310 && c <= 312) || c === 317 || c === 318) return 'storm';
    if (c === 313) return 'freezing';
    if (c >= 404 && c <= 406 || c === 456) return 'sleet';
    if (c === 400 || c === 407 || c === 408 || c === 457 || c === 499) return 'lightSnow';
    if (c === 401 || c === 409) return 'snow';
    if (c === 402 || c === 410) return 'heavySnow';
    if (c === 403) return 'blizzard';
    if (c === 500 || c === 501 || (c >= 509 && c <= 515 && c !== 511 && c !== 512 && c !== 513)) return 'fog';
    if (c === 502 || (c >= 511 && c <= 513)) return 'haze';
    if (c >= 503 && c <= 508) return 'dust';
  }
  return fromText(text);
}

function fromText(t = '') {
  if (/雷/.test(t)) return 'thunder';
  if (/暴雪/.test(t)) return 'blizzard';
  if (/雨夹雪|雨雪/.test(t)) return 'sleet';
  if (/冻雨/.test(t)) return 'freezing';
  if (/大雪/.test(t)) return 'heavySnow';
  if (/中雪/.test(t)) return 'snow';
  if (/雪/.test(t)) return 'lightSnow';
  if (/暴雨/.test(t)) return 'storm';
  if (/大雨/.test(t)) return 'heavyRain';
  if (/中雨/.test(t)) return 'rain';
  if (/阵雨/.test(t)) return 'shower';
  if (/毛毛雨/.test(t)) return 'drizzle';
  if (/雨/.test(t)) return 'lightRain';
  if (/沙|尘/.test(t)) return 'dust';
  if (/霾/.test(t)) return 'haze';
  if (/雾/.test(t)) return 'fog';
  if (/阴/.test(t)) return 'overcast';
  if (/少云/.test(t)) return 'few';
  if (/云/.test(t)) return 'partly';
  if (/晴/.test(t)) return 'clear';
  return 'overcast';
}

function windDirZh(deg) {
  if (deg == null || !Number.isFinite(deg)) return '';
  const names = ['北', '东北', '东', '东南', '南', '西南', '西', '西北'];
  return names[Math.round(((deg % 360) + 360) % 360 / 45) % 8] + '风';
}

// km/h -> Beaufort scale
function beaufort(kmh) {
  if (kmh == null) return null;
  const t = [1, 6, 12, 20, 29, 39, 50, 62, 75, 89, 103, 118];
  let i = 0; while (i < t.length && kmh >= t[i]) i++;
  return i;
}

function aqiCategory(aqi) {
  if (aqi == null) return '';
  if (aqi <= 50) return '优';
  if (aqi <= 100) return '良';
  if (aqi <= 150) return '轻度污染';
  if (aqi <= 200) return '中度污染';
  if (aqi <= 300) return '重度污染';
  return '严重污染';
}

// Daily category of ONE source from its own hourly categories (docs/backtest-4.md section 5, rule "ea"):
// - any precipitation hour in the local day → the most severe precipitation category of the day (unchanged rain/snow call);
// - otherwise the median sky level of the daytime hours 08:00–18:00 local (clear 0, few 1, partly 2, overcast 3; fog,
//   haze and dust count as overcast); an even count takes the lower (clearer) middle;
// - fewer than 9 daytime hours with a category → null (the caller falls back to its old rule).
// Rain/snow (backtest #5): when >= precipCall.dailyMinHours hours of the day carry an amount (`precip`, mm), the day is
// wet only if the total is >= precipCall.dailyWetMm (its category: the most severe precipitation hour, or fromWmo(51)
// when no hour has a precipitation category); a dry day's daytime precipitation hours count as overcast in the median.
// With fewer amounts (NWS, HKO) any precipitation hour still makes the day wet.
// Snow level (backtest #8): 小雪 / 中雪 / 大雪 / 暴雪 of a day are 24-hour amounts, and hours of steady moderate snow add up to
// a heavy snow day. With enough amounts, a day whose most severe precipitation is snow takes its level from the total of
// its snow hours (precipCall.snowDayMm). Rain keeps its most severe hour: the total was not reliably better there.
// Before, a day was its single worst hour, so one overcast hour made the whole day overcast: on days that were actually
// clear, half the icons said overcast (backtest #4: daily hit rate 37 % → 51 %, every continent better or equal).
const SKY_RANK = { clear: 0, few: 1, partly: 2, overcast: 3, fog: 3, haze: 3, dust: 3 };
const SKY_OF_RANK = ['clear', 'few', 'partly', 'overcast'];
const SNOW_LEVELS = ['lightSnow', 'snow', 'heavySnow', 'blizzard'];
const PRECIP_CALL = require('./fusion/priors.json').precipCall || {};
function dailyCat(hourly, date, tzOffset = 0) {
  const hours = (hourly || []).filter(h => h && h.t != null && Number.isFinite(h.t) &&
    new Date(h.t + tzOffset * 1000).toISOString().slice(0, 10) === date);
  return catOfHours(hours, tzOffset, PRECIP_CALL.dailyMinHours ?? 20, day => (day.length < 9 ? null : day));
}

// The same rules for the hours that are left of a day (fusion/today.js): amounts count when the same share of the hours has
// one; the sky is the median of the daytime hours left, in the evening of all hours left.
function restOfDayCat(hours, tzOffset = 0) {
  return catOfHours(hours, tzOffset, hours.length * (PRECIP_CALL.dailyMinHours ?? 20) / 24, (day, all) => (day.length ? day : all));
}

function catOfHours(hours, tzOffset, minAmounts, skyHours) {
  let wet = null, amounts = 0, total = 0, snowMm = 0;
  const day = [], all = [];
  for (const h of hours) {
    if (h.precip != null && Number.isFinite(h.precip)) {
      amounts++;
      total += h.precip;
      if (SNOW_LEVELS.includes(h.cat)) snowMm += h.precip;
    }
    if (!h.cat || !CATEGORIES[h.cat]) continue;
    const isWet = CATEGORIES[h.cat].precip;
    if (isWet && (!wet || CATEGORIES[h.cat].sev > CATEGORIES[wet].sev)) wet = h.cat;
    const rank = isWet ? 3 : SKY_RANK[h.cat];
    if (rank == null) continue;
    all.push(rank);
    const hour = new Date(h.t + tzOffset * 1000).getUTCHours();
    if (hour >= 8 && hour <= 18) day.push(rank);
  }
  if (PRECIP_CALL.dailyWetMm != null && amounts > 0 && amounts >= minAmounts) {
    if (total >= PRECIP_CALL.dailyWetMm - 1e-9) {
      if (PRECIP_CALL.snowDayMm && SNOW_LEVELS.includes(wet)) {
        return SNOW_LEVELS[PRECIP_CALL.snowDayMm.filter(mm => snowMm >= mm - 1e-9).length];
      }
      return wet || fromWmo(51);
    }
  } else if (wet) return wet;
  const sky = skyHours(day, all);
  if (!sky?.length) return null;
  sky.sort((a, b) => a - b);
  return SKY_OF_RANK[sky[Math.floor((sky.length - 1) / 2)]];
}

module.exports = { CATEGORIES, DETAIL_ORDER, fromWmo, fromQWeather, fromText, detailFromWmo, detailFromQWeather, windDirZh, beaufort,
  aqiCategory, dailyCat, restOfDayCat };
