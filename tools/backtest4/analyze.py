#!/usr/bin/env python3
"""Backtest #4, step 2: which rule puts the right SKY CONDITION on the card? (docs/backtest-4.md)

Input: debug/bt4-data.json.gz (tools/backtest4/fetch.py) and debug/bt3-data.json.gz (hourly precipitation amounts
issued 0..6 days ahead and the hourly wet/dry truth of backtest #3). Output: debug/backtest4.json and a text log.

Everything below was fixed before looking at any result.

Classes on the card: 0 clear, 1 few, 2 partly, 3 overcast (the product has no separate "cloudy": codes.js has these
four dry sky levels), 4 fog, 5 haze/dust, 6 wet (any precipitation category; which one is not scored here).

Truth (the airport's own METAR, the report nearest the full hour within 15 minutes):
  * 'sky' (primary): wet if metarToCat() gives a precipitation category; fog if a present-weather group has FG
    (not VC) or the sky is VV (sky obscured); otherwise the sky level of the highest cover (CAVOK SKC CLR NSC NCD -> 0,
    FEW -> 1, SCT BKN -> 2, OVC -> 3, as metarToCat). Mist (BR), haze, smoke and dust are visibility, not sky: the
    level comes from the cloud groups. Missing when the report has no usable sky group.
  * 'prod': the product's metarToCat() exactly (BR -> fog, HZ/FU -> haze, DU/SA... -> dust).
Model votes: each model's category from its weather code (codes.js fromWmo), equal weights (the product's forecast
weights are 1 for these 7 models; GRAPES and best_match are 0). For days 1..6 the code is rebuilt: wet when the hour's
amount >= 0.1 mm (ICON 0.2, backtest #3), else the dry level from total cloud cover (< 20, < 50, < 80 %, else 3);
ICON's own code is used for ICON. analyze checks the rebuild on day 0, where the real codes are known.

Rules (wet/dry is decided as today in every rule: wet when >= 40 % of the weight is a precipitation category):
  (a)  plurality: the dry category with the most weight, ties to the more severe (fuse.js fuseCategory, today)
  (b)  ordinal median: if fog or haze has the dry plurality it wins (as today); otherwise the weighted median of the
       sky levels (the level minimising the weighted sum of |level differences|; ties: the level with more weight, then
       the lower)
  (bm) ordinal mean: as (b) but the weighted mean level, rounded
  (c)  mean cloud: as (b) but the sky level from the mean of the models' total cloud cover (%) with thresholds
       t1 < t2 < t3 picked on the first half (grid of 5 %); (c0) the same with Open-Meteo's 20/50/80
"Now" (question 2) adds the measurement. Settings: 'neighbour' = the user is at airport A, whose METAR is hidden; the
nearest OTHER airport (any of the 89) with a report available at that time is the measurement (as metar.js does);
'airport' = the user is at A and the measurement is A's own previous report. Available = the latest report with valid
time <= t - 10 min (so it is 10-70 minutes old); its age and distance are what X and Y act on.
  (a)    today: plurality, the measurement one vote if within 60 km and <= 180 min (metar.js MAX_KM, MAX_OBS_AGE)
  (a0/b0) models only; (b k) ordinal median with the measurement as k votes (k = 1, 2, 3, 7), 60 km / 180 min
  (c X Y full) the measurement replaces the whole category if within X km and <= Y min, otherwise (a)
  (c X Y sky)  the measurement replaces only the sky level, and only if today's wet/dry decision is dry and the
               measurement is a dry sky level (not fog/haze); otherwise (a)
  (d X Y)      (c sky) with (b k=1) as the fallback instead of (a)
  X in {10, 25, 50, 100, 200} km, Y in {60, 90, 120, 180} min; the measurement's category either as metarToCat gives
  it ('prod') or by the 'sky' truth function. Choice: the best first-half exact-hit rate on the 'sky' truth in the
  neighbour setting; ties within 0.1 point go to the smaller X, then the smaller Y.
Daily (question 3): the local day (solar time, offset round(lon/15) h). Truth: wet if >= 2 of its hours are wet
(backtest #3 hourly wet flag, >= 18 hours with data), else the median sky level of the daytime hours 08-18 (fog counts
as overcast; >= 6 hours). Today's model daily code is Open-Meteo's daily weather_code = the most severe hourly code of
the day: wet if any hour is wet, else fog if any hour is fog, else the highest level of any hour. Alternatives (wet/dry
unchanged): (b) median across models; (e) each model's median daytime level, then plurality (ea) or median (eb);
(c) mean daytime cloud cover over models and hours with thresholds from the first half; (c0) 20/50/80.
Scores: exact hit rate on the classes; mean ordinal distance |level difference| on hours/days where both are a sky
level; the rate of "overcast shown under a clear sky" (forecast 3, truth 0). Selection on the first half (days 0-44),
report on the second half (days 45-89). Intervals: whole calendar days resampled 2000 times. Adoption rule
(docs/plan-b-local.md section 2): better overall AND no continent significantly worse.
Scored airports: anchors and neighbours of backtest #2 (63). The 26 cluster airports only serve as measurements.
Added AFTER the first look at partial data (reported as such in docs/backtest-4.md): the sensitivity truth 'skyB3'
(BKN counted as overcast; METAR cannot tell 5/8 from 7/8, and the fitted overcast threshold came out at 95 %), the
hourly variant (c80) with the overcast threshold fixed at 80 %, the rate of "clear or few shown under an overcast sky"
(the 2026-11-21 Macau case), and the measurement-by-distance check on the HR subset.
'HR' subset (high-cloud reporting airports, chosen by rule): >= 50 % of reports without AUTO and >= 5 % of the reports
with cloud layers list a layer at or above 15,000 ft. There a "clear" report is more trustworthy.
"""
import gzip, json, math, os, time
import numpy as np

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
D = json.load(gzip.open(os.environ.get('BT4_DATA') or os.path.join(ROOT, 'debug', 'bt4-data.json.gz'), 'rt', encoding='utf-8'))
P3 = json.load(gzip.open(os.path.join(ROOT, 'debug', 'bt3-data.json.gz'), 'rt', encoding='utf-8'))
OUT = os.environ.get('BT4_OUT') or os.path.join(ROOT, 'debug', 'backtest4.json')
MODELS = D['models']; M = len(MODELS); ICON = MODELS.index('icon_seamless')
LEADS = [0] + D['leads']
T = D['days'] * 24; HALF = T // 2
hours = np.arange(T); day = hours // 24
FIRST = hours < HALF; TEST = ~FIRST
t0 = time.time()
log = lambda *a: print(f'[{time.time() - t0:6.0f}s]', *a, flush=True)
rng = np.random.default_rng(4)

