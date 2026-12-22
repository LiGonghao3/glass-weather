#!/usr/bin/env python3
"""Backtest #9: can hourly forecasts alone announce rain? (docs/notifications.md)

Data already cached by backtests #3 and #5 (89 airports, 2026-08-22 .. 11-19, day-0 forecasts); no network access.
At every hour with two dry hours behind it, a rule may announce rain in the next L hours; it is right when a report in
those hours has precipitation. Rules were chosen on days 15-44 and are reported on days 45-89.
Run: python tools/backtest9/analyze.py
"""
import gzip
import json
import numpy as np

T = 2160
data = json.load(gzip.open('debug/bt3-data.json.gz'))
truth = json.load(gzip.open('debug/bt5-truth.json.gz'))['stations']
models = [m for m in data['models'] if 'grapes' not in m]


def arr(v):
    return np.array([np.nan if z is None else z for z in v], float)[:T]


amount, chance, wet, cont = [], [], [], []
for s in data['stations'].values():
    y = arr(truth[s['id']]['wet']) if s['id'] in truth else np.zeros(T)
    if not np.nansum(y):
        continue
    p, q = s['fc']['p']['0'], s['fc']['pop']['0']
    amount.append([arr(p[m]) if m in p else np.full(T, np.nan) for m in models])
    chance.append(np.nanmean(np.array([arr(q[m]) for m in q][:5]), 0))
    wet.append(y)
    cont.append(s['cont'])
amount, chance, wet, cont = np.array(amount), np.array(chance), np.array(wet), np.array(cont)
limit = np.array([0.2 if 'icon' in m else 0.1 for m in models])[None, :, None]
share = np.nanmean(np.where(np.isnan(amount), np.nan, amount >= limit), 1)   # share of the sources that say rain

# the product's calibration of the chance (backtest #3), learned at the airport itself with a day's delay
bins = np.digitize(np.nan_to_num(chance), range(0, 100, 10), right=True)
cal, a = chance.copy(), 1 / (45 * 24)
for s in range(len(wet)):
    num, den = np.zeros(11), np.zeros(11)
    for t in range(T):
        u = t - 24
        if u >= 0:
            num *= 1 - a
            den *= 1 - a
            if np.isfinite(wet[s, u]) and np.isfinite(chance[s, u]):
                num[bins[s, u]] += a * (chance[s, u] / 100 - wet[s, u])
                den[bins[s, u]] += a
        b = bins[s, t]
        if den[b] > 0:
            n = den[b] / a
            cal[s, t] = np.clip(chance[s, t] - 100 * num[b] / den[b] * n / (n + 3), 0, 100)


def score(hours, min_share, min_chance, again):
    i = np.arange(2, T - hours - 1)
    ahead = range(1, hours + 1)
    ok = (wet[:, i] == 0) & (wet[:, i - 1] == 0) & np.all([np.isfinite(wet[:, i + h]) for h in ahead], 0)
    hit = np.any([wet[:, i + h] == 1 for h in ahead], 0)
    rule = np.any([(share[:, i + h] >= min_share - 1e-9) & (cal[:, i + h] >= min_chance) for h in ahead], 0)
    starts = ok & (wet[:, i + 1] == 1)
    out = []
    for days in ((i // 24 >= 15) & (i // 24 < 45), i // 24 >= 45):
        said = rule & ok & days
        for s in range(len(wet)):
            last = -99
            for t in np.flatnonzero(said[s]):
                if t - last < again:
                    said[s, t] = False
                else:
                    last = t
        before = said.copy()
        for h in range(1, max(hours, again)):
            before[:, h:] |= said[:, :-h]
        due = starts & days
        by = {str(c): f'{(said & hit)[cont == c].sum() / max(1, said[cont == c].sum()):.0%} of {said[cont == c].sum()}' for c in np.unique(cont)}
        out.append((said.sum(), (said & hit).sum() / said.sum(), (due & before).sum() / due.sum(), said.sum() / len(wet) / days.sum() * 720, by))
    return out


print(f'{len(wet)} airports')
for name, rule in (('within 2 h, sources 85 %, chance 60', (2, .85, 60, 3)), ('within 4 h, half, chance 50', (4, .5, 50, 12)),
                   ('within 4 h, half, chance 60', (4, .5, 60, 12)), ('within 4 h, half, chance 70 (used)', (4, .5, 70, 12))):
    for part, (n, right, warned, month, by) in zip(('chosen on', 'tested on'), score(*rule)):
        print(f'{name} | {part}: {n} notices, right {right:.0%}, rain starts covered {warned:.0%}, {month:.1f} a month', by if part[0] == 't' else '')
