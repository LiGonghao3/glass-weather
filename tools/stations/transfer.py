#!/usr/bin/env python3
"""Step 7: does a nearer / lower non-airport station make a better learning source than the nearest METAR airport?

Repeats the backtest-2 transfer question (docs/backtest-2.md, question 3 and the "not at the airport" table) with the
targets and sources chosen by select_sites.py. Truth everywhere is GHCNh (NOAA NCEI), so airports and SYNOP stations
are measured the same way. Forecasts: fetch_fc.py (7 models, GRAPES left out as in the engine; d0, d1, d2).

Pre-registered (written before the first run):
  * Learning as in bias.js / backtest-2: decaying mean of (forecast - truth) per station x lead x model x local 6-hour
    segment, memory 21 days, shrink n/(n+12), no peeking (a forecast issued N days ahead only uses errors at least
    (N+1)·24 h old). One change, because SYNOP stations report every 1-6 h: the decay is by time (every hour all
    cells lose 1/(21·24) of their weight, as backtest-3 recommends) instead of by sample, so a 3-hourly station keeps
    a 21-day memory too. n is the raw count, as in bias.js.
  * Applied correction at target A from source B = bias_B · n/(n+12) · k, k = 0.49·exp(-|dz|/25 m) (backtest-2 fit),
    averaged over the models present at A; scored as the MAE of the equal-weight mean of the corrected models.
  * Strategies (S-names are used in the report):
      none  : no correction
      nM    : nearest METAR station <= 200 km (the engine today)
      zM    : the METAR station with the smallest |dz| <= 200 km
      nU/zU : the same over METAR + all eligible non-METAR stations (GHCNh: SYNOP + national networks)
      nR/zR : the same over METAR + realtime SYNOP stations only (what a client can get from the GTS feed)
      self  : learned at the target itself (upper bound; k = 1)
      zUlate: zU, but a non-METAR source only knows errors >= 120 h old (GHCNh delivers ~95 % within 120 h);
              robustness check added after the first run, not part of the decision rule
    Between nU and zU (and between nR and zR) the one with the lower first-half MAE (d0-d2, all targets) is kept.
    The k law is also refitted on the first half separately for METAR and non-METAR sources (k0 per kind, shared H);
    used only if it lowers the first-half MAE. (Added after the first run on part of the data, before looking at the
    final numbers: the refit k is applied to nM as well, so "adding stations" and "changing k" are measured apart.)
  * Decision rule: adding non-airport stations is recommended where the kept union strategy beats nM on the second
    half (day-block bootstrap 95 % CI below 0) for the off-airport targets (types O and N together) at d0-d2, and no
    continent and no target type is significantly worse at any lead. Otherwise: don't add (or add only where it
    passes, e.g. "no airport within 200 km").
Output: .cache/transfer.json and a text summary.
"""
import gzip, json, math, os, sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, CONTS, hav  # noqa: E402

A0, AH = 4 * 24, 86 * 24
HALF = AH // 2
WARM = 15 * 24
LEADS = [0, 1, 2]
MODELS = ['ecmwf_ifs', 'gfs_seamless', 'icon_seamless', 'jma_seamless', 'ukmo_seamless', 'meteofrance_seamless',
          'gem_seamless']
MEMORY_DAYS, N0, K0, H = 21, 12, 0.49, 25.0
GROSS = 12.0           # QC: drop truth farther than this from the d0 model mean (degC)
rng = np.random.default_rng(20261120)

sel = json.load(open(os.path.join(CACHE, 'selection.json')))
TG, STN = sel['targets'], sel['stations']
SID = sorted(s for s in STN if os.path.exists(os.path.join(CACHE, 'fc', s + '.json.gz')))
IDX = {s: i for i, s in enumerate(SID)}
S = len(SID)
lat = np.array([STN[s]['lat'] for s in SID]); lon = np.array([STN[s]['lon'] for s in SID])
elev = np.array([STN[s]['elev'] for s in SID], float)
kind = [STN[s]['kind'] for s in SID]

# ---------------------------------------------------------------- arrays: truth Y (T,S), forecasts F[L] (T,S,M)
Y = np.full((AH, S), np.nan)
for j, s in enumerate(SID):
    z = np.load(os.path.join(CACHE, 'scan', s + '.npz'))
    t = z['temp'][A0:A0 + AH].astype(float); fl = z['flag'][A0:A0 + AH]
    Y[:, j] = np.where(fl == 0, t, np.nan)
F = {L: np.full((AH, S, len(MODELS)), np.nan) for L in LEADS}
for j, s in enumerate(SID):
    d = json.load(gzip.open(os.path.join(CACHE, 'fc', s + '.json.gz'), 'rt'))['fc'].get('t', {})
    for L in LEADS:
        for m, name in enumerate(MODELS):
            v = d.get(str(L), {}).get(name)
            if v:
                F[L][:, j, m] = np.array([np.nan if x is None else x for x in v[:AH]], float)