SID = sorted(D['stations']); ST = [D['stations'][s] for s in SID]; S = len(SID)
lat = np.array([s['lat'] for s in ST]); lon = np.array([s['lon'] for s in ST])
cont = [s['cont'] for s in ST]; role = [s['role'] for s in ST]
SCORE = [i for i in range(S) if role[i] in ('anchor', 'neighbour')]
CONTS = ['AF', 'AS', 'EU', 'NA', 'SA', 'OC']
NAMES = ['clear', 'few', 'partly', 'overcast', 'fog', 'haze', 'wet']
WET_CATS = {'drizzle', 'shower', 'lightRain', 'rain', 'heavyRain', 'storm', 'thunder', 'freezing', 'sleet',
            'lightSnow', 'snow', 'heavySnow', 'blizzard'}
COV_LVL = {'CAVOK': 0, 'SKC': 0, 'CLR': 0, 'NSC': 0, 'NCD': 0, 'FEW': 1, 'SCT': 2, 'BKN': 2, 'OVC': 3, 'VV': 3}
SEV = np.array([0, 1, 2, 3, 4, 4, 9])          # codes.js sev of clear few partly overcast fog haze; wet decided first


def hav(a1, o1, a2, o2):
    r = math.radians
    x = math.sin(r(a2 - a1) / 2) ** 2 + math.cos(r(a1)) * math.cos(r(a2)) * math.sin(r(o2 - o1) / 2) ** 2
    return 2 * 6371 * math.asin(math.sqrt(min(1, x)))


DIST = np.array([[hav(lat[i], lon[i], lat[j], lon[j]) for j in range(S)] for i in range(S)])


def prod_class(cat):
    if cat is None:
        return -1
    if cat in WET_CATS:
        return 6
    return {'clear': 0, 'few': 1, 'partly': 2, 'overcast': 3, 'fog': 4, 'haze': 5, 'dust': 5}[cat]


def sky_class(cat, cov, wx):
    if cat in WET_CATS:
        return 6
    if cov == 'VV' or any('FG' in g and not g.startswith(('VC', 'RE')) for g in (wx or '').split()):
        return 4
    return COV_LVL.get(cov, -1)


# ---------------------------------------------------------------- truth
REP = []                      # per station: times (min), prod class, sky class, auto, top, cov, low
for s in ST:
    r = s['rep']
    REP.append({'t': np.array([x[0] for x in r]), 'prod': np.array([prod_class(x[1]) for x in r]),
                'sky': np.array([sky_class(x[1], x[2], x[6]) for x in r]), 'auto': np.array([x[5] for x in r]),
                'top': np.array([x[4] if x[4] is not None else -1 for x in r]),
                'cov': [x[2] for x in r], 'low': [x[3] for x in r], 'wx': [x[6] for x in r]})
TRUTH = {k: np.full((T, S), -1) for k in ('sky', 'prod')}
AUTO = np.full((T, S), -1); COVH = np.full((T, S), None, object); LOWH = np.full((T, S), None, object)
TOPH = np.full((T, S), -1)
for j, R in enumerate(REP):
    if not len(R['t']):
        continue
    for i in range(T):
        k = np.searchsorted(R['t'], 60 * i)
        best = None
        for kk in (k - 1, k):
            if 0 <= kk < len(R['t']) and abs(R['t'][kk] - 60 * i) <= 15:
                if best is None or abs(R['t'][kk] - 60 * i) < abs(R['t'][best] - 60 * i):
                    best = kk
        if best is None:
            continue
        TRUTH['sky'][i, j] = R['sky'][best]; TRUTH['prod'][i, j] = R['prod'][best]
        AUTO[i, j] = R['auto'][best]; COVH[i, j] = R['cov'][best]; LOWH[i, j] = R['low'][best]; TOPH[i, j] = R['top'][best]
# sensitivity truth (added after the first look at the data): BKN (5-7 oktas) counted as overcast instead of partly
TRUTH['skyB3'] = np.where((TRUTH['sky'] == 2) & (COVH == 'BKN'), 3, TRUTH['sky'])
log('truth built')

# sun above the horizon (for day/night splits)
doy = (np.datetime64(D['start']) + day.astype('timedelta64[D]') - np.datetime64('2026-01-01')).astype(int) + 1
decl = np.radians(23.44) * np.sin(2 * np.pi * (284 + doy) / 365)
ha = np.radians(15 * ((hours % 24)[:, None] + lon[None, :] / 15 - 12))
sinel = np.sin(np.radians(lat))[None, :] * np.sin(decl)[:, None] + np.cos(np.radians(lat))[None, :] * np.cos(decl)[:, None] * np.cos(ha)
ISDAY = sinel > 0

# ---------------------------------------------------------------- forecasts
P3S = P3['stations']; P3M = P3['models']


def arr(v):
    return np.array([np.nan if x is None else x for x in v], float)


def wmo_class(c):
    """codes.js fromWmo -> class"""
    c = np.asarray(c, float)
    out = np.full(c.shape, np.nan)
    ok = np.isfinite(c)
    cc = np.where(ok, c, -1).astype(int)
    out[ok] = 3                                                    # fromWmo's fallback is 'overcast'
    for code, k in ((0, 0), (1, 1), (2, 2), (3, 3), (45, 4), (48, 4)):
        out[ok & (cc == code)] = k
    out[ok & (cc >= 51)] = 6
    return out


def lvl_of(cc, t=(20, 50, 80)):
    return np.where(np.isfinite(cc), (cc >= t[0]).astype(float) + (cc >= t[1]) + (cc >= t[2]), np.nan)


