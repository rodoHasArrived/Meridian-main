#!/usr/bin/env python3
"""Extract LEAN's US equity exchange hours into Meridian's embedded reference file.

LEAN (Apache-2.0) keeps every market in Data/market-hours/market-hours.json. Meridian carries only
the "equity / usa / *" entry, with its calendar and schedule, exactly as LEAN writes them: this
script selects, it never edits a date or a time.

  python tools/interop/extract_lean_market_hours.py --source <lean>/Data/market-hours/market-hours.json
  python tools/interop/extract_lean_market_hours.py --source <...> --check   # verify, write nothing

The printed SHA-256 is the digest of the whole upstream file. Record it with the LEAN commit in
src/Meridian.Platform/Scheduling/LeanUsEquityHours.cs when the pin moves.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import sys
from pathlib import Path

FORMAT_VERSION = "2"
TARGET = (
    Path(__file__).resolve().parents[2]
    / "src/Meridian.Platform/Scheduling/ReferenceData/lean-us-equity-market-hours.json"
)


def extract(database: dict) -> dict:
    """Return the US equity entry with the calendars and schedule it names."""
    if FORMAT_VERSION not in database:
        raise SystemExit(f"The source does not hold version {FORMAT_VERSION} of LEAN's market-hours format.")
    content = database[FORMAT_VERSION]
    entries = [
        entry
        for entry in content["entries"]["equity"]
        if entry["market"] == "usa" and entry["tickers"] == ["*"]
    ]
    if len(entries) != 1:
        raise SystemExit(f"Expected one equity/usa/* entry, found {len(entries)}.")
    entry = entries[0]
    return {
        FORMAT_VERSION: {
            "calendars": {name: content["calendars"][name] for name in entry["calendars"]},
            "schedules": {entry["schedule"]: content["schedules"][entry["schedule"]]},
            "entries": {"equity": [entry]},
        }
    }


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--source", type=Path, required=True)
    parser.add_argument("--target", type=Path, default=TARGET)
    parser.add_argument("--check", action="store_true", help="fail when the target differs; write nothing")
    args = parser.parse_args()

    raw = args.source.read_bytes()
    selected = extract(json.loads(raw))
    print(f"source sha256 {hashlib.sha256(raw).hexdigest()}")

    if args.check:
        current = json.loads(args.target.read_text(encoding="utf-8"))
        if current != selected:
            print(f"{args.target} differs from the source entry.", file=sys.stderr)
            return 1
        print("target matches the source entry")
        return 0

    args.target.parent.mkdir(parents=True, exist_ok=True)
    args.target.write_text(json.dumps(selected, indent=1) + "\n", encoding="utf-8", newline="\n")
    print(f"wrote {args.target}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
