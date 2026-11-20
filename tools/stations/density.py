"""Station-density tables: how close are weather stations to a worldwide sample of places?

The samples are places_P.json (population-weighted draws) and places_A.json (one place per inhabited
1x1 degree cell).  For every place, and for each station configuration, we report the distance to the
nearest station, the height difference to it, station counts within 50/100/200 km, the smallest height
difference among stations within 200 km, and the two transfer factors k_near / k_best.  Results are
aggregated per continent (and for the whole world) with the place weights.

Usage:
    python tools/stations/density.py --stations .cache/stations-sets.json --out .cache/density.json
(defaults: places from .cache/ written by places.py; stations from .cache/stations-sets.json written by
stations_sets.py). Written by DeepSeek (DSH) from a spec, reviewed; fixed k_near (it used the distance instead of
the height difference).
"""
from __future__ import annotations

import argparse
import json
import math
import os
import time

import numpy as np

import sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, CONTS  # noqa: E402

R = 6371.0                       # Earth radius (km), same value as common.hav
CHUNK = 256                      # places processed per chunk
LAT_WINDOW = 200.0 / 111.0 + 0.01  # latitude prefilter (degrees) for stations within 200 km
NEAR_LIMIT = 200.0               # km, radius used for the "nearby" statistics
METRIC_KEYS = ("d1", "dz1", "n50", "n100", "n200", "dzmin", "dzmin_d", "k_near", "k_best")

# One dict of named predicates: add a configuration by adding an entry here.
# src: awc = METAR stations the app uses (aviationweather.gov); gts = SYNOP stations seen in the real-time GTS feed;
# ghcnh = eligible non-METAR GHCNh stations (SYNOP and national networks, delayed by days).
SETS = {
    "M": lambda s: s.get("src", "awc" if s["kind"] == "metar" else "") == "awc",
    "M+S": lambda s: s.get("src") in ("awc", "gts") if "src" in s else
           (s["kind"] == "metar" or (s["kind"] == "synop" and s["realtime"])),
    "M+G": lambda s: s.get("src") in ("awc", "ghcnh"),
    "M+S+G": lambda s: True,
    "M+S+O": lambda s: True,
}
DEFAULT_SETS = ["M", "M+S", "M+G", "M+S+G"]


def haversine(lat1, lon1, lat2, lon2):
    """Vectorised great-circle distance in km (same formula/radius as common.hav)."""
    r = np.radians
    x = (np.sin(r(lat2 - lat1) / 2) ** 2
         + np.cos(r(lat1)) * np.cos(r(lat2)) * np.sin(r(lon2 - lon1) / 2) ** 2)
    return 2 * R * np.arcsin(np.sqrt(np.minimum(1.0, x)))


def weighted_median(values, weights):
    """Smallest value whose cumulative weight reaches half of the total weight."""
    v = np.asarray(values, dtype=float)
    w = np.asarray(weights, dtype=float)
    if v.size == 0 or not np.isfinite(w).all() or w.sum() <= 0:
        return float("nan")
    order = np.argsort(v, kind="mergesort")
    v, w = v[order], w[order]
    cum = np.cumsum(w)
    i = int(np.searchsorted(cum, 0.5 * cum[-1], side="left"))
    return float(v[min(i, v.size - 1)])


def _wmean(mask, weights):
    """Weighted share of the rows selected by *mask* (NaN for zero total weight)."""
    total = float(weights.sum())
    return float(weights[mask].sum() / total) if total > 0 else float("nan")


def _finite(value):
    """Return a JSON-safe finite float, or None."""
    value = float(value)
    return value if math.isfinite(value) else None


def select_sets(spec):
    """Turn a comma separated --sets value into a validated list of configuration names."""
    names = [name.strip() for name in spec.split(",") if name.strip()]
    unknown = [name for name in names if name not in SETS]
    if unknown:
        raise SystemExit(f"unknown set(s): {', '.join(unknown)} (choose from {', '.join(SETS)})")
    if not names:
        raise SystemExit("--sets must name at least one configuration")
    return names


def load_inputs(places_dir, stations_path):
    """Load the two place samples, their frame summary, and the stations."""
    def read(name):
        with open(os.path.join(places_dir, name), encoding="utf-8") as f:
            return json.load(f)

    places = {"P": read("places_P.json"), "A": read("places_A.json")}
    summary = read("places_summary.json")
    with open(stations_path, encoding="utf-8") as f:
        stations = json.load(f)
    return places, summary, stations