CC = {L: np.full((T, S, M), np.nan) for L in LEADS}      # total cloud cover
LMH = {k: np.full((T, S, M), np.nan) for k in ('low', 'mid', 'high')}
CODE0 = np.full((T, S, M), np.nan)                      # day 0 real weather-code class
AMT = {L: np.full((T, S, M), np.nan) for L in LEADS}    # precipitation amount (backtest #3)
ICONC = {L: np.full((T, S), np.nan) for L in LEADS[1:]}
for j, s in enumerate(ST):
    d0 = s.get('d0') or {}
    for m, name in enumerate(MODELS):
        if name in d0.get('cloud_cover', {}):
            CC[0][:, j, m] = arr(d0['cloud_cover'][name])
        if name in d0.get('weather_code', {}):
            CODE0[:, j, m] = wmo_class(arr(d0['weather_code'][name]))
        for k in LMH:
            if name in d0.get(f'cloud_cover_{k}', {}):
                LMH[k][:, j, m] = arr(d0[f'cloud_cover_{k}'][name])
    p3 = P3S.get(SID[j])
    if p3:
        for L in LEADS:
            per = p3['fc']['p'].get(str(L)) or {}
            for m, name in enumerate(MODELS):
                if name in per:
                    AMT[L][:, j, m] = arr(per[name])
    lead = s.get('lead')
    if lead:
        for L in LEADS[1:]:
            for m, name in enumerate(MODELS):
                v = lead['cc'][str(L)].get(name)
                if v:
                    CC[L][:, j, m] = arr(v)
            if lead['wc_icon'].get(str(L)):
                ICONC[L][:, j] = wmo_class(arr(lead['wc_icon'][str(L)]))
THR = np.array([0.2 if n == 'icon_seamless' else 0.1 for n in MODELS])


def rebuilt(L):
    """model classes rebuilt from amount + total cloud (ICON: its own code)."""
    cl = lvl_of(CC[L])
    wet = AMT[L] >= THR - 1e-9
    out = np.where(np.isfinite(AMT[L]) & wet, 6, cl)
    out = np.where(np.isfinite(CC[L]) | (np.isfinite(AMT[L]) & wet), out, np.nan)
    out[:, :, ICON] = CODE0[:, :, ICON] if L == 0 else ICONC[L]
    return out


VOTES = {0: CODE0}
for L in LEADS[1:]:
    VOTES[L] = rebuilt(L)
R = {'stations': {SID[i]: {'cont': cont[i], 'role': role[i]} for i in range(S)}}

# check the rebuild on day 0
chk = {}
rb0 = rebuilt(0)
for m, name in enumerate(MODELS):
    ok = np.isfinite(CODE0[:, :, m]) & np.isfinite(rb0[:, :, m])
    chk[name] = {'agree': round(float((CODE0[:, :, m][ok] == rb0[:, :, m][ok]).mean()), 4) if ok.any() else None,
                 'fogShare': round(float((CODE0[:, :, m][ok] == 4).mean()), 5) if ok.any() else None,
                 'avail': {f'd{L}': round(float(np.isfinite(CC[L][:, SCORE, m]).mean()), 3) for L in LEADS}}
R['rebuildCheck'] = chk
log('rebuild check (agreement of rebuilt vs real day-0 class):', {k: v['agree'] for k, v in chk.items()})


# ---------------------------------------------------------------- combination rules
def counts(V, obs=None, k=0.0):
    """V: (..., M) classes -> (..., 7) weights; obs: (...) class or -1 with weight k."""
    C = np.stack([(V == c).sum(-1).astype(float) for c in range(7)], -1)
    if obs is not None and k:
        for c in range(7):
            C[..., c] += k * (obs == c)
    return C


def wet_of(C):
    W = C.sum(-1)
    return (W > 0) & (C[..., 6] / np.maximum(W, 1e-9) >= 0.4 - 1e-12)


def plurality(C):
    dry = C[..., :6]
    key = dry * 100 + SEV[:6]                          # most weight, ties to the more severe
    out = np.argmax(key, -1).astype(float)
    out[wet_of(C)] = 6
    out[C.sum(-1) == 0] = np.nan
    return out


def median_lvl(C4):
    """weighted median of levels 0..3 (L1 minimiser; ties: more weight, then lower)."""
    cost = np.stack([sum(C4[..., l] * abs(L - l) for l in range(4)) for L in range(4)], -1)
    key = -cost * 1000 + C4 * 1e-3 - np.arange(4) * 1e-6
    return np.argmax(np.round(key, 9), -1).astype(float)


def ordinal(C, how='median', level=None):
    plu = plurality(C)
    sky = C[..., :4]
    if level is not None:
        lv = level
    elif how == 'median':
        lv = median_lvl(sky)
    else:
        lv = np.floor((sky * np.arange(4)).sum(-1) / np.maximum(sky.sum(-1), 1e-9) + 0.5)
    out = np.where(np.isin(plu, (4, 5)) | (sky.sum(-1) == 0), plu, lv)
    if level is not None:
        out = np.where(np.isfinite(level) | np.isin(plu, (4, 5, 6)), out, np.nan)
    out[plu == 6] = 6
    out[np.isnan(plu)] = np.nan
    return out


# ---------------------------------------------------------------- scoring
def grp_cols(cols):
    g = {'ALL': cols}
    for c in CONTS:
        cc = [i for i in cols if cont[i] == c]
        if cc:
            g[c] = cc
    return g


HR = []
for i in SCORE:
    Rp = REP[i]
    if not len(Rp['t']):
        continue
    manned = 1 - Rp['auto'].mean()
    lay = Rp['top'] >= 0
    hi = (Rp['top'][lay] >= 15000).mean() if lay.any() else 0
    if manned >= 0.5 and hi >= 0.05:
        HR.append(i)


def hit_loss(F, Y):
    ok = np.isfinite(F) & (Y >= 0)
    return np.where(ok, (F != Y).astype(float), np.nan)


def odist(F, Y):
    ok = np.isfinite(F) & (F <= 3) & (Y >= 0) & (Y <= 3)
    return np.where(ok, np.abs(F - Y), np.nan)


def oc_clear(F, Y):
    ok = np.isfinite(F) & (Y == 0)
    return np.where(ok, (F == 3).astype(float), np.nan)


def clr_oc(F, Y):
    ok = np.isfinite(F) & (Y == 3)
    return np.where(ok, (F <= 1).astype(float), np.nan)


