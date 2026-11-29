#!/usr/bin/env python3
"""Backtest #7: the height law of the bias transfer. Rules: PREREG.md.
Run: PYTHONIOENCODING=utf-8 python tools/backtest7/analyze.py
Reads debug/bt2-data.json.gz and tools/stations/.cache (selection.json, fc/, scan/). Output: debug/backtest7.json."""
import gzip, json, math, os, sys, warnings
import numpy as np

warnings.simplefilter('ignore')
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
HS = [10, 25, 50, 100, 200, 400, math.inf]
N0, ALPHA = 12.0, 1 / 126
rng = np.random.default_rng(20261129)


def learned(E, seg):
    """Shrunk bias after each hour for the segment of that hour (T, S, M)."""
    T, S, M = E.shape; ar = np.arange(S)
    num = np.zeros((S, 4, M)); den = num.copy(); cnt = num.copy(); C = np.zeros((T, S, M), np.float32)
    for t in range(T):
        g = seg[t]; e = E[t]; ok = np.isfinite(e)
        n_, d_ = num[ar, g], den[ar, g]
        num[ar, g] = np.where(ok, (1 - ALPHA) * n_ + ALPHA * np.where(ok, e, 0), n_)
        den[ar, g] = np.where(ok, (1 - ALPHA) * d_ + ALPHA, d_); cnt[ar, g] += ok
        d, n = den[ar, g], cnt[ar, g]
        C[t] = np.where(d > 0, num[ar, g] / np.where(d > 0, d, 1), 0) * n / (n + N0)
    return C


def parts(F, Y, C, pairs, lead):
    """r = raw mean error at target i, b = mean learned bias of source j over the models present at i (T, pairs)."""
    d = (lead + 1) * 24; Cd = np.zeros_like(C); Cd[d:] = C[:-d]
    r = np.full((len(Y), len(pairs)), np.nan); b = r.copy()
    for q, (i, j) in enumerate(pairs):
        ok = np.isfinite(F[:, i]); n = ok.sum(-1); use = n >= 3
        r[:, q] = np.where(use, np.nanmean(F[:, i], -1), np.nan) - Y[:, i]
        b[:, q] = np.where(use, np.where(ok, Cd[:, j], 0).sum(-1) / np.maximum(n, 1), np.nan)
    return r, b


def boot(d, day):
    ok = np.isfinite(d); days = np.unique(day[ok.any(1)])
    s = np.array([np.where(ok, d, 0)[day == x].sum() for x in days]); n = np.array([ok[day == x].sum() for x in days])
    i = rng.integers(0, len(days), (2000, len(days))); m = s[i].sum(1) / np.maximum(n[i].sum(1), 1)
    return [round(float(s.sum() / n.sum()), 4), round(float(np.percentile(m, 2.5)), 4), round(float(np.percentile(m, 97.5)), 4)]


R = {}
# ---------------------------------------------------------------- backtest #2 airports
D = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt2-data.json.gz'), 'rt', encoding='utf-8'))
T = D['days'] * 24; MODELS = [m for m in D['models'] if m != 'cma_grapes_global']
ids = sorted(D['stations']); st = [D['stations'][s] for s in ids]; S = len(st)
lat, lon, el = (np.array([float(s[k]) for s in st]) for k in ('lat', 'lon', 'elev'))
cont = np.array([s['cont'] for s in st]); scored = np.isin([s['role'] for s in st], ('anchor', 'neighbour'))
a = np.radians
dist = 2 * 6371 * np.arcsin(np.sqrt(np.minimum(1, np.sin(a(lat[:, None] - lat[None]) / 2) ** 2 + np.cos(a(lat[:, None]))
    * np.cos(a(lat[None])) * np.sin(a(lon[:, None] - lon[None]) / 2) ** 2)))
np.fill_diagonal(dist, 1e9)
Y = np.full((T, S), np.nan)
for j, s in enumerate(st):
    for h, v in s['obs'].items():
        if v.get('t') is not None:
            Y[int(h), j] = v['t']
