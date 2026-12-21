#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
: "${CURVE_BENCH_DB:?Set CURVE_BENCH_DB to a disposable PostgreSQL 17+ database}"
(cd ../../src/Meridian.Ui/dashboard && npm run generate:contracts)
dotnet build -c Release
log=$(mktemp)
dotnet bin/Release/net10.0/CurveHistory.dll >"$log" &
server=$!
cleanup() {
  kill "$server" 2>/dev/null || true
  wait "$server" || true
  rm -f "$log"
}
trap cleanup EXIT
until grep -q '^SESSION ' "$log"; do
  if ! kill -0 "$server" 2>/dev/null; then
    cat "$log" >&2
    exit 1
  fi
  sleep 1
done
export CURVE_SESSION
CURVE_SESSION=$(awk '/^SESSION / {print $2}' "$log")
grep -v '^SESSION ' "$log" | tee obj/plans.txt
LATENCY=0 node browser.mjs | tee obj/local.txt
LATENCY=40 node browser.mjs | tee obj/latency.txt
