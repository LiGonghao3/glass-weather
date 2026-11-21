#!/usr/bin/env python3
"""Backtest #5: which rule decides "rain or no rain" on the card (hourly category, daily icon)? (docs/backtest-5.md)

Written by DeepSeek (DeepSeek Harness, headless) from the pre-registration below; reviewed and extended by Claude.
Review changes, all marked "review fix" / "review addition" in the code: a verdict for every family's chosen rule
(the across-family "chosen" is informative only), the hourly/daily consistency counted on what the card shows,
the category breakdown per shown category and continent, the pre-registered diagnostics that were missing (nodz,
day definitions), and - added AFTER seeing the verdicts - head-to-head comparisons between passing families and
the check near Macau. Run: python tools/backtest5/truth.py && python tools/backtest5/analyze.py
(then python tools/backtest5/tables.py for the report tables). No network access.

Pre-registration (fixed 2026-11-21, copied from tools/backtest5/PREREG.md; do not change):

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
DH  consistency rule: day wet if >= N hours of the day are wet under an hourly rule (H0, and the chosen Has), N in
    {1,2,3,4,6}.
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

Implementation: numpy only, functions needed from bt3/bt4/analyse are copied (and marked) because those scripts run
everything at import. Output: debug/backtest5.json plus this log.
"""
import gzip, json, math, os, time, warnings
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
OUT = os.path.join(ROOT, 'debug', 'backtest5.json')
t0 = time.time()
log = lambda *a: print(f'[{time.time() - t0:6.1f}s]', *a, flush=True)

D = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt3-data.json.gz'), 'rt', encoding='utf-8'))
TR = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt5-truth.json.gz'), 'rt', encoding='utf-8'))
D4 = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt4-data.json.gz'), 'rt', encoding='utf-8'))
MODELS, LEADS, DAYS = D['models'], D['leads'], D['days']
T = DAYS * 24
FAM = [m for m in MODELS if m != 'cma_grapes_global']       # product models, equal weights
M = len(FAM)
ND = DAYS
CONTS = ['AF', 'AS', 'EU', 'NA', 'SA', 'OC']
A_GRID = [0.1, 0.2, 0.3, 0.5, 1.0]
S_GRID = [0.40, 0.50, 0.60, 0.70, 0.80, 0.90, 1.00]
TAU_HP = [round(0.10 + 0.05 * k, 2) for k in range(13)]       # 0.10 .. 0.70
TAU_DP = [0.05] + TAU_HP                                      # 0.05, 0.10 .. 0.70
MIN_H_SRC = 4                                                 # >= 4 of 7 amount sources
MIN_D_SRC = 4                                                 # same product guard for source-days

# ---- stations (bt3 NOPRECIP rule), scored = anchor + neighbour
NOPRECIP = sorted(s for s, v in D['stations'].items() if not any(o['wet'] for o in v['obs'].values()))
SID = sorted(s for s in D['stations'] if s not in NOPRECIP)
ST = [D['stations'][s] for s in SID]
S = len(SID)
lat = np.array([s['lat'] for s in ST]); lon = np.array([s['lon'] for s in ST]); elev = np.array([s['elev'] for s in ST])
cont = [s['cont'] for s in ST]; role = [s['role'] for s in ST]
SCORE = [i for i in range(S) if role[i] in ('anchor', 'neighbour')]
SCORE_SET = np.zeros(S, bool); SCORE_SET[SCORE] = True
CONT_OF = cont
log(f'{S} stations ({len(SCORE)} scored), excluded no-precip {NOPRECIP}')

# ---- truth arrays, -1 -> NaN
Y = {}
for k in ('wet', 'inst', 'notrace', 'dz', 'tr', 're', 'lt', 'ty'):
    a = np.full((T, S), np.nan)
    for j, sid in enumerate(SID):
        v = np.array(TR['stations'][sid][k], float)
        v[v < 0] = np.nan
        a[:, j] = v
    Y[k] = a
Y['nodz'] = np.where(np.isfinite(Y['wet']),
                     np.where(Y['wet'] >= .5, np.where(Y['dz'] >= .5, 0.0, 1.0), 0.0), np.nan)

# ---- amounts and pops
AMT = {}
for L in LEADS:
    a = np.full((T, S, M), np.nan)
    for j, sid in enumerate(SID):
        per = (ST[j]['fc'].get('p') or {}).get(str(L)) or {}
        for m, name in enumerate(FAM):
            if name in per:
                a[:, j, m] = np.array([np.nan if v is None else v for v in per[name]], float)
    AMT[L] = a
