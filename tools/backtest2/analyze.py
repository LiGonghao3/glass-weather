#!/usr/bin/env python3
"""Backtest #2, step 2: answer the six questions of docs/plan-b-local.md section 4 from debug/bt2-data.json.gz.

Conventions (same as backtest #1):
  * Strictly no peeking: a forecast issued N days ahead (Open-Meteo "previous_dayN") only uses errors whose valid time
    is at least (N+1)·24 h earlier. Since that delay is a whole number of days, the local time-of-day segment of the
    state used is the segment of the forecast itself.
  * Bias = NBM-style decaying average per station × variable × lead × model × local time segment (4 × 6 h), with the
    usual start-up normalisation (an EWMA whose weights are renormalised, so the first samples are a plain mean).
    Applied correction = bias · n/(n+n0) · k(distance, height difference).
  * Parameters are chosen on the first half (days 0-44) and checked on the second half (days 45-89).
  * Scores: MAE. Confidence intervals: bootstrap over calendar days (whole days resampled, all stations together, so
    day-to-day and station-to-station correlation is kept). 2000 resamples, 95 %.
Output: debug/backtest2.json and a text summary on stdout.
"""
import gzip, json, math, os, sys
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
D = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt2-data.json.gz'), 'rt', encoding='utf-8'))
OUT = os.path.join(ROOT, 'debug', 'backtest2.json')
MODELS, LEADS, XLEADS = D['models'], D['leads'], D['extraLeads']
M = len(MODELS)
T = D['days'] * 24
HALF = T // 2
WARM = 15 * 24                                 # first-half scores start after 15 days of learning
LAPSE = 0.0065
CMA = MODELS.index('cma_grapes_global')
SID = sorted(D['stations'])
ST = [D['stations'][s] for s in SID]
S = len(SID)
lat = np.array([s['lat'] for s in ST]); lon = np.array([s['lon'] for s in ST]); elev = np.array([s['elev'] for s in ST])
cont = [s['cont'] for s in ST]; role = [s['role'] for s in ST]
ANCH = [i for i in range(S) if role[i] == 'anchor']
CONTS = ['AF', 'AS', 'EU', 'NA', 'SA', 'OC']
rng0 = np.random.default_rng(20261120)


def hav(i, j):
    r = math.radians
    x = (math.sin(r(lat[j] - lat[i]) / 2) ** 2 + math.cos(r(lat[i])) * math.cos(r(lat[j])) * math.sin(r(lon[j] - lon[i]) / 2) ** 2)
    return 2 * 6371 * math.asin(math.sqrt(min(1, x)))


DIST = np.array([[hav(i, j) for j in range(S)] for i in range(S)])

# ---------------------------------------------------------------- arrays
Y = {k: np.full((T, S), np.nan) for k in ('t', 'td', 'ws')}
for j, s in enumerate(ST):
    for h, v in s['obs'].items():
        for k in Y:
            if v.get(k) is not None:
                Y[k][int(h), j] = v[k]
F = {}
for k in ('t', 'td', 'ws'):
    for L in (LEADS if k == 't' else XLEADS):
        a = np.full((T, S, M), np.nan)
        for j, s in enumerate(ST):
            per = (s['fc'].get(k) or {}).get(str(L)) or {}
            for m, name in enumerate(MODELS):
                if name in per:
                    a[:, j, m] = np.array([np.nan if v is None else v for v in per[name]], float)
        F[(k, L)] = a