def summary(F, Y, rows, cols, dayidx=None):
    out = {}
    for g, cc in grp_cols(cols).items():
        hl = hit_loss(F, Y)[rows][:, cc]; od = odist(F, Y)[rows][:, cc]; oc = oc_clear(F, Y)[rows][:, cc]
        co = clr_oc(F, Y)[rows][:, cc]
        n = int(np.isfinite(hl).sum())
        if not n:
            continue
        out[g] = {'hit': round(1 - float(np.nanmean(hl)), 4), 'odist': round(float(np.nanmean(od)), 4) if np.isfinite(od).any() else None,
                  'ocClear': round(float(np.nanmean(oc)), 4) if np.isfinite(oc).any() else None,
                  'clearOrFewUnderOvc': round(float(np.nanmean(co)), 4) if np.isfinite(co).any() else None, 'n': n}
    return out


def boot(la, lb, rows, cols, dayv=None):
    """mean of la - lb over finite cells, day-block bootstrap; per continent."""
    dayv = day if dayv is None else dayv
    d = la - lb
    ok = np.isfinite(d); ok[~rows] = False
    days = np.unique(dayv[rows])
    out = {}
    for g, cc in grp_cols(cols).items():
        sub = np.where(ok[:, cc], d[:, cc], 0.0); cnt = ok[:, cc]
        ds = np.array([sub[dayv == dd].sum() for dd in days]); dc = np.array([cnt[dayv == dd].sum() for dd in days])
        if dc.sum() == 0:
            continue
        has = dc > 0                                   # resample only days with data in this group
        ds, dc = ds[has], dc[has]
        ix = rng.integers(0, len(ds), (2000, len(ds)))
        m = ds.sum() / dc.sum(); bs = ds[ix].sum(1) / np.maximum(dc[ix].sum(1), 1)
        out[g] = {'d': round(float(m), 4), 'lo': round(float(np.percentile(bs, 2.5)), 4),
                  'hi': round(float(np.percentile(bs, 97.5)), 4), 'n': int(dc.sum())}
    return out


def compare(Fa, Fb, Y, rows, cols, dayv=None):
    """B minus A for hit (positive = B better) and ordinal distance (negative = B better)."""
    h = boot(hit_loss(Fa, Y), hit_loss(Fb, Y), rows, cols, dayv)        # loss A - loss B = hit B - hit A
    o = boot(odist(Fb, Y), odist(Fa, Y), rows, cols, dayv)
    return {'hit': h, 'odist': o}


def verdict(cmp):
    """adoption rule: hit better overall (interval above 0) and no continent significantly worse in hit or odist."""
    h, o = cmp['hit'], cmp['odist']
    better = h['ALL']['lo'] > 0
    worse = [g for g in CONTS if (g in h and h[g]['hi'] < 0) or (g in o and o[g]['lo'] > 0)]
    oall_worse = 'ALL' in o and o['ALL']['lo'] > 0
    return {'betterOverall': bool(better), 'continentsWorse': worse, 'odistWorseOverall': bool(oall_worse),
            'pass': bool(better and not worse and not oall_worse)}


def fmt(sm, keys=('ALL',) + tuple(CONTS)):
    return '  '.join(f"{g} {sm[g]['hit']:.3f}/{sm[g]['odist'] if sm[g]['odist'] is not None else float('nan'):.3f}" for g in keys if g in sm)


SC = np.array(SCORE)
# ======================================================================= question 1: the truth
q1 = {}
Y = TRUTH['sky']
for g, cc in grp_cols(SCORE).items():
    a = AUTO[:, cc]; y = Y[:, cc]; cov = COVH[:, cc]
    okk = y >= 0
    clr = {c: float(np.mean([v == c for v in cov[okk]])) for c in ('CAVOK', 'NSC', 'NCD', 'CLR', 'SKC')}
    q1[g] = {'hoursWithTruth': round(float(okk.mean()), 3), 'autoShare': round(float((a[okk] == 1).mean()), 3),
             'classShare': {NAMES[c]: round(float((y[okk] == c).mean()), 4) for c in range(7)},
             'clearByCode': {k: round(v, 4) for k, v in clr.items()},
             'prodFogShare': round(float((TRUTH['prod'][:, cc][okk] == 4).mean()), 4),
             'prodHazeShare': round(float((TRUTH['prod'][:, cc][okk] == 5).mean()), 4)}
q1['HR'] = [SID[i] for i in HR]
# manned reports on the high-cloud airports: how often would hiding layers >= 12,000 ft (what an AUTO ceilometer
# cannot see) change the sky level?
chg = tot = 0
for i in HR:
    Rp = REP[i]
    for k in range(len(Rp['t'])):
        if Rp['auto'][k] or Rp['sky'][k] < 0 or Rp['sky'][k] > 3:
            continue
        tot += 1
        if COV_LVL.get(Rp['low'][k], 0) != Rp['sky'][k]:
            chg += 1          # 'low' is the cover below 10,000 ft: the level changes when only layers >= 10,000 ft count
q1['hrMannedLevelChangedByHighLayers'] = round(chg / max(tot, 1), 4)
# what models say when the METAR says clear, by clear code
mean_cc = np.nanmean(CC[0], -1); mean_low = np.nanmean(LMH['low'], -1)
mean_lm = np.nanmean(np.fmax(LMH['low'], LMH['mid']), -1)
byc = {}
for c in ('CAVOK', 'NSC', 'NCD', 'CLR', 'SKC', 'FEW', 'SCT', 'BKN', 'OVC'):
    msk = np.zeros((T, S), bool)
    msk[:, SCORE] = (COVH[:, SCORE] == c) & (Y[:, SCORE] <= 3)
    if msk.sum() < 50:
        continue
    byc[c] = {'n': int(msk.sum()), 'meanTotal': round(float(np.nanmean(mean_cc[msk])), 1),
              'meanLow': round(float(np.nanmean(mean_low[msk])), 1), 'meanLowMid': round(float(np.nanmean(mean_lm[msk])), 1),
              'modelsOvercast(total>=80)': round(float(np.nanmean(mean_cc[msk] >= 80)), 3),
              'thatAreHighOnly(lowMid<20)': round(float(np.nanmean((mean_cc[msk] >= 80) & (mean_lm[msk] < 20))) /
                                                  max(float(np.nanmean(mean_cc[msk] >= 80)), 1e-9), 3)}
