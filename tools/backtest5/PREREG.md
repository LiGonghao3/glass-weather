# Backtest #5 — pre-registration (fixed 2026-11-21, before any backtest #5 result was computed)

Question: which rule decides "rain or no rain" on the card (hourly category, daily icon)?
Data: only what is already cached (no new Open-Meteo calls):
- debug/bt3-data.json.gz: 89 airports, 2026-08-22..11-19 (90 d, T = 2160 hours, hour index i = hours since
  2026-08-22T00:00Z; Open-Meteo value at i is the total over (i-1h, i]). Per station: 'obs' {i: {wet, inst, notrace}},
  'fc' {'p': {lead: {model: [T amounts mm]}}, 'pop': {'0': {model: [T pop %]}}}; leads 0..6; models incl. GRAPES.
- debug/bt3-cache/: the raw IEM ASOS CSVs (wxcodes, p01i, metar) read by tools/backtest3/fetch.py metar_precip().
- debug/bt4-data.json.gz: 'd0' real weather_code per model (7 models, no GRAPES) for the category diagnostic.

## Stations and periods (as backtest #3)
- Exclude stations that never report precipitation (bt3 NOPRECIP rule). Scored = role 'anchor' or 'neighbour'.
  Cluster airports only serve as the learning airport for the neighbour case.
- Selection half: days 15..44 (learning rules learn from day 0; non-learning rules are selected on the same days so
  all rules share one selection sample). Test half: days 45..89. Nothing is chosen on the test half.
- Product models = the 7 models without GRAPES, equal weights. A source counts at an hour if its amount is finite;
  an hour is scored only if >= 4 of the 7 have a value (same rows for every rule at that lead).

## Truth
Hourly (bt3 section 2): 'wet' (main), 'inst', 'notrace' (gate sensitivity truths). Diagnostic truth 'nodz': as 'wet'
but an hour whose only precipitation evidence is drizzle (every precipitation token present or RE is DZ / FZDZ / REDZ,
and no measurable p01i >= 0.01 in) counts as dry.
Daily: local solar day, offset round(lon/15) h, hour stamp's local date (as backtest #4 / codes.js dailyCat).
Needs >= 18 hours with truth. Main: >= 2 'wet' hours. Gate sensitivities: >= 2 'notrace' hours; >= 1 'inst' hour.
Definitional diagnostics (not gates): >= 1 wet hour, >= 3 wet hours, 'nodz' >= 2.
Truth-composition report: share of main-wet hours that are DZ-only, trace-only (wet only via p01i trace), RE-only
(wet only via a recent-weather group), light-only (every present precip token has '-'), per continent; share of main
wet days whose wet hours are all DZ-only or trace-only.

## Forecast building blocks
thr_m(a) = max(a, 0.2) for ICON, a for the others (ICON's code turns wet at ~0.2 mm, backtest #3).
Source wet hour w_m(i; a) = amount >= thr_m(a). share(i; a) = mean over available sources of w_m.
Pop (d0 only): the 5 pop models (ECMWF, GFS, ICON, UKMO, GEM). Fused pop = product fuseNumber (median/MAD outlier
rule, tol 40 points, as bt3 fuse_number) of
  raw: the raw pops;
  cal-self: each source calibrated by the backtest #3 rule (a) at the airport itself (binned table, pop bins
           {0}, (0,10] .. (90,100], time decay 45 d, n0 = 3, 24 h delay, no segments), k = 1;
  cal-nb: the same table learned at the nearest OTHER airport <= 200 km (any of the 85), applied with k = 0.57
          (the product's setting; scored only at airports that have such a neighbour).

## Hourly rules (scored per lead d0..d6 where inputs exist)
H0  today: share(i; 0.1) >= 0.40.
Hs  share(i; 0.1) >= s,  s in {0.40, 0.50, 0.60, 0.70, 0.80, 0.90, 1.00}.
Ha  share(i; a) >= 0.40, a in {0.1, 0.2, 0.3, 0.5, 1.0} mm.
Has share(i; a) >= s, the full grid a x s.
Hp  (d0) fused pop >= tau, tau in {0.10, 0.15 .. 0.70}, for raw, cal-self, cal-nb.
Hc  (d0) combination: H(a*, s*) AND fused cal pop >= tau (veto), tau grid as Hp, (a*, s*) = the chosen Has.
Choice: highest selection-half ETS at d0 on the 'wet' truth, all scored stations pooled. The same (a, s) is then
used at every lead (the product has one rule). cal-nb rules choose tau on cal-nb itself.

## Daily rules (scored per lead d0..d6)
A source-day exists if >= 20 of its 24 hours have an amount. Fused day wet = share of source-days wet >= s.
D0  today: source-day wet if any hour has amount >= thr_m(0.1); s = 0.40.
DN  source-day wet if >= N hours with amount >= thr_m(a); N in {1,2,3,4,6}, a in {0.1, 0.2, 0.5}, s in {0.4,0.5,0.6,0.7}.
DS  source-day wet if its daily sum >= X mm, X in {0.2, 0.5, 1, 2, 3, 5}; s in {0.4, 0.5, 0.6, 0.7}.
DD  as DN but counting only daytime hours (local stamps 08..18), N in {1, 2, 3}.
DH  consistency rule: day wet if >= N hours of the day are wet under an hourly rule (H0, and the chosen Has), N in {1,2,3,4,6}.
DP  (d0) day wet if the mean (DPm) or the max (DPx) of the fused hourly pop over the day's 24 hours >= tau,
    tau in {0.05, 0.10 .. 0.70}; raw, cal-self, cal-nb.
Choice: highest selection-half ETS on the main daily truth, pooled over d0..d6 (DP: d0 only). One parameter set for
all leads.

## Scores
Per rule, lead, continent and ALL: n, observed wet share, shown wet share, frequency bias, POD, FAR, PC (hit rate =
proportion correct), ETS. Differences vs today (H0 or D0): ETS difference and PC difference with a day-block bootstrap
95 % interval (2000 resamples of the 45 test days, fixed seed), overall and per continent.

## Adoption rule (as backtests #2-#4)
A chosen rule is recommended only if, on the test half:
1. main truth: ETS better than today overall (interval > 0) at every lead where it applies;
2. no continent significantly worse (interval < 0) at any lead, under the main AND both gate sensitivity truths;
3. rules that use the calibrated pop are judged in the neighbour case (cal-nb), the product's real setting
   (backtest #3 found Oceania worse there).
PC and frequency bias are reported but do not decide. Oceania has 3 scored airports: its per-station numbers are shown.

## Diagnostics (no decisions)
- Category shown (d0, real weather codes from bt4): under H0 / D0 and under the recommended rule, which wet category
  the card shows (fuse.js plurality among wet sources, ties to the more severe) and what was observed: dry, DZ-only,
  other precipitation. Daily: the most severe wet category per source-day (codes.js dailyCat), then plurality.
- Hourly/daily consistency at d0: wet days with no wet fused hour; dry days with >= 1 wet fused daytime hour.
