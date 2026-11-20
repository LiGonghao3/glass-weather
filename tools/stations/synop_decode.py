#!/usr/bin/env python3
"""Decoder for WMO FM-12 SYNOP land reports (AAXX) from NOAA/NWS GTS files.

The public API is:

    reports, stats = decode_file(text, year, month)
    report = decode_report(report_text, ctx)

Only the Python 3.12 standard library is used.
"""

from __future__ import annotations

import argparse
import csv
import functools
import glob
import os
import re
import sys
from collections import defaultdict
from datetime import datetime, timezone

SECTION_MARKERS = {"222", "333", "444", "555"}
PRECIP_PERIODS = {1: 6, 2: 12, 3: 18, 4: 24, 5: 1, 6: 2, 7: 3, 8: 9, 9: 15}
GROUP_RE = re.compile(r"^[0-9/]{5}$")
AAXX_RE = re.compile(r"(?<![A-Z])AAXX\s+([0-9/]{5,6})")
BULLETIN_MARK_RE = re.compile(r"####[^\r\n#]*####")
HEADING_RE = re.compile(
    r"^([A-Z]{4}\d{0,2})\s+([A-Z]{4})\s+(\d{4,6})(?:\s+([A-Z]{3}))?\s*$"
)


def _as_int(text):
    """Return int(text) for a string of digits, otherwise None."""
    if text and text.isdigit():
        return int(text)
    return None


def _iso(year, month, day, hour, minute=0):
    """Build an ISO-8601 UTC timestamp, returning None for invalid dates."""
    try:
        stamp = datetime(year, month, day, hour, minute, tzinfo=timezone.utc)
    except (TypeError, ValueError):
        return None
    return stamp.strftime("%Y-%m-%dT%H:%MZ")


def _month_for_day(day, reference_day, year, month):
    """Apply the month-wrap rule: day > reference_day + 15 means last month."""
    if day is None or reference_day is None:
        return year, month
    if day - reference_day > 15:
        year, month = (year - 1, 12) if month == 1 else (year, month - 1)
    return year, month


def _time_from_digits(digits, year, month, reference_day, use_minutes):
    """Convert YYGG or YYGGgg digits into an ISO timestamp (or None)."""
    if len(digits) < 4 or not digits[:4].isdigit():
        return None
    day, hour = int(digits[0:2]), int(digits[2:4])
    minute = int(digits[4:6]) if use_minutes and len(digits) >= 6 and digits[4:6].isdigit() else 0
    year, month = _month_for_day(day, reference_day, year, month)
    return _iso(year, month, day, hour, minute)


def _parse_heading(first_line):
    """Parse 'TTAAii CCCC YYGGgg [BBB]' into a small dict."""
    match = HEADING_RE.match(first_line)
    if not match:
        return None
    ttaaii, cccc, time_digits, bbb = match.groups()
    return {
        "ttaaii": ttaaii,
        "cccc": cccc,
        "time_digits": time_digits,
        "bbb": bbb,
    }


def _normalise_report_segment(segment):
    """Collapse whitespace and drop control characters and end markers."""
    segment = re.sub(r"[\x00-\x08\x0b-\x1f\x7f]", " ", segment)
    segment = re.sub(r"\bNNNN\b", " ", segment)
    return " ".join(segment.split())


def _expand_token(token):
    """Split a glued run of five-character groups (e.g. '7885942580')."""
    if (
        len(token) > 5
        and len(token) % 5 == 0
        and re.fullmatch(r"[0-9/]+", token)
    ):
        return [token[i : i + 5] for i in range(0, len(token), 5)]
    return [token]


def _tokenise(segment):
    """Return (five-character groups, malformed tokens) from a report segment."""
    groups, bad = [], []
    for raw in segment.split():
        token = raw.strip(".,;:")
        if not token:
            continue
        if token == "NIL" or token in SECTION_MARKERS:
            groups.append(token)
            continue
        if re.fullmatch(r"\d{6}Z", token):  # stray observation timestamp
            continue
        for piece in _expand_token(token):
            if GROUP_RE.match(piece) or piece in SECTION_MARKERS:
                groups.append(piece)
            else:
                bad.append(piece)
    return groups, bad