q1['modelsWhenMetarSays'] = byc
log('Q1 truth', json.dumps({g: q1[g] for g in ['ALL'] + CONTS if g in q1}, ensure_ascii=False))
log('Q1 HR airports', q1['HR'], 'level changed by high layers', q1['hrMannedLevelChangedByHighLayers'])
log('Q1 models vs METAR code', json.dumps(byc))

# like-for-like diagnostics at day 0 (models only, plurality of rebuilt classes)
def vote_from_cc(ccarr):
    V = np.where(np.isfinite(ccarr), lvl_of(ccarr), np.nan)
    wet = AMT[0] >= THR - 1e-9
    return np.where(np.isfinite(AMT[0]) & wet, 6, V)


diag = {}
for name, V in (('codes', CODE0), ('total', vote_from_cc(CC[0])), ('low', vote_from_cc(LMH['low'])),
                ('lowMid', vote_from_cc(np.maximum(LMH['low'], LMH['mid'])))):
    F = plurality(counts(V))
    diag[name] = {'all': summary(F, Y, TEST, SCORE), 'HR': summary(F, Y, TEST, HR) if HR else None,
                  'manned': summary(np.where(AUTO == 0, F, np.nan), Y, TEST, SCORE),
                  'auto': summary(np.where(AUTO == 1, F, np.nan), Y, TEST, SCORE),
                  'day': summary(np.where(ISDAY, F, np.nan), Y, TEST, SCORE),
                  'night': summary(np.where(~ISDAY, F, np.nan), Y, TEST, SCORE)}
    log(f'Q1 diag {name:7s} all', fmt(diag[name]['all']), '| HR', fmt(diag[name]['HR'], ('ALL',)) if HR else '',
        '| manned', fmt(diag[name]['manned'], ('ALL',)), '| auto', fmt(diag[name]['auto'], ('ALL',)),
        '| day', fmt(diag[name]['day'], ('ALL',)), '| night', fmt(diag[name]['night'], ('ALL',)))
q1['likeForLike'] = diag
# truth that sees only below 10,000 ft vs models' low cloud, on every airport
YLOW = np.full((T, S), -1)
for i in range(T):
    for j in SCORE:
        if Y[i, j] in (0, 1, 2, 3) and LOWH[i, j] is not None:
            YLOW[i, j] = COV_LVL.get(LOWH[i, j], -1)
F_low = plurality(counts(vote_from_cc(LMH['low'])))
F_tot = plurality(counts(vote_from_cc(CC[0])))
q1['lowTruthVsLowModels'] = {'low': summary(F_low, YLOW, TEST, SCORE), 'total': summary(F_tot, YLOW, TEST, SCORE)}
R['q1'] = q1

# confusion of today's rule at day 0
def confusion(F, Yv, rows, cols):
    out = np.zeros((7, 7), int)
    f = F[rows][:, cols]; y = Yv[rows][:, cols]
    ok = np.isfinite(f) & (y >= 0)
    for a, b in zip(y[ok].astype(int), f[ok].astype(int)):
        out[a, b] += 1
    return out.tolist()


# ======================================================================= question 2: "now"
# available measurement per airport and hour: latest report at or before t - 10 min
AVC = {k: np.full((T, S), -1) for k in ('prod', 'sky')}
AVAGE = np.full((T, S), 1e9)
for j, Rp in enumerate(REP):
    if not len(Rp['t']):
        continue
    tq = 60 * hours - 10
    k = np.searchsorted(Rp['t'], tq, side='right') - 1
    ok = k >= 0
    kk = np.where(ok, k, 0)
    AVAGE[:, j] = np.where(ok, 60 * hours - Rp['t'][kk], 1e9)
    AVC['prod'][:, j] = np.where(ok, Rp['prod'][kk], -1)
    AVC['sky'][:, j] = np.where(ok, Rp['sky'][kk], -1)
ORDER = {i: [j for j in np.argsort(DIST[i]) if j != i and DIST[i, j] <= 200] for i in SCORE}


def measurement(setting, X, Y_, mapping):
    """(T,S) class of the measurement used for each target (or -1), and its distance."""
    O = np.full((T, S), -1); OD = np.full((T, S), np.nan)
    for i in SCORE:
        if setting == 'airport':
            ok = (AVAGE[:, i] <= Y_) & (AVC[mapping][:, i] >= 0)
            O[:, i] = np.where(ok, AVC[mapping][:, i], -1); OD[:, i] = np.where(ok, 0.0, np.nan)
            continue
        got = np.zeros(T, bool)
        for j in ORDER[i]:
            if DIST[i, j] > X:
                break
            ok = ~got & (AVAGE[:, j] <= Y_) & (AVC[mapping][:, j] >= 0)
            O[ok, i] = AVC[mapping][ok, j]; OD[ok, i] = DIST[i, j]
            got |= ok
    return O, OD


V0 = CODE0


def now_rule(rule, O):
    if rule == 'a0':
        return plurality(counts(V0))
    if rule == 'b0':
        return ordinal(counts(V0))
    if rule.startswith('a'):
        return plurality(counts(V0, O, 1.0))
    if rule.startswith('bk'):
        return ordinal(counts(V0, O, float(rule[2:])))
    raise ValueError(rule)


def override(base, O, how):
    if how == 'full':
        return np.where(O >= 0, O, base)
    ok = (O >= 0) & (O <= 3) & np.isfinite(base) & (base <= 3)
    return np.where(ok, O, base)


