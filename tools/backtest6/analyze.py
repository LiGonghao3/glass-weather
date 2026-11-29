#!/usr/bin/env python3
"""Backtest #6: sampling, memory and gate of the local correction on a PC that is not always on. Rules: PREREG.md.
Run: PYTHONIOENCODING=utf-8 python tools/backtest6/analyze.py   (reads debug/bt2-data.json.gz, debug/bt3-data.json.gz)
Output: debug/backtest6.json and a text summary."""
import gzip, json, os, time, warnings
import numpy as np

warnings.simplefilter('ignore')
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
load = lambda n: json.load(gzip.open(os.path.join(ROOT, 'debug', n), 'rt', encoding='utf-8'))
t0 = time.time()
log = lambda *a: print(f'[{time.time() - t0:5.0f}s]', *a, flush=True)
N0, K0, HM, GA = 12.0, 0.49, 25.0, 1 / (14 * 24)
BINS = {12: 24, 24: 48, 48: 72, 96: 120}          # lead bin -> end of the bin (the next configured lead)
SCHED = {'always': range(0, 24, 3), 'user': (15, 18, 21, 0, 3), 'office': (9, 12, 15, 18), 'evening': (19, 22)}
MINS = (24, 48, 96, 168, 336)
COLD, SEL = [45, 52, 59, 66], [0, 10, 20, 30]
rng = np.random.default_rng(20261129)


def stations(D):
    ids = sorted(D['stations']); st = [D['stations'][s] for s in ids]
    lat, lon, el = (np.array([float(s[k]) for s in st]) for k in ('lat', 'lon', 'elev'))
    a = np.radians
    d = 2 * 6371 * np.arcsin(np.sqrt(np.minimum(1, np.sin(a(lat[:, None] - lat[None]) / 2) ** 2 + np.cos(a(lat[:, None]))
        * np.cos(a(lat[None])) * np.sin(a(lon[:, None] - lon[None]) / 2) ** 2)))
    np.fill_diagonal(d, 1e9)
    role = np.array([s['role'] for s in st])
    return st, lon, el, d.argmin(1), d.min(1) <= 200, np.isin(role, ('anchor', 'neighbour')), np.array([s['cont'] for s in st])


def arr(st, var, L, models, T):
    out = np.full((T, len(st), len(models)), np.nan, np.float32)
    for j, s in enumerate(st):
        per = (s['fc'].get(var) or {}).get(str(L)) or {}
        for m, name in enumerate(models):
            if name in per:
                out[:, j, m] = [np.nan if v is None else v for v in per[name]]
    return out


def leads(T, lon, hours, L, hi):
    """h(t): hours between the valid hour and the latest fetch inside the bin (0 = none), per station."""
    lh = (np.arange(T)[:, None] + np.round(lon / 15).astype(int)[None]) % 24
    on = np.isin(lh, list(hours)); h = np.zeros(on.shape, int)
    for k in range(hi - 1, L - 1, -1):            # the smallest lead is assigned last, so the latest fetch wins
        ok = np.zeros_like(on); ok[k:] = on[:T - k]
        h[ok] = k
    return h


def boot(d, day):
    """mean and 95 % CI of d (T, S), whole days resampled"""
    ok = np.isfinite(d); days = np.unique(day[ok.any(1)])
    s = np.array([np.where(ok, d, 0)[day == x].sum() for x in days]); n = np.array([ok[day == x].sum() for x in days])
    i = rng.integers(0, len(days), (2000, len(days))); b = s[i].sum(1) / np.maximum(n[i].sum(1), 1)
    return [round(float(s.sum() / n.sum()), 4), round(float(np.percentile(b, 2.5)), 4), round(float(np.percentile(b, 97.5)), 4)]


def wmean(x, w):
    ok = np.isfinite(x) & np.isfinite(w) & (w > 0); n = ok.sum(-1)
    return np.where(n > 0, np.where(ok, x * w, 0).sum(-1) / np.maximum(np.where(ok, w, 0).sum(-1), 1e-12), np.nan), n


def gate_update(g, gn, raw, bc, used):
    for c, v in ((0, raw), (1, bc), (2, np.ones(len(gn)))):
        g[:, c] = np.where(used, (1 - GA) * g[:, c] + GA * np.where(used, v, 0), g[:, c])
    gn += used


