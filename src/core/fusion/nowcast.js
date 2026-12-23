// Minute-level precipitation (radar nowcast, e.g. QWeather minutely) is the best evidence of "is it raining right now".
// When it says precipitation is falling at this moment, the current condition must not read "sunny".
const { CATEGORIES } = require('../codes');

const WINDOW_MS = 10 * 60e3;   // look at the next 10 minutes of the nowcast

// Moderate and heavy, in mm per hour: the bounds behind the hourly codes 63 / 65 and 73 / 75 of the Open-Meteo models (snow:
// 0.2 and 0.8 cm of snowfall at 0.7 cm per mm). The minutes and the hours of the card must call the same fall the same.
const RAIN_MM_H = [2.5, 7.6];
const SNOW_MM_H = [0.2 / 0.7, 0.8 / 0.7];
const level = (mmPerHour, bounds) => bounds.filter(b => mmPerHour >= b - 1e-9).length;
const rainCat = (mmPerHour) => ['lightRain', 'rain', 'heavyRain'][level(mmPerHour, RAIN_MM_H)];
const snowCat = (mmPerHour) => ['lightSnow', 'snow', 'heavySnow'][level(mmPerHour, SNOW_MM_H)];

// returns a new `current` (or the same object when nothing changes)
function applyNowcast(current, minutely, now = Date.now()) {
  if (!current || !minutely || !Array.isArray(minutely.items) || !minutely.items.length) return current;
  const near = minutely.items.filter((m) => m.t != null && m.t - now <= WINDOW_MS && m.t - now > -5 * 60e3);
  const wet = near.filter((m) => m.precip > 0);
  if (!wet.length) return current;
  if (current.cat && CATEGORIES[current.cat]?.precip) return current;    // models already agree it is wet
  const rate = wet.reduce((sum, m) => sum + m.precip, 0) / wet.length * 12;   // mean of the wet 5-minute steps, per hour
  const snowy = wet.some((m) => m.type === 'snow') || (current.temp != null && current.temp <= 0.5 && !wet.some((m) => m.type === 'rain'));
  const cat = snowy ? snowCat(rate) : rainCat(rate);
  return { ...current, cat, detail: null, catZh: CATEGORIES[cat].zh, catFrom: 'nowcast' };
}

module.exports = { applyNowcast };
