"""Plain-assert tests for places.py.  Run: python test_places.py"""

from places import Place, area_representatives, systematic_pps, xy2d


def toy(geonameid, lat, lon, pop):
    return Place(geonameid, f"p{geonameid}", "XX", "AF", lat, lon, 0, pop)


def test_hilbert_order1():
    assert xy2d(2, 0, 0) == 0
    assert xy2d(2, 0, 1) == 1
    assert xy2d(2, 1, 1) == 2
    assert xy2d(2, 1, 0) == 3
    print("PASS test_hilbert_order1")


def test_hilbert_order2_adjacent():
    cells = {}
    for x in range(4):
        for y in range(4):
            d = xy2d(4, x, y)
            assert d not in cells, f"duplicate Hilbert index {d}"
            cells[d] = (x, y)
    assert sorted(cells) == list(range(16))
    for d in range(15):
        ax, ay = cells[d]
        bx, by = cells[d + 1]
        assert abs(ax - bx) + abs(ay - by) == 1, (d, cells[d], cells[d + 1])
    print("PASS test_hilbert_order2_adjacent")


def test_systematic_pps():
    assert systematic_pps([10, 0, 30, 60], 2) == [2, 3]
    print("PASS test_systematic_pps")


def test_cell_rule():
    places = [
        toy(7, 10.2, 20.3, 100),
        toy(5, 10.8, 20.1, 300),
        toy(3, 10.4, 20.9, 300),   # same cell, ties with 5 on population
        toy(9, 10.1, 20.2, 50),
        toy(11, -0.5, -0.2, 10),
        toy(12, -0.9, -0.7, 10),   # same cell, ties with 11 -> smaller id
    ]
    picked = sorted(p.id for p in area_representatives(places))
    assert picked == [3, 11], picked
    # The winner of cell (10, 20) is the larger population, smallest id on ties.
    winners = {p.id for p in area_representatives(places)}
    assert 3 in winners and 5 not in winners
    print("PASS test_cell_rule")


if __name__ == "__main__":
    test_hilbert_order1()
    test_hilbert_order2_adjacent()
    test_systematic_pps()
    test_cell_rule()
    print("All tests passed (4/4).")