day = np.arange(T) // 24; SEL, TEST = (day >= 15) & (day < 45), day >= 45
seg = (((np.arange(T)[:, None] % 24) + lon[None] / 15) % 24 // 6).astype(int)
PAIRS = [(i, j) for i in range(S) for j in range(S) if dist[i, j] <= 200]
DZ = np.array([el[i] - el[j] for i, j in PAIRS])
NEAR = [q for q, (i, j) in enumerate(PAIRS) if scored[i] and j == dist[i].argmin()]
P = {}
for L in (0, 1, 2, 4):
    F = np.full((T, S, len(MODELS)), np.nan)
    for j, s in enumerate(st):
        for m, name in enumerate(MODELS):
            v = s['fc']['t'].get(str(L), {}).get(name)
            if v:
                F[:, j, m] = [np.nan if x is None else x for x in v]
    P[L] = parts(F, Y, learned(F - Y[:, :, None], seg), PAIRS, L)
rb = sum(np.nansum((r * b)[SEL], 0) for r, b in P.values())
bb = sum(np.nansum(np.where(np.isfinite(r), b, np.nan)[SEL] ** 2, 0) for r, b in P.values())
g_of = lambda H, dz: np.exp(-np.abs(dz) / H)
K0 = {H: float((g_of(H, DZ) * rb).sum() / (g_of(H, DZ) ** 2 * bb).sum()) for H in HS}


def err(Pd, k, rows, cols):
    """|error| of the corrected mean for the given pairs, leads stacked along the columns"""
    out = []
    for r, b in Pd.values():
        e = np.abs(r[:, cols] - k[cols] * b[:, cols]); e[~rows] = np.nan; out.append(e)
    return np.concatenate(out, 1)


R['select'] = {}
for H in HS:
    m = [float(np.nanmean(err(P, K0[H] * g_of(H, DZ + e), SEL, NEAR))) for e in (0, 50, -50)]
    R['select'][str(H)] = {'k0': round(K0[H], 3), 'mae': [round(x, 4) for x in m], 'score': round(.9 * m[0] + .05 * m[1] + .05 * m[2], 5)}
    print('H', H, R['select'][str(H)])
best = min(v['score'] for v in R['select'].values())
CH = max(H for H in HS if R['select'][str(H)]['score'] <= best * 1.0005)
R['chosen'] = {'H': str(CH), 'k0': round(K0[CH], 2), 'k0Unknown': round(K0[math.inf], 2)}
print('chosen', R['chosen'])
kc, ku = R['chosen']['k0'], R['chosen']['k0Unknown']

# ---------------------------------------------------------------- independent set: non-airport targets (type O)
sys.path.insert(0, os.path.join(ROOT, 'tools', 'stations'))
import transfer as X  # noqa: E402  (loads truth and forecasts; its main() is not run)
tg = [(t, X.src_of(t, 'nM')) for t, ty in zip(X.TARGETS, X.TTYPE) if ty == 'O']
tg = [(t, j) for t, j in tg if j is not None]
XP = [(X.IDX[t], j) for t, j in tg]; XDZ = np.array([X.elev[i] - X.elev[j] for i, j in XP])
xc = np.array([X.STN[t]['cont'] for t, _ in tg]); xday = np.arange(X.AH) // 24; XR = xday >= 15
Q = {L: parts(X.F[L], X.Y, learned(X.F[L] - X.Y[:, :, None], X.seg), XP, L) for L in (0, 1, 2)}
print('independent targets', len(XP), {c: int((xc == c).sum()) for c in sorted(set(xc))}, '|dz| median', np.median(np.abs(XDZ)))
NC = cont[[PAIRS[q][0] for q in NEAR]]


def compare(name, new, old):
    """new/old: functions dz -> k"""
    out = {}
    for setname, Pd, dz, rows, cols, cc, dd in (('independent', Q, XDZ, XR, np.arange(len(XP)), xc, xday), ('bt2test', P, DZ, TEST, np.array(NEAR), NC, day)):
        en, eo = err(Pd, new(dz), rows, cols), err(Pd, old(dz), rows, cols)
        ct = np.tile(cc, len(Pd)); n = len(cols)
        out[setname] = {'old': round(float(np.nanmean(eo)), 4), 'new': round(float(np.nanmean(en)), 4), 'all': boot(en - eo, dd),
                        'lead': {f'd{L}': boot((en - eo)[:, k * n:(k + 1) * n], dd) for k, L in enumerate(Pd)},
                        'cont': {c: boot((en - eo)[:, ct == c], dd) for c in sorted(set(cc))}}
        print(name, setname, out[setname])
    R[name] = out
    return out


now = lambda dz: .49 * g_of(25, dz)
law = compare('law', lambda dz: kc * g_of(CH, dz), now)
unk = compare('unknown', lambda dz: np.full(len(dz), ku), lambda dz: np.zeros(len(dz)))
R['presentVsNone'] = compare('present vs none', now, lambda dz: np.zeros(len(dz)))
worse = lambda o: [c for c, v in o['cont'].items() if v[1] > 0]
R['adoptLaw'] = law['independent']['all'][2] < 0 and not worse(law['independent']) and law['bt2test']['all'][1] <= 0 and not worse(law['bt2test'])
R['adoptUnknown'] = unk['independent']['all'][2] < 0 and unk['bt2test']['all'][2] < 0 and not worse(unk['independent'])
print('adopt law:', R['adoptLaw'], '| adopt unknown k:', R['adoptUnknown'])
json.dump(R, open(os.path.join(ROOT, 'debug', 'backtest7.json'), 'w'), indent=1)
