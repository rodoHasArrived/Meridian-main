#!/usr/bin/env bash
# Create a socket-only throwaway cluster. Never take a connection string from the caller.
set -euo pipefail
root=$(git rev-parse --show-toplevel)
case "${1:-bench}" in
  bench|base|audit) ;;
  *) echo "Usage: bash benchmarks/InvestmentReview/postgres.sh [bench|base|audit]" >&2; exit 2 ;;
esac
work=$(mktemp -d)
server=
cleanup() {
  if [[ -n "$server" ]]; then docker stop "$server" >/dev/null || true; fi
  rm -rf "$work"
}
trap cleanup EXIT
mkdir "$work/socket"
server=$(docker run -d --rm --network none --mount "type=bind,src=$work/socket,dst=/var/run/postgresql" \
  -e POSTGRES_HOST_AUTH_METHOD=trust postgres:16-alpine -c listen_addresses='' \
  -c shared_preload_libraries=pg_stat_statements -c log_line_prefix='%u ' -c log_statement=mod)
for attempt in {1..90}; do
  if docker exec "$server" sh -c 'test "$(cat /proc/1/comm)" = postgres && pg_isready -U postgres' >/dev/null 2>&1; then break; fi
  sleep 1
done
sql() { docker exec -i "$server" psql -X -v ON_ERROR_STOP=1 -U postgres -d postgres "$@"; }
sql -v marker="$(basename "$work")" <<'SQL'
SELECT version();
CREATE TABLE review_fixture_identity AS SELECT :'marker'::text AS token;
CREATE EXTENSION pg_stat_statements;
CREATE ROLE wave_reader LOGIN;
ALTER ROLE wave_reader SET default_transaction_read_only = on;
REVOKE CREATE, TEMP ON DATABASE postgres FROM public;
REVOKE CREATE ON SCHEMA public FROM public;
CREATE TABLE review_input(account text, family text, population int, revision int, known timestamptz, payload text NOT NULL,
 PRIMARY KEY(account, family, population, revision));
GRANT SELECT ON review_input TO wave_reader;
SQL
if [[ "${1:-bench}" == audit ]]; then
  export INVESTMENT_REVIEW_AUDIT_SOCKET="$work/socket"
  dotnet test "$root/tests/Meridian.Tests" --no-build -c Release --filter 'FullyQualifiedName~ScopedOwners_RequireAcceptanceAndNeverDispatchCommands' \
    --logger trx --results-directory "$work/receipt"
  python - "$work/receipt" <<'PYTHON'
import sys, pathlib, xml.etree.ElementTree as ET
receipt, = pathlib.Path(sys.argv[1]).glob('*.trx')
cases = ET.parse(receipt).findall('.//{*}UnitTestResult')
assert len(cases)==5 and all(x.attrib['outcome']=='Passed' for x in cases)
for case in cases:
    print(case.attrib['testName'],case.attrib['outcome'])
PYTHON
  test "$(sql -Atc "SELECT count(*) FROM pg_tables WHERE tablename='retained_input'")" = 5
else
if [[ "${1:-bench}" == base ]]; then
  git -C "$root" archive 91c5c83011423de7d8a47c63e92be2ed2dcf65eb src/Meridian.Ui.Shared/Services/InvestmentReview |
    tar -x -C "$work" --strip-components=4
else
  cp "$root"/src/Meridian.Ui.Shared/Services/InvestmentReview/*.cs "$work/"
fi
cp "$root"/benchmarks/InvestmentReview/{Program,PostgresBench}.cs "$work/"
driver="${NUGET_PACKAGES:-$HOME/.nuget/packages}/npgsql/10.0.4/lib/net10.0/Npgsql.dll"
test -s "$driver" || { echo 'Restore Meridian.Ui.Shared in Release first.' >&2; exit 1; }
cp "$driver" "$work/"
cat > "$work/Review.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <OutputType>Exe</OutputType>
  <ImplicitUsings>enable</ImplicitUsings>
  <Nullable>enable</Nullable>
  <DefineConstants>POSTGRES</DefineConstants>
</PropertyGroup>
<ItemGroup>
  <FrameworkReference Include="Microsoft.AspNetCore.App" />
  <Reference Include="Npgsql"><HintPath>Npgsql.dll</HintPath></Reference>
</ItemGroup>
</Project>
PROJECT
dotnet build -c Release "$work/Review.csproj" >/dev/null || { dotnet build "$work/Review.csproj" -c Release; exit 1; }
run() { dotnet "$work/bin/Release/net10.0/Review.dll" "$work/socket" "$1"; }
run seed
sql <<'SQL'
ANALYZE review_input;
CREATE TABLE upcoming AS
 SELECT population,(n->>'Due')::date due,n->>'Id' notice
 FROM (SELECT DISTINCT ON(population) population,payload FROM review_input
       WHERE family='H' AND account='a' ORDER BY population,revision DESC) r
 CROSS JOIN LATERAL jsonb_array_elements(payload::jsonb->'Notices') n WHERE NOT (n->>'Cancelled')::boolean;
CREATE UNIQUE INDEX ON upcoming(due,population,notice);
GRANT SELECT ON upcoming TO wave_reader;
ANALYZE upcoming;
SQL
test "$(sql -Atc 'SELECT count(*) FROM upcoming')" = 499999
fingerprint() {
  sql -Atc 'SELECT account,family,count(*),sum(revision),sum(octet_length(payload)),sum(hashtextextended(payload,0)::numeric) FROM review_input GROUP BY account,family ORDER BY account,family'
}
before=$(fingerprint)
echo "$before"
run measure
test "$before" = "$(fingerprint)"
test "$(sql -Atc "SELECT n_tup_ins FROM pg_stat_user_tables WHERE relname='review_input'" )" = 68113
fi
sql <<'SQL'
SELECT calls,rows,round(total_exec_time::numeric,2) AS execution_ms,left(query,100) FROM pg_stat_statements WHERE userid='wave_reader'::regrole ORDER BY calls DESC;
DO $$
BEGIN
 IF NOT EXISTS (SELECT FROM pg_stat_statements WHERE userid='wave_reader'::regrole AND calls>0)
 OR EXISTS (SELECT FROM pg_stat_statements WHERE userid='wave_reader'::regrole AND ltrim(regexp_replace(query,'^--[^[:cntrl:]]+[[:space:]]+', '')) !~* '^SELECT[[:space:]]')
 OR EXISTS (SELECT FROM pg_stat_user_tables WHERE schemaname='public' AND n_tup_upd+n_tup_del>0)
 THEN RAISE EXCEPTION 'unexpected database activity'; END IF;
END $$;
SQL
docker logs "$server" >"$work/server.log" 2>&1
if grep -Ev '^wave_reader ERROR:  canceling statement due to user request$' "$work/server.log" | grep -E '^wave_reader (ERROR|LOG:.*(statement|execute))'; then exit 1; fi
echo 'PASS: SELECT-only reader, zero modifications, no unexpected errors, unchanged fixture census.'