POPS = ['ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'ukmo_seamless', 'gem_seamless']
POP = np.full((T, S, len(POPS)), np.nan)
for j, sid in enumerate(SID):
    per = (ST[j]['fc'].get('pop') or {}).get('0') or {}
    for k, name in enumerate(POPS):
        if name in per:
            POP[:, j, k] = np.array([np.nan if v is None else v / 100.0 for v in per[name]], float)

hours = np.arange(T); day = hours // 24
SEL_H = (day >= 15) & (day < 45)
TEST_H = day >= 45
CONTS_BY_COL = {c: [i for i in range(S) if cont[i] == c] for c in CONTS}

# ---- copied from tools/backtest3/analyze.py (lines 63-69): great-circle distance
def hav(i, j):
    r = math.radians
    x = math.sin(r(lat[j] - lat[i]) / 2) ** 2 + math.cos(r(lat[i])) * math.cos(r(lat[j])) * math.sin(r(lon[j] - lon[i]) / 2) ** 2
    return 2 * 6371 * math.asin(math.sqrt(min(1, x)))

DIST = np.array([[hav(i, j) for j in range(S)] for i in range(S)])

# ================================================================ copied learners (bt3 analyze.py lines 119-184)
POP_EDGES = np.array([0.0005] + [k / 10 for k in range(1, 10)])


def bins_of(V, edges):
    b = np.digitize(np.where(np.isfinite(V), V, 0.0), edges)
    return b, len(edges) + 1


def delay(L):
    return (L + 1) * 24


def table_learn(E, cell, ncell, alpha, dly, readers, start=0):
    """bt3 analyze.py table_learn: time-decayed mean of E per (station, source, cell), readers (tgt, src)."""
    T_, S_, K_ = E.shape
    num = np.zeros((S_, K_, ncell)); den = np.zeros((S_, K_, ncell))
    outs = [(np.zeros((T_, len(tg), K_)), np.zeros((T_, len(tg), K_))) for tg, _ in readers]
    ki = np.arange(K_)[None, :]
    dec = 1 - alpha
    for t in range(start, T_):
        num *= dec; den *= dec
        ok = np.isfinite(E[t])
        if ok.any():
            s_, k_ = np.nonzero(ok)
            c_ = cell[t][s_, k_]
            num[s_, k_, c_] += alpha * E[t][s_, k_]
            den[s_, k_, c_] += alpha
        tt = t + dly
        if tt < T_:
            for (tg, sr), (Bo, No) in zip(readers, outs):
                cc = cell[tt][tg]
                de = den[sr[:, None], ki, cc]
                Bo[tt] = np.where(de > 0, num[sr[:, None], ki, cc] / np.where(de > 0, de, 1), 0.0)
                No[tt] = de / alpha
    return outs


SELF = (np.arange(S), np.arange(S))


def shrunk(Bn, n0):
    B, N = Bn
    return B * (N / (N + n0) if n0 > 0 else (N > 0).astype(float))


def calib_binned(P, V, edges, Yt, mem, dly, segs, readers=(SELF,), start=0):
    """bt3 analyze.py calib_binned: bias.js-style table per probability bin (and segment)."""
    b, nb = bins_of(V, edges)
    nseg = int(segs.max()) + 1
    cell = b * nseg + segs[:, :, None]
    E = P - Yt[:, :, None]
    if start:
        E = E.copy(); E[:start] = np.nan
    return table_learn(E, cell, nb * nseg, 1.0 / (mem * 24), dly, list(readers), start)


def apply_cal(P, C, k=1.0):
    return np.clip(P - k * C, 0.0, 1.0)


def fuse_number(X, tol=0.40):
    """bt3 analyze.py fuse_number: src/core/fusion/fuse.js fuseNumber with equal weights."""
    ok = np.isfinite(X); n = ok.sum(-1)
    with np.errstate(all='ignore'), warnings.catch_warnings():
        warnings.simplefilter('ignore')
        med = np.nanmedian(X, -1)
        mad = np.nanmedian(np.abs(X - med[..., None]), -1) * 1.4826
    lim = np.maximum(3 * mad, tol)
    K = X.shape[-1]
    d = np.abs(X[..., :, None] - X[..., None, :])
    sup = ((d <= np.maximum(tol / 2, mad)[..., None, None]) & ~np.eye(K, dtype=bool) & ok[..., None, :]).any(-1)
    keep = ok & ((np.abs(X - med[..., None]) <= lim[..., None]) | sup)
    keep = np.where((n >= 3)[..., None], keep, ok)
    keep = np.where(keep.any(-1, keepdims=True), keep, ok)
    cnt = keep.sum(-1)
    return np.where(cnt > 0, np.where(keep, X, 0).sum(-1) / np.maximum(cnt, 1), np.nan)


# ================================================================ hourly shares for every (lead, a)
SHARE = {}
for L in LEADS:
    A = AMT[L]
    for a in A_GRID:
        thr = np.array([max(a, 0.2) if m == 'icon_seamless' else a for m in FAM])
        w = np.where(np.isfinite(A), (A >= thr - 1e-9).astype(float), np.nan)
        n = np.isfinite(w).sum(-1)
        SHARE[(L, a)] = np.where(n >= MIN_H_SRC, np.nansum(w, -1) / np.maximum(n, 1), np.nan)
log('hourly shares built')


def share_fc(L, a, s):
    sh = SHARE[(L, a)]
    return np.where(np.isfinite(sh), (sh >= s - 1e-9).astype(float), np.nan)


# ================================================================ pop calibration (PREREG building blocks)
ZERO = np.zeros((T, S), int)
(Bn_self,) = calib_binned(POP, POP, POP_EDGES, Y['wet'], 45, delay(0), ZERO)          # one segment, 45 d, 24 h delay
C_self = shrunk(Bn_self, 3)
P_SELF = apply_cal(POP, C_self, k=1.0)
FPOP = {'raw': fuse_number(POP), 'cal-self': fuse_number(P_SELF)}

# nearest OTHER airport within 200 km, any of the non-excluded airports (clusters included)
NEAR = []
for i in range(S):
    cand = [(DIST[i, j], j) for j in range(S) if j != i and DIST[i, j] <= 200]
    NEAR.append(min(cand)[1] if cand else None)
HASN = [i for i in SCORE if NEAR[i] is not None]
tg = np.array(HASN); sr = np.array([NEAR[i] for i in HASN])
(Bn_nb,) = calib_binned(POP, POP, POP_EDGES, Y['wet'], 45, delay(0), ZERO, [(tg, sr)])
P_NB = apply_cal(POP[:, tg], shrunk(Bn_nb, 3), k=0.57)                                # product k = 0.57
fnb = fuse_number(P_NB)
FPOP['cal-nb'] = np.full((T, S), np.nan)
FPOP['cal-nb'][:, tg] = fnb
hasn_set = set(HASN)
POP_COLS = {'raw': SCORE, 'cal-self': SCORE, 'cal-nb': HASN}
log(f'pop calibration: cal-self + cal-nb at {len(HASN)} neighbour stations '
    f'({ {c: sum(cont[i] == c for i in HASN) for c in CONTS} })')


# ================================================================ scoring helpers
# total_counts is bt3 analyze.py cat_counts (same contingency cells); metrics_sums is bt3 cat_from;
# eval_rule generalises bt3 cat_scores to a rule-vs-today day-block bootstrap (ETS and PC differences).
def metrics_sums(h, fa, m, cn):
    """POD/FAR/bias/PC/ETS from summed contingency counts (bt3 analyze.py cat_from)."""
    n = h + fa + m + cn
    hr = (h + fa) * (h + m) / n if n else 0.0
    return {'n': int(n), 'obs': float((h + m) / n) if n else 0.0,
            'shown': float((h + fa) / n) if n else 0.0,
            'bias': float((h + fa) / (h + m)) if h + m else 0.0,
            'pod': float(h / (h + m)) if h + m else 0.0,
            'far': float(fa / (h + fa)) if h + fa else 0.0,
            'pc': float((h + cn) / n) if n else 0.0,
            'ets': float((h - hr) / (h + fa + m - hr)) if (h + fa + m - hr) > 0 else 0.0}


def metric_vec(H, FA, M_, CN):
    n = H + FA + M_ + CN
    hr = np.where(n > 0, (H + FA) * (H + M_) / np.maximum(n, 1), 0.0)
    den = H + FA + M_ - hr
    ets = np.where(den > 0, (H - hr) / np.where(den > 0, den, 1), 0.0)
    pc = np.where(n > 0, (H + CN) / np.maximum(n, 1), 0.0)
    return ets, pc


def grp_cols(cols):
    g = {'ALL': list(cols)}
    for c in CONTS:
        cc = [i for i in cols if cont[i] == c]
        if cc:
            g[c] = cc
    return g


def total_counts(fc, y, rows, cols):
    ok = np.isfinite(fc) & np.isfinite(y); ok[~rows] = False
    f = fc >= .5; o = y >= .5
    H = ok & f & o; FA = ok & f & ~o; M_ = ok & ~f & o; CN = ok & ~f & ~o
    return int(H[:, cols].sum()), int(FA[:, cols].sum()), int(M_[:, cols].sum()), int(CN[:, cols].sum())


def sel_ets(fc, y, rows, cols):
    return metrics_sums(*total_counts(fc, y, rows, cols))['ets']


BOOT_IDX = {}


def boot_idx(Dd):
    if Dd not in BOOT_IDX:
        BOOT_IDX[Dd] = np.random.default_rng(20261121).integers(0, Dd, (2000, Dd))
    return BOOT_IDX[Dd]


def eval_rule(fc, y, rows, cols, rowday, base=None):
    """Scores per continent with a day-block bootstrap for the difference vs base (same rows)."""
    if base is None:
        ok = np.isfinite(fc) & np.isfinite(y)
    else:
        ok = np.isfinite(fc) & np.isfinite(base) & np.isfinite(y)
    ok[~rows] = False
    days = np.unique(rowday[rows])
    Dd = len(days)
    code = np.full(len(rowday), -1, int)
    for k, dd in enumerate(days):
        code[rowday == dd] = k
    code_ok = code >= 0
    idx = boot_idx(Dd) if Dd else None
    out = {}
    for g, cc in grp_cols(cols).items():
        sub = ok[:, cc]
        f = (fc[:, cc] >= .5); o = (y[:, cc] >= .5)

        def perday(fc_arr):
            H = (sub & fc_arr & o); FA = (sub & fc_arr & ~o)
            MM = (sub & ~fc_arr & o); CN = (sub & ~fc_arr & ~o)
            w = code_ok.astype(float)
            return np.stack([np.bincount(np.where(code_ok, code, 0), weights=a.sum(1) * w, minlength=Dd)
                             for a in (H, FA, MM, CN)], 1)
        A = perday(f)
        s = metrics_sums(*A.sum(0))
        r = {k: (round(float(v), 4) if k != 'n' else int(v)) for k, v in s.items()}
        if base is not None and Dd:
            B = perday(base[:, cc] >= .5)
            sa = metrics_sums(*A.sum(0)); sb = metrics_sums(*B.sum(0))
            va = A[idx].sum(1); vb = B[idx].sum(1)
            ea, pa = metric_vec(va[:, 0], va[:, 1], va[:, 2], va[:, 3])
            eb, pb = metric_vec(vb[:, 0], vb[:, 1], vb[:, 2], vb[:, 3])
            r['etsDiff'] = round(float(sa['ets'] - sb['ets']), 4)
            r['etsLo'] = round(float(np.percentile(ea - eb, 2.5)), 4)
            r['etsHi'] = round(float(np.percentile(ea - eb, 97.5)), 4)
            r['pcDiff'] = round(float(sa['pc'] - sb['pc']), 4)
            r['pcLo'] = round(float(np.percentile(pa - pb, 2.5)), 4)
            r['pcHi'] = round(float(np.percentile(pa - pb, 97.5)), 4)
        out[g] = r
    return out


def station_scores(fc, y, rows, j):
    ok = np.isfinite(fc[:, j]) & np.isfinite(y[:, j]); ok[~rows] = False
    f = fc[:, j] >= .5; o = y[:, j] >= .5
    c = (int((ok & f & o).sum()), int((ok & f & ~o).sum()), int((ok & ~f & o).sum()), int((ok & ~f & ~o).sum()))
    return {k: (round(float(v), 4) if k != 'n' else v) for k, v in metrics_sums(*c).items()}


# ================================================================ hourly rules
def hfc(rule, L):
    fam = rule['family']
    if fam in ('H0', 'Hs', 'Ha', 'Has'):
        a = rule.get('a', 0.1); s = 0.40 if fam == 'Ha' else rule.get('s', 0.40)
        return share_fc(L, a, s)
    if fam in ('Hp', 'Hc'):
        if L != 0:
            return np.full((T, S), np.nan)
        p = FPOP[rule['pop']]
        if fam == 'Hp':
            return np.where(np.isfinite(p), (p >= rule['tau'] - 1e-9).astype(float), np.nan)
        h = share_fc(0, rule['a'], rule['s'])
        return np.where(np.isfinite(h) & np.isfinite(p), ((h >= .5) & (p >= rule['tau'] - 1e-9)).astype(float), np.nan)
    raise ValueError(fam)


def fcs_of(rule, L, y, rows, cols):
    return eval_rule(hfc(rule, L), y, rows, cols, day)


def label_h(rule):
    f = rule['family']
    if f == 'H0':
        return 'H0'
    if f == 'Hs':
        return f'Hs s={rule["s"]:.2f}'
    if f == 'Ha':
        return f'Ha a={rule["a"]:.2f}'
    if f == 'Has':
        return f'Has a={rule["a"]:.2f} s={rule["s"]:.2f}'
    if f == 'Hp':
        return f'Hp {rule["pop"]} tau={rule["tau"]:.2f}'
    return f'Hc {rule["pop"]} a={rule["a"]:.2f} s={rule["s"]:.2f} tau={rule["tau"]:.2f}'


H0 = {'family': 'H0', 'a': 0.1, 's': 0.40}
h0_d0 = hfc(H0, 0)
h0_by_lead = {L: hfc(H0, L) for L in LEADS}

hourly_sel = []
_h0c = total_counts(h0_d0, Y['wet'], SEL_H, SCORE)
hourly_sel.append(dict(H0, label='H0', selEts=round(sel_ets(h0_d0, Y['wet'], SEL_H, SCORE), 4),
                       selN=_h0c[0] + _h0c[2]))
for s in S_GRID:
    r = {'family': 'Hs', 'a': 0.1, 's': s}
    hourly_sel.append(dict(r, label=label_h(r), selEts=round(sel_ets(hfc(r, 0), Y['wet'], SEL_H, SCORE), 4)))
for a in A_GRID:
    r = {'family': 'Ha', 'a': a, 's': 0.40}
    hourly_sel.append(dict(r, label=label_h(r), selEts=round(sel_ets(hfc(r, 0), Y['wet'], SEL_H, SCORE), 4)))
has_rows = []
for a in A_GRID:
    for s in S_GRID:
        r = {'family': 'Has', 'a': a, 's': s}
        e = sel_ets(hfc(r, 0), Y['wet'], SEL_H, SCORE)
        row = dict(r, label=label_h(r), selEts=round(e, 4))
        has_rows.append(row); hourly_sel.append(row)
has_best = max(has_rows, key=lambda r: r['selEts'])

hp_rows, hp_best = [], {}
for var in ('raw', 'cal-self', 'cal-nb'):
    cols = POP_COLS[var]
    yv = Y['wet']
    rows = []
    for tau in TAU_HP:
        r = {'family': 'Hp', 'pop': var, 'tau': tau}
        e = sel_ets(hfc(r, 0), yv, SEL_H, cols)
        row = dict(r, label=label_h(r), selEts=round(e, 4))
        rows.append(row); hourly_sel.append(row)
    hp_best[var] = max(rows, key=lambda r: r['selEts'])
    hp_rows += rows

hc_rows, hc_best = [], {}
for var in ('cal-self', 'cal-nb'):
    cols = POP_COLS[var]
    rows = []
    for tau in TAU_HP:
        r = {'family': 'Hc', 'pop': var, 'a': has_best['a'], 's': has_best['s'], 'tau': tau}
        e = sel_ets(hfc(r, 0), Y['wet'], SEL_H, cols)
        row = dict(r, label=label_h(r), selEts=round(e, 4))
        rows.append(row); hourly_sel.append(row)
    hc_best[var] = max(rows, key=lambda r: r['selEts'])
    hc_rows += rows
chosen_h = max(hourly_sel, key=lambda r: r['selEts'])
log(f'hourly selection: Has* a={has_best["a"]} s={has_best["s"]} ETS {has_best["selEts"]:.4f}; '
    f'chosen {chosen_h["label"]} ETS {chosen_h["selEts"]:.4f}')

# additional family-best rules for the result tables
hs_best = max([r for r in hourly_sel if r['family'] == 'Hs'], key=lambda r: r['selEts'])
ha_best = max([r for r in hourly_sel if r['family'] == 'Ha'], key=lambda r: r['selEts'])
H_RULES = {'H0': H0, 'Hs(best)': hs_best, 'Ha(best)': ha_best, 'Has(best)': has_best,
           'Hp(raw)': hp_best['raw'], 'Hp(cal-self)': hp_best['cal-self'], 'Hp(cal-nb)': hp_best['cal-nb'],
           'Hc(cal-self)': hc_best['cal-self'], 'Hc(cal-nb)': hc_best['cal-nb'], 'chosen': chosen_h}
log('hourly test rules:', {k: label_h(v) for k, v in H_RULES.items()})


def eval_h_rule(rule):
    Ls = [0] if rule['family'] in ('Hp', 'Hc') else LEADS
    cols = POP_COLS[rule.get('pop', 'raw')] if rule['family'] in ('Hp', 'Hc') else SCORE
    res = {}
    for L in Ls:
        fc = hfc(rule, L)
        base = h0_by_lead[L]
        res[f'd{L}'] = {v: eval_rule(fc, Y[v], TEST_H, cols, day, base) for v in ('wet', 'inst', 'notrace')}
    return res


H_TEST = {}
for name, rule in H_RULES.items():
    H_TEST[name] = eval_h_rule(rule)
# H0 vs itself has no difference; plain scores already in H_TEST['H0']
log('hourly test scores done')

# ================================================================ daily truth (local solar days 1..88)
off = np.round(lon / 15).astype(int)
DAYS_OK = np.arange(1, ND - 1)
NDOK = len(DAYS_OK)
IDX = np.empty((NDOK, S, 24), int)
for j in range(S):
    for k, dd in enumerate(DAYS_OK):
        IDX[k, j] = np.arange(24) + dd * 24 - off[j]
jgrid = np.arange(S)[None, :, None]
DTRUTH = {k: np.full((NDOK, S), np.nan) for k in ('wet', 'notrace', 'inst', 'one', 'three', 'nodz2', 'alldztr')}
DCLASS = np.full((NDOK, S), np.nan)                 # 0 dry, 1 DZ-only, 2 other (main wet days only)
for j in range(S):
    for k, dd in enumerate(DAYS_OK):
        hh = IDX[k, j]
        w = Y['wet'][hh, j]; nt = Y['notrace'][hh, j]; ins = Y['inst'][hh, j]
        nz = Y['nodz'][hh, j]; dz = Y['dz'][hh, j]; tr = Y['tr'][hh, j]
        if np.isfinite(w).sum() >= 18:
            wet = int(np.nansum(w) >= 2)
            DTRUTH['wet'][k, j] = wet
            DTRUTH['one'][k, j] = int(np.nansum(w) >= 1)
            DTRUTH['three'][k, j] = int(np.nansum(w) >= 3)
            if wet:
                wh = w >= .5
                allshort = bool(np.all(((dz >= .5) | (tr >= .5))[wh]))
                DTRUTH['alldztr'][k, j] = int(allshort)
                DCLASS[k, j] = 1 if bool(np.all((dz >= .5)[wh])) else 2
            else:
                DTRUTH['alldztr'][k, j] = 0
                DCLASS[k, j] = 0
        if np.isfinite(nt).sum() >= 18:
            DTRUTH['notrace'][k, j] = int(np.nansum(nt) >= 2)
        if np.isfinite(ins).sum() >= 18:
            DTRUTH['inst'][k, j] = int(np.nansum(ins) >= 1)
        if np.isfinite(nz).sum() >= 18:
            DTRUTH['nodz2'][k, j] = int(np.nansum(nz) >= 2)
DDAY = DAYS_OK
SEL_D = (DDAY >= 15) & (DDAY < 45)
TEST_D = DDAY >= 45
log('daily truth built')

# ---- daily source-day building blocks, per lead
DAYSRC = {}
for L in LEADS:
    DA = AMT[L][IDX, jgrid]                          # (NDOK, S, 24, M)
    exists = np.isfinite(DA).sum(2) >= 20
    d = {'exists': exists}
    thr = np.array([max(0.1, 0.2) if m == 'icon_seamless' else 0.1 for m in FAM])
    d['d0'] = (DA >= thr - 1e-9).any(2) & exists
    for a in (0.1, 0.2, 0.5):
        thr = np.array([max(a, 0.2) if m == 'icon_seamless' else a for m in FAM])
        wet = DA >= thr - 1e-9
        cnt = wet.sum(2)
        for N in (1, 2, 3, 4, 6):
            d[('n', a, N)] = exists & (cnt >= N)
        dcy = wet[:, :, 8:19, :].sum(2)
        for N in (1, 2, 3):
            d[('dd', a, N)] = exists & (dcy >= N)
    ssum = np.nansum(DA, 2)
    for X in (0.2, 0.5, 1.0, 2.0, 3.0, 5.0):
        d[('s', X)] = exists & (ssum >= X - 1e-9)
    DAYSRC[L] = d
log('daily source-days built')

# fused hourly pop over each local day for DP
popg = {}
with warnings.catch_warnings():
    warnings.simplefilter('ignore')                 # all-NaN columns outside the cal-nb target set
    for var in ('raw', 'cal-self', 'cal-nb'):
        v = FPOP[var][IDX, jgrid]
        popg[(var, 'mean')] = np.nanmean(v, 2)
        popg[(var, 'max')] = np.nanmax(v, 2)
POPDAY = popg


def fused_day(src, exists, s):
    avail = exists.sum(-1)
    num = src.sum(-1)
    sh = np.where(avail >= MIN_D_SRC, num / np.maximum(avail, 1), np.nan)
    return np.where(np.isfinite(sh), (sh >= s - 1e-9).astype(float), np.nan)


def dfc(rule, L):
    fam = rule['family']
    if fam == 'D0':
        return fused_day(DAYSRC[L]['d0'], DAYSRC[L]['exists'], 0.40)
    if fam == 'DN':
        return fused_day(DAYSRC[L][('n', rule['a'], rule['N'])], DAYSRC[L]['exists'], rule['s'])
    if fam == 'DS':
        return fused_day(DAYSRC[L][('s', rule['X'])], DAYSRC[L]['exists'], rule['s'])
    if fam == 'DD':
        return fused_day(DAYSRC[L][('dd', rule['a'], rule['N'])], DAYSRC[L]['exists'], rule['s'])
    if fam == 'DH':
        hr = H0 if rule['hrule'] == 'H0' else {'family': 'Has', 'a': has_best['a'], 's': has_best['s']}
        if rule['hrule'] == 'Has':
            hr = {'family': 'Has', 'a': has_best['a'], 's': has_best['s']}
        f = hfc(hr, L)[IDX, jgrid]
        valid = np.isfinite(f).sum(2)
        cnt = np.where(np.isfinite(f), (f >= .5).astype(float), 0.0).sum(2)
        out = np.where(valid >= 18, (cnt >= rule['N']).astype(float), np.nan)
        return out
    if fam == 'DP':
        if L != 0:
            return np.full((NDOK, S), np.nan)
        p = POPDAY[(rule['pop'], rule['stat'])]
        return np.where(np.isfinite(p), (p >= rule['tau'] - 1e-9).astype(float), np.nan)
    raise ValueError(fam)


def label_d(rule):
    f = rule['family']
    if f == 'D0':
        return 'D0'
    if f == 'DN':
        return f'DN N={rule["N"]} a={rule["a"]:.2f} s={rule["s"]:.2f}'
    if f == 'DS':
        return f'DS X={rule["X"]:g} s={rule["s"]:.2f}'
    if f == 'DD':
        return f'DD N={rule["N"]} a={rule["a"]:.2f} s={rule["s"]:.2f}'
    if f == 'DH':
        return f'DH N={rule["N"]} {rule["hrule"]}'
    return f'DP{"m" if rule["stat"] == "mean" else "x"} {rule["pop"]} tau={rule["tau"]:.2f}'


def daily_sel_ets(rule):
    Ls = [0] if rule['family'] == 'DP' else LEADS
    cols = POP_COLS[rule['pop']] if rule['family'] == 'DP' else SCORE
    tot = [0, 0, 0, 0]
    for L in Ls:
        c = total_counts(dfc(rule, L), DTRUTH['wet'], SEL_D, cols)
        tot = [a + b for a, b in zip(tot, c)]
    return metrics_sums(*tot)['ets']


D0 = {'family': 'D0'}
daily_sel = [dict(D0, label='D0', selEts=round(daily_sel_ets(D0), 4))]
for N in (1, 2, 3, 4, 6):
    for a in (0.1, 0.2, 0.5):
        for s in (0.4, 0.5, 0.6, 0.7):
            r = {'family': 'DN', 'N': N, 'a': a, 's': s}
            daily_sel.append(dict(r, label=label_d(r), selEts=round(daily_sel_ets(r), 4)))
for X in (0.2, 0.5, 1.0, 2.0, 3.0, 5.0):
    for s in (0.4, 0.5, 0.6, 0.7):
        r = {'family': 'DS', 'X': X, 's': s}
        daily_sel.append(dict(r, label=label_d(r), selEts=round(daily_sel_ets(r), 4)))
for N in (1, 2, 3):
    for a in (0.1, 0.2, 0.5):
        for s in (0.4, 0.5, 0.6, 0.7):
            r = {'family': 'DD', 'N': N, 'a': a, 's': s}
            daily_sel.append(dict(r, label=label_d(r), selEts=round(daily_sel_ets(r), 4)))
for N in (1, 2, 3, 4, 6):
    for hr in ('H0', 'Has'):
        r = {'family': 'DH', 'N': N, 'hrule': hr}
        daily_sel.append(dict(r, label=label_d(r), selEts=round(daily_sel_ets(r), 4)))
for var in ('raw', 'cal-self', 'cal-nb'):
    for stat in ('mean', 'max'):
        for tau in TAU_DP:
            r = {'family': 'DP', 'pop': var, 'stat': stat, 'tau': tau}
            daily_sel.append(dict(r, label=label_d(r), selEts=round(daily_sel_ets(r), 4)))
chosen_d = max(daily_sel, key=lambda r: r['selEts'])
log(f'daily selection: chosen {chosen_d["label"]} pooled ETS {chosen_d["selEts"]:.4f} '
    f'(D0 {daily_sel[0]["selEts"]:.4f})')

DN_best = max([r for r in daily_sel if r['family'] == 'DN'], key=lambda r: r['selEts'])
DS_best = max([r for r in daily_sel if r['family'] == 'DS'], key=lambda r: r['selEts'])
DD_best = max([r for r in daily_sel if r['family'] == 'DD'], key=lambda r: r['selEts'])
DH_best = max([r for r in daily_sel if r['family'] == 'DH'], key=lambda r: r['selEts'])
DP_best = {}
for var in ('raw', 'cal-self', 'cal-nb'):
    DP_best[var] = max([r for r in daily_sel if r['family'] == 'DP' and r['pop'] == var],
                       key=lambda r: r['selEts'])
D_RULES = {'D0': D0, 'DN(best)': DN_best, 'DS(best)': DS_best, 'DD(best)': DD_best, 'DH(best)': DH_best,
           'DP(raw)': DP_best['raw'], 'DP(cal-self)': DP_best['cal-self'], 'DP(cal-nb)': DP_best['cal-nb'],
           'chosen': chosen_d}
log('daily test rules:', {k: label_d(v) for k, v in D_RULES.items()})


def eval_d_rule(rule):
    Ls = [0] if rule['family'] == 'DP' else LEADS
    cols = POP_COLS[rule['pop']] if rule['family'] == 'DP' else SCORE
    res = {}
    for L in Ls:
        fc = dfc(rule, L)
        base = dfc(D0, L)
        res[f'd{L}'] = {v: eval_rule(fc, DTRUTH[v], TEST_D, cols, DDAY, base)
                        for v in ('wet', 'notrace', 'inst')}
    return res


D_TEST = {name: eval_d_rule(rule) for name, rule in D_RULES.items()}
log('daily test scores done')

# ================================================================ adoption verdict
def verdict_from(entry, leads):
    fails = []
    for L in leads:
        key = f'd{L}'
        a = entry[key]['wet'].get('ALL')
        if a is None or a.get('etsLo', -1) <= 0:
            fails.append({'truth': 'wet', 'lead': L, 'continent': 'ALL',
                          'reason': 'main ETS not significantly better than today',
                          'etsDiff': None if a is None else a.get('etsDiff'), 'etsLo': None if a is None else a.get('etsLo')})
        for v in ('wet', 'notrace', 'inst'):
            for c, r in entry[key][v].items():
                if c != 'ALL' and r.get('etsHi', 1) < 0:
                    fails.append({'truth': v, 'lead': L, 'continent': c,
                                  'reason': 'continent significantly worse',
                                  'etsDiff': r.get('etsDiff'), 'etsHi': r.get('etsHi')})
    return {'pass': not fails, 'failing': fails}


def neighbour_rule_h(rule):
    """Rule 3: a calibrated-pop rule is judged with cal-nb; choose its tau on cal-nb selection."""
    if rule['family'] in ('Hp', 'Hc') and rule.get('pop') == 'cal-self':
        if rule['family'] == 'Hp':
            return dict(hp_best['cal-nb'])
        return dict(hc_best['cal-nb'])
    return rule


def neighbour_rule_d(rule):
    if rule['family'] == 'DP' and rule.get('pop') == 'cal-self':
        return dict(DP_best['cal-nb'])
    return rule


verdict_h_rule = neighbour_rule_h(chosen_h)
HV = eval_h_rule(verdict_h_rule)
h_leads = [0] if verdict_h_rule['family'] in ('Hp', 'Hc') else LEADS
verdict_h = {'rule': label_h(verdict_h_rule), 'usedForChosen': chosen_h['label'],
             'leads': h_leads, **verdict_from(HV, h_leads)}
verdict_d_rule = neighbour_rule_d(chosen_d)
DV = eval_d_rule(verdict_d_rule)
d_leads = [0] if verdict_d_rule['family'] == 'DP' else LEADS
verdict_d = {'rule': label_d(verdict_d_rule), 'usedForChosen': chosen_d['label'],
             'leads': d_leads, **verdict_from(DV, d_leads)}
log('VERDICT hourly:', verdict_h['rule'], 'PASS' if verdict_h['pass'] else 'FAIL',
    f'({len(verdict_h["failing"])} failing cells)')
log('VERDICT daily :', verdict_d['rule'], 'PASS' if verdict_d['pass'] else 'FAIL',
    f'({len(verdict_d["failing"])} failing cells)')

# review fix (Claude): the pre-registration chooses ONE rule PER FAMILY; the across-family "chosen" above is only
# informative (it compares d0-only pop rules with rules pooled over d0..d6). Every family's chosen rule gets the
# adoption verdict; pop rules learned locally are judged in the neighbour case (cal-nb).
FAMILY_H = {'Hs': hs_best, 'Ha': ha_best, 'Has': has_best, 'Hp(raw)': hp_best['raw'],
            'Hp(cal-nb)': hp_best['cal-nb'], 'Hc(cal-nb)': hc_best['cal-nb']}
FAMILY_D = {'DN': DN_best, 'DS': DS_best, 'DD': DD_best, 'DH': DH_best, 'DP(raw)': DP_best['raw'],
            'DP(cal-nb)': DP_best['cal-nb']}
FAM_VERDICT = {'hourly': {}, 'daily': {}}
FAM_TEST = {'hourly': {}, 'daily': {}}
for name, rule in FAMILY_H.items():
    res = eval_h_rule(rule)
    Ls = [0] if rule['family'] in ('Hp', 'Hc') else LEADS
    FAM_TEST['hourly'][name] = res
    FAM_VERDICT['hourly'][name] = {'rule': label_h(rule), 'leads': Ls, **verdict_from(res, Ls)}
for name, rule in FAMILY_D.items():
    res = eval_d_rule(rule)
    Ls = [0] if rule['family'] == 'DP' else LEADS
    FAM_TEST['daily'][name] = res
    FAM_VERDICT['daily'][name] = {'rule': label_d(rule), 'leads': Ls, **verdict_from(res, Ls)}
for kind in ('hourly', 'daily'):
    for name, v in FAM_VERDICT[kind].items():
        log(f'FAMILY VERDICT {kind:6s} {name:11s} {v["rule"]:32s} leads {v["leads"]} '
            f'{"PASS" if v["pass"] else "FAIL"}')
        for f in v['failing']:
            log('     fail', f)

# review addition (Claude): pre-registered diagnostics that were not computed yet, and head-to-head comparisons
# between the families' chosen rules on the same stations (diagnostic only; the verdicts above decide).
DIAG = {'hourlyNodz': {}, 'dailyDefinitions': {}, 'headToHead': {}}
for name in ('Hs', 'Has', 'Hp(raw)', 'Hp(cal-nb)', 'Hc(cal-nb)'):
    rule = FAMILY_H[name]
    Ls = [0] if rule['family'] in ('Hp', 'Hc') else LEADS
    cols = HASN if rule.get('pop') == 'cal-nb' else SCORE
    DIAG['hourlyNodz'][name] = {f'd{L}': eval_rule(hfc(rule, L), Y['nodz'], TEST_H, cols, day, h0_by_lead[L])
                                for L in Ls}
for name in ('DN', 'DS', 'DD', 'DH', 'DP(raw)', 'DP(cal-nb)'):
    rule = FAMILY_D[name]
    Ls = [0] if rule['family'] == 'DP' else LEADS
    cols = HASN if rule.get('pop') == 'cal-nb' else SCORE
    DIAG['dailyDefinitions'][name] = {f'd{L}': {v: eval_rule(dfc(rule, L), DTRUTH[v], TEST_D, cols, DDAY, dfc(D0, L))
                                                for v in ('one', 'three', 'nodz2')} for L in Ls}
DIAG['headToHead']['Hp(cal-nb) vs Hs, d0'] = {v: eval_rule(hfc(hp_best['cal-nb'], 0), Y[v], TEST_H, HASN, day,
                                                           hfc(hs_best, 0)) for v in ('wet', 'inst', 'notrace')}
DIAG['headToHead']['Hp(cal-nb) vs Hc(cal-nb), d0'] = {v: eval_rule(hfc(hp_best['cal-nb'], 0), Y[v], TEST_H, HASN, day,
                                                                   hfc(hc_best['cal-nb'], 0)) for v in ('wet', 'inst', 'notrace')}
DIAG['headToHead']['DP(cal-nb) vs DS, d0'] = {v: eval_rule(dfc(DP_best['cal-nb'], 0), DTRUTH[v], TEST_D, HASN, DDAY,
                                                           dfc(DS_best, 0)) for v in ('wet', 'notrace', 'inst')}
DIAG['headToHead']['DH vs DS'] = {f'd{L}': {v: eval_rule(dfc(DH_best, L), DTRUTH[v], TEST_D, SCORE, DDAY, dfc(DS_best, L))
                                            for v in ('wet', 'notrace', 'inst')} for L in LEADS}
# the hourly pop rule without a learning airport: raw pop >= the raw tau (fallback in the product)
DIAG['headToHead']['Hp(raw) vs Hs, d0'] = {v: eval_rule(hfc(hp_best['raw'], 0), Y[v], TEST_H, SCORE, day,
                                                        hfc(hs_best, 0)) for v in ('wet', 'inst', 'notrace')}
DIAG['headToHead']['Hc(cal-nb) vs Hs, d0'] = {v: eval_rule(hfc(hc_best['cal-nb'], 0), Y[v], TEST_H, HASN, day,
                                                           hfc(hs_best, 0)) for v in ('wet', 'inst', 'notrace')}
# the user's example (5 days of drizzle near Macau): airports within 150 km of Macau (22.17 N, 113.55 E), any role;
# shown wet days today / with the DS rule vs observed, test half, d0..d6
MAC = [j for j in range(S) if math.hypot(lat[j] - 22.17, (lon[j] - 113.55) * math.cos(math.radians(22.17))) * 111.2 <= 150]
DIAG['macau'] = {'stations': [SID[j] for j in MAC], 'byLead': {}}
for L in LEADS:
    a = dfc(D0, L)[:, MAC]; b = dfc(DS_best, L)[:, MAC]; y = DTRUTH['wet'][:, MAC]
    ok = np.isfinite(a) & np.isfinite(b) & np.isfinite(y) & TEST_D[:, None]
    DIAG['macau']['byLead'][f'd{L}'] = {'days': int(ok.sum()), 'obs': round(float(y[ok].mean()), 3),
                                        'today': round(float(a[ok].mean()), 3), 'DS': round(float(b[ok].mean()), 3)}
log('macau check:', DIAG['macau'])
log('diagnostics (nodz, day definitions, head-to-head) done')

# ================================================================ truth composition
comp = {}
for g, cc in grp_cols(SCORE).items():
    w = Y['wet'][:, cc]
    den = int(np.nansum(w >= .5))
    comp[g] = {'wetHours': den,
               'dz': round(float(np.nansum(Y['dz'][:, cc] >= .5) / max(den, 1)), 4),
               'trace': round(float(np.nansum(Y['tr'][:, cc] >= .5) / max(den, 1)), 4),
               'reOnly': round(float(np.nansum(Y['re'][:, cc] >= .5) / max(den, 1)), 4),
               'lightOnly': round(float(np.nansum(Y['lt'][:, cc] >= .5) / max(den, 1)), 4)}
daily_all = {}
for g, cc in grp_cols(SCORE).items():
    m = DTRUTH['wet'][:, cc] >= .5
    den = int(m.sum())
    a = int(np.nansum(DTRUTH['alldztr'][:, cc][m] >= .5))
    daily_all[g] = {'wetDays': den, 'allDzOrTrace': round(a / max(den, 1), 4)}
log('truth composition hourly:', {g: (v['dz'], v['trace'], v['reOnly'], v['lightOnly']) for g, v in comp.items()})

# ================================================================ diagnostics: category shown (bt4 weather codes)
CATS = {'clear': (0, False), 'few': (1, False), 'partly': (2, False), 'overcast': (3, False),
        'fog': (4, False), 'haze': (4, False), 'dust': (5, False), 'drizzle': (6, True), 'shower': (7, True),
        'lightRain': (7, True), 'rain': (8, True), 'heavyRain': (9, True), 'storm': (10, True),
        'thunder': (10, True), 'freezing': (9, True), 'sleet': (9, True), 'lightSnow': (8, True),
        'snow': (9, True), 'heavySnow': (10, True), 'blizzard': (11, True)}


def from_wmo(code):
    c = int(code) if np.isfinite(code) else None
    if c is None:
        return None
    if c == 0: return 'clear'
    if c == 1: return 'few'
    if c == 2: return 'partly'
    if c == 3: return 'overcast'
    if c in (45, 48): return 'fog'
    if 51 <= c <= 55: return 'drizzle'
    if c in (56, 57, 66, 67): return 'freezing'
    if c == 61: return 'lightRain'
    if c == 63: return 'rain'
    if c == 65: return 'heavyRain'
    if c in (71, 77, 85): return 'lightSnow'
    if c == 73: return 'snow'
    if c in (75, 86): return 'heavySnow'
    if c in (80, 81): return 'shower'
    if c == 82: return 'storm'
    if c >= 95: return 'thunder'
    return 'overcast'


def fuse_category(items):
    """src/core/fusion/fuse.js fuseCategory (equal weights, ties to the more severe)."""
    xs = [(c, w) for c, w in items if c in CATS and w > 0]
    if not xs:
        return None
    W = sum(w for _, w in xs)
    pw = sum(w for c, w in xs if CATS[c][1])
    pool = [x for x in xs if CATS[x[0]][1]] if pw / W >= 0.4 else [x for x in xs if not CATS[x[0]][1]]
    score = {}
    for c, w in pool:
        score[c] = score.get(c, 0.0) + w
    return max(score, key=lambda c: (score[c], CATS[c][0]))


# weather codes on the bt3 station set
WC = np.full((T, S, M), np.nan)
for j, sid in enumerate(SID):
    st4 = D4['stations'].get(sid)
    if not st4:
        continue
    per = (st4.get('d0') or {}).get('weather_code') or {}
    for m, name in enumerate(FAM):
        if name in per and per[name] is not None:
            WC[:, j, m] = np.array([np.nan if v is None else v for v in per[name]], float)
WC_OK = np.isfinite(WC).any(-1)


def hourly_card_cat(h, j):
    return fuse_category([(from_wmo(WC[h, j, m]), 1.0) for m in range(M) if np.isfinite(WC[h, j, m])])


SKY_RANK = {'clear': 0, 'few': 1, 'partly': 2, 'overcast': 3, 'fog': 3, 'haze': 3, 'dust': 3}
SKY_OF = ['clear', 'few', 'partly', 'overcast']


def daily_source_cat(codes):
    """codes.js dailyCat precipitation branch + daytime median sky; None if < 9 daytime values."""
    cs = [from_wmo(c) for c in codes if np.isfinite(c)]
    precip = [c for c in cs if c in CATS and CATS[c][1]]
    if precip:
        return max(precip, key=lambda c: CATS[c][0])
    day = [c for c in codes[8:19] if np.isfinite(c) and from_wmo(c) in SKY_RANK]
    if len(day) < 9:
        return None
    lv = sorted(SKY_RANK[from_wmo(c)] for c in day)
    return SKY_OF[lv[(len(lv) - 1) // 2]]


def daily_card_cat(k, j):
    items = []
    for m in range(M):
        codes = WC[IDX[k, j], j, m]
        if np.isfinite(codes).sum() < 20:
            continue
        c = daily_source_cat(codes)
        if c:
            items.append((c, 1.0))
    return fuse_category(items)


def cat_diag_h(rule):
    fc = hfc(rule, 0)
    n = 0; shown = {}; obs = {'dry': 0, 'dz': 0, 'other': 0}; shown_wet = 0
    for j in SCORE:
        for h in np.nonzero(TEST_H & (fc[:, j] >= .5) & np.isfinite(Y['ty'][:, j]))[0]:
            n += 1
            ty = int(Y['ty'][h, j])
            obs['dry' if ty == 0 else ('dz' if ty == 1 else 'other')] += 1
            c = hourly_card_cat(h, j)
            if c is None:
                shown['noCode'] = shown.get('noCode', 0) + 1
            elif CATS[c][1]:
                shown[c] = shown.get(c, 0) + 1; shown_wet += 1
            else:
                shown['dry'] = shown.get('dry', 0) + 1
    return {'n': n, 'shownWetShare': round(shown_wet / max(n, 1), 3), 'shown': shown,
            'observed': {k: round(v / max(n, 1), 3) for k, v in obs.items()}}


def cat_diag_d(rule):
    fc = dfc(rule, 0)
    n = 0; shown = {}; obs = {'dry': 0, 'dz': 0, 'other': 0}; shown_wet = 0
    for k, dd in enumerate(DAYS_OK):
        if not TEST_D[k]:
            continue
        for j in SCORE:
            if not np.isfinite(DTRUTH['wet'][k, j]) or fc[k, j] < .5:
                continue
            n += 1
            cl = DCLASS[k, j]
            obs['dry' if cl == 0 else ('dz' if cl == 1 else 'other')] += 1
            c = daily_card_cat(k, j)
            if c is None:
                shown['noCode'] = shown.get('noCode', 0) + 1
            elif CATS[c][1]:
                shown[c] = shown.get(c, 0) + 1; shown_wet += 1
            else:
                shown['dry'] = shown.get('dry', 0) + 1
    return {'n': n, 'shownWetShare': round(shown_wet / max(n, 1), 3), 'shown': shown,
            'observed': {k: round(v / max(n, 1), 3) for k, v in obs.items()}}


# ================================================================ diagnostics: hourly/daily consistency d0
def consistency(hrule, drule, cols=None):
    """review fix (Claude): as pre-registered, on what the CARD shows (not on the truth): days whose icon is wet but
    none of the day's hours is shown wet, and days whose icon is dry but >= 1 daytime hour (08-18) is shown wet.
    Also the number of shown-wet hours per shown-wet day. d0, test days."""
    hf = hfc(hrule, 0); df = dfc(drule, 0)
    cols = SCORE if cols is None else cols
    out = {'days': 0, 'shownWetDays': 0, 'wetDayNoWetHour': 0, 'shownDryDays': 0, 'dryDayDaytimeWetHour': 0,
           'wetHoursPerWetDay': 0.0}
    for k, dd in enumerate(DAYS_OK):
        if not TEST_D[k]:
            continue
        for j in cols:
            if not np.isfinite(DTRUTH['wet'][k, j]) or not np.isfinite(df[k, j]):
                continue
            hh = IDX[k, j]
            hw = (hf[hh, j] >= .5) & np.isfinite(hf[hh, j])
            out['days'] += 1
            if df[k, j] >= .5:
                out['shownWetDays'] += 1
                out['wetHoursPerWetDay'] += float(hw.sum())
                if not hw.any():
                    out['wetDayNoWetHour'] += 1
            else:
                out['shownDryDays'] += 1
                if hw[8:19].any():
                    out['dryDayDaytimeWetHour'] += 1
    out['wetHoursPerWetDay'] = round(out['wetHoursPerWetDay'] / max(out['shownWetDays'], 1), 2)
    out['wetDayNoWetHourShare'] = round(out['wetDayNoWetHour'] / max(out['shownWetDays'], 1), 4)
    out['dryDayDaytimeWetHourShare'] = round(out['dryDayDaytimeWetHour'] / max(out['shownDryDays'], 1), 4)
    return out


def cat_by_shown_h(rule, cols=None):
    """review addition (Claude): for each category the card shows (real d0 weather codes, fuse.js plurality among
    the sources that are wet by their code; if the rule says wet but no source code is wet, 'noWetCode'), what the
    airport observed in that hour: dry / drizzle only / other precipitation."""
    fc = hfc(rule, 0)
    cols = SCORE if cols is None else cols
    out = {}
    for j in cols:
        for h in np.nonzero(TEST_H & (fc[:, j] >= .5) & np.isfinite(Y['ty'][:, j]))[0]:
            items = [(from_wmo(WC[h, j, m]), 1.0) for m in range(M) if np.isfinite(WC[h, j, m])]
            wet = [(c, w) for c, w in items if c in CATS and CATS[c][1]]
            if not items:
                continue
            # first-seen order + max() keeps the first of equal keys, like fuse.js (stable sort, insertion order)
            seen = list(dict.fromkeys(c for c, _ in wet))
            c = max(seen, key=lambda c: (sum(w for cc, w in wet if cc == c), CATS[c][0])) if wet else 'noWetCode'
            ty = int(Y['ty'][h, j])
            for key in (c, f'{c}|{cont[j]}'):        # overall and per continent
                o = out.setdefault(key, {'n': 0, 'dry': 0, 'dz': 0, 'other': 0})
                o['n'] += 1
                o['dry' if ty == 0 else ('dz' if ty == 1 else 'other')] += 1
    return out


# ================================================================ per-station Oceania
oc = [i for i in SCORE if cont[i] == 'OC']
per_oc = {'stations': [], 'hourlyChosen': {}, 'dailyChosen': {}}
for i in oc:
    per_oc['stations'].append({'sid': SID[i], 'lat': lat[i], 'lon': lon[i], 'cont': cont[i]})
    per_oc['hourlyChosen'][SID[i]] = {}
    for L in ([0] if chosen_h['family'] in ('Hp', 'Hc') else LEADS):
        per_oc['hourlyChosen'][SID[i]][f'd{L}'] = station_scores(hfc(chosen_h, L), Y['wet'], TEST_H, i)
    per_oc['dailyChosen'][SID[i]] = {}
    for L in ([0] if chosen_d['family'] == 'DP' else LEADS):
        per_oc['dailyChosen'][SID[i]][f'd{L}'] = station_scores(dfc(chosen_d, L), DTRUTH['wet'], TEST_D, i)

# ================================================================ CHECKS
checks = {}
# 1. truth agreement
bad = 0; ncmp = 0
for j, sid in enumerate(SID):
    stored = D['stations'][sid].get('obs') or {}
    for h in range(T):
        b = stored.get(str(h))
        if b is None:
            if np.isfinite(TR['stations'][sid]['wet'][h]) and TR['stations'][sid]['wet'][h] >= 0:
                bad += 1
            continue
        ncmp += 1
        if any(int(TR['stations'][sid][k][h]) != int(b[k]) for k in ('wet', 'inst', 'notrace')):
            bad += 1
checks['truthAgreement'] = {'compared': ncmp, 'mismatches': bad, 'pass': bad == 0}

# 2. H0 d0 test wet, all scored
a = H_TEST['H0']['d0']['wet']['ALL']
ref2 = {'pod': 0.74, 'far': 0.66, 'bias': 2.18, 'ets': 0.254}
checks['H0'] = {'d0': a, 'reference': ref2,
                'maxAbsDiff': round(max(abs(a[k] - ref2[k]) for k in ref2), 4),
                'pass': all(abs(a[k] - ref2[k]) <= 0.01 for k in ref2)}

# 3. Hp cal-self tau 0.30 and cal-nb tau 0.30 vs H0
r30 = {'family': 'Hp', 'pop': 'cal-self', 'tau': 0.30}
self30 = eval_rule(hfc(r30, 0), Y['wet'], TEST_H, SCORE, day)
nb30 = eval_rule(hfc({'family': 'Hp', 'pop': 'cal-nb', 'tau': 0.30}, 0), Y['wet'], TEST_H,
                 HASN, day, base=h0_d0)
checks['Hp'] = {'calSelfTau030': self30['ALL'],
                'calNbTau030': {k: nb30['ALL'][k] for k in ('n', 'etsDiff', 'etsLo', 'etsHi', 'pcDiff')},
                'calNbTau030OC': {k: nb30['OC'][k] for k in ('n', 'etsDiff', 'etsLo', 'etsHi')} if 'OC' in nb30 else None,
                'reference': {'self': {'pod': 0.55, 'far': 0.46, 'bias': 1.01, 'ets': 0.336},
                              'nbEtsDiff': 0.032, 'nbLo': 0.021, 'nbHi': 0.043, 'ocEtsDiff': -0.054}}

# 4. D0 d0 test shown/observed wet days
d0m = eval_rule(dfc(D0, 0), DTRUTH['wet'], TEST_D, SCORE, DDAY)['ALL']
checks['D0'] = {'d0': d0m, 'reference': {'shown': 0.55, 'obs': 0.29}}

log('CHECKS')
log(f'  1. truth wet/inst/notrace vs bt3-data: {ncmp} hours compared, {bad} mismatches '
    f'-> {"PASS" if bad == 0 else "FAIL"}')
log(f'  2. H0 d0 test wet all scored: POD {a["pod"]:.3f} FAR {a["far"]:.3f} bias {a["bias"]:.2f} ETS {a["ets"]:.4f} '
    f'(bt3 0.74 / 0.66 / 2.18 / 0.254; max |diff| {checks["H0"]["maxAbsDiff"]:.3f}) '
    f'-> {"PASS" if checks["H0"]["pass"] else "FAIL"}')
log(f'  3. Hp cal-self tau .30: POD {self30["ALL"]["pod"]:.3f} FAR {self30["ALL"]["far"]:.3f} '
    f'bias {self30["ALL"]["bias"]:.2f} ETS {self30["ALL"]["ets"]:.4f} (bt3 0.55 / 0.46 / 1.01 / 0.336)')
log(f'     cal-nb tau .30: ETS - H0 {nb30["ALL"]["etsDiff"]:+.4f} [{nb30["ALL"]["etsLo"]:+.4f}, '
    f'{nb30["ALL"]["etsHi"]:+.4f}] overall; Oceania {nb30.get("OC", {}).get("etsDiff", float("nan")):+.4f} '
    f'[{nb30.get("OC", {}).get("etsLo", float("nan")):+.4f}, {nb30.get("OC", {}).get("etsHi", float("nan")):+.4f}] '
    f'(bt3 +0.032 [+0.021, +0.043], Oceania -0.054)')
log(f'  4. D0 d0 test: shown wet days {d0m["shown"]:.1%}, observed {d0m["obs"]:.1%}, n {d0m["n"]} '
    f'(bt4 55% / 29%)')
log('CHECKS END')

# ================================================================ assemble output
R = {
    'start': D['start'], 'days': DAYS, 'models': FAM, 'leads': LEADS,
    'stations': {SID[i]: {'cont': cont[i], 'role': role[i], 'lat': float(lat[i]), 'lon': float(lon[i]),
                          'elev': float(elev[i])} for i in range(S)},
    'excludedNoPrecip': NOPRECIP,
    'scoredStations': [SID[i] for i in SCORE],
    'neighbourStations': [SID[i] for i in HASN],
    'truthComposition': {'hourly': comp, 'daily': daily_all},
    'selection': {'hourly': hourly_sel, 'daily': daily_sel},
    'chosen': {'hourly': chosen_h, 'daily': chosen_d,
               'has': has_best, 'hp': hp_best, 'hc': hc_best,
               'dailyBest': {'DN': DN_best, 'DS': DS_best, 'DD': DD_best, 'DH': DH_best, 'DP': DP_best}},
    'test': {'hourly': {k: H_TEST[k] for k in H_RULES},
             'daily': {k: D_TEST[k] for k in D_RULES},
             'verdictHourly': HV, 'verdictDaily': DV},
    'verdict': {'hourly': verdict_h, 'daily': verdict_d},
    'diagnostics': {
        'categoryHourly': {'H0': cat_diag_h(H0), 'chosen': cat_diag_h(chosen_h),
                           'recommended': cat_diag_h(verdict_h_rule)},
        'categoryDaily': {'D0': cat_diag_d(D0), 'chosen': cat_diag_d(chosen_d),
                          'recommended': cat_diag_d(verdict_d_rule)},
        'consistencyH0D0': consistency(H0, D0),
        'consistencyChosen': consistency(chosen_h, chosen_d),
        'consistencyPairs': {f'{hn}+{dn}': consistency(FAMILY_H[hn], FAMILY_D[dn],
                                                       HASN if 'cal-nb' in hn + dn else None)
                             for hn in ('Has', 'Hp(cal-nb)') for dn in ('DN', 'DS', 'DD', 'DH', 'DP(cal-nb)')},
        'consistencyH0D0nb': consistency(H0, D0, HASN),
        'categoryByShownHourly': {'H0': cat_by_shown_h(H0), 'Has': cat_by_shown_h(has_best),
                                  'Hp(cal-nb)': cat_by_shown_h(hp_best['cal-nb'], HASN)},
    },
    'familyVerdicts': FAM_VERDICT,
    'reviewDiagnostics': DIAG,
    'familyTests': FAM_TEST,
    'perStationOceania': per_oc,
    'checks': checks,
}

# readable tables
for tag, res, rules in (('HOURLY', H_TEST, H_RULES), ('DAILY', D_TEST, D_RULES)):
    log(f'--- test table {tag} (main truth, ALL) ---')
    for name in rules:
        for L in sorted(res[name]):
            r = res[name][L]['wet']['ALL']
            extra = (f'  ETS diff {r.get("etsDiff", float("nan")):+.4f} '
                     f'[{r.get("etsLo", float("nan")):+.4f}, {r.get("etsHi", float("nan")):+.4f}]'
                     if 'etsDiff' in r else '')
            log(f'  {name:16s} {L} n {r["n"]:5d} obs {r["obs"]:.3f} shown {r["shown"]:.3f} '
                f'bias {r["bias"]:.2f} POD {r["pod"]:.3f} FAR {r["far"]:.3f} PC {r["pc"]:.3f} '
                f'ETS {r["ets"]:.3f}{extra}')
log(f'--- verdict hourly {verdict_h["rule"]}: {"PASS" if verdict_h["pass"] else "FAIL"} ---')
for f in verdict_h['failing']:
    log('   fail', f)
log(f'--- verdict daily {verdict_d["rule"]}: {"PASS" if verdict_d["pass"] else "FAIL"} ---')
for f in verdict_d['failing']:
    log('   fail', f)
log('truth composition:', json.dumps(comp, sort_keys=True))
log('category hourly H0:', json.dumps(R['diagnostics']['categoryHourly']['H0'], sort_keys=True))
log('category hourly recommended:', json.dumps(R['diagnostics']['categoryHourly']['recommended'], sort_keys=True))
log('category daily D0:', json.dumps(R['diagnostics']['categoryDaily']['D0'], sort_keys=True))
log('category daily recommended:', json.dumps(R['diagnostics']['categoryDaily']['recommended'], sort_keys=True))
log('consistency H0/D0:', json.dumps(R['diagnostics']['consistencyH0D0'], sort_keys=True))
log('consistency chosen:', json.dumps(R['diagnostics']['consistencyChosen'], sort_keys=True))
log('consistency H0/D0 (cal-nb stations):', json.dumps(R['diagnostics']['consistencyH0D0nb'], sort_keys=True))
for k, v in R['diagnostics']['consistencyPairs'].items():
    log(f'consistency {k}:', json.dumps(v, sort_keys=True))
for k, v in R['diagnostics']['categoryByShownHourly'].items():
    log(f'category by shown, hourly {k}:', json.dumps(v, sort_keys=True))
log('daily truth composition:', json.dumps(daily_all, sort_keys=True))
log('Oceania per station:')
for sid, v in per_oc['hourlyChosen'].items():
    log('  hourly', sid, v)
for sid, v in per_oc['dailyChosen'].items():
    log('  daily ', sid, v)

with open(OUT, 'w', encoding='utf-8') as f:
    json.dump(R, f, ensure_ascii=False, indent=1, default=lambda o: o.item() if hasattr(o, 'item') else str(o))
log('wrote', OUT)