D = load('bt2-data.json.gz'); T = D['days'] * 24; MODELS = D['models']; M = len(MODELS)
st, lon, el, nb, has, SC, cont = stations(D); S = len(st); aS = np.arange(S)
Y = np.full((T, S), np.nan, np.float32)
for j, s in enumerate(st):
    for h_, v in s['obs'].items():
        if v.get('t') is not None:
            Y[int(h_), j] = v['t']
OFF = [0, 1, 2, 4, 6]; F = {L: arr(st, 't', L, MODELS, T) for L in OFF}
seg = (((np.arange(T)[:, None] % 24) + lon[None] / 15) % 24 // 6).astype(int)
day = np.arange(T) // 24
PROD = np.array([m != 'cma_grapes_global' for m in MODELS])
EC = np.array([m == 'ecmwf_ifs' for m in MODELS])
GW = {'OLD': 1.0 + EC, 'NEW': PROD.astype(float)}   # weight of each model in the gate and skill means
kNB = K0 * np.exp(-np.abs(el - el[nb]) / HM)


def interp(h):
    X = np.full((T, S, M), np.nan, np.float32); x = h / 24
    for a, b in zip(OFF, OFF[1:]):
        w = ((x - a) / (b - a))[..., None]; hit = ((x >= a) & (x <= b) & (h > 0))[..., None]
        X = np.where(hit & (w == 0), F[a], np.where(hit & (w == 1), F[b], np.where(hit, (1 - w) * F[a] + w * F[b], X)))
    return X.astype(np.float32)


def run(X, h, L, var, start, end):
    """Learn hour by hour from `start`; the fused value as issued, for own and nb and every minSamples."""
    al = 1 / 84 if var == 'OLD' else 1 / 126
    gw = np.broadcast_to(GW[var], (S, M))
    num = np.zeros((S, 4, M)); den = num.copy(); ad = num.copy(); cnt = num.copy()
    g = np.zeros((S, 3)); gn = np.zeros(S)
    n_ = end - start
    sB, sN, sA = (np.zeros((n_, S, 4, M), np.float32) for _ in range(3))
    sD, sG = np.zeros((n_, S)), np.zeros((n_, S))
    out = {w: {m: np.full((T, S), np.nan, np.float32) for m in MINS} for w in ('own', 'nb')}
    for t in range(start, end):
        hh = h[t]; i = t - hh - start; live = (hh > 0) & (i >= 0); q = np.maximum(i, 0); sg = seg[t]; x = X[t]
        for w, src, k in (('own', aS, np.ones(S)), ('nb', nb, kNB)):
            B, N, A = sB[q, src, sg], sN[q, src, sg], sA[q, src, sg]
            C = np.where(N > 0, B * N / (N + N0), 0) * k[:, None]
            inv = np.where((N > 0) & np.isfinite(x), 1 / np.maximum(A, .3) ** 2, np.nan)
            mi, _ = wmean(inv, gw)
            step = np.where(np.isfinite(inv), .5 * inv / mi[:, None] - .5, 0)
            lw = (1 + N / (N + N0) * np.where(np.isfinite(step), step, 0)) * PROD
            raw, n = wmean(x, lw); bc, _ = wmean(x - C, lw)
            for ms in MINS:
                use = (sG[q, src] >= ms) & (sD[q, src] < 0)
                out[w][ms][t] = np.where(live & (n >= 3), np.where(use, bc, raw), np.nan)
            if w == 'own':
                Cown = C
        y = Y[t]; learn = live & np.isfinite(y) & ((hh == L) if var == 'OLD' else True)
        e = x - y[:, None]; ok = np.isfinite(e) & (np.abs(e) <= 15) & learn[:, None]; e0 = np.where(ok, e, 0)
        r, rn = wmean(np.where(ok, x, np.nan), gw); b, _ = wmean(np.where(ok, x - Cown, np.nan), gw)
        gate_update(g, gn, np.abs(r - y), np.abs(b - y), rn > 0)
        nu, de, a_, c_ = num[aS, sg], den[aS, sg], ad[aS, sg], cnt[aS, sg]
        bp = np.where(de > 0, nu / np.where(de > 0, de, 1), 0)
        num[aS, sg] = np.where(ok, (1 - al) * nu + al * e0, nu)
        ad[aS, sg] = np.where(ok, (1 - al) * a_ + al * np.abs(e0 - bp), a_)
        den[aS, sg] = np.where(ok, (1 - al) * de + al, de); cnt[aS, sg] = c_ + ok
        p = t - start; dd = np.where(den > 0, den, 1)
        sB[p], sN[p], sA[p] = num / dd, cnt, ad / dd
        sD[p] = (g[:, 1] - g[:, 0]) / np.where(g[:, 2] > 0, g[:, 2], 1); sG[p] = gn
    return out


def err(o, rows, w):
    e = np.abs(o - Y); e[~rows] = np.nan; e[:, ~SC] = np.nan
    return e[:, has] if w == 'nb' else e


R = {'warm': {}, 'cold': {}, 'select': {}, 'pop': {}}
sel = {m: [0.0, 0] for m in MINS}
KEEP, G24 = {}, {}
for p, hrs in SCHED.items():
    for L, hi in BINS.items():
        h = leads(T, lon, hrs, L, hi); X = interp(h)
        for var in ('OLD', 'NEW'):
            o = run(X, h, L, var, 0, T)
            for w in ('own', 'nb'):
                KEEP[(p, L, var, w, 'warm')] = err(o[w][48], day >= 45, w)
                if var == 'NEW':
                    G24.setdefault(('warm', w), []).append(err(o[w][24], day >= 45, w) - KEEP[(p, L, var, w, 'warm')])
            parts = {'own': [], 'nb': []}
            for s0 in COLD:
                o = run(X, h, L, var, s0 * 24, (s0 + 14) * 24)
                for w in parts:
                    parts[w].append(err(o[w][48], (day >= s0) & (day < s0 + 14), w))
                    if var == 'NEW':
                        G24.setdefault(('cold', w), []).append(err(o[w][24], (day >= s0) & (day < s0 + 14), w) - parts[w][-1])
            for w in parts:
                KEEP[(p, L, var, w, 'cold')] = np.concatenate(parts[w], 1)
            if var == 'NEW':
                for s0 in SEL:
                    o = run(X, h, L, var, s0 * 24, (s0 + 14) * 24)
                    for w in ('own', 'nb'):
                        for m in MINS:
                            e = err(o[w][m], (day >= s0) & (day < s0 + 14), w)
                            sel[m][0] += float(np.nansum(e)); sel[m][1] += int(np.isfinite(e).sum())
        log('done', p, L)
for part in ('warm', 'cold'):
    for p in SCHED:
        for w in ('own', 'nb'):
            old, new = (np.concatenate([KEEP[(p, L, v, w, part)] for L in BINS], 1) for v in ('OLD', 'NEW'))
            row = {'old': round(float(np.nanmean(old)), 4), 'new': round(float(np.nanmean(new)), 4), 'diff': boot(new - old, day)}
            for L in BINS:
                a, b = KEEP[(p, L, 'OLD', w, part)], KEEP[(p, L, 'NEW', w, part)]
                row[f'h{L}'] = [round(float(np.nanmean(a)), 4), round(float(np.nanmean(b)), 4)] + boot(b - a, day)
            cc = cont[has] if w == 'nb' else cont; cc = np.tile(cc, new.shape[1] // len(cc))
            row['cont'] = {c: boot((new - old)[:, cc == c], day) for c in sorted(set(cont))}
            R[part][f'{p}/{w}'] = row
            log(part, p, w, row['old'], '->', row['new'], row['diff'], {k: v for k, v in row.items() if k.startswith('h')},
                'worse:', {c: v for c, v in row['cont'].items() if v[1] > 0})
R['select'] = {m: round(a / b, 5) for m, (a, b) in sel.items()}
# the choice of part 3 (24), checked on the test half: 24 minus 48, all schedules and bins pooled
for k, v in G24.items():
    d = np.concatenate(v, 1); cc = cont[has] if k[1] == 'nb' else cont; cc = np.tile(cc, d.shape[1] // len(cc))
    R['min24minus48/' + '/'.join(k)] = row = {'all': boot(d, day), 'cont': {c: boot(d[:, cc == c], day) for c in sorted(set(cont))}}
    log('24 minus 48 on the test half', k, row)
log('minSamples (selection cold starts):', R['select'])

# ---------------------------------------------------------------- precipitation probability
D3 = load('bt3-data.json.gz'); st, lon, el, nb, has, SC, cont = stations(D3); S = len(st); aS = np.arange(S)
dry = np.array([not any(o['wet'] for o in s['obs'].values()) for s in st]); SC = SC & ~dry; has = has & ~dry[nb]
W = np.full((T, S), np.nan)
for j, s in enumerate(st):
    for h_, o in s['obs'].items():
        W[int(h_), j] = o['wet']
P_ = arr(st, 'pop', 0, D3['models'], T).astype(float)
PM = [m for m in range(P_.shape[2]) if np.isfinite(P_[:, :, m]).mean() > .5]
Pp = P_[:, :, PM]; K = len(PM)
PEC = np.array([D3['models'][m] == 'ecmwf_ifs' for m in PM])
EDGE = np.array([.5, 10, 20, 30, 40, 50, 60, 70, 80, 90]); BI = np.digitize(np.nan_to_num(Pp), EDGE, right=True)
PA = 1 / (45 * 24)


def prun(h, L, var, start, end):
    gw = np.broadcast_to(1.0 + PEC if var == 'OLD' else np.ones(K), (S, K)); n_ = end - start
    num = np.zeros((S, K, 11)); den = num.copy(); g = np.zeros((S, 3)); gn = np.zeros(S)
    sn, sd = (np.zeros((n_, S, K, 11), np.float32) for _ in range(2)); sg_, sc = np.zeros((n_, S)), np.zeros((n_, S))
    out = {w: np.full((T, S), np.nan) for w in ('own', 'nb')}; I = np.arange(K)[None, :]
    for t in range(start, end):
        hh = h[t]; i = t - hh - start; live = (hh > 0) & (i >= 0); q = np.maximum(i, 0); x = Pp[t]; b = BI[t]
        for w, src, k in (('own', aS, 1.0), ('nb', nb, .57)):
            u, d = sn[q[:, None], src[:, None], I, b], sd[q[:, None], src[:, None], I, b]
            n = d / PA; sh = np.where(d > 0, 100 * u / np.where(d > 0, d, 1) * n / (n + 3), 0)
            use = (sc[q, src] >= 48) & (sg_[q, src] < 0)
            c = np.clip(x - k * sh, 0, 100)
            out[w][t] = np.where(live, np.nanmean(np.where(use[:, None], c, x), 1) / 100, np.nan)
            if w == 'own':
                own = c
        num *= 1 - PA; den *= 1 - PA
        y = W[t]; ok = np.isfinite(x) & (live & np.isfinite(y) & ((hh == L) if var == 'OLD' else True))[:, None]
        r, rn = wmean(np.where(ok, x, np.nan), gw); bb, _ = wmean(np.where(ok, own, np.nan), gw)
        gate_update(g, gn, (r / 100 - y) ** 2, (bb / 100 - y) ** 2, rn > 0)
        num[aS[:, None], I, b] += np.where(ok, PA * (x / 100 - y[:, None]), 0); den[aS[:, None], I, b] += np.where(ok, PA, 0)
        p = t - start; sn[p], sd[p], sc[p] = num, den, gn
        sg_[p] = (g[:, 1] - g[:, 0]) / np.where(g[:, 2] > 0, g[:, 2], 1)
    return out


for p, hrs in SCHED.items():
    acc = {}
    for L in (12, 24):
        h = leads(T, lon, hrs, L, BINS[L])
        for var in ('OLD', 'NEW'):
            for part, starts in (('warm', [0]), ('cold', COLD)):
                for s0 in starts:
                    o = prun(h, L, var, s0 * 24, T if part == 'warm' else (s0 + 14) * 24)
                    rows = day >= 45 if part == 'warm' else (day >= s0) & (day < s0 + 14)
                    for w in o:
                        e = (o[w] - W) ** 2; e[~rows] = np.nan; e[:, ~(SC & has if w == 'nb' else SC)] = np.nan
                        acc.setdefault((part, w, var), []).append(e)
    for part in ('warm', 'cold'):
        for w in ('own', 'nb'):
            a, b = (np.concatenate(acc[(part, w, v)], 1) for v in ('OLD', 'NEW'))
            cc = np.tile(cont, a.shape[1] // S)
            row = {'old': round(float(np.nanmean(a)), 5), 'new': round(float(np.nanmean(b)), 5), 'diff': boot(b - a, day),
                   'cont': {c: boot((b - a)[:, cc == c], day) for c in sorted(set(cont))}}
            R['pop'][f'{part}/{p}/{w}'] = row
            log('pop', part, p, w, row['old'], '->', row['new'], row['diff'], 'worse:', {c: v for c, v in row['cont'].items() if v[1] > 0})
json.dump(R, open(os.path.join(ROOT, 'debug', 'backtest6.json'), 'w'), indent=1)
log('end')
