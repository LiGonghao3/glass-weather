"""Plain-assert tests for density.py (run: python test_density.py)."""
import math

import numpy as np

import common
import os, sys
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from density import compute_place_metrics, haversine, weighted_median


def test_haversine_matches_common():
    """The vectorised haversine must agree with common.hav for a spread of coordinate pairs."""
    rng = np.random.default_rng(7)
    lat1 = rng.uniform(-89.0, 89.0, 250)
    lon1 = rng.uniform(-180.0, 180.0, 250)
    lat2 = rng.uniform(-89.0, 89.0, 250)
    lon2 = rng.uniform(-180.0, 180.0, 250)
    got = haversine(lat1, lon1, lat2, lon2)
    want = np.array([common.hav(a, b, c, d) for a, b, c, d in zip(lat1, lon1, lat2, lon2)])
    err = float(np.max(np.abs(got - want)))
    assert err < 1e-9, f"max haversine error {err}"
    # Antimeridian crossing: shorter way across the date line, ~222 km at the equator.
    assert abs(haversine(0, 179.0, 0, -179.0) - 222.39) < 0.05
    print(f"test_haversine_matches_common OK (max error {err:.2e} km)")


def test_weighted_median():
    """Cumulative-weight definition, including the '>= half' boundary."""
    assert weighted_median([1, 2, 3, 4], [1, 1, 1, 5]) == 4
    assert weighted_median([1, 2, 3, 4], [1, 1, 1, 1]) == 2
    assert weighted_median([4, 1, 3, 2], [1, 5, 1, 1]) == 1
    assert math.isnan(weighted_median([], []))
    print("test_weighted_median OK (4 and 2 as specified)")


# Toy case worked out by hand.  Places: p1 (0,0,z=10), p2 (0,1,z=100), p3 (2,2,z=500).
# Stations: s1 metar (0,0.1,elev=60), s2 synop realtime (0,0.5,elev=60),
#           s3 metar (0,1.2,elev=100), s4 other (2.5,2.5,elev=600).
# Along the equator 0.1 deg = 11.1195 km; other distances from common.hav.
TOY_PLACES = [
    {"id": "p1", "lat": 0.0, "lon": 0.0, "z": 10},
    {"id": "p2", "lat": 0.0, "lon": 1.0, "z": 100},
    {"id": "p3", "lat": 2.0, "lon": 2.0, "z": 500},
]
TOY_STATIONS = [
    {"id": "s1", "lat": 0.0, "lon": 0.1, "elev": 60, "kind": "metar", "realtime": True},
    {"id": "s2", "lat": 0.0, "lon": 0.5, "elev": 60, "kind": "synop", "realtime": True},
    {"id": "s3", "lat": 0.0, "lon": 1.2, "elev": 100, "kind": "metar", "realtime": False},
    {"id": "s4", "lat": 2.5, "lon": 2.5, "elev": 600, "kind": "other", "realtime": False},
]


def _close(got, want, tol=0.01):
    return abs(float(got) - float(want)) <= tol


def test_toy_case():
    """Check d1, dz1, counts, dzmin, k_near and k_best against hand calculations."""
    m = compute_place_metrics(TOY_PLACES, TOY_STATIONS, ["M", "M+S", "M+S+O"])

    # M = metar stations only: s1 and s3.
    # p1: nearest s1 (11.1195 km), dz 50; s3 at 133.4339 is the only other one within 200.
    assert _close(m["M"]["d1"][0], 11.1195)
    assert _close(m["M"]["dz1"][0], 50)
    assert m["M"]["n50"][0] == 1 and m["M"]["n100"][0] == 1 and m["M"]["n200"][0] == 2
    assert _close(m["M"]["dzmin"][0], 50) and _close(m["M"]["dzmin_d"][0], 11.1195)
    assert _close(m["M"]["k_near"][0], 0.49 * math.exp(-50 / 25))  # k uses the height difference dz1
    assert _close(m["M"]["k_best"][0], 0.49 * math.exp(-50 / 25))
    # p2: nearest s3 (22.239 km), dz 0; s1 is just beyond 100 km (100.0754).
    assert _close(m["M"]["d1"][1], 22.239)
    assert _close(m["M"]["dz1"][1], 0)
    assert m["M"]["n50"][1] == 1 and m["M"]["n100"][1] == 1 and m["M"]["n200"][1] == 2
    assert _close(m["M"]["dzmin"][1], 0) and _close(m["M"]["dzmin_d"][1], 22.239)
    assert _close(m["M"]["k_best"][1], 0.49)
    # p3: nothing within 200 km; nearest is s3 at 239.5145 km, so both k's are 0.
    assert _close(m["M"]["d1"][2], 239.5145)
    assert _close(m["M"]["dz1"][2], 400)
    assert m["M"]["n50"][2] == 0 and m["M"]["n100"][2] == 0 and m["M"]["n200"][2] == 0
    assert math.isnan(m["M"]["dzmin"][2]) and math.isnan(m["M"]["dzmin_d"][2])
    assert m["M"]["k_near"][2] == 0 and m["M"]["k_best"][2] == 0

    # M+S adds s2 at 55.5975 km; p1 now has a dz=50 tie, and the nearer s1 must win.
    assert _close(m["M+S"]["d1"][0], 11.1195)
    assert m["M+S"]["n50"][0] == 1 and m["M+S"]["n100"][0] == 2 and m["M+S"]["n200"][0] == 3
    assert _close(m["M+S"]["dzmin"][0], 50) and _close(m["M+S"]["dzmin_d"][0], 11.1195)
    # p2: s2 at 55.5975 km is inside 100 km but not inside 50 km, so n50 stays 1.
    assert m["M+S"]["n50"][1] == 1 and m["M+S"]["n100"][1] == 2 and m["M+S"]["n200"][1] == 3
    assert _close(m["M+S"]["k_near"][1], 0.49)  # nearest s3 has dz 0

    # M+S+O adds s4, which is only relevant to p3: 78.5963 km away, dz 100.
    assert _close(m["M+S+O"]["d1"][2], 78.5963)
    assert _close(m["M+S+O"]["dz1"][2], 100)
    assert m["M+S+O"]["n50"][2] == 0 and m["M+S+O"]["n100"][2] == 1 and m["M+S+O"]["n200"][2] == 1
    assert _close(m["M+S+O"]["dzmin"][2], 100) and _close(m["M+S+O"]["dzmin_d"][2], 78.5963)
    assert _close(m["M+S+O"]["k_near"][2], 0.49 * math.exp(-100 / 25))
    assert _close(m["M+S+O"]["k_best"][2], 0.49 * math.exp(-100 / 25))
    # For p1 and p2 the 'other' station is farther than 200 km and changes nothing.
    assert _close(m["M+S+O"]["n200"][0], 3) and _close(m["M+S+O"]["n200"][1], 3)
    print("test_toy_case OK (3 places x 4 stations, hand-checked)")


if __name__ == "__main__":
    test_haversine_matches_common()
    test_weighted_median()
    test_toy_case()
    print("all tests passed")
