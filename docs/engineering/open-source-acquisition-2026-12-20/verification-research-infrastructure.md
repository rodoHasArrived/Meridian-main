# Accounting verification, research infrastructure and reliability investigation

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-20
**Meridian research baseline:** `ead94e5918cab13d6f59a82480c7d6f9a6380a7e`

This dated source investigation supports the [acquisition assessment](README.md). It records
independent passes G, I, J, K, L, N, P and R before the program-level consolidation, with
specific licensing findings for S and combinations for T. It does not change roadmap status,
certify a production release or claim that every candidate is approved for incorporation.

## Evidence scope

The workstream inspected **25 component candidates** at exact upstream commit SHAs, their
license files and selected implementation/test files. Repository metadata and latest-release
endpoints were refreshed. Source inspection is distinct from execution: this workstream did
**not** execute the upstream test suites, benchmark the candidate engines, resolve every
transitive dependency or conduct a complete vulnerability audit. The implementation and
validation records in the parent assessment identify what Meridian actually adopted and ran.

The machine-readable [candidate records](verification-candidates.json) retain all required
register dimensions, source URLs, individual blob SHAs, maintenance dates, dependencies,
financial assumptions, validation prerequisites and recommendation. The
[opportunity records](verification-opportunities.json) retain twenty proposals, independent
Meridian source evidence, a simpler alternative and every weighted score. Dates above use
America/Phoenix; upstream commit timestamps in the JSON retain their original UTC form.

Estimated engineering savings and effort are judgments about the machinery that would otherwise
need to be built. They are not measured productivity, guaranteed delivery dates, or a claim that
Meridian still needs functionality it already has.

## Verified Meridian baseline

| Existing capability | Current source evidence | Implication |
| --- | --- | --- |
| FsCheck 3.6.0 and broad property tests | [package pin](../../../Directory.Packages.props), [reversal properties](../../../tests/Meridian.FSharp.Tests/LedgerReversalPropertyTests.fs), [ledger integration tests](../../../tests/Meridian.Tests/Ledger/LedgerIntegrationTests.cs) | Adding the dependency is not new acquisition. Additional state-machine coverage must identify a specific missing behavior. |
| Seeded synthetic worlds with an independent oracle and deliberate faults | [generator](../../../tests/Shared/SyntheticFinance/SyntheticScenarioGenerator.cs), [oracle](../../../tests/Shared/SyntheticFinance/SyntheticPortfolioOracle.cs), [fault coverage](../../../tests/Meridian.Backtesting.Tests/SyntheticFinance/SyntheticFaultDetectionCoverageTests.cs) | Do not create a second generic synthetic framework. Extend the current fixtures and retain their distinction between production detection and independent expectation. |
| Embedded SQL, resource containment and exact decimal retention | [DuckDB workbench](../../../src/Meridian.Storage/Query/DuckDbQueryService.cs), [financial recipes](../../../src/Meridian.Storage/Query/DuckDbQueryService.Recipes.cs) | Further work is scoped datasets, semantic conformance and measured workloads. Another SQL service needs evidence. |
| Exact Arrow financial export | [schema](../../../src/Meridian.Storage/Export/AnalysisExportService.ArrowSchema.cs), [loader](../../../src/Meridian.Storage/Export/AnalysisExportService.ArrowLoader.cs), [precision tests](../../../tests/Meridian.Tests/Storage/AnalysisArrowPrecisionTests.cs) | Extend existing interchange; preserve source decimal capacity and metadata. |
| LEAN source ports and contained Nautilus interoperability | [component catalog](../../../src/Meridian.Backtesting/Interop/ExternalComponentCatalog.cs), [worker](../../../tools/interop/nautilus_worker.py), [reconciler](../../../src/Meridian.Backtesting/Interop/CrossEngineReconciler.cs) | No duplicate external-engine initiative. #4427 is an active commission integration overlap at the research snapshot. |
| Native performance and walk-forward research | [performance statistics](../../../src/Meridian.FSharp.Trading/PerformanceStatistics.fs), [fund TWR](../../../src/Meridian.Ledger/FundClassTimeWeightedReturn.cs), [walk-forward service](../../../src/Meridian.Backtesting/WalkForward/WalkForwardService.cs) | External analytics should offer independent verification or genuinely new diagnostics; retain existing research/promotion authority. |
| Currency-aware journal integrity | [JournalEntry.IsBalanced](../../../src/Meridian.Ledger/JournalEntry.cs) | A second ledger is a reference engine, never a reason to replace accounting authority. |
| External Ledger USD comparison | [bounded comparator](../../../build/scripts/verification/ledger-differential.py), [parser and discrepancy tests](../../../tests/scripts/test_ledger_differential.py) | Already compares both engines to independent expected balances and detects a deliberately balanced one-cent correction. Extend commodity/event coverage and evidence retention; do not claim first integration. |

## Pass G — Independent accounting verification

