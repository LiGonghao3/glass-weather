// Minute-level precipitation (radar nowcast, e.g. QWeather minutely) is the best evidence of "is it raining right now".
// When it says precipitation is falling at this moment, the current condition must not read "sunny".
const { CATEGORIES } = require('../codes');

const WINDOW_MS = 10 * 60e3;   // look at the next 10 minutes of the nowcast

// mm per 5 min → rough intensity class
function rainCat(mm5) { return mm5 >= 1.0 ? 'heavyRain' : mm5 >= 0.25 ? 'rain' : 'lightRain'; }
function snowCat(mm5) { return mm5 >= 0.5 ? 'heavySnow' : mm5 >= 0.15 ? 'snow' : 'lightSnow'; }

// returns a new `current` (or the same object when nothing changes)
function applyNowcast(current, minutely, now = Date.now()) {
  if (!current || !minutely || !Array.isArray(minutely.items) || !minutely.items.length) return current;
  const near = minutely.items.filter((m) => m.t != null && m.t - now <= WINDOW_MS && m.t - now > -5 * 60e3);
  const wet = near.filter((m) => m.precip > 0);
  if (!wet.length) return current;
  if (current.cat && CATEGORIES[current.cat]?.precip) return current;    // models already agree it is wet
  const mm = Math.max(...wet.map((m) => m.precip));
  const snowy = wet.some((m) => m.type === 'snow') || (current.temp != null && current.temp <= 0.5 && !wet.some((m) => m.type === 'rain'));
  const cat = snowy ? snowCat(mm) : rainCat(mm);
  return { ...current, cat, detail: null, catZh: CATEGORIES[cat].zh, catFrom: 'nowcast' };
}

module.exports = { applyNowcast };
