"""Independent arithmetic and scoped, versioned test and benchmark evidence."""
import csv
import json
from fractions import Fraction as F
from pathlib import Path
from unittest import TestCase, main

ROOT = Path(__file__).resolve().parent


def inventory():
    additions = json.loads((ROOT / "coupon-requirements.json").read_text(encoding="utf8"))
    observations = json.loads((ROOT / "coupon-observations.json").read_text(encoding="utf8"))
    measured = {"IT1", "IT2", "IT3", "IT5", "N", "M", "B1 · Full search"}

    def boundary(register, key):
        if register == "workloads":
            return "partial benchmark" if key in measured or key.startswith("AC-P") else "not run"
        if key in observations["passedMethods"]:
            return "partial .NET boundary"
        return "partial UI only" if key == "A9" else "not run"

    for name in ("cases", "workloads"):
        with (ROOT / (name + ".csv")).open(encoding="utf-8-sig", newline="") as stream:
            rows = list(csv.DictReader(stream))
        for row in rows:
            yield (name, row["id"], row["status"], row.get("candidate"), boundary(name, row["id"]))
        for key, _, _ in additions:
            if (name == "workloads") == key.startswith("AC-"):
                state = boundary(name, key)
                yield (name, key, None, None, state)


def decision(units, cutoff, payout):
    settlement = 100 - 30 * units if units else 0
    day_one = 25 + settlement - (15 if cutoff >= 2 else 10)
    day_two = day_one + 10
    receipt = units * payout if units else 103
    final = day_two + receipt - 90
    pv = settlement + F(receipt - 103, 1) / F("1.05")
    exposure = 20 + (35 if cutoff >= 1 else 30) + 30 * units
    legal = 50 + 30 * units
    charge = min(100, legal) + 3 * max(0, legal - 100)
    breaches = {}
    if units and day_one < 30:
        breaches["reserve"] = 30 - day_one
    if exposure > 110:
        breaches["issuer"] = exposure - 110
    if charge > 130:
        breaches["capital cents"] = charge - 130
    if min(day_one, day_two, final) < 0:
        breaches["cash"] = -min(day_one, day_two, final)
    return day_one, day_two, final, pv, charge, breaches


class RefreshReference(TestCase):
    def test_01_direct_and_substitute(self):
        direct = (1000 - 750) * F("0.40")
        substitute = 750 * F("0.40")
        self.assertEqual((direct, substitute, direct + substitute), (100, 300, 400))
        applied = {}
        for key, signed, expected in [
                ("direct", direct, 300), ("sub", substitute, 0),
                ("sub", substitute, 0), ("reverse-sub", -substitute, 300)]:
            self.assertEqual(applied.setdefault(key, signed), signed)
            self.assertEqual(400 - sum(applied.values()), expected)

    def test_02_alternatives_and_corrections(self):
        original = [(15, 25, 38, 38, 50), (85, 95, 38, 34, 80),
                    (55, 65, 41, 33, 130), (25, 35, 44, 32, 220)]
        for n, expected in enumerate(original):
            base, stress = [decision(n, 0, payout) for payout in (33, 29)]
            self.assertEqual((*base[:3], stress[2], base[4]), expected)
            self.assertEqual((base[3], stress[3]), [
                (0, 0), (F(10, 3), F(-10, 21)), (F(100, 21), F(-20, 7)),
                (F(130, 21), F(-110, 21))][n])
        self.assertEqual(decision(3, 0, 33)[5], {"reserve": 5, "issuer": 30, "capital cents": 90})
        self.assertEqual(decision(2, 1, 33)[5], {"issuer": 5})
        for cutoff, winner in [(0, 2), (1, 1), (2, 1), (0, 2)]:
            pairs = {n: [decision(n, cutoff, p) for p in (33, 29)] for n in range(4)}
            feasible = [n for n, rows in pairs.items() if all(not row[5] for row in rows)]
            self.assertEqual(max(feasible, key=lambda n: pairs[n][0][3]), winner)
            self.assertEqual(max(feasible, key=lambda n: min(r[3] for r in pairs[n])), 0)
            self.assertEqual(pairs[1][0][0], 80 if cutoff == 2 else 85)

    def test_03_swap_and_inventory(self):
        self.assertEqual(100 * (53 - 50) + 100 * F(".40") - 5000 * F(".05") * F(90, 360), F("277.50"))
        free = 2000 - 1000 - 200
        self.assertEqual((free, divmod(free + 250, 100)), (800, (10, 50)))

    def test_04_sale(self):
        basis = 980 * F(250, 1000)
        clean_net = 250 * F(".99") - 1
        self.assertEqual((basis, 980 - basis, clean_net - basis, clean_net + 3),
                         (245, 735, F("1.50"), F("249.50")))

    def test_05_runoff_and_recovery(self):
        scheduled = 100
        default = (1000 - scheduled) * F(".1")
        prepay = (1000 - scheduled - default) * F(".2")
        recovery = default * F(".6")
        senior = 500 - scheduled - prepay
        self.assertEqual((default, prepay, 1000 - scheduled - default - prepay, default - recovery),
                         (90, 162, 648, 36))
        for lag, expected in [(2, [184, 184]), (3, [238, 184]), (2, [184, 184])]:
            self.assertEqual([senior - recovery * (month >= lag) for month in (2, 3)], expected)

    def test_06_coupon_bridge(self):
        self.assertEqual((980 + 12, 30 - 12), (992, 18))
        for gross, withholding, posted, expected in [
                (20, 2, 18, (12, 10, 10, 0)), (20, 2, 0, (12, 10, 10, 18)),
                (0, 0, 0, (30, 30, 30, 0))]:
            bank = gross - withholding
            self.assertEqual((30 - bank, 30 - withholding - bank, 30 - gross, bank - posted), expected)

    def test_07_inventory(self):
        rows = list(inventory())
        for name, count in [("cases", 259), ("workloads", 31)]:
            keys = [r[1] for r in rows if r[0] == name]
            self.assertEqual(len(keys), count)
            self.assertEqual(len(set(keys)), count)
        self.assertTrue({f"X{i:02}" for i in range(1, 25)} <= {r[1] for r in rows})


if __name__ == "__main__":
    import sys
    if sys.argv[1:] == ["--inventory"]:
        writer = csv.writer(sys.stdout, lineterminator="\n")
        writer.writerow(["register", "id", "historical", "historical_candidate", "refresh_boundary"])
        writer.writerows(inventory())
    else:
        main()
