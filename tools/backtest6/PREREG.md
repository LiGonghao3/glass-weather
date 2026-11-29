# Backtest #6 — pre-registration (fixed 2026-11-29, before any backtest #6 result was computed)

Question: how should the widget sample its own forecasts to learn the local correction on a PC that is not always on?
Found in the live stores on 2026-11-29 (9 days): one sample per lead and fetch (valid hour = now + lead) only ever sees
the hours the PC is on (shifted by the lead); alpha = 1/(21·4) instead of backtest #2's 1/(21·6); the gate and the
skill-weight mean include sources with no weight in the fusion (GRAPES, and best_match, about a second ECMWF).

Data: cached only, debug/bt2-data.json.gz (89 airports, 90 days) and debug/bt3-data.json.gz. No new downloads.

## Variants (changes tested together, they are one fix)
- OLD: learn only valid hours t = fetch + lead; alpha 1/84; gate and skill mean over 8 models + ECMWF twice.
- NEW: learn every valid hour of a lead bin [L, next L), the LATEST forecast fetched inside the bin wins; alpha 1/126;
  gate and skill mean over the 7 models that have weight.

n0 = 12, k0 = 0.49·exp(−|dz|/25 m), gate memory 14 d: unchanged (backtest #2). The fused forecast is always the 7
product models with skill weights lw, corrected where the gate is open.

## Schedules (local hours of the 3-hourly fetches)
always 0,3,..,21; user 15,18,21,0,3; office 9,12,15,18; evening 19,22.

## Forecasts and truth
Bins 12, 24, 48, 96. The forecast for valid hour t is the latest one fetched at least L and less than next-L hours
before (what the card would show). Open-Meteo keeps only whole-day offsets, so its value is interpolated linearly in
lead between d0, d1, d2, d4, d6. No peeking: correction, weight and gate come from the state at the fetch hour.
Scored at every valid hour, MAE, all anchors + neighbours ("own" = learned at the same airport, k = 1; "nb" = learned
at the nearest other airport <= 200 km, with k). CI: calendar days resampled 2000 times.

## Parts
1. Warm: learn from day 0, score days 45–89.
2. Cold start: learning starts on day 45, 52, 59, 66; score the 14 days after.
   (Selection starts for part 3: days 0, 10, 20, 30, which end before day 45.)
3. gate.minSamples in {24, 48, 96, 168, 336}: NEW, chosen on the selection cold starts, all schedules, own + nb pooled;
   48 stays unless another value is better by more than 0.1 %.
4. Precipitation probability (popCal): same OLD/NEW sampling, d0 probabilities of the 5 models as a stand-in for every
   lead (the only history there is), n0 = 3, 45 d, gate 48; bins 12 and 24; Brier score; own and nb (k = 0.57);
   warm + cold.

## Decision
NEW is adopted if, pooled over bins, it is not significantly worse than OLD in any schedule × (own, nb) × (warm, cold).
Significantly worse single bins or continents are reported. The same rule, separately, for popCal.
