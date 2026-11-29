# Backtest #7 — pre-registration (fixed 2026-11-29, before any backtest #7 result was computed)

Question: how should a bias learned at the nearest airport shrink with the height difference, when the user's height
comes from an elevation model and nobody is asked to confirm it? And what when a height is unknown?

Contamination, stated up front: an exploratory look (2026-11-29, same session) already showed the TEST half of the
backtest #2 airports: flatter height scales (50–400 m, with k0 refitted) were slightly better than 25 m at d1–d2. So that
half can no longer confirm anything by itself. The decision needs an independent set that was not looked at.

## Law and candidates
k = k0 · exp(−|dz|/H), distance plays no role (<= 200 km). H in {10, 25, 50, 100, 200, 400, infinity}. For each H, k0 is the
least-squares fit on the selection half over all airport pairs <= 200 km (d0, d1, d2, d4 pooled). Today: k0 0.49, H 25.
Learning as in the engine: 7 models (no GRAPES), 4 segments, alpha 1/126, n0 12, no peeking ((N+1)·24 h delay).

## Selection (backtest #2 airports, days 15–44, learning from day 0)
Each scored airport (anchor or neighbour) learns at its nearest other airport <= 200 km, leads d0, d1, d2, d4 pooled, MAE of the
corrected equal-weight mean. Height errors of the elevation model: score = 0.90·MAE(error 0) + 0.05·MAE(+50 m) +
0.05·MAE(−50 m) (measured: 2 % of airports and 16 % of synoptic stations are off by more than 50 m).
Chosen H = the LARGEST H whose score is within 0.05 % of the best (a flatter law is less sensitive to the height).

## Confirmation
(i) Independent: the non-airport targets (type O) of tools/stations (GHCNh truth, quality control as there), each learning at
    its nearest METAR airport (nM), d0, d1, d2, all days from 15 on. Not used for any choice.
(ii) Backtest #2 airports, days 45–89, d0, d1, d2, d4 (contaminated, reported).
CI: calendar days resampled 2000 times.

## Decision
The chosen law replaces the present one only if, against the present one (0.49, 25 m):
 - on (i) it is significantly better pooled over leads, and no continent is significantly worse (pooled over leads);
 - on (ii) it is not significantly worse pooled, and no continent is significantly worse (pooled over leads).
If it fails, the present law stays; no second candidate is tried.

Unknown height: k = the k0 fitted for H = infinity. Used if, against no correction, it is significantly better pooled on (i)
and on (ii) and no continent is significantly worse on (i); otherwise k = 0 (no correction) when a height is unknown.
