#!/usr/bin/env python3
"""Backtest #3, step 2: can local learning improve the PRECIPITATION forecast? (docs/backtest-3.md)

Input: debug/bt3-data.json.gz (tools/backtest3/fetch.py). Output: debug/backtest3.json and a text summary.

Two forecast tracks, because Open-Meteo keeps past precipitation PROBABILITIES only for "day 0":
  * track P (true pop, d0 only): precipitation_probability of the models that publish one (found from the data:
    ECMWF, GFS, ICON, UKMO, GEM). This is what the product's hourly pop is made of today.
  * track A (amounts, d0..d6): every model's hourly amount, turned into 100 % / 0 % at >= 0.1 mm ("fraction of models
    wet"), issued 0..6 days ahead. Used for lead times and for the sources that only give amounts.

Methods (pre-registered):
  equal     plain mean of the sources (track P: the five ensembles; track A: the product's 7 models, no GRAPES)
  product   track P only: the product's fuseNumber (median/MAD outlier rule, tolerance 40 points), equal weights
  (a) cal   every source recalibrated locally, then the plain mean. Calibrators: "binned" = decaying mean of
            (forecast - outcome) per probability bin (pop: {0}, (0,10], (10,20] .. (90,100]; amounts: <0.1, 0.1-0.2,
            0.2-0.5, 0.5-1, 1-2, 2-5, >=5 mm), optionally per local 6-hour segment, subtracted with shrink n/(n+n0)
            (exactly bias.js with a probability bin in the key); "logistic" = p' = sigmoid(a + b logit p) refitted
            daily on decaying-weighted history with a ridge pull of strength n0 towards a = 0, b = 1.
  (b) skill weights from the local Brier score of each source (decaying), w = 1/BS, shrunk halfway to equal
  (c) both  (a) then (b) with the Brier score of the calibrated sources
  (d) mcal  one binned calibration of the equal-weight mean per station (instead of one per source)
Memory is a time decay: every hour all cells of a station are multiplied by (1 - alpha), alpha = 1/(memory days x 24),
a sample adds alpha; n = (decayed weight)/alpha. No peeking: a forecast issued N days ahead only uses outcomes valid
at least (N+1) x 24 h earlier.
Parameters are chosen on the first half (days 15-44 scored, learning from day 0) and reported on the second half
(days 45-89). Confidence intervals: whole calendar days resampled 2000 times (all stations together).
Scores: Brier score (BS), Brier skill vs the station's sample climatology of the test half, reliability table, and
for the wet/dry call: POD (hit rate), FAR (false alarm ratio), POFD (false alarm rate), frequency bias, ETS.
Scored stations: anchors + neighbours of backtest #2 (the two dense clusters only enter the transfer pairs).
"""
import gzip, json, math, os, sys, time
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
D = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt3-data.json.gz'), 'rt', encoding='utf-8'))
OUT = os.path.join(ROOT, 'debug', 'backtest3.json')
MODELS, LEADS = D['models'], D['leads']
M = len(MODELS)
T = D['days'] * 24
HALF = T // 2
WARM = 15 * 24
# a station that never reports precipitation in 90 days cannot be told apart from one without a precipitation sensor
# (found: two South African and one Canadian AUTO station with no weather groups at all, one Florida AWOS that reports
# thunder but never rain); such stations are left out everywhere
NOPRECIP = sorted(s for s, v in D['stations'].items() if not any(o['wet'] for o in v['obs'].values()))
SID = sorted(s for s in D['stations'] if s not in NOPRECIP)
ST = [D['stations'][s] for s in SID]
S = len(SID)
lat = np.array([s['lat'] for s in ST]); lon = np.array([s['lon'] for s in ST]); elev = np.array([s['elev'] for s in ST])
cont = [s['cont'] for s in ST]; role = [s['role'] for s in ST]
SCORE = [i for i in range(S) if role[i] in ('anchor', 'neighbour')]
CONTS = ['AF', 'AS', 'EU', 'NA', 'SA', 'OC']
hours = np.arange(T); day = hours // 24
seg4 = (((hours[:, None] % 24) + lon[None, :] / 15.0) % 24 // 6).astype(int)
seg1 = np.zeros((T, S), int)
TEST = hours >= HALF
SEL = (hours >= WARM) & (hours < HALF)
t0 = time.time()
log = lambda *a: print(f'[{time.time() - t0:6.0f}s]', *a, flush=True)


def hav(i, j):
    r = math.radians
    x = (math.sin(r(lat[j] - lat[i]) / 2) ** 2 + math.cos(r(lat[i])) * math.cos(r(lat[j])) * math.sin(r(lon[j] - lon[i]) / 2) ** 2)
    return 2 * 6371 * math.asin(math.sqrt(min(1, x)))


DIST = np.array([[hav(i, j) for j in range(S)] for i in range(S)])

# ---------------------------------------------------------------- arrays
Y = {v: np.full((T, S), np.nan) for v in ('wet', 'inst', 'notrace')}
for j, s in enumerate(ST):
    for h, o in s['obs'].items():
        for v in Y:
            Y[v][int(h), j] = o[v]
AMT = {}
for L in LEADS:
    a = np.full((T, S, M), np.nan)
    for j, s in enumerate(ST):
        per = (s['fc'].get('p') or {}).get(str(L)) or {}
        for m, name in enumerate(MODELS):
            if name in per:
                a[:, j, m] = np.array([np.nan if v is None else v for v in per[name]], float)
    AMT[L] = a
POPALL = np.full((T, S, M), np.nan)
for j, s in enumerate(ST):
    per = (s['fc'].get('pop') or {}).get('0') or {}
    for m, name in enumerate(MODELS):
        if name in per:
            POPALL[:, j, m] = np.array([np.nan if v is None else v / 100.0 for v in per[name]], float)

R = {'excludedNoPrecipReports': NOPRECIP, 'stations': {SID[i]: {'cont': cont[i], 'role': role[i], 'lat': lat[i], 'lon': lon[i], 'elev': elev[i]} for i in range(S)}}

# which models publish a probability: decided from the data, not assumed
q1 = {'popAvailability': {}, 'amountAvailability': {}, 'popDistinctValues': {}}
for m, name in enumerate(MODELS):
    q1['popAvailability'][name] = round(float(np.isfinite(POPALL[:, :, m]).mean()), 3)
    q1['popDistinctValues'][name] = int(len(np.unique(POPALL[:, :, m][np.isfinite(POPALL[:, :, m])])))
    q1['amountAvailability'][name] = {f'd{L}': round(float(np.isfinite(AMT[L][:, :, m]).mean()), 3) for L in LEADS}
POPM = [m for m in range(M) if q1['popAvailability'][MODELS[m]] > 0.5]
PROD = [m for m in range(M) if MODELS[m] != 'cma_grapes_global']
AMTONLY = [m for m in PROD if m not in POPM]
CMA = MODELS.index('cma_grapes_global')
log('pop from:', [MODELS[m] for m in POPM], '| amounts only:', [MODELS[m] for m in AMTONLY + [CMA]])
q1['popModels'] = [MODELS[m] for m in POPM]
q1['amountOnlyModels'] = [MODELS[m] for m in AMTONLY]
POP = POPALL[:, :, POPM]
# "weather code is a precipitation code" == amount >= 0.1 mm for every model except ICON (about 0.2 mm); checked on a
# 20-day sample, docs/backtest-3.md section 1
CODE_THR = np.array([0.2 if MODELS[m] == 'icon_seamless' else 0.1 for m in range(M)])
BIN = {L: np.where(np.isfinite(AMT[L]), (AMT[L] >= 0.1 - 1e-9).astype(float), np.nan) for L in LEADS}
CODEWET = {L: np.where(np.isfinite(AMT[L]), (AMT[L] >= CODE_THR - 1e-9).astype(float), np.nan) for L in LEADS}

POP_EDGES = np.array([0.0005] + [k / 10 for k in range(1, 10)])
AMT_EDGES = np.array([0.1, 0.2, 0.5, 1.0, 2.0, 5.0])


def bins_of(V, edges):
    b = np.digitize(np.where(np.isfinite(V), V, 0.0), edges)
    return b, len(edges) + 1


def delay(L):
    return (L + 1) * 24


# ---------------------------------------------------------------- learners
def table_learn(E, cell, ncell, alpha, dly, readers, start=0):
    """Time-decayed mean of E per (station, source, cell). E (T,S,K) with NaN = no sample, cell (T,S,K) ints.
    readers: [(tgt, src)] index arrays. For each reader returns (bias, n) arrays (T, len(tgt), K): the value learned at
    src from samples valid <= t - dly, looked up in the target's own cell at t (its forecast's bin and segment)."""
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
                cc = cell[tt][tg]                                # (n, K)
                de = den[sr[:, None], ki, cc]
                Bo[tt] = np.where(de > 0, num[sr[:, None], ki, cc] / np.where(de > 0, de, 1), 0.0)
                No[tt] = de / alpha
    return outs


SELF = (np.arange(S), np.arange(S))


def shrunk(Bn, n0):
    B, N = Bn
    return B * (N / (N + n0) if n0 > 0 else (N > 0).astype(float))


def calib_binned(P, V, edges, Yt, mem, dly, segs, readers=(SELF,), start=0):
    """bias.js-style table per probability bin (and segment). Returns [(bias, n)] per reader."""
    b, nb = bins_of(V, edges)
    nseg = int(segs.max()) + 1
    cell = b * nseg + segs[:, :, None]
    E = P - Yt[:, :, None]
    if start:
        E = E.copy(); E[:start] = np.nan
    return table_learn(E, cell, nb * nseg, 1.0 / (mem * 24), dly, list(readers), start)


def apply_cal(P, C, k=1.0):
    return np.clip(P - k * C, 0.0, 1.0)


def logistic_calib(P, Yt, mem, n0, dly, readers=(SELF,), start=0):
    """p' = sigmoid(a + b·logit p), (a, b) per station × source, refitted every day on decaying-weighted history,
    ridge pull n0 towards (0, 1). Returns calibrated P per reader."""
    alpha = 1.0 / (mem * 24)
    x = np.log(np.clip(P, 0.01, 0.99) / (1 - np.clip(P, 0.01, 0.99)))
    ok = np.isfinite(P) & np.isfinite(Yt)[:, :, None]
    ok[:start] = False
    y = np.where(np.isfinite(Yt), Yt, 0.0)[:, :, None]
    T_, S_, K_ = P.shape
    a = np.zeros((S_, K_)); bb = np.ones((S_, K_)); fitted = np.zeros((S_, K_), bool)
    outs = [np.where(np.isfinite(P[:, tg]), P[:, tg], np.nan).copy() for tg, _ in readers]
    win = int(5 / alpha)
    lam = max(n0, 1e-3)
    for d in range(T_ // 24):
        cut = d * 24 - dly
        if cut >= start:
            lo = max(start, cut + 1 - win)
            xs = x[lo:cut + 1]; ys = y[lo:cut + 1]
            ws = ((1 - alpha) ** (cut - np.arange(lo, cut + 1)))[:, None, None] * ok[lo:cut + 1]
            xs = np.where(ok[lo:cut + 1], xs, 0.0)
            have = ws.sum(0) > 0
            for _ in range(6):
                p = 1 / (1 + np.exp(-(a + bb * xs)))
                r = ws * (p - ys); v = ws * p * (1 - p)
                ga = r.sum(0) + lam * a; gb = (r * xs).sum(0) + lam * (bb - 1)
                haa = v.sum(0) + lam; hab = (v * xs).sum(0); hbb = (v * xs * xs).sum(0) + lam
                det = haa * hbb - hab * hab
                okd = have & (det > 1e-12)
                da = np.where(okd, (hbb * ga - hab * gb) / np.where(okd, det, 1), 0)
                db = np.where(okd, (haa * gb - hab * ga) / np.where(okd, det, 1), 0)
                a = np.clip(a - da, -20, 20); bb = np.clip(bb - db, -5, 20)
            fitted |= have
        rows = slice(d * 24, (d + 1) * 24)
        for (tg, sr), o in zip(readers, outs):
            pc = 1 / (1 + np.exp(-(a[sr][None] + bb[sr][None] * x[rows][:, tg])))
            o[rows] = np.where(fitted[sr][None] & np.isfinite(P[rows][:, tg]), pc, P[rows][:, tg])
    return outs


def brier_state(P, Yt, mem, dly, readers=(SELF,), start=0):
    """Decaying (delayed) Brier score per station × source. Returns [(BS, n)] per reader."""
    E = (P - Yt[:, :, None]) ** 2
    if start:
        E = E.copy(); E[:start] = np.nan
    cell = np.zeros(P.shape, int)
    return table_learn(E, cell, 1, 1.0 / (mem * 24), dly, list(readers), start)


def mean_k(X, need=3):
    n = np.isfinite(X).sum(-1)
    return np.where(n >= need, np.nansum(X, -1) / np.maximum(n, 1), np.nan)


def skill_mean(X, BSn, need=3, floor=0.002):
    """w = 1/BS shrunk halfway to equal weights; sources without a score yet get the equal weight."""
    BS, N = BSn
    ok = np.isfinite(X)
    n = ok.sum(-1, keepdims=True)
    inv = np.where(ok & (N > 0), 1.0 / np.maximum(BS, floor), np.nan)
    allsc = (np.isfinite(inv) | ~ok).all(-1, keepdims=True) & ok.any(-1, keepdims=True)
    tot = np.nansum(inv, -1, keepdims=True)
    w = np.where(allsc & (tot > 0), 0.5 * np.nan_to_num(inv) / np.where(tot > 0, tot, 1) + 0.5 / np.maximum(n, 1),
                 1.0 / np.maximum(n, 1))
    w = np.where(ok, w, 0.0)
    num = (np.where(ok, X, 0) * w).sum(-1); den = w.sum(-1)
    return np.where((n[..., 0] >= need) & (den > 0), num / np.where(den > 0, den, 1), np.nan)


def fuse_number(X, tol=0.40):
    """The product's rule (src/core/fusion/fuse.js fuseNumber) with equal weights."""
    ok = np.isfinite(X); n = ok.sum(-1)
    with np.errstate(all='ignore'):
        import warnings
        with warnings.catch_warnings():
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


# ---------------------------------------------------------------- scores
rng0 = np.random.default_rng(20261120)
BOOT = rng0.integers(0, 45, (2000, 45))


def grp_cols(cols):
    g = {'ALL': list(cols)}
    for c in CONTS:
        cc = [i for i in cols if cont[i] == c]
        if cc:
            g[c] = cc
    return g


def bs_mean(p, y, rows, cols):
    e = (p - y) ** 2
    e = e[rows][:, cols]
    return round(float(np.nanmean(e)), 5) if np.isfinite(e).any() else None


def boot_diff(la, lb, rows, cols):
    """Mean of la − lb (losses), day-block bootstrap, overall and per continent."""
    d = la - lb
    ok = np.isfinite(d); ok[~rows] = False
    days = np.unique(day[rows])
    idx = rng0.integers(0, len(days), (2000, len(days)))
    out = {}
    for g, cc in grp_cols(cols).items():
        sub = np.where(ok[:, cc], d[:, cc], 0.0); cnt = ok[:, cc]
        ds = np.array([sub[day == dd].sum() for dd in days]); dc = np.array([cnt[day == dd].sum() for dd in days])
        if dc.sum() == 0:
            continue
        m = ds.sum() / dc.sum(); bs = ds[idx].sum(1) / np.maximum(dc[idx].sum(1), 1)
        out[g] = {'diff': round(float(m), 5), 'lo': round(float(np.percentile(bs, 2.5)), 5),
                  'hi': round(float(np.percentile(bs, 97.5)), 5), 'n': int(dc.sum())}
    return out


def table(fcs, y, rows, cols):
    """Brier and Brier skill (vs the station's sample climatology on these rows) per continent."""
    out = {}
    for name, p in fcs.items():
        e = (p - y) ** 2
        res = {}
        for g, cc in grp_cols(cols).items():
            ok = np.isfinite(e[:, cc]) & rows[:, None]
            if not ok.any():
                continue
            yy = np.where(ok, y[:, cc], np.nan)
            ybar = np.nanmean(yy, 0)
            clim = np.nansum((yy - ybar[None, :]) ** 2)
            bs = float(np.nansum(np.where(ok, e[:, cc], np.nan)))
            res[g] = {'bs': round(bs / ok.sum(), 5), 'bss': round(1 - bs / clim, 4) if clim > 0 else None,
                      'n': int(ok.sum()), 'wet': round(float(np.nanmean(yy)), 4)}
        out[name] = res
    return out


def reliability(p, y, rows, cols):
    edges = [0, 0.05, 0.15, 0.25, 0.35, 0.45, 0.55, 0.65, 0.75, 0.85, 0.95, 1.0001]
    pp = p[rows][:, cols].ravel(); yy = y[rows][:, cols].ravel()
    ok = np.isfinite(pp) & np.isfinite(yy); pp, yy = pp[ok], yy[ok]
    out = []
    for lo, hi in zip(edges[:-1], edges[1:]):
        s = (pp >= lo) & (pp < hi)
        if s.sum():
            out.append({'bin': f'{lo:.2f}-{min(hi, 1):.2f}', 'n': int(s.sum()), 'fc': round(float(pp[s].mean()), 3),
                        'obs': round(float(yy[s].mean()), 3)})
    return out


def cat_counts(fc, y, rows, cols):
    ok = np.isfinite(fc) & np.isfinite(y); ok[~rows] = False
    f = fc >= 0.5; o = y >= 0.5
    return {'h': (ok & f & o)[:, cols], 'fa': (ok & f & ~o)[:, cols], 'm': (ok & ~f & o)[:, cols], 'cn': (ok & ~f & ~o)[:, cols]}


def cat_from(h, fa, m, cn):
    n = h + fa + m + cn
    hr = (h + fa) * (h + m) / np.maximum(n, 1)
    return {'pod': h / np.maximum(h + m, 1), 'far': fa / np.maximum(h + fa, 1), 'pofd': fa / np.maximum(fa + cn, 1),
            'bias': (h + fa) / np.maximum(h + m, 1), 'ets': (h - hr) / np.maximum(h + fa + m - hr, 1e-9)}


def cat_scores(fc, y, rows, cols, ref=None):
    """POD/FAR/POFD/bias/ETS per continent; with ref (another wet/dry forecast) also the ETS difference with a
    day-block bootstrap interval."""
    out = {}
    days = np.unique(day[rows])
    idx = rng0.integers(0, len(days), (2000, len(days)))
    for g, cc in grp_cols(cols).items():
        cA = cat_counts(fc, y, rows, cc)
        perday = lambda c: np.array([[c[k][day == dd].sum() for k in ('h', 'fa', 'm', 'cn')] for dd in days], float)
        A = perday(cA)
        s = cat_from(*A.sum(0))
        r = {k: round(float(v), 4) for k, v in s.items()}
        if ref is not None:
            Bm = perday(cat_counts(ref, y, rows, cc))
            sa = cat_from(*A[idx].sum(1).T); sb = cat_from(*Bm[idx].sum(1).T)
            dif = sa['ets'] - sb['ets']
            r['etsDiff'] = round(float(s['ets'] - cat_from(*Bm.sum(0))['ets']), 4)
            r['etsLo'] = round(float(np.percentile(dif, 2.5)), 4); r['etsHi'] = round(float(np.percentile(dif, 97.5)), 4)
        out[g] = r
    return out


def best_tau(p, y, rows, cols, taus=np.arange(0.1, 0.71, 0.05)):
    best = None
    for tau in taus:
        c = cat_counts((p >= tau).astype(float) + np.where(np.isfinite(p), 0, np.nan), y, rows, cols)
        e = cat_from(*[c[k].sum() for k in ('h', 'fa', 'm', 'cn')])['ets']
        if best is None or e > best[1]:
            best = (round(float(tau), 2), float(e))
    return best[0]


def wetcall(p, tau):
    return np.where(np.isfinite(p), (p >= tau).astype(float), np.nan)


Yw = Y['wet']
MEMS = [7, 14, 21, 30, 45, 60, 90]
N0S = [0, 3, 6, 12, 24, 48, 96]
COLD_SEL, COLD_TEST = [0, 8, 16, 24], [45, 53, 61, 69]


def pick_memory(scores):
    """scores {mem: BS on the selection half}: the shortest memory within 0.1 % of the best (backtest #2 rule)."""
    best = min(scores.values())
    return min(m for m, v in scores.items() if v <= best * 1.001)


# ================================================================ data summary and question 2 (truth)
log('truth summary')
q2 = {'perContinent': {}, 'variants': {}}
for g, cc in grp_cols(SCORE).items():
    yy = Yw[:, cc]
    q2['perContinent'][g] = {'stations': len(cc), 'hoursWithTruth': round(float(np.isfinite(yy).mean()), 3),
                             'wet': round(float(np.nanmean(yy)), 4),
                             'wetInst': round(float(np.nanmean(Y['inst'][:, cc])), 4),
                             'wetNoTrace': round(float(np.nanmean(Y['notrace'][:, cc])), 4)}
q2['perStation'] = {SID[i]: {'cont': cont[i], 'hours': round(float(np.isfinite(Yw[:, i]).mean()), 3),
                             'wet': round(float(np.nanmean(Yw[:, i])), 4) if np.isfinite(Yw[:, i]).any() else None}
                    for i in range(S)}
R['q2'] = q2
for g, v in q2['perContinent'].items():
    log(f'  {g:3s} {v}')

# ================================================================ question 1: each source on its own (d0, test half)
log('Q1: sources on their own (d0)')
ysel = Yw
common0 = np.isfinite(mean_k(POP)) & np.isfinite(Yw)
src_fc = {}
for k, m in enumerate(POPM):
    src_fc[f'{MODELS[m]} pop'] = np.where(common0, POP[:, :, k], np.nan)
for m in PROD + [CMA]:
    src_fc[f'{MODELS[m]} 0/100'] = np.where(common0, BIN[0][:, :, m], np.nan)
q1['brier'] = table(src_fc, Yw, TEST, SCORE)
q1['reliabilityInTheLarge'] = {k: round(float(np.nanmean(v[TEST][:, SCORE]) - np.nanmean(np.where(np.isfinite(v), Yw, np.nan)[TEST][:, SCORE])), 4)
                               for k, v in src_fc.items()}
for k in src_fc:
    log(f'  {k:32s} BS {q1["brier"][k]["ALL"]["bs"]:.4f}  BSS {q1["brier"][k]["ALL"]["bss"]:+.3f}  mean fc − obs {q1["reliabilityInTheLarge"][k]:+.4f}')
R['q1'] = q1

# ================================================================ track A parameter choice (amounts, d0..d6)
log('track A: choosing parameters on the first half')
selA = {'cal': {}, 'mcal': {}, 'w': {}}
YA = {}
rawA = {L: mean_k(BIN[L][:, :, PROD]) for L in LEADS}
commonA = {L: np.isfinite(rawA[L]) & np.isfinite(Yw) for L in LEADS}
for segname, segs in (('none', seg1), ('4seg', seg4)):
    for mem in MEMS:
        res_cal = {n0: [] for n0 in N0S}; res_m = {n0: [] for n0 in N0S}
        for L in LEADS:
            Pb = BIN[L][:, :, PROD]
            (Bn,) = calib_binned(Pb, AMT[L][:, :, PROD], AMT_EDGES, Yw, mem, delay(L), segs)
            fr = rawA[L][:, :, None]
            (Bm,) = calib_binned(fr, fr, np.arange(1, 7) / 7 - 1e-6, Yw, mem, delay(L), segs)
            for n0 in N0S:
                pa = mean_k(apply_cal(Pb, shrunk(Bn, n0)))
                pm = apply_cal(fr, shrunk(Bm, n0))[:, :, 0]
                res_cal[n0].append(bs_mean(np.where(commonA[L], pa, np.nan), Yw, SEL, SCORE))
                res_m[n0].append(bs_mean(np.where(commonA[L], pm, np.nan), Yw, SEL, SCORE))
        selA['cal'][f'{segname}/{mem}'] = {n0: round(float(np.mean(v)), 5) for n0, v in res_cal.items()}
        selA['mcal'][f'{segname}/{mem}'] = {n0: round(float(np.mean(v)), 5) for n0, v in res_m.items()}
    log(f'  segments {segname} done')
for mem in MEMS:
    v = []
    for L in LEADS:
        Pb = BIN[L][:, :, PROD]
        v.append(bs_mean(np.where(commonA[L], skill_mean(Pb, brier_state(Pb, Yw, mem, delay(L))[0]), np.nan), Yw, SEL, SCORE))
    selA['w'][mem] = round(float(np.mean(v)), 5)
selA['raw'] = round(float(np.mean([bs_mean(np.where(commonA[L], rawA[L], np.nan), Yw, SEL, SCORE) for L in LEADS])), 5)


def choose(sel):
    """sel {'seg/mem': {n0: BS}} -> (seg, mem, n0): best segment option, then the shortest memory within 0.1 %, then
    the best n0 for that memory (steady state)."""
    best_seg = min(('none', '4seg'), key=lambda s: min(min(sel[f'{s}/{m}'].values()) for m in MEMS))
    mem = pick_memory({m: min(sel[f'{best_seg}/{m}'].values()) for m in MEMS})
    n0 = min(sel[f'{best_seg}/{mem}'], key=lambda n: sel[f'{best_seg}/{mem}'][n])
    return best_seg, mem, n0


PA = {'cal': choose(selA['cal']), 'mcal': choose(selA['mcal']), 'wMem': pick_memory(selA['w'])}
log('  chosen (track A):', PA, ' raw first-half BS', selA['raw'])


# ================================================================ track P parameter choice (true pop, d0)
log('track P: choosing parameters on the first half')
rawP = mean_k(POP)
commonP = np.isfinite(rawP) & np.isfinite(Yw)
selP = {'cal': {}, 'mcal': {}, 'logistic': {}, 'w': {}}
for segname, segs in (('none', seg1), ('4seg', seg4)):
    for mem in MEMS:
        (Bn,) = calib_binned(POP, POP, POP_EDGES, Yw, mem, delay(0), segs)
        (Bm,) = calib_binned(rawP[:, :, None], rawP[:, :, None], POP_EDGES, Yw, mem, delay(0), segs)
        selP['cal'][f'{segname}/{mem}'] = {n0: bs_mean(np.where(commonP, mean_k(apply_cal(POP, shrunk(Bn, n0))), np.nan), Yw, SEL, SCORE) for n0 in N0S}
        selP['mcal'][f'{segname}/{mem}'] = {n0: bs_mean(np.where(commonP, apply_cal(rawP[:, :, None], shrunk(Bm, n0))[:, :, 0], np.nan), Yw, SEL, SCORE) for n0 in N0S}
for mem in [14, 30, 60, 90]:
    selP['logistic'][mem] = {}
    for n0 in [6, 24, 96]:
        (Pl,) = logistic_calib(POP, Yw, mem, n0, delay(0))
        selP['logistic'][mem][n0] = bs_mean(np.where(commonP, mean_k(Pl), np.nan), Yw, SEL, SCORE)
    log(f'  logistic memory {mem}: {selP["logistic"][mem]}')
for mem in MEMS:
    selP['w'][mem] = bs_mean(np.where(commonP, skill_mean(POP, brier_state(POP, Yw, mem, delay(0))[0]), np.nan), Yw, SEL, SCORE)
selP['raw'] = bs_mean(np.where(commonP, rawP, np.nan), Yw, SEL, SCORE)
PP = {'cal': choose(selP['cal']), 'mcal': choose(selP['mcal']), 'wMem': pick_memory(selP['w'])}
best_bin = min(min(v.values()) for v in selP['cal'].values())
best_log = min(min(v.values()) for v in selP['logistic'].values())
PP['calibrator'] = 'logistic' if best_log < best_bin * 0.999 else 'binned'   # binned unless logistic is clearly better
log('  chosen (track P):', PP, f' raw {selP["raw"]}, best binned {best_bin}, best logistic {best_log}')


# cold start: n0 for a new place, chosen on 4 starts in the first half, checked on 4 starts in the second half
def cold(kind, P, V, edges, segs, mem, L, n0s, src_of_rows=None):
    res = {}
    for n0 in n0s:
        r = {}
        for name, starts in (('select', COLD_SEL), ('test', COLD_TEST)):
            vals, raws = [], []
            for s0 in starts:
                rows = (hours >= s0 * 24) & (hours < (s0 + 14) * 24)
                if kind == 'cal':
                    (Bn,) = calib_binned(P, V, edges, Yw, mem, delay(L), segs, start=s0 * 24)
                    p = mean_k(apply_cal(P, shrunk(Bn, n0)))
                    raw = mean_k(P)
                else:                                           # calibration of the mean
                    (Bn,) = calib_binned(P, V, edges, Yw, mem, delay(L), segs, start=s0 * 24)
                    p = apply_cal(P, shrunk(Bn, n0))[:, :, 0]
                    raw = P[:, :, 0]
                ok = np.isfinite(raw) & np.isfinite(Yw)
                vals.append(bs_mean(np.where(ok, p, np.nan), Yw, rows, SCORE)); raws.append(bs_mean(np.where(ok, raw, np.nan), Yw, rows, SCORE))
            r[name] = round(float(np.mean(vals)), 5); r[name + 'Raw'] = round(float(np.mean(raws)), 5)
        res[n0] = r
    return res


log('cold start')
q5 = {'coldP': {}, 'coldA': {}}
segsP = seg4 if PP['cal'][0] == '4seg' else seg1
segsPm = seg4 if PP['mcal'][0] == '4seg' else seg1
q5['coldP']['cal'] = cold('cal', POP, POP, POP_EDGES, segsP, PP['cal'][1], 0, N0S)
q5['coldP']['mcal'] = cold('mcal', rawP[:, :, None], rawP[:, :, None], POP_EDGES, segsPm, PP['mcal'][1], 0, N0S)
segsA = seg4 if PA['cal'][0] == '4seg' else seg1
segsAm = seg4 if PA['mcal'][0] == '4seg' else seg1
q5['coldA']['cal'] = cold('cal', BIN[1][:, :, PROD], AMT[1][:, :, PROD], AMT_EDGES, segsA, PA['cal'][1], 1, N0S)
q5['coldA']['mcal'] = cold('mcal', rawA[1][:, :, None], rawA[1][:, :, None], np.arange(1, 7) / 7 - 1e-6, segsAm, PA['mcal'][1], 1, N0S)
for k, v in q5['coldP'].items():
    log(f'  P {k}:', {n0: (r['select'], r['test']) for n0, r in v.items()}, 'raw', v[0]['selectRaw'], v[0]['testRaw'])
for k, v in q5['coldA'].items():
    log(f'  A d1 {k}:', {n0: (r['select'], r['test']) for n0, r in v.items()}, 'raw', v[0]['selectRaw'], v[0]['testRaw'])
# rule (as backtest #2): n0 is the one with the best first-14-day score on the selection starts
for trk, P_, key in (('P', PP, 'coldP'), ('A', PA, 'coldA')):
    for meth in ('cal', 'mcal'):
        n0c = min(q5[key][meth], key=lambda n: q5[key][meth][n]['select'])
        P_[meth] = (P_[meth][0], P_[meth][1], n0c)
log('  final parameters: track P', PP, '| track A', PA)
R['selection'] = {'trackP': selP, 'trackA': selA, 'chosenP': PP, 'chosenA': PA}


# ================================================================ the methods with the chosen parameters
def methods_P(readers=(SELF,), kcal=None, kmcal=None, Ytr=Yw):
    """Track P forecasts for each reader. kcal/kmcal: per-reader-column factor on the transferred corrections."""
    segc = seg4 if PP['cal'][0] == '4seg' else seg1
    segm = seg4 if PP['mcal'][0] == '4seg' else seg1
    calB = calib_binned(POP, POP, POP_EDGES, Ytr, PP['cal'][1], delay(0), segc, readers)
    mB = calib_binned(rawP[:, :, None], rawP[:, :, None], POP_EDGES, Ytr, PP['mcal'][1], delay(0), segm, readers)
    out = []
    for r, (tg, sr) in enumerate(readers):
        kc = 1.0 if kcal is None else kcal[r][None, :, None]
        km = 1.0 if kmcal is None else kmcal[r][None, :, None]
        Pt = POP[:, tg]
        Pc = apply_cal(Pt, shrunk(calB[r], PP['cal'][2]), kc)
        bsr = brier_state(POP, Ytr, PP['wMem'], delay(0), [(tg, sr)])[0]
        bsc_full = None
        o = {'equal': mean_k(Pt), 'cal': mean_k(Pc), 'w': skill_mean(Pt, bsr),
             'mcal': apply_cal(rawP[:, tg, None], shrunk(mB[r], PP['mcal'][2]), km)[:, :, 0]}
        out.append((o, Pc))
    # (c): weights from the Brier score of the calibrated sources, learned where the calibration was learned
    PcS = apply_cal(POP, shrunk(calib_binned(POP, POP, POP_EDGES, Ytr, PP['cal'][1], delay(0), segc)[0], PP['cal'][2]))
    for r, (tg, sr) in enumerate(readers):
        o, Pc = out[r]
        bsc = brier_state(PcS, Ytr, PP['wMem'], delay(0), [(tg, sr)])[0]
        o['cal+w'] = skill_mean(Pc, bsc)
    return [o for o, _ in out]


log('track P: test half')
(MP,) = methods_P()
MP['product'] = fuse_number(POP)
if PP['calibrator'] == 'logistic':
    (Pl,) = logistic_calib(POP, Yw, *min(((m, n) for m in selP['logistic'] for n in selP['logistic'][m]), key=lambda x: selP['logistic'][x[0]][x[1]]), delay(0))
    MP['cal(logistic)'] = mean_k(Pl)
# the amount-only sources in the pool: as 0/100, or calibrated locally (track A parameters, d0)
amt0 = BIN[0][:, :, AMTONLY]
(BnA0,) = calib_binned(amt0, AMT[0][:, :, AMTONLY], AMT_EDGES, Yw, PA['cal'][1], delay(0), segsA)
MP['equal+amount(0/100)'] = mean_k(np.concatenate([POP, amt0], -1))
Pc5 = apply_cal(POP, shrunk(calib_binned(POP, POP, POP_EDGES, Yw, PP['cal'][1], delay(0), segsP)[0], PP['cal'][2]))
MP['cal+amount(cal)'] = mean_k(np.concatenate([Pc5, apply_cal(amt0, shrunk(BnA0, PA['cal'][2]))], -1))
commonT = commonP.copy()
for v in MP.values():
    commonT &= np.isfinite(v)
MP = {k: np.where(commonT, v, np.nan) for k, v in MP.items()}
qP = {'brier': table(MP, Yw, TEST, SCORE), 'vsEqual': {}, 'reliability': {}, 'category': {}}
lossP = {k: (v - Yw) ** 2 for k, v in MP.items()}
for k in MP:
    if k != 'equal':
        qP['vsEqual'][k] = boot_diff(lossP[k], lossP['equal'], TEST, SCORE)
for k in ('equal', 'product', 'cal', 'mcal', 'cal+w'):
    qP['reliability'][k] = reliability(MP[k], Yw, TEST, SCORE)
# wet/dry call: the card (weather codes of the product's 7 models, wet when >= 40 % of the weight says precipitation)
card0 = np.where(commonT, (mean_k(CODEWET[0][:, :, PROD]) >= 0.4 - 1e-9).astype(float), np.nan)
taus = {k: best_tau(MP[k], Yw, SEL, SCORE) for k in ('equal', 'cal', 'mcal', 'cal+w', 'w')}
qP['category']['tau'] = taus
qP['category']['card'] = cat_scores(card0, Yw, TEST, SCORE)
for k, tau in taus.items():
    qP['category'][f'{k}>={tau}'] = cat_scores(wetcall(MP[k], tau), Yw, TEST, SCORE, ref=card0)
for tau in (0.15, 0.2, 0.25):                                   # lower thresholds: fewer missed rain hours
    qP['category'][f'cal>={tau}(fixed)'] = cat_scores(wetcall(MP['cal'], tau), Yw, TEST, SCORE, ref=card0)
R['trackP'] = qP
for k in MP:
    b = qP['brier'][k]['ALL']; dv = qP['vsEqual'].get(k, {}).get('ALL')
    log(f'  {k:22s} BS {b["bs"]:.5f} BSS {b["bss"]:+.3f}' + (f'  vs equal {dv["diff"]:+.5f} [{dv["lo"]:+.5f}, {dv["hi"]:+.5f}]' if dv else ''))
for k, v in qP['category'].items():
    if k != 'tau':
        a = v['ALL']
        log(f'  wet/dry {k:16s} POD {a["pod"]:.3f} FAR {a["far"]:.3f} POFD {a["pofd"]:.4f} bias {a["bias"]:.2f} ETS {a["ets"]:.3f}'
            + (f'  ETS vs card {a["etsDiff"]:+.3f} [{a["etsLo"]:+.3f}, {a["etsHi"]:+.3f}]' if 'etsDiff' in a else ''))

# truth sensitivity: same methods, learned and scored against the two other truth rules
qP['truthVariants'] = {}
for v in ('inst', 'notrace'):
    (Mv,) = methods_P(Ytr=Y[v])
    okv = commonT & np.isfinite(Y[v])
    Mv = {k: np.where(okv, x, np.nan) for k, x in Mv.items()}
    qP['truthVariants'][v] = {k: {'bs': bs_mean(x, Y[v], TEST, SCORE)} for k, x in Mv.items()}
    lv = {k: (x - Y[v]) ** 2 for k, x in Mv.items()}
    for k in Mv:
        if k != 'equal':
            qP['truthVariants'][v][k]['vsEqual'] = boot_diff(lv[k], lv['equal'], TEST, SCORE)['ALL']
    log(f'  truth={v}:', {k: x['bs'] for k, x in qP['truthVariants'][v].items()})


# ================================================================ track A: lead times d0..d6
def methods_A(L, readers=(SELF,), kcal=None, kmcal=None, models=None):
    models = PROD if models is None else models
    Pb = BIN[L][:, :, models]; V = AMT[L][:, :, models]
    segc = seg4 if PA['cal'][0] == '4seg' else seg1
    segm = seg4 if PA['mcal'][0] == '4seg' else seg1
    fr = mean_k(Pb)[:, :, None]
    calB = calib_binned(Pb, V, AMT_EDGES, Yw, PA['cal'][1], delay(L), segc, readers)
    mB = calib_binned(fr, fr, np.arange(1, 7) / 7 - 1e-6, Yw, PA['mcal'][1], delay(L), segm, readers)
    PcS = apply_cal(Pb, shrunk(calib_binned(Pb, V, AMT_EDGES, Yw, PA['cal'][1], delay(L), segc)[0], PA['cal'][2]))
    out = []
    for r, (tg, sr) in enumerate(readers):
        kc = 1.0 if kcal is None else kcal[r][None, :, None]
        km = 1.0 if kmcal is None else kmcal[r][None, :, None]
        Pt = Pb[:, tg]
        Pc = apply_cal(Pt, shrunk(calB[r], PA['cal'][2]), kc)
        o = {'equal': mean_k(Pt), 'cal': mean_k(Pc),
             'w': skill_mean(Pt, brier_state(Pb, Yw, PA['wMem'], delay(L), [(tg, sr)])[0]),
             'cal+w': skill_mean(Pc, brier_state(PcS, Yw, PA['wMem'], delay(L), [(tg, sr)])[0]),
             'mcal': apply_cal(fr[:, tg], shrunk(mB[r], PA['mcal'][2]), km)[:, :, 0]}
        out.append(o)
    return out


log('track A: lead times')
qA = {}
tauA = {}
for L in LEADS:
    (MA,) = methods_A(L)
    (MA8,) = methods_A(L, models=PROD + [CMA])
    MA['equal(+GRAPES)'] = MA8['equal']; MA['cal+w(+GRAPES)'] = MA8['cal+w']
    cm = np.isfinite(Yw)
    for v in MA.values():
        cm &= np.isfinite(v)
    MA = {k: np.where(cm, v, np.nan) for k, v in MA.items()}
    loss = {k: (v - Yw) ** 2 for k, v in MA.items()}
    res = {'brier': table(MA, Yw, TEST, SCORE), 'vsEqual': {}, 'category': {}}
    for k in MA:
        if k != 'equal':
            res['vsEqual'][k] = boot_diff(loss[k], loss['equal'], TEST, SCORE)
    res['grapes'] = boot_diff(loss['cal+w(+GRAPES)'], loss['cal+w'], TEST, SCORE)     # > 0: GRAPES makes it worse
    card = np.where(cm, (mean_k(CODEWET[L][:, :, PROD]) >= 0.4 - 1e-9).astype(float), np.nan)
    res['category']['card'] = cat_scores(card, Yw, TEST, SCORE)
    for k in ('equal', 'cal', 'mcal', 'cal+w'):
        tau = best_tau(MA[k], Yw, SEL, SCORE)
        tauA[(L, k)] = tau
        res['category'][f'{k}>={tau}'] = cat_scores(wetcall(MA[k], tau), Yw, TEST, SCORE, ref=card)
    if L in (0, 2):
        res['reliability'] = {k: reliability(MA[k], Yw, TEST, SCORE) for k in ('equal', 'cal', 'mcal')}
    qA[f'd{L}'] = res
    b = res['brier']
    log(f'  d{L}: ' + '  '.join(f'{k} {b[k]["ALL"]["bs"]:.4f}' for k in MA)
        + '  | best vs equal: ' + ', '.join(f'{k} {res["vsEqual"][k]["ALL"]["diff"]:+.4f}' for k in ('cal', 'w', 'cal+w', 'mcal')))
R['trackA'] = qA

# ================================================================ question 4: learned at airport B, used at airport A
log('Q4: transfer')
PAIRS = [(i, j) for i in range(S) for j in range(S) if i != j and DIST[i, j] <= 200]
tg = np.array([p[0] for p in PAIRS]); sr = np.array([p[1] for p in PAIRS])
dz = np.abs(elev[tg] - elev[sr]); dd = DIST[tg, sr]
q4 = {'pairs': len(PAIRS)}
# fit k = k0 · exp(−d/L − |Δz|/H) for the calibration corrections on the first half (as backtest #2), track P
segc = seg4 if PP['cal'][0] == '4seg' else seg1
segm = seg4 if PP['mcal'][0] == '4seg' else seg1
(cBp,) = calib_binned(POP, POP, POP_EDGES, Yw, PP['cal'][1], delay(0), segc, [(tg, sr)])
(mBp,) = calib_binned(rawP[:, :, None], rawP[:, :, None], POP_EDGES, Yw, PP['mcal'][1], delay(0), segm, [(tg, sr)])
Cc = shrunk(cBp, PP['cal'][2]); Cm = shrunk(mBp, PP['mcal'][2])
Pt = POP[:, tg]; Rt = rawP[:, tg][:, :, None]; Yt = Yw[:, tg]
okp = np.isfinite(mean_k(Pt)) & np.isfinite(Yt)


def fit_k(P, C, yv, name):
    """Least squares on the selection half for the mean of the corrected sources: grid over L, H, k0 closed form."""
    Pm = np.where(np.isfinite(P), P, np.nan)
    n = np.isfinite(Pm).sum(-1)
    r = (np.nansum(Pm, -1) / np.maximum(n, 1)) - yv                 # residual of the raw mean
    c = np.nansum(np.where(np.isfinite(Pm), C, 0), -1) / np.maximum(n, 1)   # mean correction
    sel = SEL[:, None] & okp
    sx = np.where(sel, r * c, 0).sum(0); sc = np.where(sel, c * c, 0).sum(0)
    best = None
    for Lk in [25, 50, 100, 200, 400, 1e9]:
        for Hk in [10, 25, 50, 100, 200, 400, 1e9]:
            g = np.exp(-dd / Lk - dz / Hk)
            k0 = float(np.clip((g * sx).sum() / max((g * g * sc).sum(), 1e-12), 0, 1))
            sse = float((-2 * k0 * g * sx + (k0 * g) ** 2 * sc).sum())
            if best is None or sse < best[0]:
                best = (sse, Lk, Hk, k0)
    _, Lk, Hk, k0 = best
    return {'k0': round(k0, 3), 'L_km': Lk if Lk < 1e8 else None, 'H_m': Hk if Hk < 1e8 else None}, k0 * np.exp(-dd / Lk - dz / Hk)


q4['fitCal'], kc = fit_k(Pt, Cc, Yt, 'cal')
q4['fitMcal'], km = fit_k(Rt, Cm, Yt, 'mcal')
log('  fitted k (cal):', q4['fitCal'], ' (mcal):', q4['fitMcal'])
fc = {'raw': mean_k(Pt), 'cal(k=1)': mean_k(apply_cal(Pt, Cc)), 'cal(k fit)': mean_k(apply_cal(Pt, Cc, kc[None, :, None])),
      'mcal(k=1)': apply_cal(Rt, Cm)[:, :, 0], 'mcal(k fit)': apply_cal(Rt, Cm, km[None, :, None])[:, :, 0],
      'w(B)': skill_mean(Pt, brier_state(POP, Yw, PP['wMem'], delay(0), [(tg, sr)])[0])}
# own learning at A, for the "share of the gain that survives"

(ownA,) = methods_P()
fc['cal(own)'] = ownA['cal'][:, tg]; fc['mcal(own)'] = ownA['mcal'][:, tg]; fc['w(own)'] = ownA['w'][:, tg]
cmn = okp.copy()
for v in fc.values():
    cmn &= np.isfinite(v)
bsp = {k: np.where(cmn & TEST[:, None], (v - Yt) ** 2, np.nan) for k, v in fc.items()}
bins_d = [(0, 30), (30, 60), (60, 100), (100, 150), (150, 200)]
bins_z = [(0, 25), (25, 100), (100, 300), (300, 5000)]
q4['byDistance'] = {}; q4['byHeight'] = {}


def summarise(mask):
    s = {k: float(np.nanmean(v[:, mask])) for k, v in bsp.items()}
    out = {k: round(v, 5) for k, v in s.items()}
    for meth in ('cal', 'mcal', 'w'):
        own = s['raw'] - s[f'{meth}(own)']
        for var in (('(k=1)', '(k fit)') if meth != 'w' else ('(B)',)):
            key = f'{meth}{var}'
            out[f'kept {key}'] = round((s['raw'] - s[key]) / own, 3) if own > 0 else None
    out['pairs'] = int(mask.sum())
    return out


for lo, hi in bins_d:
    m_ = (dd > lo) & (dd <= hi)
    if m_.any():
        q4['byDistance'][f'{lo}-{hi}'] = summarise(m_)
for lo, hi in bins_z:
    m_ = (dz >= lo) & (dz < hi)
    if m_.any():
        q4['byHeight'][f'{lo}-{hi}'] = summarise(m_)
q4['all'] = summarise(np.ones(len(PAIRS), bool))
for k, v in list(q4['byDistance'].items()) + [('all', q4['all'])]:
    log(f'  {k:8s}', {kk: vv for kk, vv in v.items() if kk.startswith('kept') or kk == 'pairs'})
for k, v in q4['byHeight'].items():
    log(f'  dz {k:8s}', {kk: vv for kk, vv in v.items() if kk.startswith('kept') or kk == 'pairs'})

# the realistic case: a place without its own measurements learns from the nearest other airport within 200 km
NEAR = []
for i in range(S):
    cand = [(DIST[i, j], j) for j in range(S) if j != i and DIST[i, j] <= 200]
    NEAR.append(min(cand)[1] if cand else None)
HASN = [i for i in SCORE if NEAR[i] is not None]
tgn = np.array(HASN); srn = np.array([NEAR[i] for i in HASN])
kfun = lambda fit: fit['k0'] * np.exp(-DIST[tgn, srn] / (fit['L_km'] or 1e12) - np.abs(elev[tgn] - elev[srn]) / (fit['H_m'] or 1e12))
(NB,) = methods_P([(tgn, srn)], kcal=[kfun(q4['fitCal'])], kmcal=[kfun(q4['fitMcal'])])
NBf = {'equal': NB['equal'], 'cal(neighbour)': NB['cal'], 'mcal(neighbour)': NB['mcal'], 'w(neighbour)': NB['w'],
       'cal+w(neighbour)': NB['cal+w'], 'cal(own)': ownA['cal'][:, tgn], 'mcal(own)': ownA['mcal'][:, tgn]}
cmn = np.isfinite(Yw[:, tgn])
for v in NBf.values():
    cmn &= np.isfinite(v)
yN = Yw[:, tgn]
cols_n = list(range(len(HASN)))
cont_bak = cont
cont = [cont_bak[i] for i in HASN]                                # grp_cols() looks up continents by column
NBf = {k: np.where(cmn, v, np.nan) for k, v in NBf.items()}
lossN = {k: (v - yN) ** 2 for k, v in NBf.items()}
q4['nearest'] = {'stations': len(HASN), 'brier': table(NBf, yN, TEST, cols_n),
                 'vsEqual': {k: boot_diff(lossN[k], lossN['equal'], TEST, cols_n) for k in NBf if k != 'equal'}}
cardN = np.where(cmn, (mean_k(CODEWET[0][:, tgn][:, :, PROD]) >= 0.4 - 1e-9).astype(float), np.nan)
q4['nearest']['category'] = {'card': cat_scores(cardN, yN, TEST, cols_n)}
for tau in (taus['cal'], 0.2):
    q4['nearest']['category'][f'cal(neighbour)>={tau}'] = cat_scores(wetcall(NBf['cal(neighbour)'], tau), yN, TEST, cols_n, ref=cardN)
cont = cont_bak
for k in NBf:
    b = q4['nearest']['brier'][k]['ALL']; dv = q4['nearest']['vsEqual'].get(k, {}).get('ALL')
    log(f'  nearest {k:18s} BS {b["bs"]:.5f} BSS {b["bss"]:+.3f}' + (f'  vs equal {dv["diff"]:+.5f} [{dv["lo"]:+.5f}, {dv["hi"]:+.5f}]' if dv else ''))
R['q4'] = q4

# ================================================================ question 6 (control): one fixed global table instead
# Is the gain LOCAL? Control: one calibration table per source, pooled over all scored stations on the first half and
# then frozen (it could ship in priors.json); "LOCO" = the same table learned without the target's own continent; and
# "global+local" = the frozen table first, then the local table (same memory and n0 as (a)) learns what is left.
log('Q6: global table vs local learning')
FIRST = hours < HALF


def global_cal(P, V, edges, Yt, loco):
    b, nb = bins_of(V, edges)
    E = P - Yt[:, :, None]
    out = np.full_like(P, np.nan)
    tables = {}
    for c in (CONTS if loco else ['ALL']):
        pool = [i for i in SCORE if (cont[i] != c if loco else True)]
        tab = np.zeros((P.shape[2], nb))
        for k in range(P.shape[2]):
            for q in range(nb):
                sel = (b[:, pool, k] == q) & np.isfinite(E[:, pool, k]) & FIRST[:, None]
                tab[k, q] = E[:, pool, k][sel].mean() if sel.sum() >= 30 else 0.0
        tables[c] = tab
        tgt = [i for i in range(S) if (cont[i] == c if loco else True)]
        for k in range(P.shape[2]):
            out[:, tgt, k] = np.clip(P[:, tgt, k] - tab[k][b[:, tgt, k]], 0, 1)
    return out, tables


def control(P, V, edges, L, memv, n0v, segs):
    Pg, tabs = global_cal(P, V, edges, Yw, False)
    Pl, _ = global_cal(P, V, edges, Yw, True)
    (Bh,) = calib_binned(Pg, V, edges, Yw, memv, delay(L), segs)
    (Bl,) = calib_binned(P, V, edges, Yw, memv, delay(L), segs)
    f = {'equal': mean_k(P), 'local': mean_k(apply_cal(P, shrunk(Bl, n0v))), 'global': mean_k(Pg),
         'global(LOCO)': mean_k(Pl), 'global+local': mean_k(apply_cal(Pg, shrunk(Bh, n0v)))}
    return f, Pg, tabs


def control_scores(f):
    cm = np.isfinite(Yw)
    for v in f.values():
        cm &= np.isfinite(v)
    f = {k: np.where(cm, v, np.nan) for k, v in f.items()}
    l = {k: (v - Yw) ** 2 for k, v in f.items()}
    return f, {'brier': table(f, Yw, TEST, SCORE),
               'globalVsEqual': boot_diff(l['global'], l['equal'], TEST, SCORE),
               'locoVsEqual': boot_diff(l['global(LOCO)'], l['equal'], TEST, SCORE),
               'localVsGlobal': boot_diff(l['local'], l['global'], TEST, SCORE),
               'hybridVsGlobal': boot_diff(l['global+local'], l['global'], TEST, SCORE),
               'hybridVsLocal': boot_diff(l['global+local'], l['local'], TEST, SCORE)}


qc = {}
fP, PgP, tabP = control(POP, POP, POP_EDGES, 0, PP['cal'][1], PP['cal'][2], segsP)
qc['tableP'] = {MODELS[POPM[k]]: [round(float(x), 3) for x in tabP['ALL'][k]] for k in range(len(POPM))}
fP, qc['P/d0'] = control_scores(fP)
qc['P/d0']['reliability'] = {k: reliability(fP[k], Yw, TEST, SCORE) for k in ('global', 'global(LOCO)', 'global+local')}
qc['P/d0']['category'] = {}
for k in ('global', 'global+local'):
    tk = best_tau(fP[k], Yw, SEL, SCORE)
    qc['P/d0']['category'][f'{k}>={tk}'] = cat_scores(wetcall(fP[k], tk), Yw, TEST, SCORE, ref=card0)
log('  P d0:', {k: v['ALL']['bs'] for k, v in qc['P/d0']['brier'].items()})
for k in ('globalVsEqual', 'locoVsEqual', 'localVsGlobal', 'hybridVsGlobal', 'hybridVsLocal'):
    log(f'    {k:15s}', ' '.join(f"{c}:{v['diff']:+.4f}[{v['lo']:+.4f},{v['hi']:+.4f}]" for c, v in qc['P/d0'][k].items()))
for L in LEADS:
    fA, _, tabA = control(BIN[L][:, :, PROD], AMT[L][:, :, PROD], AMT_EDGES, L, PA['cal'][1], PA['cal'][2], segsA)
    if L in (0, 1, 3, 6):
        qc[f'tableA/d{L}'] = {MODELS[PROD[k]]: [round(float(x), 3) for x in tabA['ALL'][k]] for k in range(len(PROD))}
    fA, qc[f'A/d{L}'] = control_scores(fA)
    log(f'  A d{L}:', {k: v['ALL']['bs'] for k, v in qc[f'A/d{L}']['brier'].items()})
    for k in ('localVsGlobal', 'hybridVsGlobal', 'hybridVsLocal'):
        log(f'    {k:15s}', ' '.join(f"{c}:{v['diff']:+.4f}[{v['lo']:+.4f},{v['hi']:+.4f}]" for c, v in qc[f'A/d{L}'][k].items()))
# cold start: a new place has the global table from day one; the hybrid adds local learning on top
qc['cold'] = {}
for name, starts in (('select', COLD_SEL), ('test', COLD_TEST)):
    acc = {k: [] for k in ('equal', 'global', 'local', 'global+local')}
    for s0 in starts:
        rows = (hours >= s0 * 24) & (hours < (s0 + 14) * 24)
        (Bl,) = calib_binned(POP, POP, POP_EDGES, Yw, PP['cal'][1], delay(0), segsP, start=s0 * 24)
        (Bh,) = calib_binned(PgP, POP, POP_EDGES, Yw, PP['cal'][1], delay(0), segsP, start=s0 * 24)
        f = {'equal': rawP, 'global': mean_k(PgP), 'local': mean_k(apply_cal(POP, shrunk(Bl, PP['cal'][2]))),
             'global+local': mean_k(apply_cal(PgP, shrunk(Bh, PP['cal'][2])))}
        for k, v in f.items():
            acc[k].append(bs_mean(np.where(commonP, v, np.nan), Yw, rows, SCORE))
    qc['cold'][name] = {k: round(float(np.mean(v)), 5) for k, v in acc.items()}
log('  cold start (first 14 days, P d0):', qc['cold'])
# a place without its own measurements: global table + the nearest airport's local table (k of question 4)
(Bhn,) = calib_binned(PgP, POP, POP_EDGES, Yw, PP['cal'][1], delay(0), segsP, [(tgn, srn)])
hyb_n = mean_k(apply_cal(PgP[:, tgn], shrunk(Bhn, PP['cal'][2]), kfun(q4['fitCal'])[None, :, None]))
glob_n = mean_k(PgP[:, tgn]); eq_n = rawP[:, tgn]
cmn2 = np.isfinite(yN) & np.isfinite(hyb_n) & np.isfinite(glob_n) & np.isfinite(eq_n)
cont = [cont_bak[i] for i in HASN]
fN = {k: np.where(cmn2, v, np.nan) for k, v in (('equal', eq_n), ('global', glob_n), ('global+neighbour', hyb_n))}
lN = {k: (v - yN) ** 2 for k, v in fN.items()}
qc['nearest'] = {'brier': table(fN, yN, TEST, cols_n),
                 'globalVsEqual': boot_diff(lN['global'], lN['equal'], TEST, cols_n),
                 'hybridVsGlobal': boot_diff(lN['global+neighbour'], lN['global'], TEST, cols_n)}
cont = cont_bak
log('  nearest airport:', {k: v['ALL']['bs'] for k, v in qc['nearest']['brier'].items()})
for k in ('globalVsEqual', 'hybridVsGlobal'):
    log(f'    {k:15s}', ' '.join(f"{c}:{v['diff']:+.4f}[{v['lo']:+.4f},{v['hi']:+.4f}]" for c, v in qc['nearest'][k].items()))
# the same control with the two truth rules that do not depend on p01i (only US/Canadian METARs carry it)
qc['truthVariants'] = {}
for v in ('inst', 'notrace'):
    Yv = Y[v]
    Pg_v, _ = global_cal(POP, POP, POP_EDGES, Yv, False)
    (Bl_v,) = calib_binned(POP, POP, POP_EDGES, Yv, PP['cal'][1], delay(0), segsP)
    f = {'equal': rawP, 'global': mean_k(Pg_v), 'local': mean_k(apply_cal(POP, shrunk(Bl_v, PP['cal'][2])))}
    cm = np.isfinite(Yv)
    for x in f.values():
        cm &= np.isfinite(x)
    l = {k: np.where(cm, (x - Yv) ** 2, np.nan) for k, x in f.items()}
    qc['truthVariants'][v] = {'globalVsEqual': boot_diff(l['global'], l['equal'], TEST, SCORE),
                              'localVsEqual': boot_diff(l['local'], l['equal'], TEST, SCORE),
                              'localVsGlobal': boot_diff(l['local'], l['global'], TEST, SCORE)}
    for k, r in qc['truthVariants'][v].items():
        log(f'  truth={v} {k:14s}', ' '.join(f"{c}:{x['diff']:+.4f}[{x['lo']:+.4f},{x['hi']:+.4f}]" for c, x in r.items()))
R['q6'] = qc

# ================================================================ cold start of the chosen settings (test starts)
R['q5'] = q5
R['params'] = {'trackP': PP, 'trackA': PA, 'tauA': {f'd{L}/{k}': v for (L, k), v in tauA.items()}}
json.dump(R, open(OUT, 'w', encoding='utf-8'), indent=1, default=float)
log('wrote', OUT)