q2 = {'settings': {}}
for setting in ('neighbour', 'airport'):
    res = {}
    O60p, OD60 = measurement(setting, 60, 180, 'prod')
    base_a = now_rule('a', O60p)
    cand = {'a(today)': base_a, 'a0': now_rule('a0', None), 'b0': now_rule('b0', None)}
    for k in (1, 2, 3, 7):
        for mp in ('prod', 'sky'):
            Om, _ = measurement(setting, 60, 180, mp)
            cand[f'bk{k}-{mp}'] = now_rule(f'bk{k}', Om)
    for mp in ('prod', 'sky'):
        Om60, _ = measurement(setting, 60, 180, mp)
        b1 = now_rule('bk1', Om60)
        for X in ((10, 25, 50, 100, 200) if setting == 'neighbour' else (0,)):
            for Yy in (60, 90, 120, 180):
                O, _ = measurement(setting, X, Yy, mp)
                cand[f'c{X}/{Yy}-full-{mp}'] = override(base_a, O, 'full')
                cand[f'c{X}/{Yy}-sky-{mp}'] = override(base_a, O, 'sky')
                cand[f'd{X}/{Yy}-{mp}'] = override(b1, O, 'sky')
    first = {k: summary(F, TRUTH['sky'], FIRST, SCORE)['ALL'] for k, F in cand.items()}
    best_hit = max(v['hit'] for v in first.values())

    def keyf(k):
        import re
        m = re.match(r'[cd](\d+)/(\d+)', k)
        if m:
            return (int(m.group(1)), int(m.group(2)))
        return (0, 0) if k in ('a0', 'b0') else (60, 180)       # today's measurement limits
    pick = sorted([k for k, v in first.items() if v['hit'] >= best_hit - 0.001], key=keyf)[0]
    res['firstHalf'] = first
    res['picked'] = pick
    res['test'] = {k: summary(cand[k], TRUTH['sky'], TEST, SCORE) for k in
                   sorted(set(['a(today)', 'a0', 'b0', 'bk1-prod', 'bk1-sky', pick] +
                              [k for k in cand if k.startswith(('c', 'd')) and k.endswith(('60/180-full-prod', '60/180-sky-prod', '25/90-sky-sky', '0/90-full-prod', '0/90-sky-sky'))]))}
    res['testB3'] = {k: summary(cand[k], TRUTH['skyB3'], TEST, SCORE).get('ALL') for k in ('a(today)', 'b0', 'bk1-prod', pick)}
    res['compareB3'] = {k: compare(base_a, cand[k], TRUTH['skyB3'], TEST, SC) for k in ('bk1-prod', pick)}
    res['testAll'] = {k: summary(F, TRUTH['sky'], TEST, SCORE).get('ALL') for k, F in cand.items()}
    res['testProdTruth'] = {k: summary(cand[k], TRUTH['prod'], TEST, SCORE)['ALL'] for k in ('a(today)', 'b0', 'bk1-prod', pick)}
    res['compare'] = {k: compare(base_a, cand[k], TRUTH['sky'], TEST, SC) for k in ('b0', 'bk1-prod', 'bk1-sky', pick)}
    res['verdict'] = {k: verdict(v) for k, v in res['compare'].items()}
    if HR:
        res['HR'] = {k: summary(cand[k], TRUTH['sky'], TEST, HR)['ALL'] for k in ('a(today)', 'b0', 'bk1-prod', pick)}
        res['compareHR'] = {k: compare(base_a, cand[k], TRUTH['sky'], TEST, HR) for k in ('bk1-prod', pick)}
    res['dayNight'] = {k: {'day': summary(np.where(ISDAY, cand[k], np.nan), TRUTH['sky'], TEST, SCORE)['ALL'],
                           'night': summary(np.where(~ISDAY, cand[k], np.nan), TRUTH['sky'], TEST, SCORE)['ALL']}
                       for k in ('a(today)', 'bk1-prod', pick)}
    res['confusionToday'] = confusion(base_a, TRUTH['sky'], TEST, SC)
    res['confusionPicked'] = confusion(cand[pick], TRUTH['sky'], TEST, SC)
    # skill of the measurement alone by distance (neighbour) / age (airport)
    O_all, OD_all = measurement(setting, 200, 180, 'sky')
    byd = {}
    edges = ((0, 0.1), (0.1, 25), (25, 50), (50, 100), (100, 200)) if setting == 'neighbour' else ((0, 0.1),)
    for lo, hi in edges:
        msk = (OD_all >= lo) & (OD_all < hi)
        Fo = np.where(msk, O_all.astype(float), np.nan); Fm = np.where(msk, base_a, np.nan)
        so = summary(Fo, TRUTH['sky'], TEST, SCORE); sm = summary(Fm, TRUTH['sky'], TEST, SCORE)
        if 'ALL' in so:
            byd[f'{lo}-{hi}'] = {'measurementAlone': so['ALL'], 'today': sm['ALL']}
            if HR:      # the fair check: airports whose observers also report high cloud
                soh = summary(Fo, TRUTH['sky'], TEST, HR); smh = summary(Fm, TRUTH['sky'], TEST, HR)
                if 'ALL' in soh:
                    byd[f'{lo}-{hi}']['HR'] = {'measurementAlone': soh['ALL'], 'today': smh['ALL'],
                                               'diff': compare(Fm, Fo, TRUTH['sky'], TEST, HR)['hit'].get('ALL')}
    res['measurementByDistance'] = byd
    q2['settings'][setting] = res
    log(f'Q2 {setting}: picked {pick}; first-half best {best_hit:.4f}, today {first["a(today)"]["hit"]:.4f}')
    for k, v in res['test'].items():
        log(f'   test {k:22s}', fmt(v))
    for k, v in res['verdict'].items():
        log(f'   verdict {k:20s}', v, 'ALL hit', res['compare'][k]['hit']['ALL'])
    log('   by distance', json.dumps(byd))
    log('   prod truth', json.dumps(res['testProdTruth']))
    log('   BKN=overcast truth', json.dumps(res['testB3']))
    for k, v in res['compareB3'].items():
        log(f'   B3 verdict {k:20s}', verdict(v), 'hit', v['hit']['ALL'], 'odist', v['odist']['ALL'])
    if HR:
        log('   HR', json.dumps(res['HR']))
        for k, v in res['compareHR'].items():
            log(f'   HR verdict {k:20s}', verdict(v), 'hit', v['hit']['ALL'], 'odist', v['odist']['ALL'])
R['q2'] = q2


# ======================================================================= question 3: hourly d0..d6
def grid_thresholds(meancc, C, rows, cols, Yv):
    best = None
    for t1 in range(5, 60, 5):
        for t2 in range(t1 + 5, 90, 5):
            for t3 in range(t2 + 5, 100, 5):
                F = ordinal(C, level=lvl_of(meancc, (t1, t2, t3)))
                h = 1 - np.nanmean(hit_loss(F, Yv)[rows][:, cols])
                if best is None or h > best[0] + 1e-9:
                    best = (h, (t1, t2, t3))
    return best


