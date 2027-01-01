"""Measure the actual pricing statements on two disposable PostgreSQL layouts."""
import argparse
import datetime
import json
from pathlib import Path
import re
import statistics
import subprocess
import sys
import time

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
STORE = ROOT / "src/Meridian.Storage/SecurityMaster"
END = datetime.date(2026, 1, 1)


def arguments():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--postgres", type=int, choices=(16, 17), default=16)
    parser.add_argument("--securities", type=int, default=40)
    parser.add_argument("--sources", type=int, default=3)
    parser.add_argument("--years", type=int, default=4)
    parser.add_argument("--hours", type=int, choices=(1, 2, 3, 4, 6, 8, 12, 24), default=24)
    parser.add_argument("--basket", type=int, default=8)
    parser.add_argument("--samples", type=int, default=12)
    parser.add_argument("--annual-first", action="store_true")
    parser.add_argument("--memory", action="store_true", help="Use tmpfs for larger synthetic fixtures.")
    args = parser.parse_args()
    if not (2 <= args.years <= 20 and 1 <= args.sources <= 32 and
            1 <= args.basket <= args.securities <= 2000 and 2 <= args.samples <= 100 and args.samples % 2 == 0):
        parser.error("Use 2–20 years, 1–32 sources, 1 ≤ basket ≤ securities ≤ 2000 and an even 2–100 samples.")
    days = (END - END.replace(year=END.year - args.years)).days
    args.rows = days * (24 // args.hours) * args.securities * args.sources
    if args.rows > 1_500_000:
        parser.error("Limit this disposable experiment to 1,500,000 observations.")
    return args


def statement(file, marker, parameters):
    """Keep the SQL body in one place. Fail on ambiguous extraction or new placeholders."""
    source = (STORE / file).read_text(encoding="utf-8")
    query, = [s.strip() for s in re.findall(r'\$"""(.*?)"""', source, re.S) if marker in s]
    if "{hierarchy}" in query:
        hierarchy, = re.findall(r'const string hierarchy = "(.*?)";', source)
        query = query.replace("{hierarchy}", hierarchy)
    query = query.replace('{Qualified("security_raw_prices")}', "{prices}")
    query = query.replace("{_options.Schema}.security_raw_prices", "{prices}")
    query = query.replace("{_options.Schema}.", "prices.")
    if (query.count("{prices}") != 1 or "{" in query.replace("{prices}", "") or
            set(re.findall(r"@(\w+)", query)) != set(parameters) or query.count(";") != 1):
        raise ValueError(f"Review the SQL shape in {file} before rerunning this experiment.")
    return re.sub(r"@(\w+)", lambda m: "$" + str(parameters.index(m[1]) + 1), query)


def statements():
    pricing = "PostgresSecurityMasterPricingStore.cs"
    queries = {
        "latest": ("uuid,timestamptz,timestamptz", statement(
            pricing, "select distinct on (source_id)", ["security_id", "as_of", "known_at"])),
        "late": ("uuid[],timestamptz,timestamptz", statement(
            "PostgresOtcCollateralStore.cs", "'price from ' || source_id", ["securities", "valued_until", "known_at"])),
        "retain": ("uuid,text,numeric,timestamptz,text,text,text,text", statement(
            pricing, 'insert into {Qualified("security_raw_prices")}',
            ["security_id", "source_id", "price", "price_as_of", "price_unit", "recorded_by", "quotation", "quote_currency"])),
        "month": ("timestamptz,timestamptz",
                  "select count(*) from {prices} where price_as_of >= $1 and price_as_of < $2;"),
    }
    for layout in ("security_raw_prices", "annual"):
        for name, (types, body) in queries.items():
            yield f"prepare {layout}_{name}({types}) as " + body.replace("{prices}", "prices." + layout)


def experiment():
    scripts = []
    for number in ("022", "034", "065", "084"):
        file, = (STORE / "Migrations").glob(f"{number}_*.sql")
        scripts.append(file.read_text(encoding="utf-8").replace("__SCHEMA__", "prices"))
    return ((HERE / "price_workload.sql").read_text(encoding="utf-8")
            .replace("-- @migrations", "\n".join(scripts))
            .replace("-- @statements", "\n".join(statements())))


def docker(*args, **kwargs):
    return subprocess.run(["docker", *args], text=True, check=True, stdout=subprocess.PIPE, **kwargs).stdout


def run(args, sql):
    image = "postgres:16.14-alpine"
    if args.postgres == 17:
        sys.path.insert(0, str(ROOT))
        from build.python.cli.integration_env import POSTGRES_IMAGE
        image = POSTGRES_IMAGE
    volume = ["--tmpfs", "/var/lib/postgresql/data:rw,size=4g"] if args.memory else []
    container = docker("run", "-d", "--rm", "--network", "none", *volume,
                       "-e", "POSTGRES_HOST_AUTH_METHOD=trust", image).strip()
    try:
        for _ in range(180):
            try:
                docker("exec", container, "pg_isready", "-h", "127.0.0.1", "-U", "postgres")
                break
            except subprocess.CalledProcessError:
                time.sleep(1)
        else:
            raise RuntimeError("Disposable PostgreSQL failed to start.")
        variables = [v for key, value in vars(args).items() for v in ("-v", f"{key}={value}")]
        output = docker("exec", "-i", container, "psql", "-XqAt", "-U", "postgres",
                        "-v", "ON_ERROR_STOP=1", *variables, input=sql, timeout=3600)
        return json.loads(output)
    finally:
        docker("rm", "-fv", container)


def summarize(result, samples):
    groups = {}
    for sample in result["measurements"]:
        group = (sample["layout"], sample["mode"], sample["workload"])
        groups.setdefault(group, []).append(sample)
    if len(groups) != 2 * (2 * 7 + 1):
        raise RuntimeError("Incomplete layout or workload coverage.")
    for group, values in sorted(groups.items()):
        layout, mode, workload = group
        if len(values) != (1 if workload == "seed" else samples):
            raise RuntimeError(f"Unexpected sample count for {group}")
        totals = [s["planning_ms"] + s["execution_ms"] for s in values]
        yield {"layout": layout, "mode": mode, "workload": workload,
               "samples": len(values), "median_plan_and_execution_ms": statistics.median(totals),
               **{"median_" + stat: statistics.median(s[stat] for s in values)
                  for stat in ("planning_ms", "execution_ms", "blocks", "wal_bytes")}}


def main():
    args = arguments()
    result = run(args, experiment())
    result["parameters"] = vars(args)
    result["summary"] = list(summarize(result, args.samples))
    print(json.dumps(result, indent=2))


if __name__ == "__main__":
    main()