The inspected engines are complementary, not interchangeable. TigerBeetle's
[AccountingAuditor](https://github.com/tigerbeetle/tigerbeetle/blob/aea893f0298328321d57015d84717082358c2d2d/src/state_machine/auditor.zig)
and [state-machine tests](https://github.com/tigerbeetle/tigerbeetle/blob/aea893f0298328321d57015d84717082358c2d2d/src/state_machine_tests.zig)
separate transfer lifecycle from posted/pending amounts. This is useful for a future reference
model of reservations, commitment and voiding. It does not model Meridian's investment lots,
accounting classification or governed economic events.

Formance's inspected development head is a v3 codebase, while its latest non-prerelease GitHub
release endpoint reports v2.4.19. Its
[transaction processor tests](https://github.com/formancehq/ledger/blob/d26078811964bd4a3afbf90679eafeebb0d68c3b/internal/domain/processing/processor_transaction_test.go)
include validation before writes and exhausted-identity/log rejection. The
[MIT license at this exact commit](https://github.com/formancehq/ledger/blob/d26078811964bd4a3afbf90679eafeebb0d68c3b/LICENSE)
is verified for this source snapshot, not a permission inferred for every past/future release.
Adopting a full service would create substantial duplicated state. The near-term value is its
model/rejection approach, with no claim of direct source reuse for merely re-expressed tests.

Beancount's
[validation](https://github.com/beancount/beancount/blob/e57b8473cdfdbaf5924a8f106b1c4264a7e3088a/beancount/ops/validation.py)
covers active accounts, currency constraints, duplicate declarations and transaction residuals.
Its [balance checker](https://github.com/beancount/beancount/blob/e57b8473cdfdbaf5924a8f106b1c4264a7e3088a/beancount/ops/balance.py)
infers tolerances unless supplied. An external verification adapter must export every leg, disable
unwanted inference and choose explicit tolerances; otherwise it can accept or repair the very
discrepancy the test intends to detect. GPL-2.0-only precludes casually copying these files into
Meridian's native library.

hledger's canonical repository is now `hledgerorg/hledger`, with `main` for 2.x and the former
1.x line retained separately. The
[balancing source](https://github.com/hledgerorg/hledger/blob/923c00eff14c32d76a43a1591c09cb27b350a3b0/hledger-lib/Hledger/Data/Balancing.hs)
distinguishes display precision from entry precision and offers explicit tolerance policies.
The [package manifest](https://github.com/hledgerorg/hledger/blob/923c00eff14c32d76a43a1591c09cb27b350a3b0/hledger-lib/hledger-lib.cabal)
declares GPL-3.0-or-later. The changed location and version semantics matter to a future oracle.

Ledger is already available as an operator-installed independent USD journal comparator in
Meridian's [bounded verification script](../../../build/scripts/verification/ledger-differential.py).
It checks both Meridian and Ledger against independently declared `EXPECTED` balances, requires
complete account sets, and detects a deliberately balanced one-cent correction. Its subprocesses
use explicit executable paths, a restricted environment, temporary working directory and timeout.
The [associated tests](../../../tests/scripts/test_ledger_differential.py) cover parser failures,
incomplete account sets, process failures and deliberately undetected corrections. The comparator
is specific to a fixed USD fixture and two-decimal amounts; it is not general multi-currency or
full-event-population certification. This existing implementation was confirmed during independent
consolidation and corrects the initial research hypothesis that no external oracle existed.

Ledger's [balance implementation](https://github.com/ledger/ledger/blob/81c26c7b97cb511a5d274dd4017a289ef820877b/src/balance.cc)
preserves commodity and precision behavior. Its
[two-commodity rejection fixture](https://github.com/ledger/ledger/blob/81c26c7b97cb511a5d274dd4017a289ef820877b/test/regress/auto-xact-unbalanced-two-commodities.test)
provides a useful upstream negative control for extending the existing comparator. The next
opportunity is multi-commodity parsing/export, complete economic event populations and durable
input/version/result receipts. Packaging a binary would still require its exact dependency and
distribution review; the current script uses an operator-installed executable.

GnuCash's [numeric subsystem](https://github.com/Gnucash/gnucash/blob/6301106e3ab787122df64b5b96a0207923d297b0/libgnucash/engine/gnc-numeric.cpp)
offers rational arithmetic and explicit rounding/denominator behavior. This is useful as a
reference, with finite integer limits; it is not a reason to claim unlimited exactness.
ERPNext's [general ledger](https://github.com/frappe/erpnext/blob/61f87877f0a8e00c6e617f47fb0b25d0019383ab/erpnext/accounts/general_ledger.py)
provides dimension/reversal design cases but is coupled to Frappe and field-specific float
precision policies. Whole-framework acquisition is not justified by the observed Meridian gap.

**Pass disposition:** retain Meridian accounting and extend existing FsCheck and Ledger comparison
capabilities for specific missing behaviors. Do not create another process framework or present
the existing USD comparison as new acquisition. A balanced book alone never proves complete
economic activity or freedom from duplicated balanced events.

## Pass I — Investment performance and attribution

Portfolio Performance's
[IRR](https://github.com/portfolio-performance/portfolio/blob/646e94023f0d29e02e4dea86044261771bd03214/name.abuchen.portfolio/src/name/abuchen/portfolio/math/IRR.java)
and [NPV](https://github.com/portfolio-performance/portfolio/blob/646e94023f0d29e02e4dea86044261771bd03214/name.abuchen.portfolio/src/name/abuchen/portfolio/math/NPVFunction.java)
use dated cash flows, actual day differences divided by 365, doubles and a goal-seek initialization
strategy. The narrow math component is more relevant than its Eclipse application.
EPL-1.0 and root ambiguity/non-convergence need explicit review before a Java oracle is introduced.

QuantStats' [statistics implementation](https://github.com/ranaroussi/quantstats/blob/d1a214fb906e76f974f45cdccf923b601c67a756/quantstats/stats.py)
makes two material differences visible. Its default annualization is 252; current Meridian uses
365. QuantStats Sortino divides the sum of squared negative returns by the number of **all**
observations; Meridian divides by the number of negative observations. Neither discrepancy is
evidence of an implementation error until the intended metric is declared.

For daily synthetic returns +2% and -1%, zero risk-free rate, sample-volatility Sharpe and the
documented formulas give these independently calculated expectations:

| Convention | Expected value |
| --- | ---: |
| Meridian-style Sharpe, 365 periods | 4.503085362 |
| QuantStats default Sharpe, 252 periods | 3.741657387 |
| Negative-only downside population, 365 periods | 9.552486587 |
| All-observation downside population, 252 periods | 11.224972160 |

These are algebraic expectations computed separately in Python, **not** executed QuantStats
or Meridian integration-test results. They demonstrate why a useful verification report must
name conventions and attribution, rather than merely compare numbers.

Alphalens' [factor performance module](https://github.com/stefan-jansen/alphalens-reloaded/blob/a751d04527ca62f9f11e181652725496bf1cefbe/src/alphalens/performance.py)
provides information coefficients, neutral factor weights, quantile spreads and turnover.
This expands research diagnostics more than it substitutes for authoritative performance reports.
Forward returns are evaluation labels; admitting them as contemporaneous features would introduce
look-ahead bias despite using a mature library.

**Pass disposition:** a convention-aware QuantStats oracle and Alphalens factor diagnostics have
clear value. They should consume retained, currency-consistent, cash-flow-adjusted inputs and
emit analytical results; they do not approve financial reporting.

## Pass J — Local analytics workbench

Current Meridian already uses DuckDB.NET.Data.Full 2.0.1, bounded in-memory sessions, locked
configuration, disabled external access, allowed storage paths and exact decimal text retention.
The [upstream decimal-write tests](https://github.com/Giorgi/DuckDB.NET/blob/967e93b6e7573d5283bc38e3898fd08a04dc5e10/DuckDB.NET.Test/DecimalWriteConversionTests.cs)
compare appended digits with the engine's independently parsed casts, rather than a writer/reader
round trip that could share a defect. That is a useful conformance design for further financial data.

The high-value gap is curated, immutable portfolio/accounting snapshots in the existing catalog.
A second operational database is unnecessary. Scope, currency, effective date, source cutoff
and evidence identity belong in the exported data contract.

Apache Arrow has separate release streams. The core repository's release endpoint reported
26.0.1, while [Arrow .NET](https://github.com/apache/arrow-dotnet) reported v23.0.0.
Its [Decimal128Array](https://github.com/apache/arrow-dotnet/blob/16b2f81da5a1e03bcf495863cc1f64218f5d452a/src/Apache.Arrow/Arrays/Decimal128Array.cs)
has decimal, string and SqlDecimal append paths and warns that a read can exceed System.Decimal.
Do not compare these independent release numbers as if Meridian were necessarily three versions
behind the same package.

QuestDB's [ASOF join implementation](https://github.com/questdb/questdb/blob/e396196bb7b5043b9e2c820ddd993dbf78d37aa9/core/src/main/java/io/questdb/griffin/engine/join/AsOfJoinRecordCursorFactory.java)
is a credible specialized engine, but no measured workload in this pass establishes that its
server/replication overhead is worthwhile. A future benchmark must include transfer, startup,
resource use and completeness. ASOF on observation time does not itself prevent research leakage
when the data became available later.

**Pass disposition:** expand existing DuckDB and Arrow contracts. Defer QuestDB until a
representative concurrent workload demonstrates a benefit.

## Pass K — Machine learning and automated research

Qlib's [DataHandlerLP](https://github.com/microsoft/qlib/blob/8a165037314818e6d6b93dc165841e5582063a74/qlib/data/dataset/handler.py)
separates raw, inference and learning data, with explicit fit windows for processors. This can
avoid writing an entire financial feature pipeline. Meridian still has to enforce when each
feature was available. The inspected
[Serializable implementation](https://github.com/microsoft/qlib/blob/8a165037314818e6d6b93dc165841e5582063a74/qlib/utils/serial.py)
supports restricted loading but retains unsafe pickle/dill paths; a worker may only accept
trusted generated artifacts under explicit policy.

ML.NET's [MLContext](https://github.com/dotnet/machinelearning/blob/23a589d6c1da47674ab398c74198c150ee5c6f7e/src/Microsoft.ML.Data/MLContext.cs)
supports seeded stochastic behavior. Native anomaly observations may be more practical than a
broad prediction platform. Model inputs, fit window, source availability and version remain part
of every result; a seed is not a cross-version numerical guarantee.

Optuna is a strong complement to Meridian's existing grid-based walk-forward training sweep.
Its [trial tests](https://github.com/optuna/optuna/blob/9fa7c90e431008144a828c90b4e09c5a347df06e/tests/study_tests/test_optimize.py)
explicitly accept positive and negative infinity as COMPLETE while failing NaN/invalid values.
Meridian must apply its own finite financial-objective and feasibility gate before choosing a
trial. A generic optimizer's success state is not a financial recommendation.

MLflow's [tracking client](https://github.com/mlflow/mlflow/blob/7b7069e4b6f03b9865943b8ae9b0140a1611dcde/mlflow/tracking/client.py)
can serve optional external research collaboration. One-way export is preferable to moving
Meridian's retained evidence into a second system of record. A logged metric is an observation,
not proof of independent verification.

**Pass disposition:** bounded Optuna trials and one useful ML.NET estimator are narrower paths
than acquiring entire research platforms. Qlib waits on point-in-time feature contracts; MLflow
waits on a demonstrated external collaboration need. Active walk-forward PR #4469 is an overlap
to reconcile before implementation.

## Pass L — Market microstructure and execution research

HftBacktest's [queue models](https://github.com/nkaz001/hftbacktest/blob/5f3ec40b2afb764e0fea112f941ed85523ef4e88/hftbacktest/src/backtest/models/queue.rs)
include conservative advancement, probabilistic depth reduction and explicit avoidance of
double-counting trade-related queue changes. This is actual reusable simulation machinery,
but aggregated depth does not reveal a real historical order's queue position. Its inspected
head and latest reported Rust release are from December 2025; maintenance continuity requires
review before committing to it.

Current Nautilus development [fill models](https://github.com/nautechsystems/nautilus_trader/blob/d3d3b6b49f906c0a7d9033d8e80452521c71a975/crates/execution/src/models/fill.rs)
offer seeded models and custom liquidity behavior. Meridian's supported 1.231.0 worker remains
a different source/runtime baseline. New-development capability does not establish behavior
of the installed wheel.

LEAN's [IB fee model](https://github.com/QuantConnect/Lean/blob/aac96bde548e0a0701dea1303ba5de56ec43834b/Common/Orders/Fees/InteractiveBrokersFeeModel.cs)
and [tests](https://github.com/QuantConnect/Lean/blob/aac96bde548e0a0701dea1303ba5de56ec43834b/Tests/Common/Orders/Fees/InteractiveBrokersFeeModelTests.cs)
are useful for explicit additional market coverage. Existing selected ports, #4427 and commission
audits already own this lane. Currency, market, unit, multiplier and partial-fill charge allocation
must be explicit; unsupported instruments must not inherit USA/USD.

**Pass disposition:** use the current interop contracts. Depth/queue scenarios are a future batch
after retained event sequencing and observation provenance exist. Do not introduce another
generic replay framework.

## Pass N — Synthetic financial world generation

Meridian already has generated scenarios, a separate expected-value oracle, deliberate faults,
production execution and a detection-layer classification. Existing faults can leave a
self-consistent but economically incorrect portfolio and ledger; only the independent expectation
then catches them. This is valuable evidence, not a deficiency to hide.

The useful extensions connect FsCheck's sequence generation/shrinking and the existing independent
Ledger USD comparator to a selected subset of generated worlds. Add cross-currency worlds,
partial operation histories and explicit model disagreement only after the relevant data contract
exists. A further performance oracle must justify its additional runtime independently.
Reproducibility requires seed, engine/version, assumptions and complete event history; a seed
alone cannot stabilize changing implementations.

**Pass disposition:** extend [the existing generator](../../../tests/Shared/SyntheticFinance/SyntheticScenarioGenerator.cs).
No new universal synthetic-world framework is proposed.

## Pass P — Financial reliability

FsCheck 3.6.0 is already adopted. Its
[state-machine implementation](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/StateMachine.fs)
supplies Setup/Operation/Machine, preconditions, generated histories and shrinking. Its
[upstream tests](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/tests/FsCheck.Test/StateMachine.fs)
exercise faulty operations and minimized traces. The namespace is Experimental; a stable
generator with an explicit semantic shrinker is a less coupled alternative.

A meaningful new suite mixes accepted postings, rejected duplicates, corrections and replay,
checking an independent per-currency model after every step. It must demonstrate that a deliberately
faulty adapter is detected. Merely asserting a property of values produced by the same production
calculation is not independent verification.

Coyote's [testing engine](https://github.com/microsoft/coyote/blob/7ce5e1d8674ab0fef49380e03181217723dbb72e/Source/Test/SystematicTesting/TestingEngine.cs)
supports machine-readable reports and replay. Its inspected
[project](https://github.com/microsoft/coyote/blob/7ce5e1d8674ab0fef49380e03181217723dbb72e/Source/Test/Test.csproj)
contains .NET 10 support, but assembly rewriting and the dependency closure make it more intrusive
than deterministic xUnit schedules. “No bug found” must not erase timeout, incomplete exploration
or uncontrolled calls. It cannot automatically certify database/process schedules.

Hypothesis' [stateful Python engine](https://github.com/HypothesisWorks/hypothesis/blob/d149a5f2f5d9f1d6a2d49c49fba56a585d47f83a/hypothesis/src/hypothesis/stateful.py)
is relevant only to Python worker contracts, where it can minimize malformed numeric/identity
inputs and ordering failures. Current inspected licensing is MPL-2.0, not a historical BSD assumption.

**Pass disposition:** use the already-pinned FsCheck for a concrete missing property. Add
Hypothesis only for a Python-owned gap; defer Coyote rewriting until a bounded race problem
justifies it. The parent assessment selected a different coherent financial implementation batch;
these opportunities are not claims of newly implemented test engines.

## Pass R — Application integration and discoverability

Meridian already exposes the external component catalog and CLI. Existing workstation/service
seams should show each real acquired capability's supported instruments, version, inputs,
configuration and refusal/unavailability reason. Do this as features arrive; a universal
interoperability framework or copied competing frontend is not justified.

Engineering-only integration should provide an equally practical interface: one reproducible
test command, fixed/retained seed, nonzero test execution, minimized financial counterexample and
clear evidence status. Optional research runtimes must leave native accounting, provider ingestion
and normal workstation use available.

Actual Budget's [OFX parser](https://github.com/actualbudget/actual/blob/3e8a81217ed4d6330a247bc6bd13bd09e225682f/packages/loot-core/src/server/transactions/import/ofx2json.ts)
is an additional UI/interchange lead. It normalizes cash transaction arrays and encoding, but
drops time-of-day/time-zone and does not emit investment positions/trades. A successful parse
cannot certify complete statement intake. Its root MIT notice and loot-core ISC package label
need reconciliation before direct copying.

## Pass S — License, version and supply-chain findings

| Finding | Consequence |
| --- | --- |
| FsCheck is already pinned 3.6.0, BSD-3-Clause | Reuse existing dependency; avoid adding another native property engine. |
| Arrow .NET and Arrow core have separate release streams | Record exact package and source repository; do not perform misleading version comparisons. |
| Nautilus v1.231.0 declares LGPL-3.0-or-later; current development declares LGPL-3.0-only | Existing Meridian descriptor matches its pinned source. A new version requires a fresh review. |
| Hypothesis current source/manifest says MPL-2.0 | Do not copy a historical BSD inventory label into a new component record. |
| Actual root MIT versus loot-core ISC label | Resolve component notices before source incorporation. |
| Formance inspected v3 development head versus latest stable v2 release | Source capability and license findings must remain tied to the exact revision inspected. |
| hledger repository and major version moved | Use canonical location and explicit tolerance/format options. |
| HftBacktest inspected maintenance snapshot is December 2025 | Review ownership/maintenance continuity before depending on it. |
| Broad Python packages pull plotting/provider/model packages | A small useful function does not automatically justify the entire transitive closure. |

Nautilus version evidence:
[v1.231.0 Cargo](https://github.com/nautechsystems/nautilus_trader/blob/27a8e54e7ac3c57d6cbf8891f0283dfbaee97317/Cargo.toml),
[v1.231.0 Python manifest](https://github.com/nautechsystems/nautilus_trader/blob/27a8e54e7ac3c57d6cbf8891f0283dfbaee97317/pyproject.toml),
[current development Cargo](https://github.com/nautechsystems/nautilus_trader/blob/d3d3b6b49f906c0a7d9033d8e80452521c71a975/Cargo.toml).

No source from these candidates was copied by this research workstream. The parent implementation's
third-party record determines the incorporated components. Process isolation is an operational
boundary; it is not a universal exemption from copyleft, dataset rights or redistribution duties.

## Pass T — Cross-domain opportunities

Four combinations follow directly from the inspected implementations:

1. **Convention-aware performance verification.** QuantStats plus Meridian's retained return series
   can classify expected 252/365 and Sortino-population differences separately from calculation errors.
2. **Economic completeness verification.** Extend the existing Ledger USD comparison with
   Meridian's explicit event population to catch duplicated or omitted balanced journals beyond
   the current fixed correction fixture.
3. **Research eligibility gate.** Optuna trial states plus Meridian's independent finite/feasibility
   verifier prevent infinite or incomplete trial outcomes from becoming valid recommendations.
4. **Semantic interchange certification.** DuckDB's independent decimal-cast checks, Arrow's wider
   decimal representation and Meridian's authority metadata can establish a numeric-domain and
   meaning-preservation report for research exports.

These are proposals derived from source findings. They are not claimed implementations or
promises of financial outcomes.

## Candidate source index

Full fields and blob identities are in [verification-candidates.json](verification-candidates.json).

| ID | Project/component | Inspected source | License | Recommendation |
| --- | --- | --- | --- | --- |
| V01 | TigerBeetle: Accounting auditor and transfer state-machine model | [aea893f02983](https://github.com/tigerbeetle/tigerbeetle/blob/aea893f0298328321d57015d84717082358c2d2d/src/state_machine/auditor.zig) | Apache-2.0 | Use as an independent verification engine |
| V02 | Formance Ledger: Transaction processor validation and model-test approach | [d26078811964](https://github.com/formancehq/ledger/blob/d26078811964bd4a3afbf90679eafeebb0d68c3b/internal/domain/validation.go) | MIT at inspected v3 development commit; not inferred for other releases | Use as an architectural reference |
| V03 | Beancount: Post-transformation validation and balance assertions | [e57b8473cdfd](https://github.com/beancount/beancount/blob/e57b8473cdfdbaf5924a8f106b1c4264a7e3088a/beancount/ops/validation.py) | GPL-2.0-only | Defer |
| V04 | hledger: Strict journal balancing and multi-commodity reports | [923c00eff14c](https://github.com/hledgerorg/hledger/blob/923c00eff14c32d76a43a1591c09cb27b350a3b0/hledger-lib/Hledger/Data/Balancing.hs) | GPL-3.0-or-later (hledger-lib package manifest) | Use as an independent verification engine |
| V05 | Ledger: Multi-commodity balance arithmetic and journal rejection | [81c26c7b97cb](https://github.com/ledger/ledger/blob/81c26c7b97cb511a5d274dd4017a289ef820877b/src/balance.cc) | BSD-3-Clause text in LICENSE.md | Use as an independent verification engine |
| V06 | GnuCash: Accounting rational arithmetic | [6301106e3ab7](https://github.com/Gnucash/gnucash/blob/6301106e3ab787122df64b5b96a0207923d297b0/libgnucash/engine/gnc-numeric.cpp) | Inspected gnc-numeric.cpp GPL-2.0-or-later; repository has mixed GPL-2/GPL-3-compatible terms | Use as an architectural reference |
| V07 | ERPNext: General-ledger posting and immutable reversal rules | [61f87877f0a8](https://github.com/frappe/erpnext/blob/61f87877f0a8e00c6e617f47fb0b25d0019383ab/erpnext/accounts/general_ledger.py) | GPL-3.0 | Use as an architectural reference |
| V08 | Actual Budget: OFX/SGML cash-transaction parser | [3e8a81217ed4](https://github.com/actualbudget/actual/blob/3e8a81217ed4d6330a247bc6bd13bd09e225682f/packages/loot-core/src/server/transactions/import/ofx2json.ts) | MIT root license; loot-core package declares ISC—component attribution unresolved | Defer |
| V09 | Portfolio Performance: Dated IRR and NPV calculation | [646e94023f0d](https://github.com/portfolio-performance/portfolio/blob/646e94023f0d29e02e4dea86044261771bd03214/name.abuchen.portfolio/src/name/abuchen/portfolio/math/IRR.java) | EPL-1.0 | Use as an independent verification engine |
| V10 | QuantStats: Return statistics and drawdown diagnostics | [d1a214fb906e](https://github.com/ranaroussi/quantstats/blob/d1a214fb906e76f974f45cdccf923b601c67a756/quantstats/stats.py) | Apache-2.0 | Use as an independent verification engine |
| V11 | Alphalens Reloaded: Factor efficacy, turnover and group-neutral returns | [a751d04527ca](https://github.com/stefan-jansen/alphalens-reloaded/blob/a751d04527ca62f9f11e181652725496bf1cefbe/src/alphalens/performance.py) | Apache-2.0 | Integrate through an external worker |
| V12 | DuckDB.NET: ADO.NET query engine and exact decimal interchange | [967e93b6e757](https://github.com/Giorgi/DuckDB.NET/blob/967e93b6e7573d5283bc38e3898fd08a04dc5e10/DuckDB.NET.Data/DuckDBConnection.cs) | MIT for provider and DuckDB notices inspected separately | Integrate as a library |
| V13 | Apache Arrow: Columnar financial data schema and decimal format | [76a9290ff3e6](https://github.com/apache/arrow/blob/76a9290ff3e602f9ce361ba6696f919a0b03583a/format/Schema.fbs) | Apache-2.0 | Integrate as a library |
| V14 | QuestDB: Timestamp-keyed ASOF join engine | [e396196bb7b5](https://github.com/questdb/questdb/blob/e396196bb7b5043b9e2c820ddd993dbf78d37aa9/core/src/main/java/io/questdb/griffin/engine/join/AsOfJoinRecordCursorFactory.java) | Apache-2.0 core; inspect commercial components separately | Defer |
| V15 | Microsoft Qlib: Separate learning/inference data handlers | [8a1650373148](https://github.com/microsoft/qlib/blob/8a165037314818e6d6b93dc165841e5582063a74/qlib/data/dataset/handler.py) | MIT | Integrate through an external worker |
| V16 | ML.NET: Native deterministic model context and time-series estimators | [23a589d6c1da](https://github.com/dotnet/machinelearning/blob/23a589d6c1da47674ab398c74198c150ee5c6f7e/src/Microsoft.ML.Data/MLContext.cs) | MIT | Integrate as a library |
| V17 | Optuna: Adaptive parameter trials and trial-state handling | [9fa7c90e4310](https://github.com/optuna/optuna/blob/9fa7c90e431008144a828c90b4e09c5a347df06e/optuna/study/_optimize.py) | MIT | Integrate through an external worker |
| V18 | MLflow: Experiment, run and artifact tracking client | [7b7069e4b6f0](https://github.com/mlflow/mlflow/blob/7b7069e4b6f03b9865943b8ae9b0140a1611dcde/mlflow/tracking/client.py) | Apache-2.0 | Defer |
| V19 | HftBacktest: Queue-position and partial-fill models | [5f3ec40b2afb](https://github.com/nkaz001/hftbacktest/blob/5f3ec40b2afb764e0fea112f941ed85523ef4e88/hftbacktest/src/backtest/models/queue.rs) | MIT | Integrate through an external worker |
| V20 | FsCheck: State-machine generation, shrinking and deterministic replay | [1ef52cfc65d5](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/StateMachine.fs) | BSD-3-Clause | Integrate as a library |
| V21 | Microsoft Coyote: Controlled concurrency exploration and evidence verdicts | [7ce5e1d8674a](https://github.com/microsoft/coyote/blob/7ce5e1d8674ab0fef49380e03181217723dbb72e/Source/Test/SystematicTesting/TestingEngine.cs) | MIT | Defer |
| V22 | QuantConnect LEAN: Broker fee schedules and convention fixtures | [aac96bde548e](https://github.com/QuantConnect/Lean/blob/aac96bde548e0a0701dea1303ba5de56ec43834b/Common/Orders/Fees/InteractiveBrokersFeeModel.cs) | Apache-2.0 | Selectively incorporate source |
| V23 | NautilusTrader: Versioned fill model and matching-engine worker | [d3d3b6b49f90](https://github.com/nautechsystems/nautilus_trader/blob/d3d3b6b49f906c0a7d9033d8e80452521c71a975/crates/execution/src/models/fill.rs) | LGPL-3.0-only at current development commit; pinned 1.231.0 source is LGPL-3.0-or-later | Integrate through an external worker |
| V24 | Hypothesis: Python rule-based stateful tests | [d149a5f2f5d9](https://github.com/HypothesisWorks/hypothesis/blob/d149a5f2f5d9f1d6a2d49c49fba56a585d47f83a/hypothesis/src/hypothesis/stateful.py) | MPL-2.0 at inspected current source | Integrate as a library |
| V25 | Apache Arrow .NET: Decimal128 arrays and IPC streaming | [16b2f81da5a1](https://github.com/apache/arrow-dotnet/blob/16b2f81da5a1e03bcf495863cc1f64218f5d452a/src/Apache.Arrow/Arrays/Decimal128Array.cs) | Apache-2.0 | Integrate as a library |

## Opportunity ranking within this workstream

Scores use the requested nine dimensions and weights, with 1–5 subjective ratings. They are
decision aids; prerequisites, coherence and current PR overlap still control batch selection.

| ID | Opportunity | Weighted score | Estimated effort |
| --- | --- | ---: | --- |
| VOP08 | Expose governed portfolio and accounting snapshots to the existing SQL workbench | 89/100 | 2–4 engineer-weeks (judgment) |
| VOP01 | Shrink mixed ledger operation histories to reproducible financial counterexamples | 85/100 | 3–7 engineer-days (judgment) |
| VOP13 | Use adaptive search inside existing walk-forward evaluation with finite objective guards | 85/100 | 2–4 engineer-weeks (judgment) |
| VOP09 | Certify cross-language Arrow financial interchange | 84/100 | 1–2 engineer-weeks (judgment) |
| VOP19 | Generate cross-currency worlds with external-oracle disagreement classification | 82/100 | 2–4 engineer-weeks (judgment) |
| VOP17 | Shrink Python worker contract failures with Hypothesis | 80/100 | 3–7 engineer-days (judgment) |
| VOP05 | Explain risk-adjusted performance differences by declared conventions | 78/100 | 1–2 engineer-weeks (judgment) |
| VOP15 | Extend execution research to queue-sensitive order-book scenarios | 78/100 | 4–6 engineer-weeks (judgment) |
| VOP02 | Extend the existing Ledger USD comparator to multi-commodity evidence | 78/100 | 1–2 engineer-weeks extending the existing comparator (judgment) |
| VOP07 | Add point-in-time factor efficacy reports using Alphalens | 77/100 | 2–4 engineer-weeks (judgment) |
| VOP18 | Show component version, availability and semantic limits in existing capability discovery | 77/100 | 1–2 engineer-weeks per concrete capability batch (judgment) |
| VOP04 | Expose strict journal-export completeness and tolerance conformance | 75/100 | 2–4 engineer-weeks plus copyleft review where selected (judgment) |
| VOP11 | Acquire Qlib feature transforms without introducing a second research authority | 75/100 | 3–5 engineer-weeks (judgment) |
| VOP12 | Add an optional native anomaly-observation model for provider data quality | 74/100 | 2–4 engineer-weeks (judgment) |
| VOP16 | Explore bounded financial state races with replayable Coyote schedules | 72/100 | 2–4 engineer-weeks (judgment) |
| VOP20 | Admit structured OFX cash data with explicit unsupported-section coverage | 70/100 | 2–3 engineer-weeks plus attribution resolution (judgment) |
| VOP03 | Compare pending, committed and voided transfers with TigerBeetle | 69/100 | 2–4 engineer-weeks (judgment) |
| VOP06 | Verify dated investor returns with an independent IRR engine | 69/100 | 1–2 engineer-weeks plus EPL review (judgment) |
| VOP14 | Export retained research evidence to MLflow without transferring authority | 58/100 | 2–3 engineer-weeks (judgment) |
| VOP10 | Measure whether QuestDB adds value beyond embedded DuckDB | 52/100 | 1–2 engineer-weeks for evidence, not service integration (judgment) |

## Validation and independent review requirements

This workstream verified source existence, exact commit/blob identities, selected license text,
package/dependency declarations where present, source/test behavior and current Meridian seams.
The independent formula example above was calculated with Python's standard math operations.
No upstream suite, external financial worker runtime, performance benchmark or end-to-end UI test
was executed in this research workstream. The supplementary implementation review below did
execute the selected Meridian model/verifier through an isolated synthetic backend.

Before adopting a proposal: pin the actual distribution, resolve its dependency/license closure,
run meaningful synthetic positive and deliberate-negative fixtures, verify optional-unavailable
behavior and retain the complete input/version/assumption/result evidence. Relevant financial
changes remain Level 2 or higher. AI review is not independent human approval.

## Supplementary review of the selected expected-shortfall batch

After the independent discovery passes, a separate review of the root agent's selected
[expected-shortfall adapter](../../../src/Meridian.Optimization/Portfolio/ExpectedShortfallPortfolio.cs)
covered formulation signs, normalization, fractional probability at the tail cutoff, tied losses,
lower-quantile versus cutoff conventions, frozen inputs, cancellation/rejection outcomes,
financial authority and decimal/currency verification. This review made no production or test
code edits. The implementation agent addressed the resulting findings.

Two related numerical defects were identified before final acceptance. Both involved loss of
financially material information before multiplication by a large notional, despite all supplied
decimal inputs being representable. Independent rational arithmetic establishes the expectations:

| Synthetic case | Independent expected amount | Review finding and corrected behavior |
| --- | ---: | --- |
| Weight `0.25`, return `-1e-28`, notional `1e28`, one scenario | USD 0.25 loss | `weight × return` rounds to zero as decimal. An independent value-space calculation now detects the discrepancy and returns `VerificationFailed` with no plan. |
| Fixed holding, equal probabilities, returns `-1e-28` and `+3e-28`, notional `1e28` | USD 1 expected gain | Multiplying probability by the unscaled return previously rounded the mean up to USD 2, falsely satisfying a USD 2 minimum. Mean construction now operates in normalized units; the false floor is rejected. A USD 1 floor remains usable and reports the USD 1 equivalent. |
| Weight `0.25`, `+1e-28` gain in a 1%-probability scenario, remaining scenario flat, notional `1e28` | USD 0.25 in that scenario; USD 0.0025 mean | Tail and aggregate mean checks alone could miss the individual scenario error. Per-scenario fraction/value comparison now rejects it even though aggregate mean error is below a cent. |

The review executed these cases against the compiled Meridian public API with independently
specified primal and KKT vectors. This isolates the adapter and verifier from native-solver
behavior; it is not evidence of an independently executed HiGHS run. The first and third cases
were rejected after the changes; the impossible mean floor was rejected by the corrected model's
constraint verification, while the representable USD 1 mean/floor case was accepted. The second
case was also reproduced before correction as a usable but incorrect USD 2 expectation.
Retained native regression cases are in
[ExpectedShortfallPrecisionTests](../../../tests/Meridian.Optimization.Tests/ExpectedShortfallPrecisionTests.cs)
and [ExpectedShortfallFailureTests](../../../tests/Meridian.Optimization.Tests/ExpectedShortfallFailureTests.cs);
their executed suite outcomes belong to the consolidated validation record.

The resulting monetary budget is a feasibility and representation-comparison budget. It does not
guarantee that a numerical optimum is within one cent of the exact global mathematical optimum,
nor establish arbitrary-precision arithmetic. Numerical KKT/solver tolerances remain a separate
qualification. Input return basis, horizon, probability and source availability are caller
declarations; no dividend, fee, FX or point-in-time normalization is inferred. Independent human
review of financial conventions and the complete validation evidence remains necessary.

### Numerical KKT review and final independent checks

Review of the larger native-workload failure also identified an inherited mixed-scale weakness
in the zero-gradient rounding allowance. A simple independent counterexample uses a carry variable
equal to a unit-cost decision variable, plus an unrelated `1e20` cost. Cancelling equality duals
`[1e20, -1e20, -1]` leave a unit stationarity error on the carry coordinate. The global objective
and dual objective both round to `1e20`, hiding the unit improvement. Before hardening, the shared
engine accepted this candidate as numerically optimal. This was reproduced through the public
engine with synthetic primal/dual vectors; it is not a claim about HiGHS producing those vectors.

The implementation now caps the allowance using the connected decision component's original
linear cost scale and the local dual-term magnitude. Exactly fixed coordinates cannot join
otherwise independent cost blocks. The count includes actual nonzero contributions, so padding
with zero rows cannot enlarge it. Existing primal, objective, complementarity and gap checks
remain applicable. An eight-epsilon allowance per contributing term is a documented numerical
policy for inherited native elimination roundoff; it is not an exact bound on every upstream
solve or a guarantee against arbitrary ill-conditioning. Standard summation-error bounds motivate
operation-count awareness but do not certify the solver's prior elimination error; see
[Higham's summation analysis](https://nhigham.com/wp-content/uploads/2023/10/high93s.pdf) and
[Higham and Mary's discussion of rounding-error bounds](https://epubs.siam.org/doi/10.1137/18M1226312).

The final independent scratch run against the rebuilt production assembly returned these outcomes:

| Independent fixture | Observed result |
| --- | --- |
| Fractional holding loses a material USD 0.25 during return conversion | `VerificationFailed`; no plan |
| Exact USD 1 mean offered against a USD 2 floor by a synthetic candidate backend | `VerificationFailed`; corrected model constraint rejects candidate |
| Same representable USD 1 mean against a USD 1 floor | `Optimal`; usable plan; implied expected amount exactly USD 1 |
| Rare off-tail gain loses USD 0.25 in an individual scenario | `VerificationFailed`; per-scenario comparison rejects candidate |
| Unit-suboptimal candidate with an unrelated fixed `1e20` cost | `VerificationFailed`; carry stationarity error rejected |
| Same candidate with an unrelated free-variable `1e20` cost | `VerificationFailed`; carry stationarity error rejected |
| Shared fixed column attempting to connect otherwise independent cost blocks | `VerificationFailed`; carry stationarity error rejected |

These seven independent fixtures completed successfully as review checks. Equivalent durable
production regression ownership is in the expected-shortfall test classes above and
[ContinuousOptimalityTests](../../../tests/Meridian.Optimization.Tests/ContinuousOptimalityTests.cs).
No remaining defect was identified within this reviewed scope after the corrections. This
statement does not replace the consolidated full-suite/native benchmark evidence, independent
human Level 2 review, or operator acceptance.