def _parse_precip_group(group):
    """Decode 6RRRtR into [millimetres, hours], or None when no amount is coded."""
    if len(group) != 5 or group[0] != "6":
        return None
    rrr_text, period_text = group[1:4], group[4]
    if not rrr_text.isdigit():
        return None
    rrr = int(rrr_text)
    if rrr <= 988:
        amount = float(rrr)
    elif rrr == 989:
        amount = 989.0  # "989 or more" in the code table
    elif rrr == 990:
        amount = 0.05  # trace
    else:  # 991..999 -> 0.1 .. 0.9 mm
        amount = round((rrr - 990) / 10.0, 1)
    period = PRECIP_PERIODS.get(_as_int(period_text) if period_text.isdigit() else None)
    return [amount, period]


def _signed_tenths(group, sign_index=1):
    """Decode snTTT/snTdTdTd style groups into a signed float in degC."""
    if len(group) != 5:
        return None
    sign, value = group[sign_index], group[sign_index + 1 :]
    if sign not in "01" or not value.isdigit():
        return None
    number = int(value) / 10.0
    return -number if sign == "1" else number


_SECTION1_SLOTS = (
    ("wind", lambda group: len(group) == 5),
    ("temp", lambda group: group.startswith("1") or group == "/////"),
    ("dew", lambda group: group.startswith("2") or group == "/////"),
    ("press", lambda group: group.startswith("3") or group == "/////"),
    ("slp", lambda group: group.startswith("4") or group == "/////"),
    ("tend", lambda group: group.startswith("5") or group == "/////"),
    ("precip", lambda group: group.startswith("6") or group == "/////"),
    ("ww", lambda group: group.startswith("7") or group == "/////"),
    ("cloud", lambda group: group.startswith("8") or group == "/////"),
)


def _decode_section1(groups, issues):
    """Decode the ordered optional groups of section 1.

    ``groups[0]`` is the (already validated) iRixhVV group.  Because any group
    may be missing, a small dynamic-programming matcher chooses the assignment
    of tokens to the expected group sequence that consumes the most tokens.
    """
    out = {
        "t": None, "td": None, "rh": None, "n": None, "wd": None,
        "ws": None, "slp": None, "precip": [], "ww": None,
    }
    slots = _SECTION1_SLOTS
    total = len(groups)

    @functools.lru_cache(maxsize=None)
    def best(position, slot_index):
        if slot_index >= len(slots):
            return 0, ()
        name, matches = slots[slot_index]
        score, plan = best(position, slot_index + 1)  # skip this group
        if position < total and matches(groups[position]):
            jump = 1
            if name == "wind":
                ff_text = groups[position][3:5]
                if (
                    ff_text == "99"
                    and position + 1 < total
                    and re.fullmatch(r"00\d{3}", groups[position + 1])
                ):
                    jump = 2
            elif name == "precip":
                while position + jump < total and groups[position + jump].startswith("6"):
                    jump += 1
            sub_score, sub_plan = best(position + jump, slot_index + 1)
            # Tiny bonus for temperature breaks otherwise plausible ties in
            # favour of the temperature group (e.g. a report with no wind).
            weight = 1.01 if name == "temp" else 1.0
            candidate = (sub_score + jump * weight, ((name, position, jump),) + sub_plan)
            if candidate[0] >= score:  # ties prefer using the earlier group
                score, plan = candidate
        return score, plan

    _, plan = best(1, 0)
    consumed = {0}
    for name, position, jump in plan:
        consumed.update(range(position, position + jump))
        group = groups[position]
        if name == "wind":
            n_text = group[0]
            if n_text.isdigit() and 0 <= int(n_text) <= 8:
                out["n"] = int(n_text)
            dd_text = group[1:3]
            dd = _as_int(dd_text)
            if dd is not None and 0 <= dd <= 36:
                out["wd"] = dd * 10
            ff_text = groups[position + 1][2:] if jump == 2 else group[3:5]
            ff = _as_int(ff_text)
            out["ws"] = float(ff) if ff is not None else None
        elif name == "temp":
            if out["t"] is None:
                out["t"] = _signed_tenths(group)
        elif name == "dew":
            if group[1] == "9":
                out["rh"] = int(group[2:5]) if group[2:5].isdigit() else None
            elif out["td"] is None:
                out["td"] = _signed_tenths(group)
        elif name == "slp":
            pppp = _as_int(group[1:5])
            if pppp is not None:
                out["slp"] = round((pppp + 10000 if pppp < 5000 else pppp) / 10.0, 1)
        elif name == "precip":
            for index in range(position, position + jump):
                decoded = _parse_precip_group(groups[index])
                if decoded is not None:
                    out["precip"].append(decoded)
        elif name == "ww":
            if out["ww"] is None and group[1:3].isdigit():
                out["ww"] = int(group[1:3])
        # press, tend and cloud groups carry no requested value.
    if len(consumed) < total:
        leftovers = [groups[i] for i in range(1, total) if i not in consumed]
        if leftovers and all(group.startswith("9") for group in leftovers):
            issues.add("ignored_9_group")
        else:
            issues.add("unknown_section1_group")
    return out


