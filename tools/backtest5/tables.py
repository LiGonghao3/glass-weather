#!/usr/bin/env python3
"""Backtest #5: print the tables of docs/backtest-5.md from debug/backtest5.json (run analyze.py first)."""
import json, os
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
R = json.load(open(os.path.join(ROOT, 'debug', 'backtest5.json'), encoding='utf-8'))
CONTS = ['AF', 'AS', 'EU', 'NA', 'SA', 'OC']


def ci(r):
    return f"{r['etsDiff']:+.3f} [{r['etsLo']:+.3f}, {r['etsHi']:+.3f}]"


def row(name, res, truth='wet'):
    for L in sorted(res):
        g = res[L][truth]
        a = g['ALL']
        s = f"{name:12s} {L} n {a['n']:6d} obs {a['obs']:.3f} shown {a['shown']:.3f} bias {a['bias']:.2f} POD {a['pod']:.2f} " \
            f"FAR {a['far']:.2f} PC {a['pc']:.3f} ETS {a['ets']:.3f}"
        if 'etsDiff' in a:
            s += f" | dETS {ci(a)} dPC {a['pcDiff']:+.3f} | " + ' '.join(
                f"{c} {g[c]['etsDiff']:+.3f}[{g[c]['etsLo']:+.3f},{g[c]['etsHi']:+.3f}]" for c in CONTS if c in g)
        print(s)


print('=== test, main truth: today + every family (hourly) ===')
row('H0', R['test']['hourly']['H0'])
for k, v in R['familyTests']['hourly'].items():
    row(k, v)
print('=== test, main truth (daily) ===')
row('D0', R['test']['daily']['D0'])
for k, v in R['familyTests']['daily'].items():
    row(k, v)
for truth in ('inst', 'notrace'):
    print(f'=== sensitivity {truth}: hourly ===')
    row('H0', R['test']['hourly']['H0'], truth)
    for k, v in R['familyTests']['hourly'].items():
        row(k, v, truth)
    print(f'=== sensitivity {truth}: daily ===')
    row('D0', R['test']['daily']['D0'], truth)
    for k, v in R['familyTests']['daily'].items():
        row(k, v, truth)
print('=== verdicts ===')
for kind in ('hourly', 'daily'):
    for k, v in R['familyVerdicts'][kind].items():
        print(kind, k, v['rule'], 'PASS' if v['pass'] else f"FAIL ({len(v['failing'])})")
D = R['reviewDiagnostics']
print('=== hourly nodz truth ===')
for k, v in D['hourlyNodz'].items():
    for L, g in v.items():
        print(k, L, ci(g['ALL']), 'shown', g['ALL']['shown'], 'obs', g['ALL']['obs'])
print('=== daily definitions ===')
for k, v in D['dailyDefinitions'].items():
    for L, g in v.items():
        print(k, L, ' '.join(f"{t}: {ci(g[t]['ALL'])} obs {g[t]['ALL']['obs']:.2f} worstCont {min((g[t][c]['etsHi'], c) for c in CONTS if c in g[t])}" for t in g))
print('=== head to head ===')
for k, v in D['headToHead'].items():
    if 'd0' in v or 'd1' in v:
        for L, g in v.items():
            print(k, L, ' | '.join(f"{t} {ci(g[t]['ALL'])}" for t in g))
    else:
        for t, g in v.items():
            print(k, t, ci(g['ALL']), ' '.join(f"{c} {g[c]['etsDiff']:+.3f}[{g[c]['etsLo']:+.3f},{g[c]['etsHi']:+.3f}]" for c in CONTS if c in g))
print('=== truth composition ===')
print(json.dumps(R['truthComposition'], indent=0))
