# Retained rate-repair picker benchmark

## Results

The summary met the acceptance thresholds on the synthetic workload. It preserved the two
initial requests and all 50 visible labels in order. PostgreSQL field bytes fell by 99.99% and
combined browser transfer fell by 99.90%. No schema change was required.

| Measurement | Existing full list | Summary |
| --- | ---: | ---: |
| PostgreSQL execution, ms | 1,370.95 | 258.68 |
| Reader time excluding JSON parsing, ms | 1,281.93 | 306.91 |
| PostgreSQL field payload, bytes | 53,425,442 | 3,674 |
| Manifest and progress JSON deserialization allocations, bytes | 83,174,800 | 0 |
| List API body, bytes | 8,203,675 | 7,775 |
| Median list API round trip, ms | 2,357.2 | 172.9 |
| Browser transfer including discovery, bytes | 8,204,450 | 8,550 |
| Median picker readiness, ms | 364.0 | 56.3 |
| Initial API requests | 2 | 2 |

Measured locally with PostgreSQL 17.10, .NET 10 Debug and headless Chromium 151. Each SQL plan
and reader measurement is a separate single observation. API medians use six warm samples per
mode, browser medians seven. Run zero is warm-up in [the samples](samples.json).

The [original plan](full-plan.json) and [summary plan](summary-plan.json) both used the tenant
index, nested-loop state lookup, descending sort and limit. The summary filtered the bounded
result to 50 rows and checked progress via a hash join per visible batch. Shared buffer hits
increased from 3,685 to 4,677, with zero shared reads in both runs. Projecting only at the API
would still transfer and deserialize all 200 rosters and progress arrays. The measured reduction
justifies a dedicated SQL read using the existing tables and indexes.


## Reproduce

Use a disposable PostgreSQL database and the dashboard's installed dependencies. Run from the
repository root with .NET 10 and a local Chromium installation. Set
`MERIDIAN_SECURITY_MASTER_CONNECTION_STRING` to the test database. The existing integration
fixture allocates and cleans up its own migrated schema.

```sh
export MERIDIAN_PICKER_OUTPUT="$(mktemp -d)"
dotnet test tests/Meridian.Tests --filter FullyQualifiedName~SecurityRateRepair
cd src/Meridian.Ui/dashboard
npm run generate:contracts
npx vitest run security-rate-repair security-master-rate-repair
PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH="$(command -v chromium)" \
  node scripts/benchmark-rate-repair.mjs "$MERIDIAN_PICKER_OUTPUT" 45a20d904e
```

The output directory contains synthetic response bodies, JSON query plans, payload and allocation
counts, and individual API timings. The browser script loads the baseline queue and client from the
specified Git revision. Keep that revision available locally. Use the matching pre-change revision
when repeating this comparison after a rebase.

## Workload and boundaries

The tenant's 200 most recent joined batches contain 500 securities each, split evenly across four
companies. An older same-company batch and a newer foreign-tenant batch act as scope controls.
The authenticated operator sees 50 entries. The ordinary integration test uses one security per
batch when the output variable is unset. The fixture checks exact sequence, timestamp precision,
direct access to older evidence and rejection of missing or duplicate outcomes.

Both reads use the production store SQL. PostgreSQL execution time comes from
`EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON)`. Reader time covers execution and draining the fields
with JSON parsing paused. Database bytes count binary field payloads including UTF-8 text, excluding
protocol framing. Allocations count synchronous System.Text.Json manifest and progress parsing on
the calling thread. Typed summary fields require no such JSON parsing. Other allocations still occur.

API measurements use ASP.NET TestServer with authenticated synthetic scope, alternating the two
routes after one warm-up each. Chromium replays their uncompressed bodies over loopback with the
same empty completed discovery page. Readiness runs from mounting the actual React queue until
the enabled picker contains all options. Each run checks every label against the baseline and
exactly two initial API requests. Browser bytes use Resource Timing transferSize for both fetches.
Browser time excludes server computation and module startup. The two timings should be interpreted
separately. This measures a large retained history. Live discovery and production network latency remain unmeasured.
