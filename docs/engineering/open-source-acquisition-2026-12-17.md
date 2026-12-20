# Open-source acquisition: financial verification and statement safety — 2026-12-17

**Status:** partial assessment and implementation; independent review required

**Baseline:** `origin/main` at `28e14a3400c52ff35dc8870642a7baa4f5b978d6`.
**Risk:** Level 2. **Evidence:** synthetic; live institution compatibility is untested.

## Summary and scope

Meridian already has QLNet bond checks, HiGHS optimization, Math.NET numerical admission,
Apache Arrow interchange, QuickFIX/n drop copy, DuckDB, and FsCheck. Reintroducing those
foundations would duplicate existing work. This batch reuses the pinned FsCheck generator and
shrinker for accounting histories, compares synthetic balances with an optional Ledger CLI,
rejects unsafe OFX encoding before statement import, adds a Math.NET-backed descriptive
portfolio-study statistic, and compares local trading sessions with an optional external calendar.
Math.NET was already pinned; Backtesting now references it directly. No external calendar or
ledger executable is shipped. None of these changes delegates accounting or financial authority.

This is **not a fresh comprehensive review of all candidates or all passes A–T**. The
[2026-12-14 register](open-source-acquisition-2026-12-14/acquisition-register.md) carries 76
component records; the [2026-12-11 register and JSON](open-source-acquisition-2026-12-11/acquisition-register.md)
contain the detailed candidate fields, and the
[2026-12-14 portfolio](open-source-acquisition-2026-12-14/opportunity-portfolio.md) lists 60
weighted opportunities and simpler alternatives. These are dated evidence, not current
recommendations without rechecking. The [2026-12-11 assessment](open-source-acquisition-2026-12-11/README.md)
records its own independently investigated passes. The
[research supplement](open-source-acquisition-2026-12-17-research.md) records four independent
grouped source investigations; they did not repeat all twenty passes or verify every historical row.

## Baseline and overlap

The checkout was clean and `origin/main` resolved to the baseline above. `global.json` requests
SDK 10.0.100 with latest-minor roll-forward; the system initially had only SDK 11.0.101. SDK
10.0.405 was installed in the session workspace for validation. Product Windows/WPF acceptance
is separate from Linux tests.