q3 = {'hourly': {}, 'daily': {}}
Y = TRUTH['sky']
THR_FIT = {}
LEADS = [L for L in LEADS if np.isfinite(CC[L][:, SCORE]).any()]
for L in LEADS:
    C = counts(VOTES[L])
    with np.errstate(all='ignore'):
        mcc = np.nanmean(CC[L], -1)
    cand = {'a(today)': plurality(C), 'b': ordinal(C), 'bm': ordinal(C, 'mean'), 'c0': ordinal(C, level=lvl_of(mcc))}
    # coarse fit on a subsample of the first half for speed, then the exact first-half hit for the pick
    best = grid_thresholds(mcc, C, FIRST, SCORE, Y)
    THR_FIT[L] = best[1]
    cand['c'] = ordinal(C, level=lvl_of(mcc, best[1]))
    # added after the first look: overcast fixed at Open-Meteo's 80 %, only t1 and t2 fitted on the first half
    b80 = None
    for t1 in range(5, 60, 5):
        for t2 in range(t1 + 5, 80, 5):
            F = ordinal(C, level=lvl_of(mcc, (t1, t2, 80)))
            h = 1 - np.nanmean(hit_loss(F, Y)[FIRST][:, SCORE])
            if b80 is None or h > b80[0] + 1e-9:
                b80 = (h, (t1, t2, 80))
    cand['c80'] = ordinal(C, level=lvl_of(mcc, b80[1]))
    res = {'thresholds': best[1], 'thresholds80': b80[1], 'first': {k: summary(F, Y, FIRST, SCORE)['ALL'] for k, F in cand.items()},
           'test': {k: summary(F, Y, TEST, SCORE) for k, F in cand.items()},
           'compare': {k: compare(cand['a(today)'], cand[k], Y, TEST, SC) for k in ('b', 'bm', 'c0', 'c', 'c80')},
           'testB3': {k: summary(F, TRUTH['skyB3'], TEST, SCORE).get('ALL') for k, F in cand.items()},
           'compareB3': {k: compare(cand['a(today)'], cand[k], TRUTH['skyB3'], TEST, SC) for k in ('b', 'bm', 'c0', 'c', 'c80')}}
    res['verdict'] = {k: verdict(v) for k, v in res['compare'].items()}
    if HR:
        res['HR'] = {k: summary(F, Y, TEST, HR)['ALL'] for k, F in cand.items()}
        res['compareHR'] = {k: compare(cand['a(today)'], cand[k], Y, TEST, HR) for k in ('b', 'bm', 'c0', 'c', 'c80')}
        res['thresholdsHR'] = grid_thresholds(mcc, C, FIRST, HR, Y)[1] if L == 0 else None
    res['confusionToday'] = confusion(cand['a(today)'], Y, TEST, SC)
    # mean signed level error of the best rule (room for a local calibration?)
    for k in ('a(today)', 'b', 'c'):
        F = cand[k]; ok = np.isfinite(F) & (F <= 3) & (Y >= 0) & (Y <= 3) & TEST[:, None]
        res.setdefault('levelBias', {})[k] = {g: round(float(np.mean((F - Y)[:, cc][ok[:, cc]])), 3)
                                              for g, cc in grp_cols(SCORE).items() if ok[:, cc].any()}
    q3['hourly'][f'd{L}'] = res
    log(f'Q3 hourly d{L}: thresholds {best[1]}, with overcast fixed at 80: {b80[1]}')
    for k, v in res['test'].items():
        log(f'   test {k:9s}', fmt(v))
    for k, v in res['verdict'].items():
        log(f'   verdict {k:4s}', v, 'ALL hit', res['compare'][k]['hit']['ALL'], 'odist', res['compare'][k]['odist']['ALL'])
    log('   level bias', res['levelBias'])
    for k, v in res['compareB3'].items():
        log(f'   B3 verdict {k:4s}', verdict(v), 'hit', v['hit']['ALL'], 'odist', v['odist']['ALL'])
    if HR:
        log('   HR', {k: (v['hit'], v['odist']) for k, v in res['HR'].items()}, 'thresholds fitted on HR', res['thresholdsHR'])
        for k, v in res['compareHR'].items():
            log(f'   HR verdict {k:4s}', verdict(v), 'hit', v['hit']['ALL'], 'odist', v['odist']['ALL'])

# ---- daily
off = np.round(lon / 15).astype(int)
ND = D['days']
WETH = np.full((T, S), np.nan)
for j, sid in enumerate(SID):
    p3 = P3S.get(sid)
    if p3 and p3.get('obs'):
        for h, o in p3['obs'].items():
            WETH[int(h), j] = o['wet']


def local_hours(j, dd):
    """hour indices (UTC) of local day dd at station j (hour ending convention ignored: 00..23 local)."""
    return np.arange(24) + dd * 24 - off[j]


DAYS_OK = range(1, ND - 1)        # the first and last local days reach outside the window for some time zones
DTRUTH = np.full((ND, S), -1)
DTRUTHB3 = np.full((ND, S), -1)                 # sensitivity: BKN counted as overcast
for j in SCORE:
    for dd in DAYS_OK:
        hh = local_hours(j, dd)
        w = WETH[hh, j]
        if np.isfinite(w).sum() < 18:
            continue
        if np.nansum(w) >= 2:
            DTRUTH[dd, j] = 6; DTRUTHB3[dd, j] = 6
            continue
        dayh = hh[8:19]
        for key, DT in (('sky', DTRUTH), ('skyB3', DTRUTHB3)):
            lv = TRUTH[key][dayh, j]
            lv = np.where(lv == 4, 3, lv)
            lv = lv[(lv >= 0) & (lv <= 3)]
            if len(lv) >= 6:
                DT[dd, j] = int(np.median(lv))   # median of an even count can be x.5: floor (towards clearer)
dayv = np.arange(ND)
DFIRST = dayv < ND // 2; DTEST = ~DFIRST