def _place_arrays(places):
    lat = np.array([p["lat"] for p in places], dtype=float)
    lon = np.array([p["lon"] for p in places], dtype=float)
    z = np.array([p["z"] for p in places], dtype=float)
    return lat, lon, z


def _station_arrays(stations):
    lat = np.array([s["lat"] for s in stations], dtype=float)
    lon = np.array([s["lon"] for s in stations], dtype=float)
    elev = np.array([s["elev"] for s in stations], dtype=float)
    masks = {name: np.array([bool(pred(s)) for s in stations], dtype=bool)
             for name, pred in SETS.items()}
    return lat, lon, elev, masks


def _exact_nearest(result, rows, plat, plon, pz, sel, slat, slon, selev):
    """Recompute d1/dz1 for rows whose nearest station was outside the 200 km latitude band."""
    if rows.size == 0 or sel.size == 0:
        return
    for i in rows:
        d = haversine(plat[i], plon[i], slat[sel], slon[sel])
        j = int(np.argmin(d))
        result["d1"][i] = float(d[j])
        result["dz1"][i] = abs(pz[i] - selev[sel][j])


def compute_place_metrics(places, stations, configs, chunk=CHUNK):
    """Per-place metrics for every configuration.

    Returns ``{config: {metric: ndarray}}`` in the order of *places*.  Places are processed in
    chunks against all stations of that latitude band; the band is wide enough to contain every
    station within 200 km, which is all the count/minimum statistics need.
    """
    plat, plon, pz = _place_arrays(places)
    slat, slon, selev, set_masks = _station_arrays(stations)
    n = len(places)

    result = {name: {key: np.full(n, np.nan) for key in METRIC_KEYS} for name in configs}
    for name in configs:
        result[name]["d1"][:] = np.inf

    for start in range(0, n, chunk):
        stop = min(start + chunk, n)
        p_lat, p_lon, p_z = plat[start:stop], plon[start:stop], pz[start:stop]

        lo = float(p_lat.min()) - LAT_WINDOW
        hi = float(p_lat.max()) + LAT_WINDOW
        cand = np.nonzero((slat >= lo) & (slat <= hi))[0]
        if cand.size:
            c_lat, c_lon = slat[cand], slon[cand]
            dlat = np.abs(p_lat[:, None] - c_lat[None, :])
            dist = haversine(p_lat[:, None], p_lon[:, None], c_lat[None, :], c_lon[None, :])
            dist[dlat > LAT_WINDOW] = np.inf

        for name in configs:
            m = result[name]
            if not cand.size:
                m["d1"][start:stop] = np.inf
                continue
            keep = np.nonzero(set_masks[name][cand])[0]
            if keep.size == 0:
                m["d1"][start:stop] = np.inf
                continue

            d = dist[:, keep]
            dz = np.abs(p_z[:, None] - selev[cand[keep]][None, :])
            rows = np.arange(d.shape[0])

            d1 = d.min(axis=1)
            dz1 = np.where(np.isfinite(d1), dz[rows, d.argmin(axis=1)], np.nan)
            in200 = d <= NEAR_LIMIT
            any200 = in200.any(axis=1)

            m["d1"][start:stop] = d1
            m["dz1"][start:stop] = dz1
            m["n50"][start:stop] = (d <= 50.0).sum(axis=1)
            m["n100"][start:stop] = (d <= 100.0).sum(axis=1)
            m["n200"][start:stop] = in200.sum(axis=1)

            # Smallest |dz| within 200 km; ties are broken by the nearer station.
            dzmin = np.where(in200, dz, np.inf).min(axis=1)
            tie = in200 & (dz == dzmin[:, None])
            dzmin_d = np.where(tie, d, np.inf).min(axis=1)
            m["dzmin"][start:stop] = np.where(any200, dzmin, np.nan)
            m["dzmin_d"][start:stop] = np.where(any200, dzmin_d, np.nan)
            m["k_best"][start:stop] = np.where(
                any200, 0.49 * np.exp(-np.where(any200, dzmin, 0.0) / 25.0), 0.0)

    # The band misses stations farther than 200 km; recover the true nearest station for those
    # (rare) places so d1/dz1 are exact everywhere.
    for name in configs:
        d1 = result[name]["d1"]
        rows = np.nonzero((~np.isfinite(d1)) | (d1 > NEAR_LIMIT))[0]
        sel = np.nonzero(set_masks[name])[0]
        _exact_nearest(result[name], rows, plat, plon, pz, sel, slat, slon, selev)
        d1, dz1 = result[name]["d1"], result[name]["dz1"]
        result[name]["k_near"] = np.where(
            d1 <= NEAR_LIMIT, 0.49 * np.exp(-np.where(np.isfinite(dz1), dz1, 0.0) / 25.0), 0.0)

    return result


