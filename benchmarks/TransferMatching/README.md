# Scoped household transfer benchmarks

Run from the repository root with .NET 10. All fixtures are synthetic USD. The
benchmarks measure different portions of a request and cannot be added together.

| Legs | Fixture | Expected group result |
| ---: | --- | --- |
| 100 | 50 distinct declared pairs | 50 internal pairs |
| 1,000 | 500 equal debits and 500 equal credits on one day | Search limit, with no partial pairing or return |
| 10,000 | 9,998 historical legs and a current pair | One internal pair |
| 100,000 | Four accounts across ten years and a current pair | One internal pair |

## Matcher

```sh
dotnet build src/Meridian.FSharp.Ledger -c Release
dotnet fsi benchmarks/TransferMatching/ScopedTransfers.fsx
```

The script warms up each fixture and checks all treatments. It then reports
seven-run medians for wall time and managed bytes allocated on the calling
thread. This includes global identity admission, time partitioning, component
discovery, candidate resolution and projection onto the measurement period.
Every leg reaches the kernel, even for the long histories.

## HTTP endpoint with PostgreSQL

```sh
dotnet build tests/Meridian.Tests -c Release
python build/python/cli/buildctl.py integration-env up
MERIDIAN_TRANSFER_BENCHMARK=1 python build/python/cli/buildctl.py integration-env run --suite meridian-integrations --configuration Release --no-build --filter 'FullyQualifiedName~HouseholdTransferEvidence'
```

The integration fixture calls the real family returns route with ASP.NET
TestServer, synthetic account permissions and a temporary PostgreSQL 17
projection. The fixture runs `ANALYZE` after each load because autovacuum cannot
collect statistics on temporary tables. Setup is outside the timed requests.
The source uses one repeatable-read transaction for the measured
and retained histories. It rejects unbounded cash reads and checks that no
more than 1,000 observations reach the index in these fixtures.

The environment switch requests one warmup and seven measured requests per
fixture. Without it, the integration test checks financial results once per
fixture and applies no timing threshold. SQL time includes materialization and
discovery. HTTP time includes that SQL work, authorization, the household and
owner calculations, individual account returns and response serialization.
Allocated bytes are process-wide and can include concurrent test activity.
Run this test alone to minimize noise. The temporary relation models an
indexed source. These numbers exclude network transit, provider access,
production broker JSON decoding, statement ingestion and journal posting.

## Evidence rules

The five-day rule bounds each edge. A chain can extend across many dates.
A gap over five days separates amount groups only after global transaction
identity and posted-journal checks. Two declared, confirmed broker transfers
can be paired under the existing policy only when the entire component has a
unique complete assignment. A text hint, incomplete journal, duplicate or
disputed revision cannot supply that proof. Matching does not post a journal.

For a component of size n, comparisons are bounded by the lesser of the
debit-credit product and max(65,536, 32n). Up to 512 legs the product is at
most 128n. Above 512 legs the cap is at most 128n. Disjoint components thus
spend at most 128 times the input size across a classification. Day counts
let dense components fail closed before allocating their adjacency lists.

## Storage contract

The existing broker source reads a whole checksum-bound history and verifies
statement decisions. It builds one authorized index per request. All selected
capital observations must agree with the retained slice, including repeated
ordinary capital. If a full-history statement issue changes coverage or
classification, the return is withheld for review.

Only a source that already has a complete normalized capital projection and a
shared repeatable-read or serializable transaction may supply
`IAccountReturnHistorySource.ScopedEvidence`. The optional PostgreSQL reader
expects `household_capital_flows` in the supplied schema. See
[the integration fixture](../../tests/Meridian.Tests/Ui/WorkstationEndpointsTests.TransferEvidence.cs)
for the columns and indexes. Use a unique stable bigint row key, non-null
account and transaction keys, normalized units, signed decimal amounts and
inclusive UTC calendar dates. Keep repeated identities as separate rows.
Tenant, company and the authorized accounts constrain every query. The caller
owns the transaction and must use the same snapshot for measured rows.

The reader begins with the selected slice and expands batches of at most 512
rows by account-scoped transaction identity, journal and matching amount/day
ranges. Journal and identity searches span all dates and currencies. Each
seek returns at most 512 rows. Exhausting 4,096 queries rejects the entire
discovery. No table is created by the production reader and no existing
installation is switched to a new source of accounting authority.
