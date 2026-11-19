#!/usr/bin/env python3
"""Build tools/archive/sites.csv from IEM ASOS network listings.

Implements the rule-based selection described in the task: ICAO 4-letter
stations, still active, archive since 2020-01-01, farthest-point sampling
inside each unit, and a 7-day METAR completeness check (>= 140 of 168 hours).

Two documented source-reality shims:
  * IEM US ASOS listings use 3-letter local ids; the CONUS ICAO is K + id.
  * IEM's Macau network is MR__ASOS; MO__ASOS is empty.

The quota table sums to 33 METAR sites; EXTRA_SITES adds the plateau station from GHCNh.
Shortfalls are logged as warnings instead of being filled with invented stations.
"""

from __future__ import annotations

import argparse
import csv
import io
import json
import math
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from dataclasses import dataclass
from datetime import date, datetime, timedelta, timezone
from pathlib import Path

USER_AGENT = "glass-weather-archive/0.1 (research)"
BASE_URL = "https://mesonet.agron.iastate.edu"
TIMEOUT_S = 60
MIN_INTERVAL_S = 2.0
MAX_RETRIES = 3
OBS_THRESHOLD = 140
OBS_DAYS = 7
ARCHIVE_CUTOFF = date(2020, 1, 1)
STATED_TOTAL = 33  # quota table; EXTRA_SITES are added on top

NETWORK_REGION = {
    "CN__ASOS": "CN",
    "HK__ASOS": "HK",
    "MO__ASOS": "MO",
    "JP__ASOS": "JP",
    "SG__ASOS": "SG",
    "DE__ASOS": "DE",
    "NY_ASOS": "US",
    "GA_ASOS": "US",
    "IL_ASOS": "US",
    "TX_ASOS": "US",
    "CO_ASOS": "US",
    "WA_ASOS": "US",
    "CA_ASOS": "US",
}
MO_FALLBACK_NETWORK = "MR__ASOS"

CN_UNITS = [
    "CN-plateau",
    "CN-south-coast",
    "CN-northeast",
    "CN-northwest-arid",
    "CN-southwest",
    "CN-jiangnan",
    "CN-north-plain",
]
US_UNITS = ["US-west", "US-mountain", "US-central", "US-east"]
UNIT_ORDER = CN_UNITS + ["HK", "MO", "JP", "SG", "DE"] + US_UNITS

QUOTA = {
    "CN-plateau": 0,  # no active METAR station; see EXTRA_SITES
    "CN-south-coast": 3,
    "CN-northeast": 3,
    "CN-northwest-arid": 3,
    "CN-southwest": 3,
    "CN-jiangnan": 3,
    "CN-north-plain": 3,
    "HK": 1,
    "MO": 1,
    "JP": 4,
    "SG": 1,
    "DE": 4,
    "US-west": 1,
    "US-mountain": 1,
    "US-central": 1,
    "US-east": 1,
}

# Archive points should sit where users live. Each unit starts from its main-city airport (SEEDS);
# for JP/DE/US the candidates are also limited to major-city airports (RESTRICT), otherwise
# farthest-point sampling picks remote islands (Kitadaito, Yonaguni, Sylt). The full candidate
# pool is still used for the training-station selection in A1 (docs/training-spec.md 1.1).
SEEDS = {
    "CN-south-coast": "ZGGG", "CN-jiangnan": "ZSPD", "CN-north-plain": "ZBAA", "CN-northeast": "ZYHB",
    "CN-northwest-arid": "ZWWW", "CN-southwest": "ZUUU", "JP": "RJTT", "DE": "EDDF",
    "US-west": "KSEA", "US-mountain": "KDEN", "US-central": "KORD", "US-east": "KJFK",
}
RESTRICT = {
    "JP": ["RJTT", "RJBB", "RJCC", "ROAH", "RJFF", "RJGG", "RJSS", "RJOA", "RJCH", "RJFK"],
    "DE": ["EDDF", "EDDM", "EDDB", "EDDH", "EDDL", "EDDK", "EDDS", "EDDN", "EDDP", "EDDW", "EDDV"],
    "US-west": ["KSEA", "KSFO", "KLAX", "KSAN"],
    "US-mountain": ["KDEN", "KELP"],
    "US-central": ["KORD", "KDFW", "KIAH", "KMDW"],
    "US-east": ["KJFK", "KATL", "KLGA"],
}
# No active METAR station above 2500 m in IEM (ZULS/ZUBD/ZUKD stopped 2014-2018) and aviationweather.gov
# has none either; GHCNh has one plateau national station in 2026 (Xigaze 55578, ~1 month lag). It is
# added as a fixed row without the `metar` source; its truth comes from GHCNh later.
EXTRA_SITES = [
    {"site_id": "chm55578", "icao": "", "name": "Xigaze", "lat": 29.25, "lon": 88.8833, "elev_m": 3837.0,
     "region": "CN", "unit": "CN-plateau", "network": "GHCNh:CHM00055578", "archive_begin": "",
     "obs_hours_7d": "", "sources": "om;om_aq;qweather"},
]