def summarise(metrics, groups, weights, all_weights):
    """Aggregate per-place metrics per continent and for ALL.

    *weights* are used for the continent rows and *all_weights* for the ALL row (frame-population
    scaled for sample P, plain cells for sample A).
    """
    out = {}
    for name, m in metrics.items():
        per_cont = {}
        for cont in CONTS + ["ALL"]:
            sel = np.ones(len(groups), dtype=bool) if cont == "ALL" else groups == cont
            w = all_weights if cont == "ALL" else weights
            ws = w[sel]
            row = {}
            for lim in (50, 100, 200):
                row[f"share{lim}"] = _wmean(m[f"n{lim}"][sel] > 0, ws)
            row["med_d1"] = weighted_median(m["d1"][sel], ws)

            near = sel & (m["d1"] <= NEAR_LIMIT)
            row["med_dz1"] = weighted_median(m["dz1"][near], w[near])
            has200 = sel & np.isfinite(m["dzmin"])
            row["med_dzmin"] = weighted_median(m["dzmin"][has200], w[has200])
            row["share200_dz50"] = _wmean(m["dzmin"][sel] <= 50.0, ws)
            row["mean_k_near"] = float((ws * m["k_near"][sel]).sum() / ws.sum()) \
                if ws.sum() > 0 else float("nan")
            row["mean_k_best"] = float((ws * m["k_best"][sel]).sum() / ws.sum()) \
                if ws.sum() > 0 else float("nan")
            per_cont[cont] = row
        out[name] = per_cont
    return out


def sparse_countries(places, metrics, configs, min_cells=10, threshold=0.5, top=40):
    """Countries with >=10 cells whose within-100-km share under M is below 50%, by M+S gain."""
    if "M" not in configs or "M+S" not in configs:
        return []
    groups = {}
    for i, p in enumerate(places):
        groups.setdefault((p["cc"], p["cont"]), []).append(i)

    rows = []
    for (cc, cont), idx in groups.items():
        if len(idx) < min_cells:
            continue
        idx = np.asarray(idx)
        share = {name: float((metrics[name]["n100"][idx] > 0).mean()) for name in configs}
        if share["M"] >= threshold:
            continue
        gain = share["M+S"] - share["M"]
        rows.append((gain, {
            "cc": cc,
            "cont": cont,
            "cells": int(len(idx)),
            "share": {name: round(value, 4) for name, value in share.items()},
            "gain": round(gain, 4),
        }))
    rows.sort(key=lambda item: (-item[0], item[1]["cc"]))
    return [row for _, row in rows[:top]]


def per_place_rows(places, metrics, configs):
    """Compact per-place records (metrics rounded to 0.1; non-finite values become null)."""
    def r1(value):
        value = float(value)
        return round(value, 1) if math.isfinite(value) else None

    rows = []
    for i, p in enumerate(places):
        row = {"id": p["id"], "cont": p["cont"], "cc": p["cc"], "weight": p["weight"]}
        for name in configs:
            row[name] = {key: r1(metrics[name][key][i]) for key in METRIC_KEYS}
        rows.append(row)
    return rows


# --------------------------------------------------------------------------- Markdown output

_SUMMARY_COLUMNS = [
    ("n50%", "share50", lambda v: f"{100 * v:.1f}%"),
    ("n100%", "share100", lambda v: f"{100 * v:.1f}%"),
    ("n200%", "share200", lambda v: f"{100 * v:.1f}%"),
    ("d1", "med_d1", lambda v: f"{v:.0f}"),
    ("dz1", "med_dz1", lambda v: f"{v:.0f}"),
    ("dzmin", "med_dzmin", lambda v: f"{v:.0f}"),
    ("dz50%", "share200_dz50", lambda v: f"{100 * v:.1f}%"),
    ("k_near", "mean_k_near", lambda v: f"{v:.3f}"),
    ("k_best", "mean_k_best", lambda v: f"{v:.3f}"),
]


