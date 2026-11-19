// Fusion weights. All tunable numbers live in priors.json (shared with the native engine, and the file that
// weight training will regenerate); this module only reads it and holds the formulas. Evidence: docs/current-weights.md.
//
// FORECASTS (hourly / daily): one vote per independent forecast (forecast.default), except forecast.perSource.
//   Backtest #1 (docs/backtest-2026-11-19.md): hand-tuned model weights were 15–20 % worse than equal weights.
//   Sources of one model family share one vote (fuse.js). om_best duplicates another model → 0.
//
// CURRENT CONDITIONS: inverse-variance weights.
//   Each model keeps weight 1. Their equal-weight mean has error variance  var·(rho + (1−rho)/n)  for n model families.
//   An observation d km away, Δz m higher/lower and a minutes old has error variance
//       σo² = s0 + c·√d + (½·lapse·Δz)²  [temperature only]  + k·a
//   and gets weight  W_models · σmean² / σo²  (W_models = sum of the model weights).
const P = require('./priors.json');

const WEIGHTS_ARE_TEST = !!P.isTest;
const FORECAST = P.forecast.perSource;
const MODEL_CURRENT = P.current.modelError;
const OBS = P.current.obsError;
const LAPSE = P.current.lapseCPerM;
const MAX_OBS_AGE_MIN = P.current.maxObsAgeMin;
const ASSUMED_OBS = P.current.assumedObs;
const DEFAULT_OBS_DIST_KM = P.current.defaultObsDistKm;

function forecastWeight(source) {
  return FORECAST[source] ?? P.forecast.default;
}

// error variance of the equal-weight mean of n model families
function modelMeanVar(field, n) {
  const m = MODEL_CURRENT[field] || MODEL_CURRENT.temp;
  return m.var * (m.rho + (1 - m.rho) / Math.max(1, n));
}

// error variance of an observation used as the value at the location
function obsVar(field, { distKm = 0, dz = 0, ageMin = 0 } = {}) {
  const o = OBS[field] || OBS.temp;
  const zTerm = field === 'temp' ? (0.5 * LAPSE * dz) ** 2 : 0;
  return o.s0 + o.c * Math.sqrt(Math.max(0, distKm)) + zTerm + o.k * Math.max(0, ageMin);
}

// kept for code that lists per-source forecast weights
const BASE_WEIGHTS = { forecast: FORECAST };

module.exports = {
  BASE_WEIGHTS, WEIGHTS_ARE_TEST, FORECAST, MODEL_CURRENT, OBS, LAPSE, MAX_OBS_AGE_MIN, ASSUMED_OBS, DEFAULT_OBS_DIST_KM,
  forecastWeight, modelMeanVar, obsVar,
};