COLUMNS = [
    "site_id",
    "icao",
    "name",
    "lat",
    "lon",
    "elev_m",
    "service_region",
    "unit",
    "network",
    "archive_begin",
    "obs_hours_7d",
    "sources",
]

WARNINGS: list[str] = []


def warn(message: str) -> None:
    WARNINGS.append(message)
    print(f"[warn] {message}", file=sys.stderr, flush=True)


def info(message: str) -> None:
    print(f"[info] {message}", file=sys.stderr, flush=True)


@dataclass
class Station:
    icao: str
    name: str
    lat: float
    lon: float
    elev_m: float
    region: str
    network: str
    archive_begin: str
    unit: str = ""
    obs_hours_7d: int = 0


class IEMClient:
    """Throttled, retrying HTTP client for mesonet.agron.iastate.edu."""

    def __init__(self, min_interval: float = MIN_INTERVAL_S) -> None:
        self.min_interval = max(MIN_INTERVAL_S, min_interval)
        self._last_request = 0.0

    def _throttle(self) -> None:
        wait = self.min_interval - (time.monotonic() - self._last_request)
        if wait > 0:
            time.sleep(wait)

    def get(self, url: str) -> bytes:
        last_error: BaseException | None = None
        for attempt in range(MAX_RETRIES + 1):
            self._throttle()
            try:
                request = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
                with urllib.request.urlopen(request, timeout=TIMEOUT_S) as response:
                    body = response.read()
                self._last_request = time.monotonic()
                return body
            except urllib.error.HTTPError as exc:
                self._last_request = time.monotonic()
                last_error = exc
                retryable = exc.code == 429 or 500 <= exc.code < 600
                if not retryable or attempt >= MAX_RETRIES:
                    raise
                wait = 2.0 ** attempt
                warn(f"HTTP {exc.code} for {url}; retry {attempt + 1}/{MAX_RETRIES} in {wait:.0f}s")
            except (urllib.error.URLError, TimeoutError, OSError) as exc:
                self._last_request = time.monotonic()
                last_error = exc
                if attempt >= MAX_RETRIES:
                    raise
                wait = 2.0 ** attempt
                warn(f"{type(exc).__name__} for {url}; retry {attempt + 1}/{MAX_RETRIES} in {wait:.0f}s")
            time.sleep(wait)
        raise last_error  # pragma: no cover


def haversine_km(lat1: float, lon1: float, lat2: float, lon2: float) -> float:
    radius = 6371.0
    phi1, phi2 = math.radians(lat1), math.radians(lat2)
    dphi = math.radians(lat2 - lat1)
    dlambda = math.radians(lon2 - lon1)
    a = math.sin(dphi / 2.0) ** 2 + math.cos(phi1) * math.cos(phi2) * math.sin(dlambda / 2.0) ** 2
    a = min(1.0, max(0.0, a))
    return 2.0 * radius * math.asin(math.sqrt(a))


