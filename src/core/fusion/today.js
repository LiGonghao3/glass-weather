// Today's row says what is still to come, not what the day was: its category and precipitation probability come from the
// hours between now and local midnight. Snow that ended at 10:00 is no reason for a snow icon at 13:00. The max and min
// stay those of the whole day. Backtest #10 (docs/backtest-10.md): against airport reports the rain/no-rain icon was right
// more often at 08, 12, 16 and 20 h and on every continent. No parameter of its own: the hours are judged by the rules of a
// whole day (codes.js restOfDayCat).
const { restOfDayCat } = require('../codes');

// sources, raw as the providers give them (before popcal.js, whose hourly calibration is not made for a day's maximum) →
// the same list with today's row rewritten. An hour's amount is what fell in the 60 minutes before it, so the hours used
// are now < t <= midnight. A source without such hours has no vote on today's weather, unless no source has any.
function restOfToday(sources, { now = Date.now(), tzOffset = 0 } = {}) {
  const date = new Date(now + tzOffset * 1000).toISOString().slice(0, 10);
  const midnight = Date.parse(date) + 86400e3 - tzOffset * 1000;
  const left = sources.map(s => (!s || s.error || s.na ? []
    : (s.hourly || []).filter(h => h && Number.isFinite(h.t) && h.t > now && h.t <= midnight)));
  if (!left.some(L => L.length)) return sources;
  return sources.map((s, i) => {
    if (!s || s.error || s.na || !(s.daily || []).some(d => d.date === date)) return s;
    const pops = left[i].map(h => h.pop).filter(p => Number.isFinite(p));
    const rest = { cat: restOfDayCat(left[i], tzOffset), detail: null, pop: pops.length ? Math.max(...pops) : null };
    return { ...s, daily: s.daily.map(d => (d.date === date ? { ...d, ...rest } : d)) };
  });
}

module.exports = { restOfToday };
