#!/usr/bin/env python3
"""List synthetic scenario templates, create a bounded authoring copy, or inspect a result.

A generated template still needs independent expectations and an actual adapter test.
It does not certify a provider or enable a financial connection.
"""
import argparse
import importlib.util
import json
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[2]
CATALOG = ROOT / "tests/fixtures/provider-simulation"


def templates() -> dict[str, Path]:
    return {path.stem: path for path in sorted(CATALOG.glob("*.json")) if path.is_file()}


def create_template(template: Path, identity: str, seed: int, output: Path) -> None:
    if not re.fullmatch(r"[A-Za-z0-9_.-]{1,120}", identity) or not 0 <= seed <= 2**64 - 1:
        raise ValueError("Scenario identity or seed is invalid")
    scenario = json.loads(template.read_text(encoding="utf-8"))
    if scenario.get("EvidenceCategory", "synthetic") != "synthetic":
        raise ValueError("Only a declared synthetic template can be copied")
    scenario.update(Id=identity, Version=1, Seed=seed, EvidenceCategory="synthetic")
    output.parent.mkdir(parents=True, exist_ok=True)
    with output.open("x", encoding="utf-8") as stream:
        stream.write(json.dumps(scenario, indent=2) + "\n")


def inspect_packet(path: Path) -> dict:
    spec = importlib.util.spec_from_file_location("provider_certification_runner", ROOT / "scripts/dev/run-provider-certification.py")
    runner = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(runner)
    if not 0 < path.stat().st_size <= 1_048_576:
        raise ValueError("Certification packet size is invalid")
    header = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=runner.unique_object)
    result = runner.packet_summary(path, header["SourceRevision"])
    return {"sourceRevision": header["SourceRevision"], "capability": result["capability"],
            "purpose": result["purpose"], "outcome": result["outcome"], "resultDigest": result["resultDigest"],
            "scope": result["scope"], "probes": [{"id": item["Probe"], "outcome": item["Outcome"], "code": item["Code"]}
                                                 for item in result["evidence"]]}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("list", help="List committed synthetic authoring templates.")
    create = sub.add_parser("new", help="Copy one template without overwriting an existing scenario.")
    create.add_argument("--template", required=True, choices=templates())
    create.add_argument("--id", required=True)
    create.add_argument("--seed", type=int, default=0)
    create.add_argument("--output", type=Path, required=True)
    inspect = sub.add_parser("inspect", help="Verify a retained packet and show requirement-level outcomes.")
    inspect.add_argument("packet", type=Path)
    args = parser.parse_args()
    try:
        if args.command == "list":
            values = []
            for name, path in templates().items():
                scenario = json.loads(path.read_text(encoding="utf-8"))
                values.append({"template": name, "id": scenario["Id"], "revision": scenario["Version"],
                               "host": scenario["Host"], "exchanges": len(scenario["Steps"]),
                               "evidence": scenario.get("EvidenceCategory", "synthetic")})
            print(json.dumps(values, indent=2))
        elif args.command == "new":
            create_template(templates()[args.template], args.id, args.seed, args.output)
            print(f"Created synthetic scenario template: {args.output}")
            print("Define independent expected outcomes and load it through ProviderScenario.Parse in an actual adapter test.")
        else:
            print(json.dumps(inspect_packet(args.packet), indent=2))
    except (ValueError, OSError, KeyError) as error:
        parser.error(str(error))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
