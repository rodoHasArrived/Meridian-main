# Open-source financial technology acquisition — 2026-12-11

**Status:** implemented batch; draft review required

**Placement:** supporting, dated assessment

**Owner:** core-team

**Reviewed:** 2026-12-11, America/Phoenix

**Risk:** Level 2 — financially consequential analytical interchange

## Executive decision

Acquire narrow capabilities through Meridian's existing owners. The refreshed source already
contains QLNet bond corroboration, HiGHS optimization, Math.NET numerical admission, QuickFIX/n
drop copy, DuckDB analytical SQL, FsCheck properties, LEAN source ports and Nautilus worker
interoperability. Introducing these foundations again would not accelerate development.

The selected batch makes **existing Apache Arrow exports retain exact financial numbers**.
At the reviewed baseline, JSON numeric tokens passed through `GetDouble()` and Arrow decimal
values were mapped to `DoubleType`. The regression reproduced that behavior. This implementation
uses the already installed Apache.Arrow **23.0.0** integer and decimal arrays and IPC writer,
reuses Meridian's exact decimal admission, and validates the C# producer with an independent
PyArrow reader. It adds no package, worker, service, database, financial posting or provider
connection. [Baseline exporter](https://github.com/rodoHasArrived/Meridian-main/blob/2daa2fe7e26b3a8234865be83b4f4c0c3d6757ab/src/Meridian.Storage/Export/AnalysisExportService.Formats.Arrow.cs)
· [baseline parser](https://github.com/rodoHasArrived/Meridian-main/blob/2daa2fe7e26b3a8234865be83b4f4c0c3d6757ab/src/Meridian.Storage/Export/AnalysisExportService.IO.cs).

This assessment contains **75 component records across 65 upstream locations**, **56 ranked
opportunities**, independently investigated passes A–Q, and consolidated application, supply-chain
and cross-domain passes R–T. **PO01** is the sole selected implementation batch; part of PO02/P23
is delivered as its independent consumer validation. An adoption
recommendation for another component is a scoped future decision, not evidence of implementation.
Exact source inspection is distinguished from upstream test execution and distribution approval.

### Deliverables

| Deliverable | Contents |
| --- | --- |
| [Acquisition register](acquisition-register.md) / [JSON](candidates.json) | All 20 requested fields for 75 components, exact source/version/license references, maintenance snapshots, limitations and recommendations. |
| [Opportunity portfolio](opportunity-portfolio.md) / [JSON](opportunities.json) | 56 opportunities, nine weighted dimensions, competing simpler alternatives, coherent batches and 12 program dispositions. |
| [Validation](validation.md) | Executed, failed-and-resolved, unexecuted and infrastructure-dependent checks; performance costs; review boundaries. |
| [Evidence](evidence/README.md) | Compact retained measurements, native consumer conformance, test summaries, dependency evidence and agent-review receipts. |
| [Reproducible native/consumer probe](../../../benchmarks/Meridian.ArrowExport.Probe/README.md) | Real C# exports, generated Python loader, deliberately corrupted amount and local resource measurements. |
| [Component record](../../reference/third-party-components.md#apache-arrow-exact-financial-interchange) | Exact release, actual reused implementations, notices, dependency graph, distribution and upgrade procedure. |

The [December 10 assessment](../open-source-acquisition-2026-12-10/README.md) remains historical
evidence. This refresh does not rewrite its findings or claim its Math.NET work as newly delivered.
Roadmap registries and current source remain authoritative over either dated assessment.

## Repository baseline and scope

| Item | Reviewed evidence |
| --- | --- |
| Repository | `rodoHasArrived/Meridian-main` |
| Refreshed `origin/main` | `2daa2fe7e26b3a8234865be83b4f4c0c3d6757ab` |
| Publication base after rebase | `d31f5c51c64be7b9850f303509a9d47ba3ec85f8` (#4158); original research pins remain above. |
| Implementation branch | `codex/oss-exact-arrow-interchange` |
| Isolation | Separate clean checkout; existing workspace and unrelated branches preserved. |
| Runtime | `.NET 10`; selected projects target `net10.0`. Native proof used SDK 10.0.100 on Linux x64. |
| Supported operating envelope | Windows 11 x64 is the product acceptance target. Linux compilation is not installed Windows/WPF acceptance; see [ADR-019](../../adr/019-production-support-matrix-and-deployment-posture.md). |
| Ownership | Storage primitives own format IO; linked `Meridian.Storage.Accounting` owns ledger-backed export projections. ProviderSdk, instrument, optimization and financial authorities retain their current boundaries. |
| Guidance reviewed | Root `AGENTS.md`, solo-development workflow, implementation assurance and test-writer skills, source ownership/nearest READMEs, modular-monolith ADR, platform support, product/MDIF and roadmap state. |

Current issues and active PR file lists were inspected before selecting the batch. Relevant
open work included return measurement #2645, schedule validation #3126, tax lots #2641,
performance #2738, supply chain #2661, provider admission #2657 and backtesting #2732.
These are planning signals; the code and tests below establish capability status.

The retained [overlap snapshot](evidence/pr-overlap.json) covers 23 open PRs and exact heads.
No inspected PR changed the selected `AnalysisExportService` production files. Shared-document
and nearby-domain overlaps still require attention:

| PR | Inspected head | Relationship |
| --- | --- | --- |
| [#4158](https://github.com/rodoHasArrived/Meridian-main/pull/4158) | `ca039647fbddc0aa7a4b4cfef3489d812633d3ea` | Storage README and audit/catalog work; reconcile the shared README if merged first. |
| [#4144](https://github.com/rodoHasArrived/Meridian-main/pull/4144) | See retained snapshot | Ledger approval code in the linked accounting area; no Arrow implementation overlap. |
| [#4107](https://github.com/rodoHasArrived/Meridian-main/pull/4107) | See retained snapshot | EDGAR acquisition; avoid duplicating it in a new provider batch. |
| [#4106](https://github.com/rodoHasArrived/Meridian-main/pull/4106) | See retained snapshot | FRED/discovery work; preserve existing vintage and availability contracts. |
| [#4108](https://github.com/rodoHasArrived/Meridian-main/pull/4108) | See retained snapshot | Third-party component documentation is shared; merge records without losing either provenance chain. |

Publication refresh: #4158 merged as `d31f5c51c64be7b9850f303509a9d47ba3ec85f8` while this work was in progress. The branch was rebased onto it; both handwritten README updates were retained and only the combined, reviewed SRC-STORAGE fingerprint was refreshed. The [publication overlap record](evidence/pr-overlap-publication.json) inspects all file lists for 22 currently open PRs and confirms no direct export/test/probe overlap. Open #4106 still shares the engineering index and #4108 the third-party record.

The rebase exposed one existing-main gate failure: #4158 extracted schedule interfaces into
`security-master-schedule.ts` without directly exporting the new leaf through the dashboard type
barrel. This PR adds the missing type-only export, preserves the existing compatibility re-export,
and documents the narrow integration repair. The unchanged validator confirms one declaration
per type and no duplicate bindings; no financial/UI runtime behavior is added by that repair.

The original baseline already includes #4146, #4141, #4150, #4131, #4132 and #4157. A PR description
or earlier roadmap entry was not treated as proof that any other change had landed.

## Existing capabilities and material gaps

| Area | Implemented evidence at baseline | Acquisition implication |
| --- | --- | --- |
| Instruments and Security Master | `QlNetBondPricingCheck`, `QlNetBondScheduleCheck`, governed calendars, curves and economic versions | Extend comparability to adjusted schedules/payment lags; retain unsupported outcomes and authoritative terms. |
| Contract lifecycle and lending | `ContractualCashFlowEngine` with exercise/prepayment paths, retained run comparison; direct-lending accrual parity tests | Independent schedules and fixture corpora are more useful than another authoritative contract engine. |
| Optimization | `HighsOptimizationBackend`, `SolutionVerifier`, `QuadraticMatrixAnalyzer`, `CashFlowMatchingOptimizer` | Add financial templates and dual evidence. Current primal feasibility is not an independent global-optimality certificate. |
| Providers | Typed FRED vintage observations, EDGAR records/orchestration, OpenFIGI, rate-limit and SDK contracts | Add structured XBRL and selected SDMX/H.15 coverage; do not replace stronger admission with a broad wrapper. |
| Connectivity | `Meridian.Connectivity.Fix` observed-only drop copy, current IB gateway and brokerage materialization | Acquire transport/recovery components or one concrete venue behind existing lifecycle owners. |
| Accounting/reconciliation | Native and F# journal validation, text-journal parsing, ledger exports, authoritative posting/replay | Calibrate independent verifiers on synthetic discrepancies; external systems never become ledger authority. |
| Performance | `BacktestMetricsEngine`, `XirrCalculator`, `ReturnMeasurement.fs` | Compare cash-flow timing and conventions before exposing additional external metrics. |
| Analytics storage | Read-only `DuckDbQueryService`, retained exports, Apache Arrow 23.0.0 | Exact typed transport is a demonstrated gap; a second financial database is not justified. |
| Research/execution | Strategy workflows, LEAN ports, pinned Nautilus worker, seeded synthetic scenarios | Extend current interoperability; require point-in-time data and observed/modelled distinction. |
| Application | Shared export endpoints, WPF analysis export view model, browser reporting export runner | Existing surfaces can discover and run the selected profile; no competing UI is needed. |

Paths and exact upstream source supporting each row are linked in the acquisition register and
opportunity records. “Existing” means source inspected at the baseline, not that every deployment
has configured or accepted the feature.

## Independent investigative passes

Three investigations examined instrument/optimization, provider/connectivity, and
verification/infrastructure source separately before consolidation. They did not implement
competing production branches. Findings below keep their domain distinctions; R–T combine them
with direct inspection of Meridian application and release boundaries.

### A — Institutional instrument analytics

QLNet is already a native, opt-in corroborating engine. The highest-value extension is a governed
calendar adapter for adjusted accrual/payment dates and payment lags, followed by retained
curve calibration/repricing evidence. Callable trees, CDS and derivatives expand capability but
need explicit models and retained market inputs. QuantLib, Strata, FinancePy and finmath offer
distinct conventions; their binary floating-point results require monetary residual tolerances.
Analytical values must not replace authoritative accounting valuation. Components A04–A12;
opportunities OA03–OA06, OA15–OA16. [Schedule checker](../../../src/Meridian.Instruments/FixedIncome/Verification/QlNetBondScheduleCheck.cs).

### B — Contract lifecycle

The existing contract engine already generates deterministic, hashed schedules and scenarios.
ACTUS dictionary/test concepts can strengthen a conformance corpus, but an Apache-licensed
service facade does not license its separately restricted core. The PAM test corpus has its own
CC-BY-SA terms. Preserve projected obligations, observed events and authorized postings as three
different states. Components A13, A14, A30; OA08, OA20, OA22.
[Contract engine](../../../src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.cs).

### C — Financial optimization

HiGHS and Math.NET already supply solver and matrix machinery. Reuse native row/column duals to
test continuous LP/QP optimality against original coefficients; retain unsupported certificate
status for mixed-integer cases. Tax-lot, duration, liquidity and collateral templates can share
the existing owner. OR-Tools CP-SAT adds a different Boolean/integer assignment capability.
CVXPY/Riskfolio/skfolio add formulations at the cost of Python and solver dependency graphs.
PyPortfolioOpt's covariance repair must never silently alter submitted economics. Components
A16–A24; OA09–OA12, OA18 and OA21. [Verifier](../../../src/Meridian.Optimization/SolutionVerifier.cs).

### D — Data acquisition

Current Meridian FRED retains vintages, decimal values, missing observations and source evidence.
The inspected OpenBB FRED transform removes vintage fields, drops missing values and uses floats;
it is unsuitable as an unchanged replacement. A narrow H.15 CSV component, structured
EdgarTools XBRL extraction checked by Arelle, or one dimension-preserving SDMX dataset gives
actual new coverage. SEC transport alone would duplicate current code and active work. Provider
licenses do not convey dataset access or redistribution rights. Components P01–P08;
PO04–PO09. [FRED admission](../../../src/Meridian.Infrastructure/Adapters/Fred/FredHistoricalDataProvider.EconomicObservations.cs).

### E — Institutional connectivity

QuickFIX/n is already integrated for read-only drop copy. Its upstream TLS transport and resend
machinery can extend the current lifecycle without adding order authority. For crypto, choose a
specific native exchange adapter or restricted CCXT worker and preserve spot/margin/derivative
account identity. CryptoExchange.Net is transport infrastructure, not a completed venue connector.
Hummingbot throttling and ib_async lifecycle behavior are useful conformance references. Current
StockSharp licensing blocks incorporation in this initiative. Components P13–P20; PO12–PO17.
[FIX boundary](../../../src/Meridian.Connectivity.Fix/README.md).

### F — Risk and exposure

ORE supplies substantial exposure/XVA machinery but brings a large trade, curve and scenario
runtime. Defer it until typed positions and market scenarios are ready. Start with Riskfolio tail
metric definition conformance, FinancePy key-rate assumptions, and Strata CDS leg comparisons.
Require recovery, survival, curve and scenario identities before comparing results. Components
A09–A11, A17; OA13, OA15, OA16. [Tail-risk and model evidence](acquisition-register.md).

### G — Accounting verification

Ledger CLI is a narrow permissive synthetic oracle if ordinary and virtual posting semantics are
strictly admitted. Beancount tolerances/inference, hledger distribution terms and Formance's
runtime graph need separate review. GnuCash scrubbing and ERPNext balancing allowances are
negative-test inspiration, not suitable automatic correction of Meridian financial records.
An oracle must detect deliberately wrong currency, amount, duplicates and transaction state.
Components V-01–V-08; batches B08/B14. [Native validation](../../../src/Meridian.FSharp.Ledger/JournalValidation.fs).

### H — Financing and account management

Fineract's progressive loan generator offers an independent schedule implementation without
adopting its account/ledger authority. It still depends on substantial Fineract modules; inspect
the packaged dependency graph and map MathContext, day-count, partial repayment and restructuring
semantics before an optional worker. Existing Meridian principal relief and accounting remain
explicit events. Components A25/A14; OA07/OA22.
[Financing source comparison](acquisition-register.md).

### I — Performance and attribution

Current native return engines remain the owner. QuantStats' default 252-period annualization
differs from inspected Meridian 365-period risk metrics; that is a definition to expose, not
automatic proof of a calculation defect. Portfolio Performance provides dated/currency-aware
flow vectors for boundary-flow comparisons. Build a fixed synthetic corpus before adding Java
or Python execution. Components V-06, V-10, V-11, V-21; batch B09.
[Return measurement](../../../src/Meridian.FSharp.Ledger/ReturnMeasurement.fs).

### J — Local analytics

DuckDB.NET and guarded SQL already exist. The upstream CLR decimal reader can narrow high-scale
values; Meridian's raw scaled-integer path is the correct comparison boundary. The selected Arrow
batch makes typed interchange usable without creating another database. Governed cross-domain
views are the next analytical increment. QuestDB currently adds more operational scope than
demonstrated need. Components V-12, V-13, V-24, P23/P24; B01/B13.
[Query service](../../../src/Meridian.Storage/Query/DuckDbQueryService.cs).

### K — Automated research

Optuna ask/tell can supply adaptive search while Meridian executes and retains trials. Qlib,
Alphalens, skfolio and MLflow are useful after feature availability, train/test boundaries and
experiment identity are explicit. Model deserialization and external run servers add security and
authority concerns. ML.NET SSA uses Single-valued data and native dependencies; its forecasts are
analytical outputs, not monetary records. Components V-11, V-14–V-17; batch B10.
[Research opportunities](opportunity-portfolio.md).

### L — Microstructure and execution research

LEAN selective fee/fill ports and Nautilus interoperability already exist; preserve their reviewed
pins. Current Nautilus development source has moved core backtesting into Rust, which does not
authorize upgrading Meridian's worker. HftBacktest queue models need retained L2/L3 events and
latency assumptions; bars cannot prove historical queue position. Future conformance should
compare supported fills with explicit unknown/modelled fields. Components V-18, V-21, V-22;
batch B12. [External-engine records](acquisition-register.md).

### M — Calendars and reference data

Exchange Calendars and Pandas Market Calendars can produce dated discrepancy reports for early
closes, interruptions and exceptional sessions. They must not overwrite governed settlement
calendars. The implementations share ancestry/dependencies, so agreement is partly correlated.
Retain individual file notices when selecting fixtures. OpenFIGI examples supplement existing
mapping; TA-Lib can check indicator conventions. Components P08–P12; PO10/PO11.
[Calendar and identifier evidence](acquisition-register.md).

### N — Synthetic financial worlds

Existing scenario generators and financial properties are the foundation. FsCheck command
generation/shrinking can acquire a mature minimal-failure search mechanism while an independently
authored account/currency model establishes expected truth. TigerBeetle's fault taxonomy is
architectural inspiration unless code is actually incorporated. Keep explicit seeds, synthetic
flags and failure controls; do not create another universal simulation framework. V-01, V-19,
V-23; batch B11. [Synthetic opportunities](opportunity-portfolio.md).

### O — Precision and computational safety

Existing Math.NET EVD admission already preserves original coefficients and reports tolerances.
Brent/root acquisition requires explicit brackets and cash residuals; it does not resolve
multiple-IRR economics. For this batch, CLR decimal admission and Arrow scaled integers avoid a
binary floating-point conversion entirely. This is numeric value preservation, not preservation
of original JSON spelling, arbitrary-precision decimal arithmetic or every downstream operation.
Components A01–A03, A22, P24, V-24. [Exact schema implementation](../../../src/Meridian.Storage/Export/AnalysisExportService.ArrowSchema.cs).

### P — Reliability and automated verification

FsCheck is already a dependency. Its state-machine operation shrinking is a distinct increment
beyond existing example/property suites. Coyote could explore a bounded asynchronous coordinator,
but uncontrolled I/O cannot be assumed part of its deterministic schedule. First prove sequential
financial invariants and known failing histories, then add concurrency/fault models. Components
V-19, V-20, V-23; batch B11. [Reliability portfolio](opportunity-portfolio.md).

### Q — Standardized interchange

Exact Arrow IPC is selected because a real existing workflow loses values today. LibOFX and
FinTS offer scoped parser/account interoperability but require concrete institution need, encoding,
TAN/credential and license review. Existing structured OFX/text-journal paths should not be
duplicated. Round-trip checks must retain currency, quantity, units, nulls and source identity;
format validity alone cannot establish accounting correctness. P21–P24, V-05, V-24.
[Native/consumer conformance](evidence/interop-validation.json).

### R — Application integration

The existing Arrow profile is discoverable through `ExportEndpoints`, the WPF
`AnalysisExportViewModel`, and the browser reporting export runner. Its description and generated
dictionary explain exact numeric support. The supplied loader exposes the actual schema and
component metadata and gives explicit legacy/version/type errors. No new frontend or generic
engine registry is justified by this one batch. Browser preview remains a JSON/UI preview; the
typed file and independent consumer are the precision acceptance boundary.
[Endpoints](../../../src/Meridian.Ui.Shared/Endpoints/ExportEndpoints.cs) ·
[WPF](../../../src/Meridian.Wpf/ViewModels/AnalysisExportViewModel.cs) ·
[browser](../../../src/Meridian.Ui/dashboard/src/screens/reporting-screen.exports-runner.tsx).

### S — Licensing, security and supply chain

The incorporated Arrow binary and Scalars dependency are Apache-2.0 at exact version 23.0.0.
ASF and embedded FlatBuffers notices are retained and copied to build outputs. Package repository
signatures were verified; source-to-binary reproducible builds were not performed. The scoped
dependency audit and its limits are recorded in validation.

Candidate licensing is component/version specific. OpenBB/OpenBQ's inspected Apache source must
not be used to relicense older AGPL distributions. StockSharp's inspected proprietary terms and
Rateslib's source-available terms prevent unapproved incorporation. ACTUS service/core/corpus
licenses differ. Process isolation does not remove license obligations. No deferred candidate is
claimed to have passed a complete dependency or security audit. [Source transitions and exact
license links](candidates.json) · [retained Arrow notice](../../../src/Meridian.Storage/THIRD-PARTY-NOTICES.Arrow.txt).

### T — Cross-domain acquisition opportunities

The source findings support four coherent combinations: exact Arrow plus raw DuckDB coefficients
and synthetic corruption cases for transport conformance; governed calendar discrepancies plus
QLNet schedule comparison for assumption drift; FRED/XBRL admission plus deliberate vintage/unit
corruption for provider conformance; and FsCheck histories plus an external journal oracle for
replay/conservation verification. These are proposed workflows built from specific inspected
components. Only the Arrow transport and its corruption control are delivered here. See batches
B01, B02, B06, B08 and B11 in the [portfolio](opportunity-portfolio.md).

## Prioritization and strategic programs

Each opportunity has scores from 1 to 5. Weighted score is
`sum(weight_percent * dimension_score / 5)`, out of 100. Weights are the requested development
acceleration 20, operator value 20, correctness 15, expansion 10, architectural fit 10,
maintainability 10, licensing/dependency simplicity 5, readiness 5 and efficiency 5.
These are judgment-based priorities, not measured ROI or delivery commitments.

| Rank | Opportunity | Score | Immediate reason / simpler alternative |
| --- | --- | ---: | --- |
| 1 | PO01 — exact Arrow financial interchange | 95 | Demonstrated loss in an existing workflow; invariant text is simpler but lacks typed analytics. |
| 2 | OA03 — governed QLNet schedules/payment lags | 94 | Extends installed verification; retain unsupported status and hand fixtures otherwise. |
| 3 | OA21 — HiGHS continuous-model optimality evidence | 94 | Reuses available duals; retain truthful feasibility-only evidence otherwise. |
| 4 | OA09 — constrained tax-lot allocation | 92 | Reuses integer search; a constrained greedy selector is simpler but covers fewer objectives. |
| 5 | PO12 — native TLS for current FIX drop copy | 92 | Reuses transport and current session owner; continue an external TLS tunnel otherwise. |
| 6 | PO10 — versioned calendar discrepancy report | 91 | Broadens historical sessions; selected hand-maintained fixtures are simpler. |
| 7 | VOP-11 — governed DuckDB financial views | 88 | Extends an existing query engine; continue separate retained exports otherwise. |
| 8 | PO13 — FIX resend/recovery conformance | 87 | Reuses session implementation; a few hand-written recovery cases provide narrower assurance. |
| 9 | VOP-03 — FsCheck posting/replay histories | 87 | Acquires shrinking rather than building a generator framework; deterministic example sequences are simpler. |

All 56 entries link to component prerequisites and avoided-work estimates and include their own
acceptance criteria, effort estimate and simpler alternative. Estimates describe engineering
work likely avoided by acquiring existing algorithms/protocol handling; they are not elapsed time
measured in this task. No recommendation to use an architectural reference is counted as actual
source reuse.

The 12 requested programs remain useful planning groups, with these dispositions:

| Program | Decision and sequence |
| --- | --- |
| 1. Instrument analytics | Extend QLNet schedule conformance; then retained curves/callable analytical models. |
| 2. Contract lifecycle | Preserve existing authority; acquire independent loan/contract fixtures after license review. |
| 3. Optimization | Extend HiGHS templates and verifiable evidence before introducing another general solver. |
| 4. Data providers | Prefer structured XBRL, one SDMX dataset or narrow H.15; coordinate active FRED/EDGAR work. |
| 5. Connectivity | Extend FIX TLS/recovery; choose one concrete new venue instead of a second framework. |
| 6. Risk/exposure | Financial-definition conformance first; ORE waits for model/input readiness. |
| 7. Independent verification | Calibrated external journal comparisons, never replacement ledger authority. |
| 8. Performance/attribution | Convention-explicit synthetic vectors before external metric presentation. |
| 9. Local analytics | Deliver this exact Arrow batch; then governed DuckDB views. |
| 10. Quantitative research | Point-in-time feature contracts, bounded Optuna trials, optional experiment export. |
| 11. Reliability/synthetic testing | Extend FsCheck histories first; add selected Coyote/fault scenarios afterward. |
| 12. Execution research | Preserve LEAN/Nautilus owners and pins; queue models require appropriate observed book data. |

## Implemented architecture and actual reuse

```mermaid
flowchart TD
    A["Retained JSONL and export profile"] --> B["Exact number admission"]
    B --> C{"Column values compatible?"}
    C -->|No| D["Explicit export failure"]
    C -->|Yes| E["Arrow Int64 or decimal arrays"]
    E --> F["Staged IPC publication with metadata"]
    F --> G["Generated consumer checks"]
    G --> H["Arrow-backed pandas values"]
    G --> I["Explicit version or type rejection"]
```

The new schema and consumer partials stay inside `AnalysisExportService`; public export contracts,
canonical financial authorities and storage ownership do not move. Source admission reuses
`SecurityScheduleDecimal.TryRead`. Whole-column inference is Meridian-owned integration code.
Apache supplies `Decimal128Array.Builder`, `Decimal256Array.Builder`, scaled coefficient handling,
null bitmaps, Arrow buffers and IPC serialization. PyArrow independently reads the IPC; it is not
required to run Meridian. No upstream source algorithm was copied or independently rewritten
and then described as acquired code.

| Boundary | Implemented behavior |
| --- | --- |
| JSON numbers | Lexical Int64 where available; otherwise exact CLR decimal admission. Out-of-range, underflowing or rounded-only values reject the export. |
| Column inference | Scan every non-null value. All Int64 stays Int64; mixed integer/decimal values choose a common scale and sufficient precision. |
| Decimal width | Precision ≤38 uses Decimal128; larger common representations use Decimal256. CLR maximum plus `1e-28` requires precision 57, scale 28. |
| Schema | First-record columns plus established historical-price companions. Later unknown fields fail explicitly. Missing known fields become null, never zero. |
| Types | Numeric/string/Boolean mixtures reject. An unparseable timestamp string prevents timestamp inference instead of becoming a fabricated null. |
| Text tables | Supplied string columns remain strings, including monetary/date/basis-looking names; no historical-price columns are invented. |
| Provenance | IPC metadata includes `analysis-arrow.v2`, `exact-clr-decimal-v1` or `invariant-text-v1`, and actual Arrow assembly version. Existing file checksums/manifest remain. |
| Failure | Existing staging/rollback preserves prior output on failure; cancellation does not publish a partial replacement. |
| Python | Compatible decimals widen exactly; Int64 promotes to decimal(19,0) first when necessary. Arrow-backed pandas avoids nullable-integer float conversion. |
| Compatibility | Generated consumer rejects legacy/unknown encoding, schema, missing/mixed component versions and floating-point columns. Empty groups are skipped; all-empty selection is explicit. |

The package is already pinned in `Directory.Packages.props`. Exact upstream tag `v23.0.0` resolves
to `79e3844aca811abb3f9c463c0c27d407723e13be` in `apache/arrow-dotnet`. The nuspec still names
`apache/arrow` but records that commit; the split-repository source identity is retained in the
component record. [Decimal arrays](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/Arrays/Decimal256Array.cs)
· [IPC writer](https://github.com/apache/arrow-dotnet/blob/79e3844aca811abb3f9c463c0c27d407723e13be/src/Apache.Arrow/Ipc/ArrowFileWriter.cs).

### Why this batch

It addresses a reproduced financial defect through an existing user workflow, reuses mature
columnar serialization, avoids active implementation-file overlaps, and can be checked with
independent scaled-integer expectations and another language implementation. Implementing a
decimal columnar format, null representation, buffer ownership and compatible cross-language IPC
from scratch would plausibly require weeks of engineering and validation. The register records
bounded component-specific estimates; no measured labor saving is claimed.

Invariant text is the simpler alternative and remains appropriate for ledger text exports.
Switching the analytical exporter to text everywhere would remove useful numeric typing. A custom
financial serialization format, another analytical database, or a new universal worker abstraction
would add more original work and maintenance than this integration needs.

## User and operator acceptance

Choose the existing **Apache Arrow / Feather** analysis export profile in Meridian's export
workflow. The profile returns typed IPC files, the generated data dictionary and `load_data.py`.
Use a fresh export directory when comparing legacy files. Retain the export manifest/checksums
with the files. The current browser/WPF surfaces call the same service; no new configuration is
required in the Meridian host.

The executed consumer environment was **PyArrow 23.0.0 with pandas 2.2.3**. Follow the
[probe guide](../../../benchmarks/Meridian.ArrowExport.Probe/README.md) to reproduce the complete
synthetic workflow. Missing Python packages affect that optional consumer, not Meridian's other
workflows. Inspect the IPC schema for actual decimal scale; do not assume every amount has two
fractional digits. Keep currency and instrument identity columns when selecting or joining data.

Legacy double exports cannot recover lost digits. Regenerate from retained source where possible;
the new loader refuses to label old output exact. Numeric values beyond the admitted CLR domain
need original JSONL or another explicitly designed format. The implementation does not perform FX,
financial aggregation, valuation, ledger posting or order authorization.

## Verification, performance and limits

The final focused C# run passed **93 tests, zero failed, zero skipped**. The baseline negative
control failed for the intended double-vs-decimal reason. The actual C# producer and generated
Python loader passed **13 conformance checks**, including deliberate one-cent corruption detection.
Two separate agent reviews executed additional consumer checks and found issues that were fixed.
They are AI reviews; user-required independent human review remains outstanding.

Five measured warm runs after one warm-up per workload produced median end-to-end export costs
of **286.4 ms for 10,000 rows** and **1,142.1 ms for 100,000 rows**. The larger workload allocated
about **422.7 MB cumulatively per run**; the entire probe's peak working set was **251.7 MB**.
Allocation is not peak memory. These are synthetic Linux measurements including parsing,
admission, schema construction, IPC writing and staged replacement; they establish neither
speedup nor Windows production capacity. [Raw measurements](evidence/measurements.json).

Exact numeric preservation applies to Arrow analysis exports and their .NET preview admission. Generic numeric CSV, XLSX and Parquet analysis exports still use the existing binary floating-point parsing and have not received this guarantee. Accounting invariant text-table exports use a separate string-preserving input path.

Full-group buffering remains inherited and is a later performance opportunity. Decimal256 support
must be checked in other consumers. Python Decimal arithmetic context may round later arithmetic
even when interchange is exact. Timestamp conventions, nested JSON-as-text behavior, browser JSON
preview representation and source dataset quality are not certified by this batch. The optional
consumer was tested on the exact versions recorded above; other environments require validation.

## Next implementation batches and review

1. Review this batch's numeric admission, scale inference, strict schema, consumer migration and
   distributed notices; run hosted gates and Windows export acceptance before merge.
2. Refresh active PRs, then implement governed QLNet adjusted-schedule/payment-lag conformance with
   independently calculated holiday, month-end and settlement fixtures.
3. Add retained HiGHS continuous LP/QP dual evidence and independently checked optimality conditions;
   keep mixed-integer results explicitly outside that certificate scope.
4. Extend existing FIX transport with reviewed-release TLS and local resend/recovery conformance.
5. Add versioned calendar discrepancy reports and bounded FsCheck histories; follow with structured
   XBRL or governed DuckDB views when domain inputs and owners are ready.

Merge and live financial mutations are not authorized by this work. The draft PR must retain
explicit acceptance criteria and current validation results; it must not mark unexecuted platform,
database, live-provider or operator checks successful. See [validation](validation.md) for the
complete boundary between implemented behavior and demonstrated evidence.
