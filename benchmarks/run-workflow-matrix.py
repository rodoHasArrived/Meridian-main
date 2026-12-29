#!/usr/bin/env python3
"""Run fresh synthetic workstation processes and retain each result, including budget misses."""

import argparse
import json
import math
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parents[1]
PROBE = ROOT / "benchmarks/Meridian.Benchmarks/bin/Release/net10.0/Meridian.Benchmarks.dll"
HOST = ROOT / "src/Meridian/bin/Release/net10.0/Meridian.runtimeconfig.json"
CASES = {
    "control": (0, False, None),
    "ingestion": (0, True, None),
    "research": (1, False, None),
    "combined": (1, True, None),
    "representative": (2, True, None),
    "scaling": (4, True, None),
    "default-gc": (2, True, "System.GC."),
    "default-pool": (2, True, "System.Threading.ThreadPool."),
}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--cases", choices=CASES, nargs="+", default=list(CASES))
    parser.add_argument("--cancel-listing", action="store_true")
    parser.add_argument("--unread-listing", action="store_true", help="read every stress run again for each response")
    parser.add_argument("--arrivals", type=int, help="fixed offered arrivals per trial")
    parser.add_argument("--arrival-interval-ms", type=int, help="interval between intended arrivals")
    args = parser.parse_args()
    if (args.arrivals is None) != (args.arrival_interval_ms is None):
        parser.error("specify both scheduled-arrival options")
    if args.arrivals is not None and (not 5 <= args.arrivals <= 10000 or
                                      not 1 <= args.arrival_interval_ms <= 60000 or args.cancel_listing):
        parser.error("scheduled mode requires 5–10000 arrivals, 1–60000 ms interval and no cancellation probe")
    if args.runs < 1:
        parser.error("runs must be positive")
    args.output.mkdir(parents=True, exist_ok=False)
    host = json.loads(HOST.read_text())
    defaults = json.loads(PROBE.with_suffix(".runtimeconfig.json").read_text())
    failed = False
    for trial in range(1, args.runs + 1):
        for case in args.cases:
            studies, ingest, reset = CASES[case]
            config = args.output / f"{case}.runtimeconfig.json"
            options = host["runtimeOptions"]
            props = options["configProperties"].copy()
            if reset:
                props = {k: v for k, v in props.items() if not k.startswith(reset)}
                props.update((k, v) for k, v in defaults["runtimeOptions"]["configProperties"].items()
                             if k.startswith(reset))
            config.write_text(json.dumps({**host, "runtimeOptions": {**options, "configProperties": props}}, indent=2))
            cmd = ["dotnet", "exec", "--runtimeconfig", config, PROBE, "--workflow", "--studies", str(studies)]
            if not ingest:
                cmd.append("--no-ingestion")
            if args.cancel_listing:
                cmd.append("--cancel-listing")
            if args.unread_listing:
                cmd.append("--unread-listing")
            if args.arrivals is not None:
                cmd.extend(["--arrivals", str(args.arrivals), "--arrival-interval-ms", str(args.arrival_interval_ms)])
            result = subprocess.run(cmd, stdout=subprocess.PIPE, text=True, check=False)
            path = args.output / f"{case}-{trial}.json"
            path.write_text(result.stdout)
            if result.returncode not in (0, 1):
                result.check_returncode()
            data = json.loads(result.stdout)
            if result.returncode != int(bool(data["failures"])):
                raise RuntimeError(f"Inconsistent exit status for {path}")
            if args.arrivals is not None:
                receipts = data["offeredInteractions"]
                if (data["expectedArrivals"] != args.arrivals or
                        data["arrivalIntervalMs"] != args.arrival_interval_ms or
                        data["offeredSamples"] != args.arrivals or
                        [r["Sequence"] for r in receipts] != list(range(args.arrivals)) or
                        any(not math.isclose(r["DueMs"], i * args.arrival_interval_ms,
                                             rel_tol=0, abs_tol=0.001)
                            for i, r in enumerate(receipts))):
                    raise RuntimeError(f"Incomplete or inconsistent scheduled population for {path}")
                times = []
                for r in receipts:
                    queue, service, response = (r[k] for k in ("QueueMs", "ServiceMs", "ResponseMs"))
                    if (not all(math.isfinite(x) and x >= 0 for x in (queue, service, response)) or
                            not math.isclose(queue, r["StartMs"] - r["DueMs"], rel_tol=0, abs_tol=0.001) or
                            not math.isclose(response, queue + service, rel_tol=0, abs_tol=0.001)):
                        raise RuntimeError(f"Inconsistent arrival timing for {path}")
                    times.append(response)
                p95 = sorted(times)[math.ceil(0.95 * len(times)) - 1]
                if not math.isclose(data["offeredP95Ms"], p95, rel_tol=0, abs_tol=0.001):
                    raise RuntimeError(f"Inconsistent offered p95 for {path}")
            failed |= bool(data["failures"])
            print(path.name, round(data["offeredP95Ms"] if args.arrivals is not None else data["startedP95Ms"], 1), "ms", data["failures"], flush=True)
    return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())