def _decode_section333(groups):
    """Return all 6RRRtR occurrences found in section 333."""
    precip = []
    for group in groups:
        if group.startswith("6"):
            decoded = _parse_precip_group(group)
            if decoded is not None:
                precip.append(decoded)
    return precip


def decode_report(text, ctx):
    """Decode one station report.

    ``ctx`` may contain ``year``, ``month``, ``bulletin``, ``bulletin_day``,
    ``bulletin_time``, ``iw`` (wind-unit indicator) and ``bbb``.
    Raises ValueError when the text is not a decodable station report.
    """
    ctx = ctx or {}
    raw = _normalise_report_segment(text).rstrip("=").strip()
    if not raw:
        raise ValueError("empty report")
    if raw.upper() == "NIL" or re.match(r"^\d{5}\s+NIL\b", raw, re.IGNORECASE):
        raise ValueError("NIL report")
    report_raw = raw
    raw = re.sub(r"^(?:COR|CCA|CCB|CCC|RRA|RRB|RRC)\s+", "", raw, flags=re.IGNORECASE)
    first_token = raw.split()[0] if raw.split() else ""
    glued_ok = (
        len(first_token) > 5
        and len(first_token) % 5 == 0
        and re.fullmatch(r"[0-9/]+", first_token) is not None
    )
    if not re.fullmatch(r"\d{5}", first_token) and not glued_ok:
        raise ValueError("missing 5-digit station index")
    groups, bad_tokens = _tokenise(raw)
    if not groups:
        raise ValueError("no groups")

    # Optional correction markers in front of the station index.
    while groups and groups[0].upper() in {"COR", "CCA", "CCB", "CCC", "RRA", "RRB", "RRC"}:
        groups.pop(0)

    if not groups or not re.fullmatch(r"\d{5}", groups[0]):
        raise ValueError("missing 5-digit station index")
    station = groups[0]
    if station.startswith("0000"):
        raise ValueError("invalid station index")
    if len(groups) > 1 and groups[1].upper() == "NIL":
        raise ValueError("NIL report")
    if len(groups) > 2 and groups[1] == station:
        groups.pop(1)  # duplicated station index in the feed

    if len(groups) < 2 or not GROUP_RE.match(groups[1]):
        raise ValueError("missing section 1 header")
    header = groups[1]
    ir = int(header[0]) if header[0].isdigit() else None
    ix = int(header[1]) if header[1].isdigit() else None

    # Split section 1 from the optional 222/333/444/555 sections.
    sections = defaultdict(list)
    sections["1"].append(header)
    current = "1"
    issues = set()
    if bad_tokens:
        issues.add("malformed_group_token")
    if ir is not None and not 0 <= ir <= 4:
        issues.add("ir_out_of_range")
    if ix is not None and not 1 <= ix <= 7:
        issues.add("ix_out_of_range")
    for group in groups[2:]:
        if group in SECTION_MARKERS:
            current = group
        elif len(group) == 5 and group.startswith("222"):
            current = "222"  # padded section marker such as 222//
        else:
            sections[current].append(group)

    values = _decode_section1(sections["1"], issues)
    values["precip"].extend(_decode_section333(sections["333"]))

    iw = ctx.get("iw")
    if values["ws"] is not None and iw in (3, 4):
        values["ws"] = round(values["ws"] * 0.514444, 1)  # knots -> m/s
    elif values["ws"] is not None and iw not in (0, 1):
        issues.add("missing_or_unknown_wind_unit")

    year, month = ctx.get("year"), ctx.get("month")
    bulletin_day = ctx.get("bulletin_day")
    obs_time = None
    obs_digits = ctx.get("obs_digits", "")
    if obs_digits:
        obs_time = _time_from_digits(obs_digits, year, month, bulletin_day, False)

    report = {
        "station": station,
        "obs_time": obs_time,
        "bulletin": ctx.get("bulletin"),
        "bulletin_time": ctx.get("bulletin_time"),
        "bbb": ctx.get("bbb"),
        "ir": ir,
        "ix": ix,
        "auto": ix is not None and 4 <= ix <= 7,
        "t": values["t"],
        "td": values["td"],
        "rh": values["rh"],
        "n": values["n"],
        "wd": values["wd"],
        "ws": values["ws"],
        "slp": values["slp"],
        "precip": values["precip"],
        "ww": values["ww"],
        "raw": report_raw,
    }
    report["_issues"] = issues
    return report


