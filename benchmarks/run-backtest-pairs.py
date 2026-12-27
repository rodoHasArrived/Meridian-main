"""Run two 40-symbol, 250-day replays in each of three fresh processes per JIT setting."""

import argparse
import json
from pathlib import Path
import subprocess
import tempfile


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("assembly", type=Path, help="full Release Meridian.Benchmarks.dll")
    args = parser.parse_args()
    runtime = json.loads(args.assembly.with_suffix(".runtimeconfig.json").read_text())
    delay = "System.Runtime.TieredCompilation.CallCountingDelayMs"
    settings = {
        "default": {},
        "no delay": {delay: 0},
        "no delay or PGO": {delay: 0, "System.Runtime.TieredPGO": False},
    }
    with tempfile.TemporaryDirectory() as root:
        config = Path(root, "replay.runtimeconfig.json")
        options = runtime["runtimeOptions"]
        baseline = options.get("configProperties", {})
        for run in range(3):
            for name, overrides in settings.items():
                options["configProperties"] = baseline | overrides
                config.write_text(json.dumps(runtime))
                print(f"{name}, process {run + 1}", flush=True)
                subprocess.run(["dotnet", "exec", "--runtimeconfig", config,
                                args.assembly, "--backtest-pair"], check=True)


if __name__ == "__main__":
    main()