def daily_inputs(L):
    V = VOTES[L]
    dmax = np.full((ND, S, M), np.nan); dmed = np.full((ND, S, M), np.nan); dwet = np.full((ND, S, M), np.nan)
    dcc = np.full((ND, S), np.nan)
    for j in SCORE:
        for dd in DAYS_OK:
            hh = local_hours(j, dd)
            v = V[hh, j, :]                                  # (24, M)
            full = np.isfinite(v).sum(0) >= 20               # openmeteo.js keeps days with >= 20 hours
            dfull = np.isfinite(v[8:19]).sum(0) >= 9
            wet = (v == 6).any(0); fog = (v == 4).any(0)
            lv = np.where(v <= 3, v, np.nan)
            mx = np.nanmax(np.where(np.isfinite(lv), lv, -1), 0)
            dm = np.where(wet, 6, np.where(fog, 4, mx))
            dmax[dd, j] = np.where(full, dm, np.nan)
            dwet[dd, j] = np.where(full, wet, np.nan)
            day_lv = np.where(v[8:19] == 4, 3, np.where(v[8:19] <= 3, v[8:19], np.nan))   # fog counts as overcast
            with np.errstate(all='ignore'):
                md = np.floor(np.nanmedian(day_lv, 0))
            dmed[dd, j] = np.where(full & dfull, np.where(wet, 6, md), np.nan)
            c = CC[L][hh[8:19], j, :]
            cok = np.isfinite(c).sum(0) >= 9                 # a model counts if it has >= 9 of the 11 daytime hours
            with np.errstate(all='ignore'):
                dcc[dd, j] = np.nanmean(np.nanmean(c[:, cok], 0)) if cok.any() else np.nan
    return dmax, dmed, dwet, dcc


DTHR = {}
for L in LEADS:
    dmax, dmed, dwet, dcc = daily_inputs(L)
    Cmax = counts(dmax); Cmed = counts(dmed)
    cand = {'a(today)': plurality(Cmax), 'b': ordinal(Cmax), 'ea': plurality(Cmed), 'eb': ordinal(Cmed),
            'c0': ordinal(Cmax, level=lvl_of(dcc))}
    best = None
    for t1 in range(5, 60, 5):
        for t2 in range(t1 + 5, 90, 5):
            for t3 in range(t2 + 5, 100, 5):
                F = ordinal(Cmax, level=lvl_of(dcc, (t1, t2, t3)))
                h = 1 - np.nanmean(hit_loss(F, DTRUTH)[DFIRST][:, SCORE])
                if best is None or h > best[0] + 1e-9:
                    best = (h, (t1, t2, t3))
    DTHR[L] = best[1]
    cand['c'] = ordinal(Cmax, level=lvl_of(dcc, best[1]))
    res = {'thresholds': best[1], 'test': {k: summary(F, DTRUTH, DTEST, SCORE) for k, F in cand.items()},
           'compare': {k: compare(cand['a(today)'], cand[k], DTRUTH, DTEST, SC, dayv) for k in ('b', 'ea', 'eb', 'c0', 'c')}}
    res['verdict'] = {k: verdict(v) for k, v in res['compare'].items()}
    res['testB3'] = {k: summary(F, DTRUTHB3, DTEST, SCORE).get('ALL') for k, F in cand.items()}
    res['compareB3'] = {k: compare(cand['a(today)'], cand[k], DTRUTHB3, DTEST, SC, dayv) for k in ('b', 'ea', 'eb', 'c0', 'c')}
    for k, v in res['compareB3'].items():
        log(f'   B3 verdict {k:4s}', verdict(v), 'hit', v['hit']['ALL'], 'odist', v['odist']['ALL'])
    if HR:
        res['HR'] = {k: summary(F, DTRUTH, DTEST, HR)['ALL'] for k, F in cand.items() if 'ALL' in summary(F, DTRUTH, DTEST, HR)}
        res['compareHR'] = {k: compare(cand['a(today)'], cand[k], DTRUTH, DTEST, HR, dayv) for k in ('ea', 'eb', 'c0', 'c')}
        for k, v in res['compareHR'].items():
            log(f'   HR verdict {k:4s}', verdict(v), 'hit', v['hit']['ALL'], 'odist', v['odist']['ALL'])
    res['confusionToday'] = confusion(cand['a(today)'], DTRUTH, DTEST, SC)
    # wet/dry of the daily icon (diagnostic only, question 4)
    fw = cand['a(today)'] == 6; ow = DTRUTH == 6
    ok = np.isfinite(cand['a(today)']) & (DTRUTH >= 0) & DTEST[:, None]
    okc = ok[:, SCORE]; fwc = fw[:, SCORE] & okc; owc = ow[:, SCORE] & okc
    res['wetDry'] = {'forecastWetDays': round(float(fwc.sum() / okc.sum()), 3), 'observedWetDays': round(float(owc.sum() / okc.sum()), 3),
                     'pod': round(float((fwc & owc).sum() / max(owc.sum(), 1)), 3),
                     'far': round(float((fwc & ~owc).sum() / max(fwc.sum(), 1)), 3)}
    q3['daily'][f'd{L}'] = res
    log(f'Q3 daily d{L}: thresholds {best[1]}  wet/dry {res["wetDry"]}')
    for k, v in res['test'].items():
        log(f'   test {k:9s}', fmt(v))
    for k, v in res['verdict'].items():
        log(f'   verdict {k:4s}', v, 'ALL hit', res['compare'][k]['hit']['ALL'], 'odist', res['compare'][k]['odist']['ALL'])

# hourly wet/dry (question 4, diagnostic): today's 40 % rule vs truth, by lead
q4 = {}
for L in LEADS:
    F = plurality(counts(VOTES[L]))
    ok = np.isfinite(F) & (Y >= 0) & TEST[:, None]
    okc = ok[:, SCORE]; fw = (F == 6)[:, SCORE] & okc; ow = (Y == 6)[:, SCORE] & okc
    q4[f'd{L}'] = {'forecastWet': round(float(fw.sum() / okc.sum()), 4), 'observedWet': round(float(ow.sum() / okc.sum()), 4),
                   'pod': round(float((fw & ow).sum() / max(ow.sum(), 1)), 3), 'far': round(float((fw & ~ow).sum() / max(fw.sum(), 1)), 3)}
R['q3'] = q3; R['q4'] = q4
log('Q4 hourly wet/dry', q4)
with open(OUT, 'w', encoding='utf-8') as f:
    json.dump(R, f, ensure_ascii=False, indent=1, default=lambda o: o.tolist() if hasattr(o, 'tolist') else str(o))
log('wrote', OUT)