def _new_stats():
    return {
        "bulletins": 0,
        "aaXX_bulletins": 0,
        "reports": 0,
        "nil_reports": 0,
        "decode_failures": 0,
        "with_t": 0,
        "with_td": 0,
        "with_precip": 0,
        "with_ww": 0,
        "issues": {},
    }


def _note_issue(stats, category, raw, limit=5):
    entry = stats["issues"].setdefault(category, {"count": 0, "examples": []})
    entry["count"] += 1
    if len(entry["examples"]) < limit:
        entry["examples"].append(raw[:400])


def _split_bulletins(text):
    """Yield bulletin chunks; separators themselves are discarded."""
    pieces = BULLETIN_MARK_RE.split(text)
    if len(pieces) == 1:  # no separators at all
        yield text
        return
    for piece in pieces:
        if piece.strip():
            yield piece


def decode_file(text, year, month):
    """Decode every AAXX bulletin in ``text``.

    Returns ``(reports, stats)``.  Garbage is counted in ``stats`` and in
    ``stats['issues']`` instead of raising.
    """
    stats = _new_stats()
    reports = []
    for chunk in _split_bulletins(text):
        stats["bulletins"] += 1
        lines = [line.strip() for line in chunk.splitlines() if line.strip()]
        if not lines:
            continue
        heading = _parse_heading(lines[0])
        bulletin = None
        bulletin_time = None
        bulletin_day = None
        bbb = None
        if heading:
            bulletin = f"{heading['ttaaii']} {heading['cccc']}"
            bbb = heading["bbb"]
            time_digits = heading["time_digits"]
            bulletin_day = int(time_digits[0:2])
            bulletin_time = _time_from_digits(time_digits, year, month, None, True)
        else:
            _note_issue(stats, "unparsable_heading", lines[0])

        pieces = AAXX_RE.split(chunk)
        if len(pieces) < 3:
            continue
        stats["aaXX_bulletins"] += 1
        for index in range(1, len(pieces), 2):
            code = pieces[index]
            body = pieces[index + 1]
            obs_digits = code[:4]
            iw = int(code[4]) if len(code) == 5 and code[4].isdigit() else None
            ctx = {
                "year": year,
                "month": month,
                "bulletin": bulletin,
                "bulletin_time": bulletin_time,
                "bulletin_day": bulletin_day,
                "bbb": bbb,
                "iw": iw,
                "obs_digits": obs_digits,
            }
            body = re.sub(r"\bNNNN\b", " ", body)
            for segment in re.split(r"=(?![A-Za-z])", body):
                cleaned = _normalise_report_segment(segment)
                if not cleaned:
                    continue
                upper = cleaned.upper()
                if upper == "NIL" or upper.startswith("NIL "):
                    stats["nil_reports"] += 1
                    continue
                try:
                    report = decode_report(cleaned, ctx)
                except ValueError as exc:
                    message = str(exc)
                    if "NIL" in message.upper():
                        stats["nil_reports"] += 1
                    else:
                        stats["decode_failures"] += 1
                        first = cleaned.split()[0] if cleaned.split() else ""
                        if "<http" in cleaned.lower() or "avast" in cleaned.lower() or "utm_" in cleaned.lower():
                            category = "email_spam"
                        elif re.fullmatch(r"\d{6,}", first):
                            category = "six_digit_station_index"
                        elif first and len(first) < 5:
                            category = "short_station_index"
                        elif message.startswith("missing section 1 header"):
                            category = "missing_first_group"
                        elif message.startswith("missing 5-digit station") or message.startswith("invalid station"):
                            category = "invalid_station_index"
                        else:
                            category = "invalid_station_or_header"
                        _note_issue(stats, category, cleaned)
                    continue
                issue_set = report.pop("_issues", set())
                for issue in issue_set:
                    _note_issue(stats, issue, cleaned)
                stats["reports"] += 1
                stats["with_t"] += report["t"] is not None
                stats["with_td"] += report["td"] is not None
                stats["with_precip"] += bool(report["precip"])
                stats["with_ww"] += report["ww"] is not None
                reports.append(report)
    return reports, stats