def assign_unit(region: str, lat: float, lon: float, elev_m: float) -> str:
    if region == "CN":
        if elev_m >= 2500:
            return "CN-plateau"
        if lat < 25.5 and lon >= 105:
            return "CN-south-coast"
        if lat >= 40.5 and lon >= 119:
            return "CN-northeast"
        if (lon < 106 and lat >= 34) or (lon < 110 and lat >= 37):
            return "CN-northwest-arid"
        if lon < 110 and lat < 34:
            return "CN-southwest"
        if 25.5 <= lat < 32.5:
            return "CN-jiangnan"
        return "CN-north-plain"
    if region == "US":
        if lon < -114:
            return "US-west"
        if lon < -100:
            return "US-mountain"
        if lon < -87:
            return "US-central"
        return "US-east"
    return region


def sources_for(region: str) -> str:
    sources = ["om", "metar", "om_aq"]
    if region in ("CN", "HK", "MO"):
        sources.append("qweather")
    if region == "HK":
        sources.append("hko")
    if region == "US":
        sources.append("nws")
    if region == "DE":
        sources.append("dwd")
    if region == "JP":
        sources.append("jma")
    if region == "SG":
        sources.append("nea")
    return ";".join(sources)


def station_from_feature(
    feature: dict,
    region: str,
    network: str,
    us_ids: bool,
) -> Station | None:
    props = feature.get("properties") or {}
    sid = str(props.get("sid") or "").strip()

    if us_ids:
        # IEM US ASOS uses 3-letter local ids; CONUS ICAO is K + local id.
        if re.fullmatch(r"[A-Z]{3}", sid):
            icao = "K" + sid
        elif re.fullmatch(r"[A-Z]{4}", sid):
            icao = sid
        else:
            return None
    else:
        if not re.fullmatch(r"[A-Z]{4}", sid):
            return None
        icao = sid

    archive_end = props.get("archive_end")
    if archive_end is not None and str(archive_end).strip() not in ("", "null", "None"):
        return None
    online = props.get("online")
    if online is False or (isinstance(online, str) and online.strip().lower() == "false"):
        return None

    raw_begin = str(props.get("archive_begin") or "").strip()
    if len(raw_begin) < 10:
        return None
    try:
        archive_begin = datetime.strptime(raw_begin[:10], "%Y-%m-%d").date()
    except ValueError:
        return None
    if archive_begin > ARCHIVE_CUTOFF:
        return None

    geometry = feature.get("geometry") or {}
    coordinates = geometry.get("coordinates")
    if not isinstance(coordinates, (list, tuple)) or len(coordinates) < 2:
        return None
    try:
        lon = float(coordinates[0])
        lat = float(coordinates[1])
    except (TypeError, ValueError):
        return None

    try:
        elev_m = float(props.get("elevation"))
    except (TypeError, ValueError):
        elev_m = 0.0

    return Station(
        icao=icao,
        name=str(props.get("sname") or sid),
        lat=lat,
        lon=lon,
        elev_m=elev_m,
        region=region,
        network=network,
        archive_begin=raw_begin[:10],
        unit=assign_unit(region, lat, lon, elev_m),
    )


