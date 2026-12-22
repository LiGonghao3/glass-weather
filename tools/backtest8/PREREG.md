# Backtest #8 — pre-registration (fixed 2026-12-22, before any result was computed)

Question: how should a wet day's intensity word (小/中/大/暴 雪 or 雨) be chosen for one source: the category of its most
severe hour (today's rule, A) or its 24-hour total (B)?

- Forecasts: Open-Meteo historical-forecast API, 7 product models, hourly weather_code and precipitation,
  2025-12-01..2026-02-28.
- Truth: GHCN-Daily PRCP (mm, melted). Stations by rule (fetch.py): GSN stations, one per 10° x 20° cell, >= 70 days
  with PRCP. No station is picked or dropped by hand.
- Observing days differ between countries: per station, the forecast day window is shifted by -12, -6, 0, 6 or 12 hours,
  whichever correlates best between the 7-model mean total and PRCP. Both rules use the same window.
- Classes, 24 h, GB/T 28592 (already the definition in strings/_vocab.json):
  snow 0.1 / 2.5 / 5 / 10 mm; rain 0.1 / 10 / 25 / 50 mm.
- Rule A: worst wet hour (codes.js dailyCat). Rule B: that hour still decides the kind (snow or rain); the level comes
  from the total: snow = the amount in hours with a snow category; rain = the amount in hours with a rain category.
  Thunder, freezing rain and sleet carry no level and are left out.
- Fused level: plurality of the sources, equal weights, ties to the more severe (fuse.js).
- Scored days: fused kind is the same under both rules, PRCP >= 0.1 mm; snow days also need observed TMAX <= 2 °C where given.
- Scores: share of days with the exact class; mean absolute class error; bias (shown minus observed class).

Adoption, separately for snow and for rain: B is adopted if the exact-class share is better overall (day-block bootstrap
95 % interval of the difference above 0, 2000 resamples) and no continent with >= 100 scored days is significantly worse.
