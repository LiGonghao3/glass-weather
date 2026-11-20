#!/usr/bin/env python3
"""Step 2: read the GHCNh 2026 archive (NOAA NCEI, successor of ISD) and keep compact hourly series per station.

Input: the all-stations tar of station-year PSV files, e.g.
  https://www.ncei.noaa.gov/oa/global-historical-climatology-network/hourly/archive/ghcn-hourly_v1.1.0_d2026_c20261119.tar.gz
(4.5 GB; downloading it once is ~30x faster than reading 12,600 Parquet files one by one). The tar is streamed, so it
is never unpacked to disk.
Per station:
  * meta: lat, lon, elev, newest report time (for the latency measurement), temperature reports in the window by report
    type (FM-12 = SYNOP, FM-15/FM-16 = METAR/SPECI, other = national networks etc.) and by source code;
  * hourly arrays over the window: temperature of the report nearest the full hour (within 10 min), its type
    (1 SYNOP, 2 METAR, 3 other), GHCNh quality flag set (0/1), dew point, 1-hour precipitation, the longest-period
    precipitation amount reported at that hour with its period (h), and present weather codes (MW1 manual SYNOP,
    AW1 automatic, AU1 METAR) as strings.
Output: .cache/scan/<station>.npz and .cache/scan-meta.json.
Usage: python tools/stations/scan.py <tar.gz>
"""
import io, json, os, sys, tarfile, time
from datetime import datetime, timezone

import numpy as np
import pandas as pd

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE  # noqa: E402

WINDOW_START = datetime(2026, 8, 18, tzinfo=timezone.utc)
DAYS = 90
NH = DAYS * 24
T0 = WINDOW_START.timestamp()
OUTDIR = os.path.join(CACHE, 'scan')
PCOLS = ['precipitation_3_hour', 'precipitation_6_hour', 'precipitation_9_hour', 'precipitation_12_hour',
         'precipitation_15_hour', 'precipitation_18_hour', 'precipitation_21_hour', 'precipitation_24_hour']
COLS = ['DATE', 'LATITUDE', 'LONGITUDE', 'ELEVATION', 'temperature', 'temperature_Quality_Code',
        'temperature_Report_Type', 'temperature_Source_Code', 'dew_point_temperature', 'precipitation',
        'pres_wx_MW1', 'pres_wx_AW1', 'pres_wx_AU1'] + PCOLS


def rtype(s):
    s = str(s).upper().replace('-', '')
    if s.startswith('FM12'):
        return 1
    if s.startswith('FM15') or s.startswith('FM16'):
        return 2
    return 3


def fnum(x):
    try:
        v = float(x)
        return v if np.isfinite(v) else np.nan
    except (TypeError, ValueError):
        return np.nan