raw0 = np.nanmean(F[0], -1)
gross = np.isfinite(Y) & (np.abs(Y - raw0) > GROSS)
QC = {'grossRemoved': int(gross.sum()), 'truthHours': int(np.isfinite(Y).sum())}
Y[gross] = np.nan

hours = np.arange(AH)
seg = (((hours[:, None] % 24) + lon[None, :] / 15.0) % 24 // 6).astype(int)
day = hours // 24
TEST = hours >= HALF
SEL = (hours >= WARM) & (hours < HALF)


def learn(E):
    """Time-decayed bias per station x model x segment; returns bias B and raw count N valid after each hour."""
    T_, S_, M_ = E.shape
    keep = 1.0 - 1.0 / (MEMORY_DAYS * 24)
    num = np.zeros((S_, 4, M_)); den = np.zeros((S_, 4, M_)); cnt = np.zeros((S_, 4, M_))
    B = np.zeros((T_, S_, M_)); N = np.zeros((T_, S_, M_))
    ar = np.arange(S_)
    for t in range(T_):
        num *= keep; den *= keep
        g = seg[t]
        e = E[t]; ok = np.isfinite(e)
        num[ar, g] += np.where(ok, e, 0.0); den[ar, g] += ok; cnt[ar, g] += ok
        pos = den[ar, g] > 0
        B[t] = np.where(pos, num[ar, g] / np.where(pos, den[ar, g], 1), 0.0)
        N[t] = cnt[ar, g]
    return B, N


def shift(X, d):
    out = np.zeros_like(X)
    out[d:] = X[:-d]
    return out


CORR, CORR_LATE = {}, {}
LATE = 120
for L in LEADS:
    B, N = learn(F[L] - Y[:, :, None])
    d = (L + 1) * 24
    CORR[L] = shift(B * (N / (N + N0)), d)          # usable correction per station x model at each hour
    # robustness: a source whose data arrive late (GHCNh: ~95 % of reports within 120 h) only knows errors that are
    # at least max((N+1)·24, LATE) hours old
    CORR_LATE[L] = shift(B * (N / (N + N0)), max(d, LATE))


def kfac(i, j, k0=K0, hh=H):
    return k0 * math.exp(-abs(elev[i] - elev[j]) / hh)


def corrected_err(L, i, j, k, late=False):
    """Error of the equal mean of models at target i corrected with source j's learned bias times k.

    mean_m(F - k·C) over the models present at i = mean(F) - k·mean(C over those models), so the two means are
    computed once per (lead, target, source) and any k costs one multiply (the k grid below relies on this)."""
    key = (L, i, j, late)
    if key not in _PARTS:
        CC = CORR_LATE if late else CORR
        Fi = F[L][:, i, :]
        ok = np.isfinite(Fi)
        n = ok.sum(-1)
        with np.errstate(invalid='ignore'):
            rm = np.where(n >= 3, np.nanmean(Fi, -1), np.nan)
            cb = (np.where(ok, CC[L][:, j, :], 0.0).sum(-1) / np.maximum(n, 1)) if j is not None else np.zeros(AH)
        _PARTS[key] = (rm, cb)
    rm, cb = _PARTS[key]
    return rm - k * cb - Y[:, i]


_PARTS = {}


# only targets whose own forecasts and all candidate sources' forecasts are present (no silent fallbacks)
TARGETS = [t for t in TG if t in IDX and all(x in IDX for x in TG[t]['sources'].values())]
TI = [IDX[t] for t in TARGETS]
TTYPE = [TG[t]['type'] for t in TARGETS]
TCONT = [STN[t]['cont'] for t in TARGETS]


def src_of(t, strat):
    s = TG[t]['sources']
    cand = {'nM': ['nM'], 'zM': ['zM'], 'nU': ['nM', 'nX'], 'zU': ['zM', 'zX'], 'nR': ['nM', 'nR'], 'zR': ['zM', 'zR']}[strat]
    c = [s[k] for k in cand if k in s and s[k] in IDX]
    if not c:
        return None
    i = IDX[t]
    if strat.startswith('n'):
        return IDX[min(c, key=lambda x: hav(lat[i], lon[i], STN[x]['lat'], STN[x]['lon']))]
    return IDX[min(c, key=lambda x: (abs(STN[x]['elev'] - elev[i]), hav(lat[i], lon[i], STN[x]['lat'], STN[x]['lon'])))]


def errors(strat, L, kmode=None):
    E = np.full((AH, len(TARGETS)), np.nan)
    for c, t in enumerate(TARGETS):
        i = IDX[t]
        if strat == 'none':
            E[:, c] = corrected_err(L, i, None, 0)
        elif strat == 'self':
            E[:, c] = corrected_err(L, i, i, 1.0)
        else:
            late = strat.endswith('late')
            j = src_of(t, strat[:-4] if late else strat)
            if j is None:
                E[:, c] = corrected_err(L, i, None, 0)
            else:
                k = kmode(i, j) if kmode else kfac(i, j)
                E[:, c] = corrected_err(L, i, j, k, late and kind[j] != 'metar')
    return E


def boot(a, b, groups, rows, B=2000):
    d = np.abs(a) - np.abs(b)
    ok = np.isfinite(d) & rows[:, None]
    days = np.unique(day[rows])
    idx = rng.integers(0, len(days), (B, len(days)))
    out = {}
    gl = {'ALL': list(range(d.shape[1]))}
    for c, g in enumerate(groups):
        for key in g:
            gl.setdefault(key, []).append(c)
    for g, cols in gl.items():
        sub = np.where(ok[:, cols], d[:, cols], 0.0); cnt = ok[:, cols]
        ds = np.array([sub[day == x].sum() for x in days]); dc = np.array([cnt[day == x].sum() for x in days])
        if dc.sum() == 0:
            continue
        bs = ds[idx].sum(1) / np.maximum(dc[idx].sum(1), 1)
        out[g] = {'diff': round(float(ds.sum() / dc.sum()), 4), 'lo': round(float(np.percentile(bs, 2.5)), 4),
                  'hi': round(float(np.percentile(bs, 97.5)), 4), 'n': int(dc.sum())}
    return out


def mae(E, rows, cols):
    e = np.abs(E[rows][:, cols])
    return round(float(np.nanmean(e)), 4) if np.isfinite(e).any() else None


def main():
    common_ok = None
    STRATS = ['none', 'nM', 'zM', 'nU', 'zU', 'nR', 'zR', 'self', 'zUlate']
    ERR = {(s, L): errors(s, L) for s in STRATS for L in LEADS}
    # score only where every strategy has a value
    common_ok = np.ones((AH, len(TARGETS)), bool)
    for v in ERR.values():
        common_ok &= np.isfinite(v)
    ERR = {k: np.where(common_ok, v, np.nan) for k, v in ERR.items()}
    R = {'targets': len(TARGETS), 'byType': {t: TTYPE.count(t) for t in 'AON'}, 'qc': QC,
         'stations': S, 'sourceStats': {}, 'mae': {}, 'select': {}, 'cmp': {}}
    # source statistics (distance, |dz|) per strategy
    for s in ['nM', 'zM', 'nU', 'zU', 'nR', 'zR']:
        dd, zz, kinds, none = [], [], {}, 0
        for t in TARGETS:
            j = src_of(t, s); i = IDX[t]
            if j is None:
                none += 1; continue
            dd.append(hav(lat[i], lon[i], lat[j], lon[j])); zz.append(abs(elev[i] - elev[j]))
            kinds[kind[j]] = kinds.get(kind[j], 0) + 1
        R['sourceStats'][s] = {'noSource': none, 'medKm': round(float(np.median(dd)), 1) if dd else None,
                               'medDz': round(float(np.median(zz)), 1) if zz else None, 'kinds': kinds}
    groups = [[TTYPE[c], TCONT[c], 'off' if TTYPE[c] in 'ON' else 'air'] for c in range(len(TARGETS))]
    allc = list(range(len(TARGETS)))
    off = [c for c in allc if TTYPE[c] in 'ON']
    for (s, L), E in ERR.items():
        R['mae'][f'{s}/d{L}'] = {'ALL': mae(E, TEST, allc), 'off': mae(E, TEST, off),
                                 **{g: mae(E, TEST, [c for c in allc if TTYPE[c] == g]) for g in 'AON'},
                                 **{g: mae(E, TEST, [c for c in allc if TCONT[c] == g]) for g in CONTS}}
    # first-half choice between nearest and lowest-|dz|
    for a, b in (('nU', 'zU'), ('nR', 'zR'), ('nM', 'zM')):
        fa = np.mean([mae(ERR[(a, L)], SEL, allc) for L in (0, 1, 2)])
        fb = np.mean([mae(ERR[(b, L)], SEL, allc) for L in (0, 1, 2)])
        R['select'][f'{a}|{b}'] = {a: round(fa, 4), b: round(fb, 4), 'kept': a if fa <= fb else b}
    # refit k per source kind on the first half (k0 per kind, shared H), scored with the kept union strategy
    kept = R['select']['nU|zU']['kept']; keptR = R['select']['nR|zR']['kept']
    best = None
    for hh in [10, 15, 25, 50, 100, 200, 400, 1e9]:
        for k0m in np.arange(0.0, 1.51, 0.1):
            for k0x in np.arange(0.0, 1.51, 0.1):
                km = lambda i, j: (k0m if kind[j] == 'metar' else k0x) * math.exp(-abs(elev[i] - elev[j]) / hh)
                sc = sum(mae(np.where(common_ok, errors(kept, L, km), np.nan), SEL, allc) for L in (0, 1, 2))
                if best is None or sc < best[0]:
                    best = (sc, hh, k0m, k0x)
    R['kRefit'] = {'H': best[1] if best[1] < 1e8 else None, 'k0Metar': round(best[2], 2), 'k0NonMetar': round(best[3], 2)}
    km = lambda i, j: (best[2] if kind[j] == 'metar' else best[3]) * math.exp(-abs(elev[i] - elev[j]) / best[1])
    base_sel = np.mean([mae(ERR[(kept, L)], SEL, allc) for L in (0, 1, 2)])
    REF = {(s, L): np.where(common_ok, errors(s, L, km), np.nan) for s in ('nM', 'zM', kept, keptR) for L in LEADS}
    ref_sel = np.mean([mae(REF[(kept, L)], SEL, allc) for L in (0, 1, 2)])
    R['kRefit']['firstHalf'] = {'default': round(base_sel, 4), 'refit': round(ref_sel, 4), 'used': bool(ref_sel < base_sel)}
    print('k refit:', R['kRefit'], flush=True)
    for (s, L), E in REF.items():
        R['mae'][f'{s}(refit)/d{L}'] = {'ALL': mae(E, TEST, allc), 'off': mae(E, TEST, off),
                                        **{g: mae(E, TEST, [c for c in allc if TTYPE[c] == g]) for g in 'AON'},
                                        **{g: mae(E, TEST, [c for c in allc if TCONT[c] == g]) for g in CONTS}}
    for L in LEADS:
        c = {}
        c[f'{kept}-nM'] = boot(ERR[(kept, L)], ERR[('nM', L)], groups, TEST)
        c[f'{keptR}-nM'] = boot(ERR[(keptR, L)], ERR[('nM', L)], groups, TEST)
        c['nM-none'] = boot(ERR[('nM', L)], ERR[('none', L)], groups, TEST)
        c[f'{kept}-none'] = boot(ERR[(kept, L)], ERR[('none', L)], groups, TEST)
        c['zM-nM'] = boot(ERR[('zM', L)], ERR[('nM', L)], groups, TEST)
        c['self-nM'] = boot(ERR[('self', L)], ERR[('nM', L)], groups, TEST)
        c['zUlate-nM'] = boot(ERR[('zUlate', L)], ERR[('nM', L)], groups, TEST)
        # like for like with the refitted k law: the effect of adding stations alone, and of the k law alone
        c[f'{kept}(refit)-nM(refit)'] = boot(REF[(kept, L)], REF[('nM', L)], groups, TEST)
        c[f'{keptR}(refit)-nM(refit)'] = boot(REF[(keptR, L)], REF[('nM', L)], groups, TEST)
        c['zM(refit)-nM(refit)'] = boot(REF[('zM', L)], REF[('nM', L)], groups, TEST)
        c['nM(refit)-nM'] = boot(REF[('nM', L)], ERR[('nM', L)], groups, TEST)
        c[f'{kept}(refit)-nM'] = boot(REF[(kept, L)], ERR[('nM', L)], groups, TEST)
        R['cmp'][f'd{L}'] = c
        m = R['mae']
        print(f'd{L}: MAE off-airport  none {m[f"none/d{L}"]["off"]}  nM {m[f"nM/d{L}"]["off"]}  zM {m[f"zM/d{L}"]["off"]}'
              f'  nU {m[f"nU/d{L}"]["off"]}  zU {m[f"zU/d{L}"]["off"]}  nR {m[f"nR/d{L}"]["off"]}  zR {m[f"zR/d{L}"]["off"]}'
              f'  self {m[f"self/d{L}"]["off"]} | refit: nM {m[f"nM(refit)/d{L}"]["off"]} {kept} {m[f"{kept}(refit)/d{L}"]["off"]}', flush=True)
        for key in (f'{kept}-nM', f'{kept}(refit)-nM(refit)', f'{keptR}(refit)-nM(refit)', 'nM(refit)-nM'):
            print(f'     {key}: ' + ', '.join(f'{g} {v["diff"]:+.3f} [{v["lo"]:+.3f},{v["hi"]:+.3f}]' for g, v in c[key].items()), flush=True)
    print(json.dumps({'select': R['select'], 'kRefit': R['kRefit'], 'sourceStats': R['sourceStats'], 'qc': QC}, indent=1))
    json.dump(R, open(os.path.join(CACHE, 'transfer.json'), 'w'), indent=1)


if __name__ == '__main__':
    main()
