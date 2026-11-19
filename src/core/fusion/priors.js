// ⚠ TEST WEIGHTS — placeholders until docs/weight-training-plan.md produces trained regional priors.
// Backtest #1 showed hand-tuned model weights were worse than equal weights, so all models are equal here.
// - qw `current` is station-based observation, not a model forecast → higher weight (the robust filter below
//   still overrules it if it disagrees wildly with everyone else).
// - hko / nws / dwd are official station observations and national forecasts → same reasoning as qw.
// - om_best is Open-Meteo's pick of one of the other models, i.e. a duplicate opinion → half weight.
// - Sources of the same model family (`upstream`, e.g. the three HARMONIE runs) split one family weight between them
//   (see fuse.js) — that is structure, not tuning.
const BASE_WEIGHTS = {
  CN: {
    current:  { qw: 3,   hko: 3, nws: 3, dwd: 3, om_best: 0.5, om_cma: 1, om_ecmwf: 1, om_gfs: 1, om_icon: 1, om_jma: 1, om_ukmo: 1, om_mf: 1, om_gem: 1, om_knmi: 1, om_dmi: 1, om_metno: 1, om_ch: 1, om_it: 1 },
    forecast: { qw: 1.5, hko: 1.5, nws: 1.5, dwd: 1.5, om_best: 0.5, om_cma: 1, om_ecmwf: 1, om_gfs: 1, om_icon: 1, om_jma: 1, om_ukmo: 1, om_mf: 1, om_gem: 1, om_knmi: 1, om_dmi: 1, om_metno: 1, om_ch: 1, om_it: 1 },
  },
  OTHER: {
    current:  { qw: 1,   hko: 3, nws: 3, dwd: 3, om_best: 0.5, om_cma: 1, om_ecmwf: 1, om_gfs: 1, om_icon: 1, om_jma: 1, om_ukmo: 1, om_mf: 1, om_gem: 1, om_knmi: 1, om_dmi: 1, om_metno: 1, om_ch: 1, om_it: 1 },
    forecast: { qw: 1,   hko: 1.5, nws: 1.5, dwd: 1.5, om_best: 0.5, om_cma: 1, om_ecmwf: 1, om_gfs: 1, om_icon: 1, om_jma: 1, om_ukmo: 1, om_mf: 1, om_gem: 1, om_knmi: 1, om_dmi: 1, om_metno: 1, om_ch: 1, om_it: 1 },
  },
};
const WEIGHTS_ARE_TEST = true;

module.exports = { BASE_WEIGHTS, WEIGHTS_ARE_TEST };
