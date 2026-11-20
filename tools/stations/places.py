#!/usr/bin/env python3
"""Rule-based worldwide samples of populated places (GeoNames cities1000).

Usage:  python tools/stations/places.py [cities1000.txt]

Input: GeoNames cities1000 (CC BY 4.0, https://download.geonames.org/export/dump/cities1000.zip), downloaded into
.cache/geonames/ when no path is given. Writes .cache/places_P.json (sample P: population-weighted, 500 draws per
continent, systematic PPS along a Hilbert curve), .cache/places_A.json (sample A: the largest place in every
inhabited 1x1 degree cell) and .cache/places_summary.json. Deterministic: no random numbers.
Written by DeepSeek (DSH) from a spec, reviewed and adapted.
"""

from __future__ import annotations

import bisect
import json
import math
import statistics
import sys
from collections import Counter
from dataclasses import dataclass

import os, zipfile
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from common import CACHE, continent, get  # noqa: E402

CONTINENTS = ("AF", "AS", "EU", "NA", "SA", "OC")
CONT_INDEX = {c: i for i, c in enumerate(CONTINENTS)}
SKIP_CODES = {"PPLX", "PPLH", "PPLQ", "PPLW", "PPLCH"}
N_P = 500
GRID = 1 << 16                  # 65536 x 65536 Hilbert grid
GRID_MAX = GRID - 1


@dataclass(frozen=True)
class Place:
    id: int
    name: str
    cc: str
    cont: str
    lat: float
    lon: float
    z: int
    pop: int


def xy2d(n: int, x: int, y: int) -> int:
    """Distance of cell (x, y) along the standard Hilbert curve of side n."""
    d = 0
    s = n // 2
    while s > 0:
        rx = 1 if (x & s) else 0
        ry = 1 if (y & s) else 0
        d += s * s * ((3 * rx) ^ ry)
        # Rotate the quadrant so the next step follows the curve.
        if ry == 0:
            if rx == 1:
                x = n - 1 - x
                y = n - 1 - y
            x, y = y, x
        s //= 2
    return d


def hilbert_index(lat: float, lon: float) -> int:
    x = math.floor((lon + 180.0) / 360.0 * GRID_MAX)
    y = math.floor((lat + 90.0) / 180.0 * GRID_MAX)
    x = min(max(x, 0), GRID_MAX)
    y = min(max(y, 0), GRID_MAX)
    return xy2d(GRID, x, y)


def height(elev: str, dem: str) -> int:
    """Elevation column if present, otherwise dem; -9999 or missing dem -> 0."""
    elev = elev.strip()
    if elev:
        try:
            return int(elev)
        except ValueError:
            pass
    dem = dem.strip()
    if dem:
        try:
            value = int(dem)
        except ValueError:
            return 0
        return 0 if value == -9999 else value
    return 0


def load_places(path: str) -> list[Place]:
    places: list[Place] = []
    with open(path, encoding="utf-8", errors="replace") as handle:
        for line in handle:
            f = line.rstrip("\n").split("\t")
            if len(f) < 19 or f[6] != "P" or f[7] in SKIP_CODES:
                continue
            try:
                pop = int(f[14])
                lat = float(f[4])
                lon = float(f[5])
            except ValueError:
                continue
            if pop <= 0:
                continue
            cont = continent(f[8], lon)
            if cont is None or cont == "AN":
                continue
            places.append(
                Place(int(f[0]), f[2], f[8], cont, lat, lon,
                      height(f[15], f[16]), pop)
            )
    return places


def systematic_pps(pops: list[int], n: int) -> list[int]:
    """Systematic PPS draw: indices selected by points start + k*step."""
    total = sum(pops)
    if n <= 0 or total <= 0:
        return []
    step = total / n
    start = step / 2.0
    cumulative = []
    running = 0
    for pop in pops:
        running += pop
        cumulative.append(running)
    picks = []
    for k in range(n):
        point = start + k * step
        # First place whose cumulative population is >= the sample point,
        # i.e. the interval (previous cumulative, cumulative].
        idx = bisect.bisect_left(cumulative, point)
        if idx >= len(cumulative):
            idx = len(cumulative) - 1
        picks.append(idx)
    return picks