hours = np.arange(T)
seg = (((hours[:, None] % 24) + lon[None, :] / 15.0) % 24 // 6).astype(int)   # local solar time segment
day = hours // 24


def delay(L):
    return (L + 1) * 24


# ---------------------------------------------------------------- learners
def learn(E, alpha, segs=None):
    """E (T,S,M) errors. Returns post-update bias B, count N and mean |e − b_prev| A for the segment of each hour."""
    T_, S_, M_ = E.shape
    segs = seg[:T_] if segs is None else segs
    nseg = int(segs.max()) + 1
    num = np.zeros((S_, nseg, M_)); den = np.zeros((S_, nseg, M_)); cnt = np.zeros((S_, nseg, M_))
    ad = np.zeros((S_, nseg, M_))
    B = np.zeros((T_, S_, M_)); N = np.zeros((T_, S_, M_)); A = np.full((T_, S_, M_), np.nan)
    ar = np.arange(S_)
    for t in range(T_):
        g = segs[t]
        e = E[t]; ok = np.isfinite(e); e0 = np.where(ok, e, 0.0)
        nu, de, c, a_ = num[ar, g], den[ar, g], cnt[ar, g], ad[ar, g]
        bprev = np.where(de > 0, nu / np.where(de > 0, de, 1), 0.0)
        nu = np.where(ok, (1 - alpha) * nu + alpha * e0, nu)
        a_ = np.where(ok, (1 - alpha) * a_ + alpha * np.abs(e0 - bprev), a_)
        de = np.where(ok, (1 - alpha) * de + alpha, de)
        c = c + ok
        num[ar, g], den[ar, g], cnt[ar, g], ad[ar, g] = nu, de, c, a_
        pos = de > 0
        B[t] = np.where(pos, nu / np.where(pos, de, 1), 0.0); N[t] = c
        A[t] = np.where(pos, a_ / np.where(pos, de, 1), np.nan)
    return B, N, A


def shift(X, d, fill):
    out = np.full_like(X, fill)
    out[d:] = X[:-d]
    return out


def mean_models(Fx, need=3):
    n = np.isfinite(Fx).sum(-1)
    with np.errstate(invalid='ignore'):
        m = np.nanmean(np.where(np.isfinite(Fx), Fx, np.nan), -1)
    return np.where(n >= need, m, np.nan), n


_cache = {}


def state(k, L, alpha, start=0):
    """Learned bias state usable for forecasting (already delayed), learning from `start`."""
    key = (k, L, alpha, start)
    if key not in _cache:
        E = F[(k, L)][start:] - Y[k][start:, :, None]
        B, N, A = learn(E, alpha, seg[start:])
        d = delay(L)
        pad = lambda X, f: np.concatenate([np.full((start,) + X.shape[1:], f), shift(X, d, f)]) if start else shift(X, d, f)
        _cache[key] = (pad(B, 0.0), pad(N, 0.0), pad(A, np.nan))
    return _cache[key]


def corrected(k, L, alpha, n0, src=None, kfac=None, start=0, drop=None):
    """Forecasts at each station minus the bias learned at station src[j] (default: itself), times kfac[j]."""
    Fx = F[(k, L)].copy()
    if drop is not None:
        Fx[:, :, drop] = np.nan
    B, N, _ = state(k, L, alpha, start)
    shr = np.where(N > 0, N / (N + n0), 0.0) if n0 > 0 else (N > 0).astype(float)
    C = B * shr
    if src is not None:
        C = C[:, src, :] * (kfac[None, :, None] if kfac is not None else 1.0)
    Fc = Fx - C
    if k == 'ws':
        Fc = np.maximum(Fc, 0.0)
    return Fx, Fc


def inv_shrunk(k, L, alpha, n0, Fc, src=None):
    _, _, A = state(k, L, alpha)
    if src is not None:
        A = A[:, src, :]
    w = 1.0 / np.maximum(np.where(np.isfinite(A), A, np.nan), 0.3) ** 2
    w = np.where(np.isfinite(Fc), w, np.nan)
    eq = np.where(np.isfinite(Fc), 1.0, np.nan)
    tot = np.nansum(w, -1, keepdims=True); n = np.nansum(eq, -1, keepdims=True)
    have = np.isfinite(tot) & (tot > 0)
    wn = np.where(have, 0.5 * w / np.where(have, tot, 1) + 0.5 / np.maximum(n, 1), eq / np.maximum(n, 1))
    wn = np.where(np.isfinite(wn), wn, np.where(np.isfinite(Fc), 1.0 / np.maximum(n, 1), 0))
    num = np.nansum(np.where(np.isfinite(Fc), Fc * wn, 0), -1); den = np.nansum(np.where(np.isfinite(Fc), wn, 0), -1)
    cntm = np.isfinite(Fc).sum(-1)
    return np.where(cntm >= 3, num / np.where(den > 0, den, 1), np.nan)


def gate(raw, bc, y, L, alpha_g=1 / (14 * 24)):
    """Per station and lead: use the corrected mean only while its recent (decaying, delayed) MAE beats the raw one."""
    E = np.stack([np.abs(raw - y), np.abs(bc - y)], -1)
    E = np.where(np.isfinite(E).all(-1, keepdims=True), E, np.nan)
    B, N, _ = learn(E, alpha_g, np.zeros((len(E), E.shape[1]), int))
    B = shift(B, delay(L), 0.0); N = shift(N, delay(L), 0.0)
    use = (N[..., 1] >= 48) & (B[..., 1] < B[..., 0])
    return np.where(use, bc, raw), use


# ---------------------------------------------------------------- statistics
def boot_diff(a, b, cols_group, rows, B=2000):
    """Mean of |a| − |b| (abs errors given) with a day-block bootstrap CI, overall and per group of columns."""
    d = a - b
    ok = np.isfinite(d)
    ok[~rows] = False
    out = {}
    days = np.unique(day[rows])
    groups = {'ALL': list(range(d.shape[1]))}
    for j, g in enumerate(cols_group):
        groups.setdefault(g, []).append(j)
    idx = rng0.integers(0, len(days), (B, len(days)))
    for g, cols in groups.items():
        sub = np.where(ok[:, cols], d[:, cols], 0.0); cnt = ok[:, cols]
        ds = np.array([sub[day == dd].sum() for dd in days]); dc = np.array([cnt[day == dd].sum() for dd in days])
        if dc.sum() == 0:
            continue
        m = ds.sum() / dc.sum()
        bs = ds[idx].sum(1) / np.maximum(dc[idx].sum(1), 1)
        out[g] = {'diff': round(float(m), 4), 'lo': round(float(np.percentile(bs, 2.5)), 4),
                  'hi': round(float(np.percentile(bs, 97.5)), 4), 'n': int(dc.sum())}
    return out


def mae(err, rows, cols):
    e = np.abs(err[rows][:, cols])
    return round(float(np.nanmean(e)), 4) if np.isfinite(e).any() else None


TEST = hours >= HALF
SEL = (hours >= WARM) & (hours < HALF)
R = {'stations': {SID[i]: {'cont': cont[i], 'role': role[i], 'lat': lat[i], 'lon': lon[i], 'elev': elev[i]} for i in range(S)}}

# ================================================================ Q4: alpha and n0 (self-learning, temperature)
print('Q4: decay and shrinkage')
MEM_DAYS = [3, 7, 14, 21, 30, 45]
alpha_of = lambda d: 1.0 / (d * 6)             # a segment gets 6 samples a day
q4 = {'alpha': {}, 'n0': {}}
for md in MEM_DAYS:
    a = alpha_of(md); sel, tst = [], []
    for L in LEADS:
        Fx, Fc = corrected('t', L, a, 0)
        bc, _ = mean_models(Fc); y = Y['t']
        sel.append(mae(bc - y, SEL, ANCH)); tst.append(mae(bc - y, TEST, ANCH))
    q4['alpha'][md] = {'select': round(float(np.mean(sel)), 4), 'test': round(float(np.mean(tst)), 4),
                       'perLeadTest': dict(zip(map(str, LEADS), tst))}
    print(f'  memory {md:2d} d: select {np.mean(sel):.4f}  test {np.mean(tst):.4f}')
# rule: the shortest memory within 0.1 % of the best on the selection half (the curve is flat beyond ~2 weeks, and a
# shorter memory follows the seasons, which 90 days cannot test)
best_sel = min(q4['alpha'][md]['select'] for md in MEM_DAYS)
best_md = min(md for md in MEM_DAYS if q4['alpha'][md]['select'] <= best_sel * 1.001)
ALPHA = alpha_of(best_md)
q4['chosenMemoryDays'] = best_md
N0S = [0, 3, 6, 12, 24, 48]
for n0 in N0S:
    res = {}
    for name, starts in (('select', [0, 8, 16, 24]), ('test', [45, 53, 61, 69])):
        vals = []
        for s0 in starts:
            rows = (hours >= s0 * 24) & (hours < (s0 + 14) * 24)
            for L in LEADS:
                Fx, Fc = corrected('t', L, ALPHA, n0, start=s0 * 24)
                bc, _ = mean_models(Fc); raw, _ = mean_models(Fx)
                vals.append((mae(bc - Y['t'], rows, ANCH), mae(raw - Y['t'], rows, ANCH)))
        res[name] = round(float(np.mean([v[0] for v in vals])), 4)
        res[name + 'Raw'] = round(float(np.mean([v[1] for v in vals])), 4)
    q4['n0'][n0] = res
    print(f'  n0 {n0:2d}: first-14-day MAE select {res["select"]:.4f} (raw {res["selectRaw"]:.4f})  test {res["test"]:.4f} (raw {res["testRaw"]:.4f})')
N0 = min(N0S, key=lambda n0: q4['n0'][n0]['select'])
q4['chosenN0'] = N0
R['q4'] = q4
print(f'  chosen: memory {best_md} d (alpha {ALPHA:.5f} per segment sample), n0 {N0}')

# ================================================================ Q3: how far can the bias travel
print('Q3: bias learned at airport B applied at airport A')
PAIRS = [(i, j) for i in range(S) for j in range(S) if i != j and DIST[i, j] <= 200]
dz_of = lambda i, j: abs(elev[i] - elev[j])
q3 = {'pairs': len(PAIRS), 'byDistance': {}, 'fit': {}}
# per pair and lead: r = raw mean error at A, beta = mean learned bias at B over the models available at A
rb = {}
for L in LEADS:
    Fx = F[('t', L)]
    B, N, _ = state('t', L, ALPHA)
    shr = np.where(N > 0, N / (N + N0), 0.0) if N0 else (N > 0).astype(float)
    C = B * shr
    raw, _ = mean_models(Fx)
    r = raw - Y['t']
    for i, j in PAIRS:
        avail = np.isfinite(Fx[:, i, :])
        beta = np.where(avail, C[:, j, :], np.nan)
        with np.errstate(invalid='ignore'):
            beta = np.nanmean(beta, -1)
        selfb = np.where(avail, C[:, i, :], np.nan)
        with np.errstate(invalid='ignore'):
            selfb = np.nanmean(selfb, -1)
        rb[(L, i, j)] = (r[:, i], beta, selfb)
bins = [(0, 30), (30, 60), (60, 100), (100, 150), (150, 200)]
for lo, hi in bins:
    ks, gain = [], []
    for (L, i, j), (r, beta, sb) in rb.items():
        if not (lo < DIST[i, j] <= hi):
            continue
        ok = SEL & np.isfinite(r) & np.isfinite(beta)
        if ok.sum() < 200:
            continue
        ks.append(float((r[ok] * beta[ok]).sum() / max((beta[ok] ** 2).sum(), 1e-9)))
        okt = TEST & np.isfinite(r) & np.isfinite(beta)
        gain.append((np.abs(r[okt]).mean(), np.abs(r[okt] - beta[okt]).mean()))
    if ks:
        q3['byDistance'][f'{lo}-{hi}'] = {'n': len(ks), 'kMedian': round(float(np.median(ks)), 3),
                                          'maeRaw': round(float(np.mean([g[0] for g in gain])), 4),
                                          'maeFullTransfer': round(float(np.mean([g[1] for g in gain])), 4)}
        print(f'  {lo:3d}-{hi:3d} km: {len(ks):4d} pair-leads, k* median {np.median(ks):.2f}, '
              f'MAE raw {np.mean([g[0] for g in gain]):.3f} -> full transfer {np.mean([g[1] for g in gain]):.3f}')
# grid fit of k = k0 * exp(-d/L - dz/H) on the first half (MSE; k0 in closed form per L, H), checked on the second
# half (MAE). k0 < 1 means that even at 0 km only part of a station's bias belongs to the place around it.
Ls = [10, 25, 50, 100, 200, 400, 800, 1e9]
Hs = [5, 10, 15, 25, 50, 100, 200, 400, 1e9]
SELD = {}
for key_, (r, beta, sb) in rb.items():
    ok = SEL & np.isfinite(r) & np.isfinite(beta)
    SELD[key_] = (float((r[ok] * beta[ok]).sum()), float((beta[ok] ** 2).sum()), float((r[ok] ** 2).sum()))
best = None
for Lk in Ls:
    for Hk in Hs:
        g = {key_: math.exp(-DIST[key_[1], key_[2]] / Lk - dz_of(key_[1], key_[2]) / Hk) for key_ in rb}
        k0 = sum(g[q] * SELD[q][0] for q in rb) / max(sum(g[q] ** 2 * SELD[q][1] for q in rb), 1e-9)
        k0 = min(1.0, max(0.0, k0))
        sse = sum(SELD[q][2] - 2 * k0 * g[q] * SELD[q][0] + (k0 * g[q]) ** 2 * SELD[q][1] for q in rb)
        if best is None or sse < best[0]:
            best = (sse, Lk, Hk, k0)
_, LK, HK, K0 = best
kfun = lambda i, j: K0 * math.exp(-DIST[i, j] / LK - dz_of(i, j) / HK)
tst = {'raw': [], 'fit': [], 'full': []}
for (L, i, j), (r, beta, sb) in rb.items():
    ok = TEST & np.isfinite(r) & np.isfinite(beta)
    tst['raw'].append(np.abs(r[ok]).mean()); tst['full'].append(np.abs(r[ok] - beta[ok]).mean())
    tst['fit'].append(np.abs(r[ok] - kfun(i, j) * beta[ok]).mean())
q3['fit'] = {'k0': round(K0, 3), 'L_km': LK if LK < 1e8 else None, 'H_m': HK if HK < 1e8 else None,
             'testMAE': {k: round(float(np.mean(v)), 4) for k, v in tst.items()}}
print(f'  fit: k0 = {K0:.3f}, L = {LK} km, H = {HK} m; test MAE raw {np.mean(tst["raw"]):.4f}, full {np.mean(tst["full"]):.4f}, fitted {np.mean(tst["fit"]):.4f}')
R['q3'] = q3

# nearest other airport within 200 km for each station (the realistic "learn from a nearby airport" setting)
NEAR = []
for i in range(S):
    cand = [(DIST[i, j], j) for j in range(S) if j != i and DIST[i, j] <= 200]
    NEAR.append(min(cand)[1] if cand else None)

# ================================================================ Q2, Q5, Q6: forecast skill per continent
print('Q2/Q5/Q6: forecasts')
q2 = {}
for k in ('t', 'td', 'ws'):
    for L in (LEADS if k == 't' else XLEADS):
        y = Y[k]
        Fx, Fc = corrected(k, L, ALPHA, N0)
        raw, _ = mean_models(Fx); bc, _ = mean_models(Fc)
        bcg, use = gate(raw, bc, y, L)
        bci = inv_shrunk(k, L, ALPHA, N0, Fc)
        _, Fc7 = corrected(k, L, ALPHA, N0, drop=CMA)
        bc7, _ = mean_models(Fc7)
        Fx7 = Fx.copy(); Fx7[:, :, CMA] = np.nan
        raw7, _ = mean_models(Fx7)
        common = np.isfinite(raw) & np.isfinite(bc) & np.isfinite(bci) & np.isfinite(bc7) & np.isfinite(y)
        methods = {'equal': raw, 'bc+equal': bc, 'bc+equal(gated)': bcg, 'bc+invMAE(shrunk)': bci,
                   'equal(noCMA)': raw7, 'bc+equal(noCMA)': bc7}
        if k == 't':
            # realistic: bias learned at the nearest other airport ≤ 200 km, shrunk by distance
            src = np.array([NEAR[i] if NEAR[i] is not None else i for i in range(S)])
            kf = np.array([kfun(i, NEAR[i]) if NEAR[i] is not None else 0.0 for i in range(S)])
            _, Fcn = corrected(k, L, ALPHA, N0, src=src, kfac=kf)
            bcn, _ = mean_models(Fcn)
            bcng, _ = gate(raw, bcn, y, L)
            methods['bc(neighbour)+equal'] = bcn
            methods['bc(neighbour)+equal(gated)'] = bcng
            methods['bc(neighbour)+invMAE(neighbour,shrunk)'] = inv_shrunk(k, L, ALPHA, N0, Fcn, src=src)
            methods['raw+invMAE(neighbour,shrunk)'] = inv_shrunk(k, L, ALPHA, N0, Fx, src=src)
            Fn7 = Fcn.copy(); Fn7[:, :, CMA] = np.nan
            methods['bc(neighbour)+equal(noCMA)'] = mean_models(Fn7)[0]
            # the package for a place without its own measurements: no GRAPES, bias and weights from the neighbour
            methods['final'] = inv_shrunk(k, L, ALPHA, N0, Fn7, src=src)
            methods['final(no bias)'] = inv_shrunk(k, L, ALPHA, N0, Fx7, src=src)
            common &= np.isfinite(bcn) & np.isfinite(methods['bc(neighbour)+invMAE(neighbour,shrunk)']) & np.isfinite(methods['final'])
        err = {m: np.where(common, v - y, np.nan) for m, v in methods.items()}
        ae = {m: np.abs(e) for m, e in err.items()}
        res = {'mae': {}, 'vsEqual': {}, 'cma': None, 'inv': None, 'gatedUse': round(float(use[TEST][:, ANCH].mean()), 3)}
        for m in methods:
            res['mae'][m] = {'ALL': mae(err[m], TEST, ANCH), **{c: mae(err[m], TEST, [i for i in ANCH if cont[i] == c]) for c in CONTS}}
        ag = [cont[i] for i in ANCH]
        sub = lambda X: X[:, ANCH]
        for m in methods:
            if m != 'equal':
                res['vsEqual'][m] = boot_diff(sub(ae[m]), sub(ae['equal']), ag, TEST)
        res['cma'] = boot_diff(sub(ae['bc+equal']), sub(ae['bc+equal(noCMA)']), ag, TEST)   # > 0: CMA makes it worse
        res['inv'] = boot_diff(sub(ae['bc+invMAE(shrunk)']), sub(ae['bc+equal']), ag, TEST)  # > 0: invMAE worse
        res['gate'] = boot_diff(sub(ae['bc+equal(gated)']), sub(ae['bc+equal']), ag, TEST)
        if k == 't':
            res['nbInv'] = boot_diff(sub(ae['bc(neighbour)+invMAE(neighbour,shrunk)']), sub(ae['bc(neighbour)+equal']), ag, TEST)
            res['nbCma'] = boot_diff(sub(ae['bc(neighbour)+equal']), sub(ae['bc(neighbour)+equal(noCMA)']), ag, TEST)
            res['finalVsEqual'] = boot_diff(sub(ae['final']), sub(ae['equal']), ag, TEST)
            res['finalVsEqualNoCMA'] = boot_diff(sub(ae['final']), sub(ae['equal(noCMA)']), ag, TEST)
            res['finalVsNoBias'] = boot_diff(sub(ae['final']), sub(ae['final(no bias)']), ag, TEST)
        q2[f'{k}/d{L}'] = res
        mm = res['mae']
        print(f'  {k:2s} d{L}: equal {mm["equal"]["ALL"]:.3f}  bc {mm["bc+equal"]["ALL"]:.3f}  gated {mm["bc+equal(gated)"]["ALL"]:.3f}'
              f'  inv {mm["bc+invMAE(shrunk)"]["ALL"]:.3f}  noCMA {mm["bc+equal(noCMA)"]["ALL"]:.3f}'
              + (f'  nb {mm["bc(neighbour)+equal"]["ALL"]:.3f}  nb+inv {mm["bc(neighbour)+invMAE(neighbour,shrunk)"]["ALL"]:.3f}'
                 f'  raw+nbInv {mm["raw+invMAE(neighbour,shrunk)"]["ALL"]:.3f}  nb noCMA {mm["bc(neighbour)+equal(noCMA)"]["ALL"]:.3f}' if k == 't' else ''))
R['q2'] = q2

# ================================================================ Q1: the observation weight with error correlation
print('Q1: current conditions, airport B as the observation for airport A')
PR = json.load(open(os.path.join(ROOT, 'src', 'core', 'fusion', 'priors.json'), encoding='utf-8'))['current']
VARM, RHOM = PR['modelError']['temp']['var'], PR['modelError']['temp']['rho']
S0, CO = PR['obsError']['temp']['s0'], PR['obsError']['temp']['c']
OPAIRS = [(i, j) for i in range(S) for j in range(S) if i != j and DIST[i, j] <= 60]
Fx0, Fc0 = F[('t', 0)], None
B0, N0_, _ = state('t', 0, ALPHA)
C0 = B0 * (np.where(N0_ > 0, N0_ / (N0_ + N0), 0.0) if N0 else (N0_ > 0).astype(float))
raw0, nmod = mean_models(Fx0)
P = len(OPAIRS)
y_ = np.full((T, P), np.nan); m_ = np.full((T, P), np.nan); mbc_ = np.full((T, P), np.nan); o_ = np.full((T, P), np.nan)
n_ = np.zeros((T, P)); d_ = np.zeros(P); dz_ = np.zeros(P); grp = []
for p, (i, j) in enumerate(OPAIRS):
    y_[:, p] = Y['t'][:, i]; m_[:, p] = raw0[:, i]; n_[:, p] = nmod[:, i]
    avail = np.isfinite(Fx0[:, i, :])
    with np.errstate(invalid='ignore'):
        beta = np.nanmean(np.where(avail, C0[:, j, :], np.nan), -1)
    mbc_[:, p] = raw0[:, i] - kfun(i, j) * np.nan_to_num(beta)
    o_[:, p] = Y['t'][:, j] + LAPSE * (elev[j] - elev[i])
    d_[p] = DIST[i, j]; dz_[p] = elev[j] - elev[i]
    grp.append('CN/HK/MO' if ST[i]['net'] in ('CN__ASOS', 'HK__ASOS', 'MO__ASOS') else
               'NY/NJ' if ST[i]['net'] in ('NY_ASOS', 'NJ_ASOS') else cont[i])
ok = np.isfinite(y_) & np.isfinite(m_) & np.isfinite(o_)
sig_m = VARM * (RHOM + (1 - RHOM) / np.maximum(n_, 1))
sig_o = (S0 + CO * np.sqrt(d_) + (0.5 * LAPSE * dz_) ** 2)[None, :] * np.ones((T, 1))
q1 = {'pairs': P, 'pairsByGroup': {g: grp.count(g) for g in sorted(set(grp))}, 'settings': {}}
DBINS = [(0, 15), (15, 30), (30, 60)]
for setting, mod in (('raw', m_), ('bc', mbc_)):
    eo = o_ - y_; em = mod - y_
    # correlation of the two errors, per-pair demeaned, on the first half; constant and by distance bin
    def rho(sel_cols):
        xs, ys = [], []
        for p in sel_cols:
            okp = ok[:, p] & (hours < HALF)
            if okp.sum() < 200:
                continue
            a = eo[okp, p]; b = em[okp, p]
            xs.append(a - a.mean()); ys.append(b - b.mean())
        if not xs:
            return None
        a = np.concatenate(xs); b = np.concatenate(ys)
        return float(np.corrcoef(a, b)[0, 1])
    rho_all = rho(range(P))
    rho_bin = {f'{lo}-{hi}': rho([p for p in range(P) if lo < d_[p] <= hi]) for lo, hi in DBINS}
    # model-error variance actually seen on the first half (for the "fitted σm²" variant)
    sel = ok & (hours[:, None] < HALF)
    msem = float(np.mean(em[sel] ** 2)); mseo = float(np.mean(eo[sel] ** 2))
    def share_new(rho_arr, sm):
        c = rho_arr * np.sqrt(sm * sig_o)
        w = (sm - c) / np.maximum(sm + sig_o - 2 * c, 1e-9)
        return np.clip(w, 0, 1)
    rho_d = np.zeros(P)
    for p in range(P):
        for lo, hi in DBINS:
            if lo < d_[p] <= hi:
                rho_d[p] = rho_bin[f'{lo}-{hi}'] if rho_bin[f'{lo}-{hi}'] is not None else rho_all
    W = {
        'modelOnly': np.zeros((T, P)),
        'equal': 1.0 / (n_ + 1),
        'current(rho=0)': sig_m / (sig_m + sig_o),
        'new(rho const)': share_new(np.full(P, rho_all)[None, :], sig_m),
        'new(rho by distance)': share_new(rho_d[None, :], sig_m),
    }
    if setting == 'bc':
        scale = msem / float(np.mean(sig_m[sel]))
        W['new(rho const, fitted σm²)'] = share_new(np.full(P, rho_all)[None, :], sig_m * scale)
    est = {k: np.where(ok, w * o_ + (1 - w) * mod, np.nan) for k, w in W.items()}
    ae = {k: np.abs(v - y_) for k, v in est.items()}
    rs = {'rho': round(rho_all, 3), 'rhoByDistance': {k: (round(v, 3) if v is not None else None) for k, v in rho_bin.items()},
          'mseModelFirstHalf': round(msem, 3), 'mseObsFirstHalf': round(mseo, 3), 'mae': {}, 'meanShare': {}, 'cmp': {}}
    for k in W:
        rs['mae'][k] = {'ALL': mae(est[k] - y_, TEST, list(range(P))),
                        **{g: mae(est[k] - y_, TEST, [p for p in range(P) if grp[p] == g]) for g in sorted(set(grp))}}
        rs['meanShare'][k] = round(float(np.nanmean(np.where(ok & TEST[:, None], W[k], np.nan))), 3)
    for k in W:
        if k.startswith('new'):
            rs['cmp'][k] = {'vsEqual': boot_diff(ae[k], ae['equal'], grp, TEST),
                            'vsModelOnly': boot_diff(ae[k], ae['modelOnly'], grp, TEST),
                            'vsCurrent': boot_diff(ae[k], ae['current(rho=0)'], grp, TEST)}
    rs['cmp']['equal'] = {'vsModelOnly': boot_diff(ae['equal'], ae['modelOnly'], grp, TEST),
                          'vsCurrent': boot_diff(ae['equal'], ae['current(rho=0)'], grp, TEST)}
    q1['settings'][setting] = rs
    print(f'  [{setting}] rho {rho_all:.3f} by distance {rs["rhoByDistance"]}')
    for k in W:
        print(f'    {k:28s} MAE {rs["mae"][k]["ALL"]:.4f}  mean obs share {rs["meanShare"][k]:.3f}')
R['q1'] = q1
R['params'] = {'memoryDays': best_md, 'alphaPerSegmentSample': ALPHA, 'n0': N0, 'k0': q3['fit']['k0'],
               'L_km': q3['fit']['L_km'], 'H_m': q3['fit']['H_m']}
json.dump(R, open(OUT, 'w', encoding='utf-8'), indent=1, default=float)
print('wrote', OUT)