def _merge_stats(total, part):
    for key in (
        "bulletins", "aaXX_bulletins", "reports", "nil_reports",
        "decode_failures", "with_t", "with_td", "with_precip", "with_ww",
    ):
        total[key] += part[key]
    for category, entry in part["issues"].items():
        merged = total["issues"].setdefault(category, {"count": 0, "examples": []})
        merged["count"] += entry["count"]
        for example in entry["examples"]:
            if len(merged["examples"]) < 5:
                merged["examples"].append(example)
    return total


def summarise(reports, stats):
    """Return a printable multi-line summary."""
    count = stats["reports"]
    distinct = len({report["station"] for report in reports})

    def share(value):
        return f"{value} ({100.0 * value / count:.1f}%)" if count else f"{value} (0.0%)"

    lines = [
        f"Bulletins: {stats['bulletins']}",
        f"AAXX bulletins: {stats['aaXX_bulletins']}",
        f"Reports: {count}",
        f"NIL reports: {stats['nil_reports']}",
        f"Decode failures: {stats['decode_failures']}",
        f"Distinct stations: {distinct}",
        f"Reports with t: {share(stats['with_t'])}",
        f"Reports with td: {share(stats['with_td'])}",
        f"Reports with any group 6: {share(stats['with_precip'])}",
        f"Reports with ww: {share(stats['with_ww'])}",
    ]
    return "\n".join(lines)


def _format_precip(precip):
    return ";".join(
        f"{amount}/{'' if hours is None else hours}" for amount, hours in precip
    )


CSV_FIELDS = [
    "station", "obs_time", "bulletin", "bulletin_time", "bbb", "ir", "ix",
    "auto", "t", "td", "rh", "n", "wd", "ws", "slp", "precip", "ww", "raw",
]


def write_reports_csv(reports, path):
    """Write one row per decoded report."""
    with open(path, "w", newline="", encoding="utf-8") as handle:
        writer = csv.DictWriter(handle, fieldnames=CSV_FIELDS)
        writer.writeheader()
        for report in reports:
            row = dict(report)
            row["precip"] = _format_precip(report["precip"])
            writer.writerow(row)


def write_stations_csv(reports, path):
    """Write per-station aggregates."""
    grouped = defaultdict(list)
    for report in reports:
        grouped[report["station"]].append(report)
    with open(path, "w", newline="", encoding="utf-8") as handle:
        writer = csv.writer(handle)
        writer.writerow(["station", "n_reports", "first_obs_time", "last_obs_time", "share_with_t"])
        for station in sorted(grouped):
            items = grouped[station]
            times = [item["obs_time"] for item in items if item["obs_time"]]
            with_t = sum(item["t"] is not None for item in items)
            writer.writerow([
                station,
                len(items),
                min(times) if times else "",
                max(times) if times else "",
                f"{100.0 * with_t / len(items):.1f}%",
            ])


def _read_inputs(path, year, month):
    if os.path.isdir(path):
        files = sorted(glob.glob(os.path.join(path, "sn.*.txt")))
    else:
        files = [path]
    total = _new_stats()
    reports = []
    for filename in files:
        with open(filename, encoding="utf-8", errors="replace") as handle:
            part_reports, part_stats = decode_file(handle.read(), year, month)
        reports.extend(part_reports)
        _merge_stats(total, part_stats)
    return reports, total


def main(argv=None):
    """Command-line entry point."""
    parser = argparse.ArgumentParser(description="Decode AAXX SYNOP bulletins.")
    parser.add_argument("input", help="directory containing sn.*.txt, or one file")
    parser.add_argument("output", help="output CSV path")
    parser.add_argument("--year", type=int, required=True, help="year of the data")
    parser.add_argument("--month", type=int, required=True, help="month of the data")
    args = parser.parse_args(argv)

    reports, stats = _read_inputs(args.input, args.year, args.month)
    write_reports_csv(reports, args.output)
    station_path = os.path.join(
        os.path.dirname(os.path.abspath(args.output)),
        os.path.splitext(os.path.basename(args.output))[0] + "_stations.csv",
    )
    write_stations_csv(reports, station_path)
    print(summarise(reports, stats))
    if stats["issues"]:
        print("\nConstructs not decoded:")
        for category in sorted(stats["issues"]):
            entry = stats["issues"][category]
            print(f"  {category}: {entry['count']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