def download_network(client: IEMClient, network: str) -> list[dict]:
    url = f"{BASE_URL}/geojson/network/{urllib.parse.quote(network)}.geojson"
    try:
        body = client.get(url)
    except urllib.error.HTTPError as exc:
        warn(f"network {network}: HTTP {exc.code}; skipped")
        return []
    except Exception as exc:  # network/parse errors must not abort the run
        warn(f"network {network}: {type(exc).__name__}; skipped")
        return []
    try:
        document = json.loads(body.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        warn(f"network {network}: bad JSON ({type(exc).__name__}); skipped")
        return []
    features = document.get("features")
    if not isinstance(features, list):
        warn(f"network {network}: no feature list; skipped")
        return []
    if not features:
        warn(f"network {network}: 0 features")
    return features


def obs_hours_7d(client: IEMClient, icao: str, end_date: date) -> int:
    start_date = end_date - timedelta(days=OBS_DAYS)
    query = urllib.parse.urlencode(
        {
            "station": icao,
            "data": "tmpc",
            "year1": start_date.year,
            "month1": start_date.month,
            "day1": start_date.day,
            "year2": end_date.year,
            "month2": end_date.month,
            "day2": end_date.day,
            "tz": "Etc/UTC",
            "format": "onlycomma",
            "missing": "M",
            "report_type": "3",
        }
    )
    text = client.get(f"{BASE_URL}/cgi-bin/request/asos.py?{query}").decode("utf-8", "replace")
    rows = csv.reader(io.StringIO(text))
    header = next(rows, None)
    if not header:
        return 0
    names = [cell.strip().lower() for cell in header]
    try:
        valid_col = names.index("valid")
        tmpc_col = names.index("tmpc")
    except ValueError:
        return 0

    hours: set[str] = set()
    for row in rows:
        if len(row) <= max(valid_col, tmpc_col):
            continue
        valid = row[valid_col].strip()
        value = row[tmpc_col].strip()
        if len(valid) < 13 or value in ("", "M", "m", "NA", "NaN", "nan", "None"):
            continue
        try:
            float(value)
        except ValueError:
            continue
        hours.add(valid[:13])
    return len(hours)


def select_unit(
    unit: str,
    candidates: list[Station],
    quota: int,
    client: IEMClient,
    end_date: date,
) -> list[Station]:
    if unit in RESTRICT:
        allowed = set(RESTRICT[unit])
        candidates = [s for s in candidates if s.icao in allowed]
    remaining = sorted(candidates, key=lambda s: (s.archive_begin, s.icao))
    picks: list[Station] = []

    while len(picks) < quota and remaining:
        if not picks:
            seed = [s for s in remaining if s.icao == SEEDS.get(unit)]
            candidate = seed[0] if seed else remaining[0]
        else:
            candidate = None
            best_distance = -1.0
            for station in sorted(remaining, key=lambda s: s.icao):
                distance = min(
                    haversine_km(station.lat, station.lon, picked.lat, picked.lon)
                    for picked in picks
                )
                if distance > best_distance:
                    best_distance = distance
                    candidate = station
            assert candidate is not None

        try:
            hours = obs_hours_7d(client, candidate.icao, end_date)
        except Exception as exc:
            warn(f"station {candidate.icao}: METAR request failed ({type(exc).__name__}); rejected")
            hours = 0

        remaining.remove(candidate)
        candidate.obs_hours_7d = hours
        if hours >= OBS_THRESHOLD:
            picks.append(candidate)
        else:
            info(f"station {candidate.icao} ({unit}): {hours} obs hours in 7d; rejected")

    if len(picks) < quota:
        warn(f"unit {unit}: quota {quota}, picked {len(picks)} (candidates exhausted)")
    return picks


def min_pairwise_km(stations: list[Station]) -> float | None:
    if len(stations) < 2:
        return None
    best = math.inf
    for i, first in enumerate(stations):
        for second in stations[i + 1 :]:
            best = min(best, haversine_km(first.lat, first.lon, second.lat, second.lon))
    return best


def write_csv(path: Path, stations: list[Station]) -> None:
    rows = [
        [e["site_id"], e["icao"], e["name"], f"{e['lat']:.4f}", f"{e['lon']:.4f}", f"{e['elev_m']:.1f}",
         e["region"], e["unit"], e["network"], e["archive_begin"], e["obs_hours_7d"], e["sources"]]
        for e in EXTRA_SITES
    ]
    for station in stations:
        rows.append(
                [
                    station.icao.lower(),
                    station.icao,
                    station.name,
                    f"{station.lat:.4f}",
                    f"{station.lon:.4f}",
                    f"{station.elev_m:.1f}",
                    station.region,
                    station.unit,
                    station.network,
                    station.archive_begin,
                    station.obs_hours_7d,
                    sources_for(station.region),
                ]
        )
    rows.sort(key=lambda r: (r[6], r[7], r[0]))  # service_region, unit, site_id
    with open(path, "w", encoding="utf-8", newline="") as handle:
        writer = csv.writer(handle, lineterminator="\n")
        writer.writerow(COLUMNS)
        writer.writerows(rows)


def build_pool(client: IEMClient) -> list[Station]:
    pool: list[Station] = []
    seen: set[str] = set()
    keys_printed = False

    for network, region in NETWORK_REGION.items():
        features = download_network(client, network)
        source_network = network

        if network == "MO__ASOS" and not features:
            info(f"{network} is empty; trying {MO_FALLBACK_NETWORK} (IEM's Macau network)")
            features = download_network(client, MO_FALLBACK_NETWORK)
            source_network = MO_FALLBACK_NETWORK

        if features and not keys_printed:
            first = features[0]
            props = first.get("properties") or {}
            info(
                f"GeoJSON property keys ({source_network}/{first.get('id')}): "
                + ", ".join(sorted(props))
            )
            keys_printed = True

        kept = 0
        for feature in features:
            station = station_from_feature(
                feature,
                region=region,
                network=source_network,
                us_ids=region == "US",
            )
            if station is None:
                continue
            if station.icao in seen:
                warn(f"duplicate station {station.icao} in {source_network}; keeping first")
                continue
            seen.add(station.icao)
            pool.append(station)
            kept += 1

        info(f"network {source_network}: {len(features)} features, {kept} kept")

    return pool


def print_summary(selected: dict[str, list[Station]]) -> None:
    print()
    print(f"{'unit':<20}{'quota':>7}{'picked':>8}{'min_pair_km':>14}")
    for unit in UNIT_ORDER:
        picks = selected.get(unit, [])
        distance = min_pairwise_km(picks)
        distance_text = f"{distance:.1f}" if distance is not None else "n/a"
        print(f"{unit:<20}{QUOTA[unit]:>7}{len(picks):>8}{distance_text:>14}")
    total = sum(len(selected.get(unit, [])) for unit in UNIT_ORDER)
    print(f"{'TOTAL':<20}{sum(QUOTA.values()):>7}{total:>8}")


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--output",
        default=str(Path(__file__).resolve().with_name("sites.csv")),
        help="CSV output path (default: next to this script)",
    )
    parser.add_argument(
        "--sleep",
        type=float,
        default=MIN_INTERVAL_S,
        help="minimum seconds between requests (>= 1.0)",
    )
    args = parser.parse_args(argv)

    quota_total = sum(QUOTA.values())
    if quota_total != STATED_TOTAL:
        warn(f"quota table sums to {quota_total}, not the stated {STATED_TOTAL}")

    end_date = datetime.now(timezone.utc).date()
    info(f"7-day METAR window: {(end_date - timedelta(days=OBS_DAYS)).isoformat()} .. {(end_date - timedelta(days=1)).isoformat()} UTC")

    client = IEMClient(min_interval=args.sleep)
    info("US ASOS 3-letter ids are expanded to CONUS ICAO with a K prefix")
    pool = build_pool(client)

    by_unit: dict[str, list[Station]] = {unit: [] for unit in UNIT_ORDER}
    for station in pool:
        if station.unit not in by_unit:
            warn(f"station {station.icao}: unknown unit {station.unit}; skipped")
            continue
        by_unit[station.unit].append(station)

    selected: dict[str, list[Station]] = {}
    for unit in UNIT_ORDER:
        candidates = by_unit[unit]
        if not candidates:
            warn(f"unit {unit}: no candidates (quota {QUOTA[unit]})")
        selected[unit] = select_unit(unit, candidates, QUOTA[unit], client, end_date)

    stations = sorted(
        (station for unit in UNIT_ORDER for station in selected[unit]),
        key=lambda s: (s.region, s.unit, s.icao.lower()),
    )
    output = Path(args.output)
    write_csv(output, stations)
    info(f"wrote {len(stations)} rows to {output}")

    print_summary(selected)

    if len(stations) != STATED_TOTAL:  # METAR rows only
        warn(
            f"wrote {len(stations)} rows, not {STATED_TOTAL}: "
            "see per-unit shortfalls above"
        )

    if WARNINGS:
        print()
        print("Warnings:")
        for message in WARNINGS:
            print(f"  - {message}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
