// Fusion weights. All tunable numbers live in priors.json (shared with the native engine, and the file that
// weight training will regenerate); this module only reads it and holds the formulas. Evidence: docs/current-weights.md.
//
// FORECASTS (hourly / daily): one vote per independent forecast (forecast.default), except forecast.perSource.
//   Backtest #1 (docs/backtest-2026-11-19.md): hand-tuned model weights were 15–20 % worse than equal weights.
//   Sources of one model family share one vote (fuse.js). om_best duplicates another model → 0.
//
// CURRENT CONDITIONS: priors current.obsWeighting = 'vote' → a measurement counts like one forecast (backtest #2).
//   With 'variance', inverse-variance weights:
//   Each model keeps weight 1. Their equal-weight mean has error variance  var·(rho + (1−rho)/n)  for n model families.
//   An observation d km away, Δz m higher/lower and a minutes old has error variance
//       σo² = s0 + c·√d + (½·lapse·Δz)²  [temperature only]  + k·a
//   and gets weight  W_models · (σmean² − c) / (σo² − c),  c = ρ·σmean·σo  (W_models = sum of the model weights).
//   ρ (current.obsModelCorr) is the correlation between the observation's error and the model mean's error: the place
//   has its own local character that neither a nearby station nor the models capture, so they tend to be wrong
//   together (backtest #2, docs/backtest-2.md). With ρ = 0 this is plain inverse-variance weighting. For a single
//   observation the resulting share is (σm² − c)/(σm² + σo² − 2c), the minimum-variance combination of two correlated
//   estimates.
const P = require('./priors.json');

const WEIGHTS_ARE_TEST = !!P.isTest;
const FORECAST = P.forecast.perSource;
const MODEL_CURRENT = P.current.modelError;
const OBS = P.current.obsError;
const LAPSE = P.current.lapseCPerM;
const MAX_OBS_AGE_MIN = P.current.maxObsAgeMin;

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

// weight of one observation relative to the total model weight (see header); 0 when the observation adds nothing
const OBS_CORR = P.current.obsModelCorr || {};
// 'vote' or 'variance' (see header). Backtest #2: 'variance' with ρ beat one vote overall but was significantly worse
// in three of eight regions, so by the rule in docs/plan-b-local.md section 2 the engine uses one vote.
const OBS_WEIGHTING = P.current.obsWeighting || 'variance';
const MAX_OBS_RATIO = 20;   // an observation may outweigh the models at most 20:1 (share ≤ 95 %)
function obsToModelRatio(field, sm2, so2) {
  const rho = OBS_CORR[field] ?? OBS_CORR.temp ?? 0;
  const c = rho * Math.sqrt(sm2 * so2);
  const num = sm2 - c, den = so2 - c;
  if (!(num > 0)) return 0;
  if (!(den > 0)) return MAX_OBS_RATIO;
  return Math.min(MAX_OBS_RATIO, num / den);
}

// kept for code that lists per-source forecast weights
const BASE_WEIGHTS = { forecast: FORECAST };

module.exports = {
  BASE_WEIGHTS, WEIGHTS_ARE_TEST, FORECAST, MODEL_CURRENT, OBS, LAPSE, MAX_OBS_AGE_MIN,
  forecastWeight, modelMeanVar, obsVar, obsToModelRatio, OBS_CORR, OBS_WEIGHTING,
};