The active PR list included bond-discovery work (#4444), financial contract economics (#4428,
#4415, #4410), LEAN fee integration (#4427), and EDGAR discovery (#4414). Those are not evidence
that a feature is merged. An OFX change also overlaps the FinancialOperations project touched by
#4382; inspect current branch state before integrating either change.

Source at the baseline includes `QlNetBondPricingCheck` and `QlNetBondScheduleCheck` under
`src/Meridian.Instruments/FixedIncome/Verification/`, `HighsOptimizationBackend` and
`QuadraticMatrixAnalysis` under `src/Meridian.Optimization/`, and FsCheck properties in
`tests/Meridian.Tests/Ledger/LedgerIntegrationTests.cs`. The latter cover generated balanced
line ordering and duplicate line IDs. Fixed reversal examples exist in
`tests/Meridian.Tests/Ledger/LedgerJournalReversalTests.cs`; they do not establish the
generated, out-of-order history and reconstruction scenario added here.

## Refreshed upstream observations

Source was inspected at the versions linked below; upstream suites were not executed. Licenses
are evidence, not legal approval. Math.NET is an existing component used by an additional project.

| Component | Inspected source and license | Disposition and limitations |
| --- | --- | --- |
| FsCheck 3.6.0 | [Property API](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck.Xunit/PropertyAttribute.fs), [replay example](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/examples/FsCheck.Examples.Xunit.CSharp/ReplayExample.cs), [BSD-3-Clause license](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/License.txt) | Already pinned test dependency; use as a generator and shrinker, not as an independent accounting engine. |
| QLNet 1.13.2 | [Black formula](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/src/QLNet/Pricingengines/BlackFormula.cs), [cap/floor tests](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/tests/QLNet.Tests/T_CapFloor.cs), [BSD license](https://github.com/amaggiulli/QLNet/blob/571d01e9ae72feb32f3ee4c4eeff184fa432c5b4/LICENSE) | Existing non-authoritative bond verification. Cap/floor analytics are a possible future study, not implemented here; curves, fixings, volatility, dates, conventions and negative-rate treatment need explicit admission. |
| QuantLib 1.44.1 | [numeric types](https://github.com/lballabio/QuantLib/blob/3d3fd3babb3c629e03b6f5dce71cc2907fbf723b/ql/types.hpp), [license](https://github.com/lballabio/QuantLib/blob/3d3fd3babb3c629e03b6f5dce71cc2907fbf723b/LICENSE.TXT) | Reference; C++/SWIG deployment is a cost and binary64 results are not authoritative decimal accounting. |
| Math.NET 5.0.0 | [project](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Numerics.csproj), [MIT license](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/LICENSE.md) | Already used for managed eigendecomposition; numerical residuals and tolerances remain material. |
| HiGHS 1.16.1 | [tag](https://github.com/ERGO-Code/HiGHS/tree/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da), [package notes](https://github.com/ERGO-Code/HiGHS/blob/ae2dc9ee986af5687dc9c0bf2759f3d5e8b558da/nuget/README.md) | Existing MIT solver. `Directory.Packages.props` pins 1.16.1 but its comment still names the 1.16.0 commit `f3f113d2`; the backend identifies `ae2dc9ee`. Review and correct that provenance discrepancy separately. |
| OR-Tools 9.15 | [.NET package](https://github.com/google/or-tools/blob/551ad10d94835c99e5e1e684500d3db398c0e345/ortools/dotnet/Google.OrTools-full.csproj.in), [integer model](https://github.com/google/or-tools/blob/551ad10d94835c99e5e1e684500d3db398c0e345/ortools/sat/cp_model.proto), [Apache-2.0](https://github.com/google/or-tools/blob/551ad10d94835c99e5e1e684500d3db398c0e345/LICENSE) | Defer another solver until a discrete problem requires CP-SAT; integer scaling and overflow bounds require review. |
| ACTUS service | [service build](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/build.gradle.kts), [events API](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/src/main/java/org/actus/webapp/controllers/EventController.java), [core license](https://github.com/actusfrf/actus-core-license/blob/7677145ac1b58b1677d8d2519b316ed6de7889fa/actus-core-license.md) | Defer incorporation. The Apache-licensed Java service depends on a separately licensed core; exact core source and artifact license were not verified. |
| Microsoft Coyote 1.8.0 | [testing engine](https://github.com/microsoft/coyote/blob/7ce5e1d8674ab0fef49380e03181217723dbb72e/Source/Test/SystematicTesting/TestingEngine.cs), [rewriting limitations](https://github.com/microsoft/coyote/blob/7ce5e1d8674ab0fef49380e03181217723dbb72e/docs/concepts/binary-rewriting.md), [MIT license](https://github.com/microsoft/coyote/blob/7ce5e1d8674ab0fef49380e03181217723dbb72e/LICENSE) | Defer bounded concurrency exploration; rewriting, uncontrolled APIs, runtime compatibility and telemetry need review. |
| Beancount 3.2.3 | [loader](https://github.com/beancount/beancount/blob/eeda2aa2a3204ffb980dab11220b2abde5e80b38/beancount/loader.py), [balance validation](https://github.com/beancount/beancount/blob/eeda2aa2a3204ffb980dab11220b2abde5e80b38/beancount/ops/validation.py), [license](https://github.com/beancount/beancount/blob/eeda2aa2a3204ffb980dab11220b2abde5e80b38/pyproject.toml) | Potential independent reference, with inferred balance tolerances and GPL-2.0-only licensing. A separate process does not settle distribution obligations. |
| hledger 2.0 | [balancing](https://github.com/simonmichael/hledger/blob/30d558d27a011a721d5c279b5aa8df2e38ea89f7/hledger-lib/Hledger/Data/Balancing.hs), [license](https://github.com/simonmichael/hledger/blob/30d558d27a011a721d5c279b5aa8df2e38ea89f7/hledger-lib/hledger-lib.cabal) | Potential independent reference; GPL-3.0-or-later, commodity precision, conversions and virtual postings require mapping and legal review. |
| TigerBeetle 0.18.1 | [.NET client](https://github.com/tigerbeetle/tigerbeetle/blob/6966f637c9d38cf1d07d46e701b6952ec3c89eaa/src/clients/dotnet/TigerBeetle/Client.cs), [integration tests](https://github.com/tigerbeetle/tigerbeetle/blob/6966f637c9d38cf1d07d46e701b6952ec3c89eaa/src/clients/dotnet/TigerBeetle.Tests/IntegrationTests.cs), [package license](https://github.com/tigerbeetle/tigerbeetle/blob/6966f637c9d38cf1d07d46e701b6952ec3c89eaa/src/clients/dotnet/TigerBeetle/TigerBeetle.props) | Apache-2.0 database/server, not a lightweight test dependency or a replacement for Meridian's ledger. Defer a separate synthetic comparison. |

## Selected batch and provenance

The previous portfolio ranked generated posting/replay histories (VOP-03) at 87/100 using
subjective 20/20/15/10/10/10/5/5/5 weights. This narrower batch is a first step, not completion of
VOP-03. A simpler alternative is a handful of fixed reversal examples; FsCheck adds bounded
generated histories and failure shrinking without another dependency. Reimplementing a general
generator, shrinking and replay facility would plausibly take several engineer-weeks; this is
an estimate, not measured saved time.

`FsCheck.Xunit` **3.6.0** is already centrally pinned in `Directory.Packages.props` and referenced
by `tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj`. Its release tag resolves to commit
`1ef52cfc65d5c318f5ee4da467df9087ad03e34c`. Copyright (c) 2008–2014 Kurt Schelfthout;
BSD-3-Clause requires retaining the notice, conditions and disclaimer on redistribution.
The test package's .NET Standard group depends on FsCheck 3.6.0, FSharp.Core and
`xunit.extensibility.execution`; resolved versions follow Meridian's package management. The
package and upstream source are unmodified; no source is copied and no runtime deployment is
added. For an upgrade, review the exact package license and dependencies and rerun these
properties and existing FsCheck suites. Financial review remains required.

The new tests generate up to 25 synthetic USD interest journals per history, post them in reverse
date order, append distinct-ID reversals, check independently summed cash and income balances,
check historical as-of balances, preserve equal-date posting order and line IDs during
reconstruction, and reject a duplicate. The generator uses seed `20261217` and 200 cases;
the reversal implementation generates fresh line UUIDs, so those IDs are not fixed by the seed.
A separate linked, balanced but incorrect correction leaves a hand-calculated USD -0.01
discrepancy, demonstrating that balance alone does not prove economic equivalence. FsCheck
generates and shrinks inputs; it is **not** an independent ledger implementation. The replay is
in-memory `Ledger` reconstruction, not PostgreSQL recovery, idempotent store replay, concurrency,
approval, period-lock or crash-recovery proof. Amounts are bounded to 0.01–1,000.00 USD; sub-cent,
overflow and other-currency behavior are not covered by this batch.

The separate optional `build/scripts/verification/ledger-differential.py` runs Meridian's existing
text-journal CLI and an operator-provided Ledger CLI against fixed synthetic, explicit USD postings.
It checks signed account balances against independent hand calculations, then runs both engines on a
deliberately different but balanced one-cent correction and compares it with the original reference.
It fails on missing,
malformed, incomplete or divergent output and process failures. This is a controlled mismatch
between inputs, not evidence that the external engine detects every incorrect real-world posting.
No live journal is accepted or exported. Run after building the host and installing Ledger separately:

```bash
dotnet build src/Meridian/Meridian.csproj -c Release -p:EnableWindowsTargeting=true
python3 build/scripts/verification/ledger-differential.py \
  --dotnet "$(command -v dotnet)" \
  --meridian-dll src/Meridian/bin/Release/net10.0/Meridian.dll \
  --ledger "$(command -v ledger)"
```

The tool isolates configuration in a temporary directory, uses bounded subprocesses and does not
ship Ledger. It only compares final account balances; it does not verify postings, identities,
currency conversion, durable state, approval, period locks or as-of semantics.

### Retained-run empirical interval statistic

The existing Strategy portfolio study now calls the already pinned Math.NET Numerics 5.0.0
[`ArrayStatistics.QuantileCustomInplace`](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Statistics/ArrayStatistics.cs)
with inverse empirical CDF `R1`. This is dependency reuse, not copied source. The direct package
reference makes the existing MIT-licensed library available to Backtesting and its notice is
included in that project's output. Package-to-source provenance and complete transitive review
were not independently established for this change. A GitHub public-advisories query for
`MathNet.Numerics@5.0.0` returned no entries at investigation time; this is not a security guarantee.
Avoiding a separately engineered empirical rank selection and its boundary tests might save roughly
one to three engineer-days; this is an unmeasured estimate, not the effort required for the
surrounding currency, UX or validation work.

The signed fifth percentile describes unadjusted changes in combined retained values between
adjacent shared-grid dates. All runs must have an actual value and the common reporting currency
at both endpoints and the preceding combined value must be positive. Carried observations and
missing or inconsistent currency evidence are excluded; no FX conversion is applied. The response
and browser show exclusion counts and the valid intervals' minimum and maximum lengths. Fewer than 20
observations yields no percentile, 20–99 is labelled small-sample, and 100 or more is labelled
measured, not statistically reliable. Interval lengths may differ; cash flows are not adjusted.
It is not a daily return, VaR, forecast, execution control or authoritative accounting valuation.
Math.NET operates on binary64 values, not exact decimal financial amounts. Existing calculations
can overflow on extreme decimal inputs before this statistic is reached. The older combined
portfolio-study amounts still choose each run's last nonblank currency and can add earlier values
with missing or different currencies; the new percentile's endpoint filter does not repair those
existing totals. Do not rely on those totals without verifying each retained currency.

### Optional exchange-session comparison

`build/scripts/verification/exchange-calendar-differential.py` compares the existing public
loopback calendar endpoints against separately installed
[`exchange_calendars` 4.13.4](https://github.com/gerrymanoim/exchange_calendars/tree/eb6e13dbd430ab3dfc9770d19a419defa99b626f),
Apache-2.0. It uses the library's XNYS schedule; no upstream code is copied. The explicit inclusive
range is limited to 366 days. Meridian's UTC times are **derived** from its returned trading-day
flags and its current status endpoint's `America/New_York` session constants, not historical
session-time records. Output includes both operands and differences; exit codes are 0 for agreement,
1 for differences, and 2 for errors. Only regular sessions are compared; this is neither a
settlement calendar nor permission to update governed reference data automatically.
Each connection has a five-second connect timeout and a five-second total response deadline; the
tool connects directly to the chosen loopback IP and does not follow redirects or use proxies.

For an already-running local Meridian host, install the reference separately into an operator-owned
virtual environment, then run:

```bash
python3 -m venv .venv-calendar
.venv-calendar/bin/python -m pip install 'exchange_calendars==4.13.4'
.venv-calendar/bin/python build/scripts/verification/exchange-calendar-differential.py \
  --origin http://127.0.0.1:8080 --from 2026-11-25 --to 2026-11-27
```

Replace the port with the selected host's port; only explicit HTTP loopback IPs are accepted.
This optional installation is not a locked deployment: transitive versions, timezone data,
provenance, vulnerability and license review remain the operator's responsibility. The inspected
4.13.4 wheel had SHA-256 `81527406b14087b12d0b72b4ffed2c2a523e549aadee1f69ee9c41cefd8c1bbd`;
its correspondence to the inspected source commit was not established.

A temporary local harness linked the actual Meridian `CalendarEndpoints.cs` and
`TradingCalendar.cs`, with minimal interface/route-metadata stubs; it was not the complete
Meridian host. The separately installed reference and harness agreed for 2026-11-25–27, including
Thanksgiving closure and the 18:00 UTC early close. For 2025-01-09 the tool returned a mismatch:
Meridian reported an open session while the reference did not. The
[NYSE announcement](https://ir.theice.com/press/news-details/2024/The-New-York-Stock-Exchange-Will-Close-Markets-on-January-9-to-Honor-the-Passing-of-Former-President-Jimmy-Carter-on-National-Day-of-Mourning/default.aspx)
confirms that day's national-mourning closure. The operational calendar now explicitly includes
that closure and names it in holiday/status results. After the correction, the same source-linked
harness and reference agreed for 2025-01-08–10. Other exceptional historical closures have not
been comprehensively reviewed.

### OFX encoding admission

The [LibOFX preprocessing source](https://github.com/libofx/libofx/blob/ea5d1cb71a6319b689a87249d53c96f719821113/lib/ofx_preproc.cpp)
informed the encoding-risk investigation; it is GPL-2.0-or-later research material, not copied,
linked, packaged, or executed by Meridian. Meridian's existing connector previously decoded
invalid bytes using replacement characters, potentially changing account identifiers or transaction
descriptions. The connector now strictly decodes UTF-8 and returns a blocking issue without
statement records for invalid bytes or unsupported/ambiguous declarations. It permits ASCII-only
legacy OFX 1.x declarations using `USASCII` and `1252`; non-ASCII legacy encodings require a
separately obtained UTF-8 export. These are bounded statement-import checks, not a general LibOFX
integration or a claim that every institution's exports are supported. Meridian remains authoritative
for statement admission and subsequent reconciliation. Synthetic regression cases cover the
admission boundary; institution exports are **live-untested**.

## Validation and remaining work

For the expansion, `dotnet restore src/Meridian.Backtesting/Meridian.Backtesting.csproj
/p:EnableWindowsTargeting=true --disable-parallel -v:q` and `dotnet build
src/Meridian.Backtesting/Meridian.Backtesting.csproj -c Release --no-restore
/p:EnableWindowsTargeting=true -m:1 --nologo -v:q` passed; the build emitted 567 warnings.
The exact `StrategyRunPortfolioStudyTests.cs` and `TradingCalendarTests.cs` were also linked into a
session-only test project using those compiled assemblies and Math.NET 5.0.0: 111 passed, none
skipped. A preceding run exposed an old test assuming 2025 had no exceptional closure; the
ordinary-year fixture was corrected and the explicit closure regression retained. This isolated
harness emitted assembly-version conflict warnings and is not the normal test project or
packaging proof. Its first run lacked Math.NET and failed; adding the actual dependency to the
harness resolved that setup error. The normal targeted `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj
-c Release /p:EnableWindowsTargeting=true --filter 'FullyQualifiedName~StrategyRunPortfolioStudyTests'
--no-restore -m:1 --nologo -v:q` was stopped during compilation when free disk dropped to 114 MB;
it did not produce test results.

The browser portfolio-study test file passed 13 tests via Vitest. `NODE_OPTIONS=--max-old-space-size=4096
npm --prefix src/Meridian.Ui/dashboard run typecheck:strict` passed; the first attempt without
the explicit heap setting failed with Node heap exhaustion. `python3 -m unittest
tests/scripts/test_exchange_calendar_differential.py -v` passed eight tests. The calendar
comparison's real-package, source-linked endpoint results are described above. These checks do
not prove Windows/WPF behavior, full application packaging or production data compatibility.

The focused command
`dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj -c Release --no-restore -p:EnableWindowsTargeting=true -p:FSharpTestSlice=Ledger --filter FullyQualifiedName~LedgerReversalPropertyTests --verbosity quiet`
passed two tests on Linux with SDK 10.0.405. A baseline run of the existing `LedgerKernelTests`
passed 57 tests before the change. The same test command without the filter passed the complete
`FSharpTestSlice=Ledger` slice: 135 tests, none skipped. The complete project command
`dotnet test tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj -c Release --no-restore -p:EnableWindowsTargeting=true --verbosity quiet`
passed 663 tests, none skipped. `dotnet list tests/Meridian.FSharp.Tests/Meridian.FSharp.Tests.fsproj package --vulnerable --include-transitive --no-restore`
reported no known vulnerabilities from the configured NuGet source; this is a time-limited
feed result, not a security guarantee. These results do not certify upstream, database, WPF,
browser or production behavior. No benchmark or measured development-efficiency comparison was
run. The full local `bash scripts/ci.sh` was not run; hosted required checks remain authoritative.

On Linux, `dotnet build src/Meridian/Meridian.csproj -c Release
-p:EnableWindowsTargeting=true --verbosity quiet` succeeded with 817 warnings and no errors.
`python3 -m unittest tests/scripts/test_ledger_differential.py -v` passed nine tests. The
documented synthetic comparison also passed against separately unpacked Ubuntu Ledger package
`3.3.2-1build4` (`3.3.2-20230330` at runtime); its altered balanced correction was detected.
The local package SHA-256 was
`1af6fa83b3c365f5e0fa8e6da80fa115e2271c294d6d5a356de9dc11faac56d3`. A session-local wrapper
explicitly supplied that unpacked package's library paths; the verifier does not inherit loader
paths. Upstream [v3.3.2](https://github.com/ledger/ledger/tree/abc7c069b91f513ecfafe562cb7b39829250d2df)
resolves to commit `abc7c069b91f513ecfafe562cb7b39829250d2df`, but package-to-commit
correspondence was not independently established. The binary is not included in Meridian, and its
complete transitive license and security review was not performed. The comparison used an isolated
temporary journal and made no live provider calls.

`dotnet build src/Meridian.FinancialOperations/Meridian.FinancialOperations.csproj --no-restore
/p:EnableWindowsTargeting=true -m:1 --verbosity quiet` passed on the final connector code. The
focused `dotnet test tests/Meridian.Tests/Meridian.Tests.csproj --no-restore
/p:EnableWindowsTargeting=true -m:1 --filter
'FullyQualifiedName~OfxStatementConnectorTests|FullyQualifiedName~StatementImportServiceTests'
--verbosity quiet` did not complete: after the missing test assets were restored, disk headroom fell
below 1 GiB and the local run was stopped. GitHub Actions targeted test run `50171582002` at
commit `0f555279c8f183782bb668a2c106e29d5cb5864f` passed 179 tests, none skipped, with that
filter on Linux. It is synthetic evidence, not live-institution compatibility proof.

Further work should refresh the remaining upstream and Meridian evidence, re-evaluate the
historical ranking against current source and open PRs, and expand the independent ledger comparison
beyond its single synthetic final-balance scenario. Storage-backed replay, concurrency and operator
acceptance require separate tests. Financial review of the property scope and licensing/distribution
review for any future packaged external oracle remain outstanding.