def sample_p(places: list[Place], n: int = N_P) -> list[dict]:
    rows: list[dict] = []
    for cont in CONTINENTS:
        group = [p for p in places if p.cont == cont]
        group.sort(key=lambda p: (hilbert_index(p.lat, p.lon), p.id))
        hits = Counter(systematic_pps([p.pop for p in group], n))
        for idx, place in enumerate(group):
            if hits[idx]:
                rows.append(make_row(place, hits[idx]))
    return sort_rows(rows)


def area_representatives(places: list[Place]) -> list[Place]:
    """One place per 1x1 degree cell: largest population, then smallest id."""
    best: dict[tuple[int, int], Place] = {}
    for place in places:
        cell = (math.floor(place.lat), math.floor(place.lon))
        current = best.get(cell)
        if (current is None or place.pop > current.pop
                or (place.pop == current.pop and place.id < current.id)):
            best[cell] = place
    return list(best.values())


def sample_a(places: list[Place]) -> list[dict]:
    return sort_rows([make_row(p, 1) for p in area_representatives(places)])


def make_row(place: Place, weight: int) -> dict:
    return {
        "id": place.id,
        "name": place.name,
        "cc": place.cc,
        "cont": place.cont,
        "lat": place.lat,
        "lon": place.lon,
        "z": place.z,
        "pop": place.pop,
        "weight": weight,
    }


def sort_rows(rows: list[dict]) -> list[dict]:
    return sorted(rows, key=lambda r: (CONT_INDEX[r["cont"]], r["id"]))


def median(values: list[int]):
    return statistics.median(values) if values else None


def build_summary(places: list[Place], p_rows: list[dict],
                  a_rows: list[dict]) -> dict:
    summary = {}
    for cont in CONTINENTS:
        frame = [p for p in places if p.cont == cont]
        p_cont = [r for r in p_rows if r["cont"] == cont]
        a_cont = [r for r in a_rows if r["cont"] == cont]
        summary[cont] = {
            "frame_places": len(frame),
            "frame_pop": sum(p.pop for p in frame),
            "p_places": len(p_cont),
            "p_weight": sum(r["weight"] for r in p_cont),
            "a_cells": len(a_cont),
            "p_median_z": median([r["z"] for r in p_cont]),
            "a_median_z": median([r["z"] for r in a_cont]),
        }
    return summary


def write_json(path: str, value) -> None:
    with open(path, "w", encoding="utf-8", newline="\n") as handle:
        json.dump(value, handle, ensure_ascii=False, indent=2)
        handle.write("\n")


def main(argv: list[str]) -> int:
    if len(argv) >= 2:
        path = argv[1]
    else:
        d = os.path.join(CACHE, 'geonames')
        os.makedirs(d, exist_ok=True)
        path = os.path.join(d, 'cities1000.txt')
        if not os.path.exists(path):
            z = os.path.join(d, 'cities1000.zip')
            if not os.path.exists(z):
                open(z, 'wb').write(get('https://download.geonames.org/export/dump/cities1000.zip', cache=False))
            zipfile.ZipFile(z).extract('cities1000.txt', d)
    places = load_places(path)
    p_rows = sample_p(places)
    a_rows = sample_a(places)
    summary = build_summary(places, p_rows, a_rows)
    write_json(os.path.join(CACHE, "places_P.json"), p_rows)
    write_json(os.path.join(CACHE, "places_A.json"), a_rows)
    write_json(os.path.join(CACHE, "places_summary.json"), summary)
    print(f"frame: {len(places)} places; P: {len(p_rows)} rows; "
          f"A: {len(a_rows)} cells")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