def _cell(value, fmt):
    if value is None or (isinstance(value, float) and not math.isfinite(value)):
        return "—"
    return fmt(value)


def markdown_table(header, rows):
    """Render a list of rows as a GitHub-flavoured Markdown table."""
    lines = ["| " + " | ".join(header) + " |",
             "|" + "|".join(["---"] * len(header)) + "|"]
    for row in rows:
        lines.append("| " + " | ".join(str(cell) for cell in row) + " |")
    return "\n".join(lines)


def sample_markdown(sample, summary, configs):
    """One wide table: continent rows, one column group per configuration."""
    header = ["cont"]
    for name in configs:
        header.extend(f"{name} {label}" for label, _, _ in _SUMMARY_COLUMNS)
    rows = []
    for cont in CONTS + ["ALL"]:
        row = [cont]
        for name in configs:
            stats = summary[name][cont]
            row.extend(_cell(stats[key], fmt) for _, key, fmt in _SUMMARY_COLUMNS)
        rows.append(row)
    return f"**Sample {sample}** (shares in %, distances in km, dz in m)\n\n" + \
        markdown_table(header, rows)


def sparse_markdown(rows, configs):
    """Markdown table of the sparse-country list."""
    header = ["cc", "cont", "cells"] + [f"{name} n100%" for name in configs] + ["gain M+S-M"]
    body = []
    for r in rows:
        body.append([r["cc"], r["cont"], r["cells"]]
                    + [f"{100 * r['share'][name]:.1f}%" for name in configs]
                    + [f"{100 * r['gain']:+.1f} pp"])
    if not body:
        return "*No country qualifies.*"
    return markdown_table(header, body)


# --------------------------------------------------------------------------- CLI

def main(argv=None):
    """Parse arguments, compute both samples, write JSON, print the report tables."""
    started = time.perf_counter()
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--places-dir", default=CACHE, help="folder with places_P/A.json and places_summary.json")
    ap.add_argument("--stations", default=os.path.join(CACHE, "stations-sets.json"), help="stations JSON file")
    ap.add_argument("--out", default=os.path.join(CACHE, "density.json"), help="output JSON file")
    ap.add_argument("--sets", default=",".join(DEFAULT_SETS),
                    help="comma separated station configurations (default: M,M+S,M+S+O)")
    args = ap.parse_args(argv)
    configs = select_sets(args.sets)

    places, frame, stations = load_inputs(args.places_dir, args.stations)

    results, summaries = {}, {}
    for sample in ("P", "A"):
        metrics = compute_place_metrics(places[sample], stations, configs)
        groups = np.array([p["cont"] for p in places[sample]])
        if sample == "P":
            weights = np.array([p["weight"] for p in places[sample]], dtype=float)
            all_weights = np.array(
                [p["weight"] / 500.0 * frame[p["cont"]]["frame_pop"] for p in places[sample]],
                dtype=float)
        else:
            weights = np.ones(len(places[sample]), dtype=float)
            all_weights = np.ones(len(places[sample]), dtype=float)
        results[sample] = metrics
        summaries[sample] = summarise(metrics, groups, weights, all_weights)

    sparse = sparse_countries(places["A"], results["A"], configs)
    output = {
        "P": {name: {cont: {key: _finite(value) for key, value in row.items()}
                     for cont, row in summaries["P"][name].items()} for name in configs},
        "A": {name: {cont: {key: _finite(value) for key, value in row.items()}
                     for cont, row in summaries["A"][name].items()} for name in configs},
        "sparseCountries": sparse,
        "perPlace": {sample: per_place_rows(places[sample], results[sample], configs)
                     for sample in ("P", "A")},
    }
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(output, f, ensure_ascii=False, allow_nan=False, separators=(",", ":"))

    print(f"# Station density\n\nStations: {len(stations)}; "
          f"places: P={len(places['P'])}, A={len(places['A'])}; sets: {', '.join(configs)}\n")
    for sample in ("P", "A"):
        print(sample_markdown(sample, summaries[sample], configs))
        print()
    print("**Sparse countries (sample A, >=10 cells, M n100 < 50%)**\n")
    print(sparse_markdown(sparse, configs))
    elapsed = time.perf_counter() - started
    print(f"\nRun time: {elapsed:.1f} s")
    return output


if __name__ == "__main__":
    main()
