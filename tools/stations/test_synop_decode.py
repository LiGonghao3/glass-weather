#!/usr/bin/env python3
"""Plain-assert tests for synop_decode.py (run: python test_synop_decode.py)."""

from synop_decode import decode_file

YEAR = 2026
MONTH = 11


def make_bulletin(report, aa_code="19184", heading="SMMS01 WMKK 191800", number=1):
    report = report.strip().rstrip("=")
    return (
        f"####{number:09d}####\n"
        f"{heading}\n\n"
        f"AAXX {aa_code}\n"
        f"{report}=\n"
    )


def decode_one(report, aa_code="19184", heading="SMMS01 WMKK 191800"):
    reports, stats = decode_file(make_bulletin(report, aa_code, heading), YEAR, MONTH)
    assert len(reports) == 1, (report, reports, stats)
    return reports[0], stats


def test_full_sample():
    report, stats = decode_one(
        "96449 11465 71900 10249 20246 30093 40112 57022 60241 72122 83531 "
        "333 83616 86365="
    )
    assert report["station"] == "96449"
    assert report["t"] == 24.9
    assert report["td"] == 24.6
    assert report["slp"] == 1011.2
    assert report["precip"] == [[24.0, 6]]
    assert report["ww"] == 21
    assert report["ir"] == 1
    assert report["ix"] == 1
    assert report["auto"] is False
    assert report["obs_time"] == "2026-11-19T18:00Z"
    assert report["bulletin"] == "SMMS01 WMKK"
    assert report["bulletin_time"] == "2026-11-19T18:00Z"
    assert report["bbb"] is None
    assert report["n"] == 7 and report["wd"] == 190 and report["ws"] == 0.0
    assert stats["reports"] == 1 and stats["decode_failures"] == 0


def test_automatic_station_and_missing_groups():
    report, _ = decode_one("14447 46/// ///// 10169 20127 39992 40021 52046=")
    assert report["ir"] == 4
    assert report["ix"] == 6
    assert report["auto"] is True
    assert report["t"] == 16.9
    assert report["td"] == 12.7
    assert report["slp"] == 1002.1


def test_wind_and_dewpoint():
    report, _ = decode_one("60672 46/// /3006 10207 21025=", aa_code="19181")
    assert report["t"] == 20.7
    assert report["td"] == -2.5
    assert report["wd"] == 300
    assert report["ws"] == 6.0  # iw=1: metres per second

    knots, _ = decode_one("60672 46/// /3006 10207 21025=", aa_code="19184")
    assert knots["ws"] == 3.1  # 6 knots -> m/s


def test_nil():
    reports, stats = decode_file(make_bulletin("60692 NIL="), YEAR, MONTH)
    assert reports == []
    assert stats["nil_reports"] == 1
    assert stats["reports"] == 0


def test_temperature_groups():
    report, _ = decode_one("12345 11/// ///// 11023=")
    assert report["t"] == -2.3

    warmer, _ = decode_one("12345 11/// ///// 10249=")
    assert warmer["t"] == 24.9


def test_humidity_instead_of_dewpoint():
    report, _ = decode_one("12345 11/// ///// 29085=")
    assert report["rh"] == 85
    assert report["td"] is None


def test_precipitation_codes():
    trace, _ = decode_one("12345 11/// ///// 69907=")
    assert trace["precip"] == [[0.05, 3]]

    zero, _ = decode_one("12345 11/// ///// 60001=")
    assert zero["precip"] == [[0.0, 6]]

    missing, _ = decode_one("12345 11/// ///// 6////=")
    assert missing["precip"] == []

    both, _ = decode_one("12345 11/// /3006 10207 21025 60241 333 60014=")
    assert both["precip"] == [[24.0, 6], [1.0, 24]]


def test_report_spanning_two_lines():
    report, _ = decode_one(
        "96449 11465 71900 10249 20246 30093 40112 57022 60241\n72122 83531 "
        "333 83616 86365="
    )
    assert report["t"] == 24.9
    assert report["ww"] == 21
    assert report["precip"] == [[24.0, 6]]


def test_section_333_does_not_replace_temperature():
    report, _ = decode_one("12345 11/// /3006 10207 21025 333 10251 60014=", aa_code="19181")
    assert report["t"] == 20.7  # not 25.1 from the 333 max-temperature group
    assert report["precip"] == [[1.0, 24]]


def test_pressure_below_1000():
    report, _ = decode_one("12345 11/// ///// 49985=")
    assert report["slp"] == 998.5


def test_extra_wind_group():
    report, _ = decode_one("12345 11/// /30199 00042 10207 21025=", aa_code="19181")
    assert report["ws"] == 42.0
    assert report["t"] == 20.7


def test_missing_wind_group_temperature_still_decoded():
    report, _ = decode_one("12345 11/// 10249 20246 40112=")
    assert report["t"] == 24.9
    assert report["td"] == 24.6
    assert report["slp"] == 1011.2
    assert report["wd"] is None and report["ws"] is None


def test_previous_month_wrap():
    report, _ = decode_one(
        "12345 11/// 10249 20246 40112=",
        aa_code="20184",
        heading="SMMS01 WMKK 011800",
    )
    assert report["obs_time"] == "2026-10-20T18:00Z"
    assert report["bulletin_time"] == "2026-11-01T18:00Z"


def test_bbb_and_non_aaXX_bulletin():
    text = (
        "####000000001####\n"
        "SMXX01 XXXX 191800 CCA\n\n"
        "AAXX 19184\n"
        "12345 11/// 10249 20246 40112=\n"
        "####000000002####\n"
        "SNXX01 XXXX 191800\n\n"
        "BBXX\n"
        "DBUXMBJ 19111 99179 11178 43/// /0510 10275 20239 30135 40184 52015=\n"
    )
    reports, stats = decode_file(text, YEAR, MONTH)
    assert len(reports) == 1
    assert reports[0]["bbb"] == "CCA"
    assert stats["bulletins"] == 2
    assert stats["aaXX_bulletins"] == 1


def test_garbage_does_not_crash():
    text = (
        "####000000001####\n"
        "SMXX01 XXXX 191800\n\n"
        "AAXX 19184\n"
        "not a report at all=\n"
        "12345 11/// 10249 20246 40112=\n"
        "####000000002####\n"
        "SMXX01 XXXX 191800\n\n"
        "AAXX 19184\n"
        "ZZZZZ 99999=\n"
    )
    reports, stats = decode_file(text, YEAR, MONTH)
    assert any(report["station"] == "12345" for report in reports)
    assert stats["bulletins"] == 2
    assert stats["decode_failures"] >= 1


def main():
    tests = [value for name, value in sorted(globals().items()) if name.startswith("test_")]
    for test in tests:
        test()
        print(f"PASS {test.__name__}")
    print(f"\n{len(tests)} tests passed")


if __name__ == "__main__":
    main()