def process(sid, raw):
    df = pd.read_csv(io.BytesIO(raw), sep='|', usecols=lambda c: c in COLS, dtype=str, keep_default_na=False,
                     na_values=[''], low_memory=False)
    for c in COLS:
        if c not in df.columns:
            df[c] = None
    lat, lon, elev = (fnum(df.LATITUDE.iloc[-1]), fnum(df.LONGITUDE.iloc[-1]), fnum(df.ELEVATION.iloc[-1])) if len(df) else (None,) * 3
    ts = pd.to_datetime(df.DATE, format='%Y-%m-%dT%H:%M:%S', utc=True, errors='coerce')
    rel = ((ts.astype('int64') // 10 ** 9) - T0).to_numpy(float) / 3600.0
    rel[ts.isna().to_numpy()] = np.nan
    hr = np.floor(rel + 0.5)
    dm = np.abs(rel - hr) * 60
    inw = (rel >= -0.5) & (rel < NH - 0.5)
    near = inw & (dm <= 10)
    temp = np.full(NH, np.nan, np.float32); typ = np.zeros(NH, np.int8); flag = np.zeros(NH, np.int8)
    td = np.full(NH, np.nan, np.float32); p1 = np.full(NH, np.nan, np.float32)
    pa = np.full(NH, np.nan, np.float32); pp = np.zeros(NH, np.int8)
    wx = {}
    tv = pd.to_numeric(df.temperature, errors='coerce').to_numpy(float)
    has_t = np.isfinite(tv)
    rt = np.array([rtype(x) for x in df.temperature_Report_Type])
    qc = df.temperature_Quality_Code.notna().to_numpy() & (df.temperature_Quality_Code.astype(str).str.strip() != '')
    counts = {k: int((has_t & inw & (rt == k)).sum()) for k in (1, 2, 3)}
    src = df.temperature_Source_Code[has_t & inw].value_counts().head(5).to_dict()
    last = float(np.nanmax(rel[has_t])) * 3600 + T0 if has_t.any() else None
    off = np.full(NH, 99.0)
    tdv = pd.to_numeric(df.dew_point_temperature, errors='coerce').to_numpy(float)
    p1v = pd.to_numeric(df.precipitation, errors='coerce').to_numpy(float)
    pav = {c: pd.to_numeric(df[c], errors='coerce').to_numpy(float) for c in PCOLS}
    for i in np.nonzero(near)[0]:
        h = int(hr[i]); d = dm[i]
        if has_t[i] and (d < off[h] - 1e-6 or (abs(d - off[h]) < 1e-6 and flag[h] and not qc[i])):
            off[h] = d; temp[h] = tv[i]; typ[h] = rt[i]; flag[h] = qc[i]
            if np.isfinite(tdv[i]):
                td[h] = tdv[i]
        if np.isfinite(p1v[i]) and not np.isfinite(p1[h]):
            p1[h] = p1v[i]
        for c in reversed(PCOLS):           # longest period first
            v = pav[c][i]
            if np.isfinite(v):
                per = int(c.split('_')[1])
                if per > pp[h]:
                    pa[h] = v; pp[h] = per
                break
        for c, tag in (('pres_wx_MW1', 'M'), ('pres_wx_AW1', 'A'), ('pres_wx_AU1', 'U')):
            v = df[c].iloc[i]
            if isinstance(v, str) and v.strip():
                wx.setdefault(str(h), []).append(tag + ':' + v.strip())
    meta = {'id': sid, 'lat': lat, 'lon': lon, 'elev': None if elev is None or not np.isfinite(elev) or elev < -900 else elev,
            'last': last, 'nSynop': counts[1], 'nMetar': counts[2], 'nOther': counts[3], 'sources': src,
            'nWx': len(wx), 'nP1': int(np.isfinite(p1).sum()), 'nPa': int(np.isfinite(pa).sum())}
    np.savez_compressed(os.path.join(OUTDIR, sid + '.npz'), temp=temp, typ=typ, flag=flag, td=td, p1=p1, pa=pa, pp=pp,
                        wx=np.array(json.dumps(wx)), meta=np.array(json.dumps(meta)))
    return meta


def main():
    os.makedirs(OUTDIR, exist_ok=True)
    t0 = time.time(); n = 0; metas = {}
    with tarfile.open(sys.argv[1], 'r|gz') as tar:
        for m in tar:
            if not m.isfile() or not m.name.endswith('.psv'):
                continue
            sid = os.path.basename(m.name).split('GHCNh_')[1].rsplit('_2026', 1)[0]
            raw = tar.extractfile(m).read()
            try:
                metas[sid] = process(sid, raw)
            except Exception as e:
                print(sid, 'error', e, flush=True)
            n += 1
            if n % 500 == 0:
                print(f'{n} stations  {time.time() - t0:.0f}s', flush=True)
    json.dump({'windowStart': WINDOW_START.isoformat(), 'days': DAYS, 'source': os.path.basename(sys.argv[1]),
               'stations': metas}, open(os.path.join(CACHE, 'scan-meta.json'), 'w'))
    print('done', n, 'stations', f'{time.time() - t0:.0f}s', flush=True)


if __name__ == '__main__':
    main()
