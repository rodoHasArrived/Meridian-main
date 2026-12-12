# Open-source financial technology acquisition — December 10, 2026

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-10

This is a dated source investigation and implementation assessment owned by
[Engineering](../README.md). It preserves the findings behind one bounded acquisition batch;
[roadmap registry data](../../roadmap/README.md) and the
[source registry](../../source/README.md) remain authoritative for ongoing product and module status.
It is not a second roadmap or a production-release certification.

## Executive summary

Meridian already incorporates substantial open-source financial infrastructure: QLNet checks,
HiGHS optimization, QuickFIX/n drop copy, Stock Indicators, DuckDB, Arrow, FsCheck and contained
external execution engines. The highest-value acquisition identified here strengthens an
existing capability: **Math.NET Numerics 5.0.0 supplies managed symmetric eigenvalue decomposition
for scale-relative quadratic-model admission**, while Meridian verifies the original financial
model and retains numerical evidence. The implementation keeps HiGHS as the solver and all
financial authority in Meridian.

The investigation contains **77 distinct component candidates and 53 ranked opportunities**.
Three independent investigations covered the financial mathematics/contract/optimization owners,
the provider/connectivity/reference owners, and the accounting/research/reliability owners before
consolidation. All 20 requested passes are identified below. The candidate count includes an
explicitly blocked ISDA research lead; it does not mean 77 complete upstream security audits or
77 approved dependencies.

The selected batch addresses a concrete defect. The previous custom PSD admission shifted a
matrix by a diagonal tolerance with a unit-sized floor. It could admit a materially indefinite
covariance when the entries were small. The old original-model verifier also allowed non-finite
intermediate arithmetic to evade ordinary comparisons. Acquiring an established eigensolver
avoids writing and maintaining a new decomposition algorithm, while Meridian-specific admission,
financial semantics and independent checks remain Meridian code.

**Focused validation passed: 75 tests, zero failures and zero skips.** The production library,
dedicated test owner and resource probe compiled. The probe confirms the known indefinite
negative control is rejected and measures the added admission cost; it does not claim a speedup.
The wider QuantScript graph encountered compiler resource failures and remains unexecuted.
See [validation.md](validation.md) for retained evidence and remaining hosted/human gates.

### Deliverables

| Artifact | Purpose |
| --- | --- |
| [Acquisition register](acquisition-register.md) | Readable component inventory and exact source/license links. |
| [candidates.json](candidates.json) | All 20 requested fields for each of 77 candidates, plus inspection and maintenance evidence. |
| [Opportunity portfolio](opportunity-portfolio.md) | Ranked opportunities, simpler alternatives and 11 coherent implementation batches. |
| [opportunities.json](opportunities.json) | All nine weighted dimensions, source evidence, effort estimates and acceptance prerequisites for 53 opportunities. |
| This assessment | Baseline, A–T findings, 12 strategic program dispositions, selected design, financial boundaries, limitations and next batches. |
| [Validation record](validation.md) | Actual executed outcomes, failures, unavailable lanes and measured resource evidence; maintained separately from planning claims. |
| [Third-party component record](../../reference/third-party-components.md) | Durable incorporated-component provenance and review requirements. |
| [Optimization notices](../../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.md) | Exact upstream identity, notices and upgrade procedure for the implementation owner. |

## Baseline and existing capabilities

### Repository and temporal baseline

The investigation began from `origin/main` commit
`b4c642ce4ae16a7c7e3a678830e0eb335618fa66`, using the isolated branch
`codex/oss-acquisition-numerical-verification`. Existing uncommitted work in another checkout was
not taken as this batch's starting state. Source references in the research inventory concern
that investigation baseline unless marked as newly implemented.

The branch was subsequently fast-forwarded onto publication integration base
`56225036574dff2cc9522ec7ccd7361342f56f70` (PR #4148), ten main commits after the
investigation baseline. Intervening merges include #4145, #4124, #4113, #4115, #4142,
#4133, #4110, #4122 and #4126. None changes the selected optimization source, dedicated test owner,
central package catalog, solution, CI roster, source registry or QuantScript README. The
engineering index merged cleanly. The original research baseline remains separately identified.
See the publication and final validation fields in [validation.md](validation.md).

The review followed [repository instructions](../../../AGENTS.md), the
[solo-developer workflow](../../ai/solo-developer-workflow.md),
[documentation ownership](../../documentation-ownership.md) and source-module ownership. Relevant
architectural constraints include the [modular operational monolith](../../adr/017-modular-operational-monolith.md),
[contractual schedule kernel](../../adr/025-contractual-schedule-kernel.md),
[stored curves and valuation seam](../../adr/026-stored-curves-and-valuation-seam.md),
[single economic model](../../adr/027-single-economic-model-consolidation.md) and
[bitemporal terms](../../adr/034-bitemporal-security-master-terms.md). ADR status is retained in
each document; a proposed ADR is not treated as a substitute for implemented source.

Current priorities were read from [program state](../../roadmap/data/program-state.yml) and
[roadmap items](../../roadmap/data/roadmap-items.yml). The active browser/WPF lanes, retained
research evidence and portfolio/accounting productization favor extending current owners.
The registry's bounded Backtesting Studio item does not authorize a new enterprise risk platform
or unrestricted live strategy activation. This assessment changes no registry completion claim.

### Supported targets and deployment

[Optimization](../../../src/Meridian.Optimization/Meridian.Optimization.csproj) and
[QuantScript](../../../src/Meridian.QuantScript/Meridian.QuantScript.csproj) target .NET 10.
The [central package catalog](../../../Directory.Packages.props) owns dependency pins.
The accepted [support matrix](../../adr/019-production-support-matrix-and-deployment-posture.md)
defines Windows 11 x64, a single-operator local workstation, and the desktop installer as the
v0.1.0 production envelope. The loopback browser workstation and WPF shell share financial
contracts. Linux execution of focused tests is development evidence, not proof of Windows
installed-product acceptance. Available HiGHS binaries for other platforms do not enlarge
Meridian's supported production envelope.

The selected Math.NET net6.0-compatible managed asset is usable from net10.0 and does not add a
native BLAS provider. Optional Python, JVM, Rust or external services in future proposals must
have explicit readiness and unavailable outcomes; their existence in an upstream project does
not make them an installation prerequisite for Meridian.

### Current owner inventory

| Area | Current source evidence | Acquisition implication |
| --- | --- | --- |
| Governed instrument economics | [Security Master contracts](../../../src/Meridian.Contracts/SecurityMaster/), [curves](../../../src/Meridian.Contracts/SecurityMaster/SecurityCurves.cs) and valid-time terms under ADR-034 | External observations and model inputs require explicit identity, term revision, effective time and source evidence. |
| Fixed income | [QLNet pricing check](../../../src/Meridian.Instruments/FixedIncome/Verification/QlNetBondPricingCheck.cs), [schedule check](../../../src/Meridian.Instruments/FixedIncome/Verification/QlNetBondScheduleCheck.cs) | QLNet 1.13.2 is already an optional verification dependency. Extend convention coverage, not another basic bond pricer. |
| Contracts and financing | [Contractual engine](../../../src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.cs), [arrangements](../../../src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementBuilder.cs), [direct loans](../../../src/Meridian.Instruments/AssetOperations/DirectLoanProjectionService.cs), [swaps](../../../src/Meridian.Instruments/Derivatives/SwapProjectionService.cs) | Projected schedules and replay already exist. ACTUS/Fineract are potential conformance engines, not replacement financial authorities. |
| Optimization and liquidity matching | [Engine](../../../src/Meridian.Optimization/OptimizationEngine.cs), [HiGHS backend](../../../src/Meridian.Optimization/Solvers/HighsOptimizationBackend.cs), [minimum variance](../../../src/Meridian.Optimization/Portfolio/MinimumVariancePortfolio.cs), [cash-flow matching](../../../src/Meridian.Optimization/CashFlowMatching/CashFlowMatchingOptimizer.cs) | Shared LP/QP/MIP infrastructure already uses Highs.Native 1.16.0. Numerical admission and arithmetic verification are the immediate gaps. |
| Research and performance | [QuantScript portfolio workflow](../../../src/Meridian.QuantScript/Api/MinimumVariancePortfolioBuilder.cs), [return measurement](../../../src/Meridian.FSharp.Ledger/ReturnMeasurement.fs) | Exact TWR, linked Modified Dietz and money-weighted semantics already exist. New metrics need convention mapping and point-in-time research inputs. |
| Providers | [Historical provider contract](../../../src/Meridian.Infrastructure/Adapters/Core/IHistoricalDataProvider.cs), [typed FRED observations](../../../src/Meridian.Infrastructure/Adapters/Fred/FredHistoricalDataProvider.EconomicObservations.cs), [EDGAR](../../../src/Meridian.Infrastructure/Adapters/Edgar/EdgarReferenceDataProvider.cs) | Reuse cancellation, provenance, identity and missing-data contracts; SDMX dimensions and rich XBRL are distinct extensions. |
| Connectivity and reconciliation | [FIX owner](../../../src/Meridian.Connectivity.Fix/), [OFX parser](../../../src/Meridian.FinancialOperations/Reconciliation/Connectors/Ofx/OfxDocumentParser.cs) | QuickFIX/n 1.14.1 and bounded OFX import already exist. Prioritize diagnosis and conformance before additional connector frameworks. |
| Accounting | [Journal validation](../../../src/Meridian.FSharp.Ledger/JournalValidation.fs), [ledger kernel tests](../../../tests/Meridian.FSharp.Tests/LedgerKernelTests.fs) | Balancing and currency invariants already exist. Independent sequential posting/restart scenarios remain useful. |
| Local analytics | [DuckDB service](../../../src/Meridian.Storage/Query/DuckDbQueryService.cs), [Arrow export](../../../src/Meridian.Storage/Export/AnalysisExportService.Formats.Arrow.cs), [ledger export](../../../src/Meridian.Storage.Accounting/Export/AnalysisExportServiceLedgerExtensions.cs) | DuckDB.NET 1.5.6.1 and Arrow 23.0.0 are present. Extend exact interchange and governed views instead of installing a second financial database. |
| Calendars and identifiers | [Trading calendar](../../../src/Meridian.Platform/Scheduling/TradingCalendar.cs), [governed business calendars](../../../src/Meridian.Storage/Calendars/FileBusinessDayCalendarSource.cs), [OpenFIGI](../../../src/Meridian.Infrastructure/Adapters/OpenFigi/OpenFigiClient.cs) | Trading sessions, settlement/accrual calendars and identity mapping have different semantics and ownership. |
| Synthetic reliability | [Seeded financial scenarios](../../../tests/Shared/SyntheticFinance/SyntheticScenarioGenerator.cs), [FsCheck ledger tests](../../../tests/Meridian.FSharp.Tests/LedgerKernelTests.fs) | Reuse existing generators and FsCheck 3.6.0 for sequential, shrinking and replay coverage. |
| Application surfaces | [QuantScript](../../../src/Meridian.QuantScript/README.md), [browser workstation](../../../src/Meridian.Ui/dashboard/), [WPF](../../../src/Meridian.Wpf/) | Put acquired capabilities into current workflows and shared contracts. Do not import a competing frontend. |

Historical December 7–8 assessments remain useful evidence of earlier work, but descriptions such
as “no optimizer,” “no runtime bond verification” or “no financial SQL workbench” are not current
gap findings. Current source, tests and schemas determine the scope here.

### Active-development overlap

The overlap check is a dated observation, not an assurance about future branches. At
**2026-12-11 05:25 UTC / December 10 22:25 America/Phoenix**, complete changed-file lists
for 36 open PRs showed no overlap in selected Optimization source, the dedicated test project,
solution registration, CI test roster, source registry or QuantScript README. The earlier
source-patch check also found no new `MatrixChecks` references.
[PR #4108](https://github.com/rodoHasArrived/Meridian-main/pull/4108) overlaps central package
properties at head `a709b05ce13c4b34a4f79e2aabaec6d37130632d` for independent test-host
dependencies; it does not add Math.NET. Its future NuGet lock profiles will require refresh
if it lands first; this baseline contains no such profiles. Further targeted overlap includes:

| Area | Inspected overlap | Consequence |
| --- | --- | --- |
| FRED/SEC source evidence | [#4106](https://github.com/rodoHasArrived/Meridian-main/pull/4106), head `a72474636e88c421be8ffadcd5edb79b4ab7279f`; [#4107](https://github.com/rodoHasArrived/Meridian-main/pull/4107), head `d7eee93764a07d4a3d96b6cd68a5aabb7cce27f9` | Sequence provider acquisition after those evidence seams; PR descriptions do not prove main implementation. |
| OpenFIGI identity | [#4125](https://github.com/rodoHasArrived/Meridian-main/pull/4125), head `ebf9eceb44fed891dafb2f25d6c7fd70c0add1b4` | Avoid duplicating listing-distinction and ambiguous-mapping work. |
| Execution research | [#4094](https://github.com/rodoHasArrived/Meridian-main/pull/4094), [#4132](https://github.com/rodoHasArrived/Meridian-main/pull/4132) | Coordinate queue/liquidity and external-engine semantics before new simulation work. |
| Backfill sessions | [#4113](https://github.com/rodoHasArrived/Meridian-main/pull/4113), merged as `37c8b497314916d941d29ba93d486b89057ec65e` during review | Calendar discrepancy work must account for the newer retained session-evidence implementation. |

## Investigation method and evidence limits

The register distinguishes package integration, selective copied source, external execution,
independent verification, architectural reference and existing adequate capability. A
Meridian-authored adapter is not called upstream code reuse. Each serious candidate has named
source modules, an inspected commit or explicit source-access limitation, license evidence,
financial assumptions, prerequisites and validation requirements.

Exact development HEADs are discovery evidence. They are not automatic dependency upgrade
recommendations. Maintenance timestamps indicate observed activity, not a commitment to future
support or release stability. Upstream test files were sampled where recorded; **no upstream
test suite was executed by these investigative passes**. Unselected packages were not all
installed, benchmarked, vulnerability-scanned or exhaustively audited for transitive licenses.

The three research groups worked independently on their assigned owners before consolidation.
Cross-cutting passes R, S and T contain convergent findings from more than one group. The
following 20 sections preserve each pass's distinct question and disposition. The linked
register and JSON retain the longer component-level evidence.

## Independent investigative passes

### Pass A — Institutional instrument analytics

QLNet's [piecewise yield curves](https://github.com/amaggiulli/QLNet/blob/31d50e5e0c37ba6ebb4110368b21eefcdb666045/src/QLNet/Termstructures/Yield/PiecewiseYieldCurve.cs)
and callable-bond engine can acquire significant calibration and optionality machinery. The
current QLNet schedule check refuses adjusted/lagged schedules, making governed calendar support
a concrete next increment. Curve quotes, settlement, coupon conventions and exercise schedules
must be retained; modeled option-adjusted value must remain distinguishable from contractual
yield-to-worst and authoritative accounting valuation.

Strata offers a more independent comparator than adding another QuantLib-family port. Its
[fixed-coupon bond pricer](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/main/java/com/opengamma/strata/pricer/bond/DiscountingFixedCouponBondProductPricer.java)
has explicit US, German, UK DMO and Japanese yield conventions and single-coupon special cases.
Its fractional price units require mapping to Meridian's per-100 measures. FinancePy key-rate
duration is useful reference material subject to GPL review; Rateslib incorporation is rejected
under the inspected free terms. Extend the existing analytics/verification seam before creating
a generic calculation registry. Candidates A04–A12; opportunities OA03–OA06 and OA16–OA17.

### Pass B — Financial contract lifecycle

Meridian already has deterministic contractual event generation, principal/rate changes,
exercise/prepayment partials and retained replay. ACTUS is therefore a conformance opportunity.
The [service controller](https://github.com/actusfrf/actus-service/blob/7293157a7f272925dbce68b5a037d2e23c585c9e/src/main/java/org/actus/webapp/controllers/EventController.java)
maps contract terms and observed risk factors into event streams, but its core dependency is
access-gated and separately licensed. The public facade's Apache license does not clear that core.
The CC-BY-SA dictionary is a distinct component with its own obligations.

Fineract's embeddable progressive schedule module is narrower than a whole banking platform and
deserves a separate artifact/dependency review. In either case, projected obligations, observed
payments and authorized postings remain separate Meridian facts. No projected event becomes
postable by agreeing with an external engine. Candidates A13–A15, A25; OA07–OA08.

### Pass C — Universal financial optimization

The universal solver seam is already implemented. HiGHS supports the existing LP/QP/MIP
workflows; the selected work strengthens its input and result admission. The original verifier
checks feasibility and objective arithmetic, not a separately validated global optimum.
Solver-reported optimality must retain that qualification.

[OR-Tools CP-SAT](https://github.com/google/or-tools/blob/dfe6e93aaf51d16eed638625a224babd9aba705a/ortools/sat/csharp/CpSolver.cs)
is a later candidate for discrete assignment and scheduling. Existing HiGHS MIP is simpler for
ordinary lot constraints. OSQP can provide a different QP implementation for investigation;
CVXPY/Clarabel enable conic templates when a real workflow needs them. Upstream inaccurate or
almost-solved statuses cannot become usable recommendations without original financial
constraint checks. PyPortfolioOpt's spectral covariance repair changes inputs; it is not an
acceptable silent admission policy. Candidates A16–A24, A28; OA01–OA02, OA09–OA14, OA18–OA19.

### Pass D — Financial data provider acquisition

Existing FRED and EDGAR adapters already cover typed economic observations and selected SEC
facts. The strongest broader acquisition is [sdmx1's typed client](https://github.com/khaeru/sdmx/blob/beaac45bd1e8ad15fb4525d3373d3bacbb3dece0/sdmx/client.py)
and SDMX-ML grammar, preserving dimensions, units, status flags and DSD/codelist versions. A daily
equity-bar abstraction would discard important meaning. Start with one bounded dataset and
explicit data-availability dates.

The inspected OpenBB/OpenBQ root is Apache-2.0 at the recorded SHA, unlike assumptions in some
older assessments. Its H.15 fetcher uses prior-date selection and percent conversion; its ECB
fetcher derives crosses from EUR legs. Retain effective dates and both legs, with explicit
missing outcomes. EdgarTools and Arelle add filing/context interpretation after current source
evidence work; original issuer/accession lineage cannot silently become instrument identity.
Underlying data permissions remain separate from software licenses. P01–P06, P22, P24;
OP-P02–OP-P08.

### Pass E — Institutional connectivity

QuickFIX/n is already in the read-only drop-copy owner. The immediate extension is session,
resend, quarantine and readiness visibility, not another FIX platform. CCXT and native
CryptoExchange.Net adapters offer different coverage/runtime tradeoffs for a concrete new venue.
Their capabilities, emulation flags, rate weights and correction semantics require explicit
mapping to Meridian's current provider/execution contracts.

An instructive counterexample is [ib_async's correction test](https://github.com/ib-api-reloaded/ib_async/blob/69cf7945dcb110d521a1294b12c04697177f68e7/tests/test_execution_corrections.py):
it retains original/corrected execution IDs and demonstrates an aggregate filled count that
differs from broker order status. Raw-event reuse is possible; aggregate financial state is not
automatically authoritative. StockSharp's inspected current license is proprietary, so source
incorporation is rejected absent a compatible grant. No live financial mutation occurred.
P07–P15, P23; OP-P09–OP-P11 and OP-P14–OP-P17.

### Pass F — Risk and exposure analytics

ORE's inspected exposure/XVA components consume simulation cubes, close-out values, netting sets,
collateral and survival curves. Their specialized value is substantial only after Meridian can
provide those governed inputs. A large risk runtime without model/CSA evidence would not deliver
a meaningful risk capability. Keep it as a later isolated research sandbox.

[Strata CDS pricing](https://github.com/tradingtechnologies/Strata/blob/171b1c3c9347e36534f014779064b1ff1bc19216/modules/pricer/src/main/java/com/opengamma/strata/pricer/credit/IsdaCdsProductPricer.java)
separates protection and risky-annuity components with explicit accrual-on-default conventions.
finmath swaption Monte Carlo assumes a particular forward/discount basis and uses numeraire
weights. Riskfolio tail-risk functions are a smaller first oracle if alpha, signs, sampling,
currency and missing-data rules are pinned. A model label alone establishes no convention
equivalence. A09–A12, A17; OA13 and OA15–OA17.

### Pass G — Accounting verification and financial invariants

The journal kernel already checks balancing, duplicate identifiers and functional currencies.
The useful acquisition is an independent generated sequence spanning posting, fees, transfers,
restart and duplicate replay, with per-currency expectations. Existing FsCheck generation,
shrinking and replay infrastructure can support that test without a new framework.

Ledger is a permissively licensed candidate for exported multi-commodity checks. Beancount's
[interpolation](https://github.com/beancount/beancount/blob/a8dfa67d85d93412a5873844789f7b619f9132e1/beancount/core/interpolate.py)
and hledger balancing can infer amounts/tolerances; an oracle must expose or disable those
inferences. It must reject a deliberately omitted leg and material small imbalance. Formance's
VM uses arbitrary integers but treats a missing scoped balance differently from Meridian.
None of these justify replacing the authoritative ledger. REL-01–REL-08, REL-21;
REL-OP-01, REL-OP-04, REL-OP-06.

### Pass H — Financing, lending and accounts

The inspected Fineract [embeddable generator](https://github.com/apache/fineract/blob/458d0d092444c136b8888452a6bae3640c3b945d/fineract-progressive-loan-embeddable-schedule-generator/src/main/java/org/apache/fineract/portfolio/loanaccount/loanschedule/domain/EmbeddableProgressiveLoanScheduleGenerator.java)
constructs progressive loan scheduling with a no-op persistence wrapper. This is a stronger
selective acquisition lead than embedding a core banking service. A minimized shadow JAR still
needs an actual transitive artifact review and independent principal/interest fixtures.

ACTUS may broaden contract-family comparison after source/license access is resolved. Neither
library can infer missing contractual terms, account scope or currency. Partial repayment,
restructuring and principal relief remain effective-dated observed events governed by Meridian
posting and review. First target a synthetic independent schedule comparison against current
direct-loan projections. A14, A25; OA07–OA08.

### Pass I — Investment performance and attribution

Current return measurement already distinguishes exact TWR, Modified Dietz approximation,
money-weighted roots, reporting currency and posted/pro-forma status. The gap is additional
convention-level differential evidence. Portfolio Performance's IRR is a unique-root control;
its returning one root cannot justify hiding Meridian's multi-root ambiguity.

[QuantStats statistics](https://github.com/ranaroussi/quantstats/blob/d1a214fb906e76f974f45cdccf923b601c67a756/quantstats/stats.py)
show specific assumptions about sample standard deviation, annualization, observation-count
CAGR and an initial drawdown baseline. Supply synthetic prepared returns and explicit periods;
do not let input heuristics choose prices versus returns. Alphalens IC/quantile turnover is a
new research extension after frozen universe and label-availability contracts exist. Fees,
external flows, income and financing must retain their distinct definitions. REL-09–REL-11;
REL-OP-03, REL-OP-05, REL-OP-08.

### Pass J — Local analytical workbench

DuckDbQueryService already offers read-only bounded SQL with a file allowlist, disabled external
access, locked settings, exact DECIMAL projections and retained results. Additional views and
temporal joins are more valuable than a competing QuestDB deployment.

A narrow precision gap exists in generic Arrow export: CLR decimal inference maps to DoubleType.
[Arrow .NET Decimal128Array](https://github.com/apache/arrow-dotnet/blob/5939bcae4e1e44bed61353694d384ac94f97f244/src/Apache.Arrow/Arrays/Decimal128Array.cs)
already supports exact decimal/string/SqlDecimal builders. Its accessors also warn about CLR
decimal overflow/rounding, which must be handled deliberately. Current ledger exports separately
preserve invariant decimal text; this finding is not a claim that those ledger exports lose
precision. Pin source correspondence to the current package before a change. REL-12–REL-15;
REL-OP-02, REL-OP-15.

### Pass K — Automated quantitative research

Qlib distinguishes raw, learning and inference processors; those are not chronological data
availability controls. Adoption still requires fit-only-training behavior, retained universe
membership and independent checks against future information. Do not accept untrusted pickle or
dill artifacts as a convenient integration format.

[Optuna TPE](https://github.com/optuna/optuna/blob/180739d2dd7e3ef2e1f08ce452b9fda753bc1c5b/optuna/samplers/_tpe/sampler.py)
can replace original adaptive-search engineering once Meridian exposes a bounded trial protocol
with chronological held-out evaluation. ML.NET is a native alternative for advisory data-quality
classification before predictive trading. MLflow export is a narrower interoperability step
than another mandatory tracking authority. No prediction becomes a promised financial outcome
or an execution permission. A19, REL-16–REL-19; OA12 and REL-OP-08–REL-OP-12.

### Pass L — Microstructure and execution research

Current Meridian already reuses LEAN fill conventions and contains Nautilus with manifests and
cross-engine comparisons. Preserve that initiative and coordinate the overlapping PRs.
[HftBacktest queue models](https://github.com/nkaz001/hftbacktest/blob/5f3ec40b2afb764e0fea112f941ed85523ef4e88/hftbacktest/src/backtest/models/queue.rs)
provide reusable queue-progress assumptions from trades/depth changes once retained L2 events
are available. A bar cannot establish queue position, and cancellation placement remains a model
assumption.

Current Nautilus source has evolved to a v2 layout while Meridian's worker stays pinned to
1.231.0. Treat new fill/seed behavior as version-drift conformance, not an automatic runtime
upgrade. Hummingbot is not a reason to create a second OMS. REL-20, REL-23–REL-24, P10;
REL-OP-13–REL-OP-14.

### Pass M — Calendars and reference data

An offline [exchange_calendars XNYS](https://github.com/gerrymanoim/exchange_calendars/blob/eb6e13dbd430ab3dfc9770d19a419defa99b626f/exchange_calendars/exchange_calendar_xnys.py)
comparison can supply historical holidays, ad-hoc closures and special closes against current
session logic. Retain timezone/tzdata, coverage, purpose, commit and source hash. A discrepancy
artifact is review evidence; it cannot silently replace a governed settlement or accrual calendar.

Pandas Market Calendars shares dependency/ancestry with exchange_calendars, so agreement is not
fully independent verification. OpenFIGI examples add little over the current native client.
Stock Indicators' repository/package identity has moved, but Meridian's Skender 2.7.4 remains a
reviewed pin. TA-Lib is a more useful independent convention oracle than an automatic upgrade.
P17–P21, A04; OP-P01, OP-P13, OA03.

### Pass N — Synthetic financial worlds

The existing versioned, seeded synthetic scenario generator already produces instruments,
corporate actions and named discrepancies. Its inspected specification is USD-oriented. Extend
it with explicit multi-currency contracts and independent invariants rather than claiming a
second random helper is a new acquired financial world.

Combine those domain fixtures with FsCheck shrinking, crash faults inspired by TigerBeetle and
optional independent transfer interpretation. Each injected discrepancy must have an expected
financial effect; demonstrate the system comparison catches it. Keep projected contracts,
observed synthetic receipts and authorized test postings distinguishable. All such artifacts
must retain a synthetic label and reproducible seed. REL-01, REL-02, REL-21; REL-OP-01,
REL-OP-06, REL-OP-16.

### Pass O — Precision and computational safety

The selected Math.NET EVD replaces the fragile PSD algorithm, not Meridian's financial rules.
Normalization uses the actual matrix scale rather than a unit floor. A materially asymmetric
matrix is refused. The original matrix is never repaired, diagonally shifted or eigenvalue-clipped.
Singular PSD and zero matrices have explicit acceptance behavior.

Binary floating-point diagnostics need explicit tolerance, finite checks and retained version
evidence. Matrix residuals and monetary residuals have different units; no universal financial
epsilon is introduced. Decimal ledger/cash-flow contracts remain intact. Existing root-finding
work is not replaced merely because Math.NET and SciPy have alternatives. A01–A03, A27–A29;
OA01–OA02, OA19. Independent arithmetic and the implementation acceptance are detailed below.

### Pass P — Financial reliability and verification

[FsCheck's runner](https://github.com/fscheck/FsCheck/blob/1ef52cfc65d5c318f5ee4da467df9087ad03e34c/src/FsCheck/Runner.fs)
already retains random state, shrunk arguments and replay information. Extend the existing
dependency for consequential posting/restart cases. TigerBeetle's simulated storage provides a
fault taxonomy, but citing its approach is architectural inspiration unless actual source is
copied and attributed.

Coyote can systematically explore controlled task schedules, yet only rewritten/controlled
operations participate. First select a small in-memory accounting seam, inject a known race,
and reproduce its scheduling trace. A passing conventional stress test is not equivalent to
systematic concurrency coverage. REL-01, REL-21–REL-22; REL-OP-01, REL-OP-06–REL-OP-07.

### Pass Q — Financial interoperability

SDMX supplies typed statistical exchange; LibOFX can supply differential parsing against the
existing bounded native import; Arrow supplies columnar schemas. These preserve different
financial meanings and should not be forced into a single universal message format.
LibOFX's native double values are not an exact decimal oracle and its GPL obligations require a
distribution-specific review.

[CCXT Precise](https://github.com/ccxt/ccxt/blob/0df2033e065960f2f79b1b91e4bc4353464c41d0/ts/src/base/Precise.ts)
uses scaled integers and is useful for numeric interchange fixtures. Its division truncates at
a configured precision; that cannot silently become Meridian's accounting rounding policy.
FinTS is a regional account/statement option, with payment operations excluded from a read-only
worker contract. P05, P09, P15–P16, REL-13–REL-14; OP-P12, OP-P16–OP-P17, REL-OP-02.

### Pass R — Application integration and user acceptance

The selected batch uses the existing QuantScript minimum-variance workflow. The unchanged
`PortfolioOptimizationReport.Result.Optimization` exposes the added matrix evidence and
verification scope. Documentation demonstrates nested access; the batch does not add a new
optimization screen or duplicate browser/WPF financial logic.

For subsequent work, exchange-calendar differences belong beside retained data/reference
evidence; FIX session diagnostics belong in current provider health; economic/factor datasets
must declare units, availability and source. A missing runtime, unsupported input, infeasible
model and actual zero are different outcomes. Engineering-only property tests need a replay
command and demonstrated fault detection rather than a product screen. OA19, OP-P14,
REL-OP-01; see [user acceptance](#user-facing-acceptance).

### Pass S — Licensing, security and supply chain

Exact source/license pins change several earlier assumptions: OpenBB/OpenBQ currently has an
Apache-2.0 root notice; current StockSharp is proprietary; Strata, FinancePy, PyPortfolioOpt,
hledger and Arrow .NET have canonical repository changes recorded in the register. ACTUS has
separate dictionary, facade and core terms. ISDA source access remains gated; no assent or
exact implementation inspection is claimed. Rateslib explicitly blocks the intended free-source
incorporation.

All candidate recommendations are component-scoped. An optional worker is not a general
copyleft exemption. No “clean dependency graph” claim follows from retrieving a license. Only
Math.NET is added by this implementation; its exact package, notices and validation are linked
below. Dataset access and redistribution permissions remain independent of provider software.

### Pass T — Creative capability combinations

The strongest combinations produce explainable disagreement evidence. Matrix spectral evidence
plus original constraints distinguishes bad model input, unavailable runtime and infeasible
allocation. Retained Meridian/QLNet/Strata schedules can localize assumption drift before price
comparison. A Fineract schedule oracle plus synthetic posting sequences can expose
contract-to-ledger inconsistencies without promoting projections to financial authority.

Calendar differences can explain absent backfill dates; Arelle plus EdgarTools can preserve issuer
lineage and XBRL context; exact Arrow/worker interchange can prevent serialization error from being
misdiagnosed as model error. Frozen research populations plus optional Alphalens/Optuna can retain
reproducible feature and evaluation evidence. These are source-grounded proposals, not implemented
certification systems or proofs of global optimization. OA19–OA20, OP-P01, OP-P05–OP-P06,
OP-P16, REL-OP-02, REL-OP-08–REL-OP-10, REL-OP-16.

## Strategic program dispositions

The requested programs remain discovery categories. The implementation portfolio consolidates
them into 11 concrete batch groups; neither count authorizes simultaneous integration.

| Original program | Disposition | Practical sequence |
| --- | --- | --- |
| 1. Institutional instrument analytics | Retain within existing Instruments/Contracts owners | Calendar comparability, retained curve calibration, then explicit optionality models; no competing accounting valuation. |
| 2. Contract lifecycle | Consolidate with current contractual projection/conformance | Fineract narrow oracle first; ACTUS source/license access before any core integration. |
| 3. Universal optimization | Already established; strengthen current owner | Selected numerical admission, then tax-lot/collateral/cash-flow templates; acquire a second solver only for a real model need. |
| 4. Data provider acquisition | Retain as typed datasets through existing provider seams | Coordinate FRED/SEC changes; one SDMX dataset or H.15 adapter before broad provider packages. |
| 5. Institutional connectivity | Retain existing FIX and provider lifecycle | Diagnostics and correction conformance first; concrete venue or regional bank adapter afterward. |
| 6. Risk/exposure analytics | Split near-term definition checks from deferred exposure infrastructure | QuantStats/Riskfolio conventions and curve sensitivities before ORE, CSA/netting and stochastic exposure. |
| 7. Independent verification | Retain as an assurance program, not a second ledger | FsCheck posting/replay, selected external accounting/valuation comparators, deliberate error detection. |
| 8. Performance/attribution | Consolidate with research/performance owners | Equivalent return definitions first; factor attribution after point-in-time populations. |
| 9. Local analytics | Already implemented foundation; extend precision and views | Exact generic Arrow decimals and read-only domain views; defer competing QuestDB service. |
| 10. Automated research | Defer runtime expansion until data/trial contracts | Frozen inputs, availability controls, then Optuna/Alphalens; advisory ML.NET before predictive execution. |
| 11. Reliability/synthetic testing | Consolidate with program 7 and existing test infrastructure | Reuse FsCheck/seeded worlds, extend multi-currency and crash tests, then a narrow Coyote pilot. |
| 12. Advanced execution research | Continue existing external-engine initiative | Coordinate active PRs, pinned-version drift and retained L2 queue experiments; no duplicate simulation framework. |

## Selected batch and architecture decisions

### Actual acquisition and original work avoided

The selected package is [MathNet.Numerics 5.0.0](https://www.nuget.org/packages/MathNet.Numerics/5.0.0),
release commit `4435308e1b0efcb40dc483140059a4e3a2204044`. The actual reused implementation is
[`ManagedLinearAlgebraProvider.Double.cs`](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Providers/LinearAlgebra/ManagedLinearAlgebraProvider.Double.cs):
`EigenDecomp`, `SymmetricTridiagonalize` and `SymmetricDiagonalize`. The explicit
[`ManagedLinearAlgebraProvider.Instance`](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Providers/LinearAlgebra/ManagedLinearAlgebraProvider.cs)
is called directly, avoiding process-global provider changes. No Math.NET source file is copied
or modified; this is pinned native .NET package integration of its managed numerical implementation.

An estimated **5–10 engineer-days of original EVD/convergence/edge-case engineering** are avoided,
against an estimated **2–4 engineer-days of adapter, financial admission, evidence and regression
integration**. These are planning judgments based on the scoped numerical work, not measured
session velocity or a claim to have saved Math.NET's total development cost. Mathematical
independence and financial validation still require Meridian-authored tests.

### Why this batch

It repairs an observed financial-model admission problem in a usable existing workflow, requires
one permissively licensed managed dependency, and has independently calculable small examples.
It avoids overlapping provider and execution changes and adds no persistence schema. Installing
a second optimizer or building a universal worker framework would not resolve this specific
defect. Replacing every financial root finder would broaden review without evidence of need.

### Numerical behavior and retained evidence

[`QuadraticMatrixAnalysis.cs`](../../../src/Meridian.Optimization/QuadraticMatrixAnalysis.cs) owns
scale-relative symmetry/PSD admission. It normalizes finite coefficients by the largest absolute
entry, checks the symmetric decomposition's residual and eigenvector orthogonality, and records
dimension, scale, normalized eigenvalue range, tolerance, method, source/package and loaded
runtime identity. It uses binary64 numerical allowance
`64 × machine epsilon × dimension × max(1, normalized spectral radius)`; residual and
orthogonality budgets are twice that allowance. This is approximate numerical admission, not
exact arithmetic or an accounting rounding rule.

The zero matrix uses an explicit analytical shortcut. Singular PSD matrices are supported.
Materially asymmetric or indefinite matrices are refused before solver execution. Symmetric
averaging is confined to the numerical representation where symmetry has been admitted; the
caller's original coefficients are retained and the original financial objective is independently
recomputed. No diagonal shift, spectral clipping, nearest-PSD projection or covariance shrinkage
is performed.

[`SolutionVerifier`](../../../src/Meridian.Optimization/SolutionVerifier.cs) rejects non-finite
candidate arithmetic, row activity, objective and objective discrepancy, as well as invalid
tolerances. The portfolio owner rejects non-finite or negative recomputed variance instead of
presenting clamped negative variance as zero risk. The existing cash-flow matching decimal replay
continues to verify published holdings in the request currency.

[`OptimizationResult`](../../../src/Meridian.Optimization/OptimizationResult.cs) exposes
`MatrixAnalysis` and `VerificationScope`. A usable result still requires a solver-reported
optimal outcome and independent original-constraint/objective checks. **Independent global
optimality, dual/KKT certificates or branch-and-bound proof verification are not implemented.**
Analytic/brute-force fixtures validate representative small solves, not arbitrary optimality.

### Independent regression anchor

Consider the symmetric matrix `Q = [[2e-12, 4e-12], [4e-12, 2e-12]]`. Its eigenvectors are
proportional to `[1, 1]` and `[1, -1]`; the eigenvalues follow directly as `6e-12` and `-2e-12`.
The latter is materially negative relative to the matrix. The `[1, -1]` direction has curvature
`-4e-12`. These expectations do not use either Math.NET or HiGHS.

The previous shift was `1e-10 × max(1, trace / n) = 1e-10`, and the second shifted Cholesky
pivot was `1.0184313725490198e-10`, so both pivots passed. Scaling the same financial shape
should not make it convex. Tests must exercise tiny, ordinary and large representable scales,
negative diagonals, singular Gram matrices, material asymmetry, overflowing rows/objectives and
invalid solver output. Expected values come from closed-form arithmetic or independent fixture
construction, not solely a second call to the acquired implementation.

### Failure and resource boundaries

Missing/incompatible Math.NET loading has a named unavailable outcome for quadratic work.
HiGHS remains optional at runtime; missing native assets do not create an allocation. A real
missing-assembly test is required in addition to injected failure tests. Cancellation is checked
before and after numerical admission; the synchronous EVD and residual calculations cannot be
interrupted in the middle. Their cost is O(n³) time and O(n²) storage. A cancellation token is
not a hard CPU-time limit, and representative measurements are required before claiming scale
or throughput. The [resource evidence](validation.md) records that boundary.

### Financial authority and units

The Optimization project does not become an owner of Security Master identities, account
records, ledgers, reconciled holdings, accounting valuations, risk approvals or order authority.
It returns analytical proposals and diagnostics. Currency, return periods, financial units,
position quantities, source observations and model assumptions remain explicit inputs. Existing
mixed-currency rejection is retained; no implicit FX conversion is introduced.

An external agreement is evidence only within matched assumptions. Accounting carrying values
and reported financial statements cannot be overwritten by a model price. Projected contractual
events do not become observed transactions, and a mathematically feasible allocation does not
become an authorized order. No live orders, fund transfers or external account mutations were
performed by this initiative.

## User-facing acceptance

The existing [QuantScript minimum-variance builder](../../../src/Meridian.QuantScript/Api/MinimumVariancePortfolioBuilder.cs)
is the user entry point. After obtaining an existing `PortfolioOptimizationReport`, the retained
details are available through the public result graph:

```csharp
var optimization = report.Result.Optimization;
var numericalAdmission = optimization.MatrixAnalysis;
var verificationScope = optimization.VerificationScope;
var originalConstraintChecks = optimization.Verification;
```

No extra runtime configuration or native Math.NET provider is required. Users can inspect
supported outcomes, original assumptions, matrix/model identity, solver identity and refusal
diagnostics. Existing `OptimizerAvailability()` remains the HiGHS readiness probe; it is not a
claim that every arbitrary quadratic input or external research engine is usable.

Acceptance requires a valid synthetic portfolio, rejected indefinite covariance, unavailable
solver/numerical runtime, non-finite candidate, and reproducible version/tolerance evidence.
There is no new WPF/browser screen or changed order workflow in this batch. Windows UI and
installed-product acceptance remain distinct from the focused numerical library tests.

## Licensing, security and supply chain

Math.NET's [exact MIT license](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/LICENSE.md)
contains the 2002–2022 Math.NET copyright notice. The complete notice is retained in
[`THIRD-PARTY-NOTICES.MathNet.txt`](../../../src/Meridian.Optimization/THIRD-PARTY-NOTICES.MathNet.txt)
and distributed by the owning project. The
[reviewed project manifest](https://github.com/mathnet/mathnet-numerics/blob/4435308e1b0efcb40dc483140059a4e3a2204044/src/Numerics/Numerics.csproj)
and package metadata show no runtime package dependencies for the selected net6.0 asset. Separate
native provider packages are not needed. The pin stays at 5.0.0; the observed 6.0 beta is not adopted.

The stable release dates to 2022, and the observed development activity includes the later beta
effort. That age is a maintenance consideration, not evidence of abandonment. Upgrade review
must confirm package/source correspondence, exact notices, runtime dependencies, vulnerability
findings, decomposition behavior and all integration regressions. The selected dependency audit's
actual command/outcome belongs in [validation.md](validation.md); this assessment does not infer
security clearance from an MIT label.

Material unselected-candidate constraints are preserved in the register:

| Finding | Required disposition |
| --- | --- |
| ACTUS dictionary CC-BY-SA, facade Apache, separately licensed gated core | Review each layer and obtain exact core source/version before incorporation. |
| ISDA official custom license/download gate | No source-version or acceptance claim; defer until authorized access and license review. |
| Rateslib and current StockSharp restrictions | Reject source incorporation under the inspected terms; separate grants would require a new decision. |
| FinancePy, cvxportfolio, Beancount, hledger, GnuCash, ERPNext, LibOFX and other copyleft components | Review actual integration and distribution; process separation alone does not settle obligations. |
| NLopt mixed source/binary terms | Review the resolved component mix; a permissive dispatcher does not license the default combined binary. |
| QuickFIX/n naming/acknowledgment and Pandas Market Calendars retained notices | Preserve specific notices; a shorthand license family is insufficient. |
| Source repository/package transitions | Verify the exact package provenance; current HEAD or an old brand is not a compatible release pin. |
| Provider datasets and broker credentials | Review data access/redistribution separately; preserve secrets, request bounds and provider restrictions. |

### Supporting generation-memory correction

Running the required generation workflow exposed a repository-scale memory problem: successive
snapshots retained distinct copies of nearly 299 MB of unchanged files. This batch includes a
narrow supporting correction in `build/scripts/run-maintained-generation.py`: every file is
still fully read and byte-compared, but equal immutable bytes share the invocation-start buffer.
Original rollback data, protected-content checks, allowed output paths, producer catalog,
convergence, stamps and hooks are unchanged. This is Meridian-authored validation support,
not an additional upstream acquisition.

All 28 maintained-generation tests pass, including same-size/preserved-timestamp edits, new/deleted
paths and restoration of user-local bytes after an unauthorized write. Four retained snapshots
used about 339 MiB peak RSS versus 1,165 MiB in separate local probes. This is a snapshot-memory
measurement, not a full generation throughput benchmark; earlier process termination is
consistent with memory pressure but the operating-system cause was not independently proven.
The [validation record](validation.md) contains commands, evidence and owner-review requirements.

## Validation, performance and independent review

The selected financial change is **Level 2**. The durable execution record is
[validation.md](validation.md). Required focused evidence includes compilation of the owning
project, numerical/model rejection tests, existing native solver conformance, finite arithmetic,
real missing-assembly behavior, package/license audit and the bounded resource probe. New tests
belong in the dedicated `Meridian.Optimization.Tests` owner, with existing solver conformance
included rather than duplicated as a new solver oracle.

The broader QuantScript graph's Contracts compiler exited 137 under this environment's resource
limit during validation attempts. Its integration tests therefore remain unexecuted until a
successful lane is retained. A narrower source-owning test project establishes real local
evidence without bypassing the solution's normal test discovery or hosted required checks.
No production C# QuantScript/UI changes are required for nested access to the result evidence.

An additional read-only source-document fingerprint audit found 28 issues in an exact archive of
the publication base and 25 in this working tree, with zero new issues. The two reviewed owning
module fingerprints were refreshed; unrelated baselines were not rewritten. The broader
documentation lane and publication-check outcomes are recorded separately from generation success.

No PostgreSQL schema, ledger persistence, provider SDK, execution adapter, WPF or browser behavior
is intentionally changed by this batch. Those lanes must be labelled not exercised/not applicable
with reasons, not reported green. Full installed Windows acceptance, broader integration lanes
and hosted quality gates retain their independent authority.

The [resource probe](admission-probe.json) measured complete numerical admission, including
normalization and residual/orthogonality checks, on deterministic matrices. At 200 assets,
median admission was **25.6264 ms** and **967,296 current-thread allocated bytes**, versus
**2.1059 ms** and **320,040 bytes** for the old check. The stronger check is about 12.2 times
slower in this local microprobe; OA01's performance score was reduced and the portfolio re-ranked.
First admission was 32.0651 ms. These are admission measurements, not application startup or
solver throughput. [Validation details](validation.md) retain methodology, footprint and limits.
Development acceleration remains an engineering estimate.

Independent human review must assess the financial meaning of PSD/symmetry tolerance, rejection
of negative recomputed variance, original-model feasibility scope, unsupported cases, retained
provenance and notices, dependency checks, missing-runtime behavior and actual resource results.
Reviewers must also confirm the final base/PR overlap and the supported Windows envelope. Keep
the PR in draft; this assessment grants no merge or live-trading authorization.

## Rejected alternatives and known limitations

| Alternative | Decision and reason |
| --- | --- |
| Write a new eigensolver | Reject for this batch: mature MIT code supplies convergence machinery; domain admission and independent tests remain necessary. |
| Repair covariance automatically | Reject: shifts, clipping or shrinkage alter the requested financial model. A governed repair policy would be separate work. |
| Replace HiGHS or add an optimizer framework | Defer: existing solver covers this batch; the observed problem is admission and verification. |
| Add all QLNet analytics at once | Defer: existing checks and contract ownership make targeted calendar/curve increments more coherent. |
| Embed ACTUS/Fineract as authoritative servicing | Reject that ownership model; consider scoped independent schedules after prerequisites. |
| Install a new ledger, analytics database or competing frontend | Reject without a concrete missing capability and authority justification. |
| Acquire every provider/framework in the register | Reject: narrowly useful components do not justify an entire runtime/dependency surface. |
| Treat agreeing engines as certified financial truth | Reject: shared lineage, inferred tolerances and convention differences can produce misleading agreement. |

Remaining limits include synchronous uninterruptible decomposition, dense matrix cost, binary64
approximation, no independent arbitrary global-optimality certificate, and no newly extended
investment universe, pricing model, provider or order functionality. Broad upstream discovery is
not exhaustive test/security coverage. Deferred opportunities retain unresolved data rights,
artifact graphs, governance mappings and point-in-time prerequisites explicitly.

## Recommended subsequent batches

1. **Governed calendar and numerical conformance:** extend the current QLNet schedule check;
   compare versioned exchange sessions without installing external reference values silently.
2. **Posting/replay invariants:** use the existing FsCheck/synthetic infrastructure to compare
   sequential per-currency conservation, duplicate handling and restart against an independent
   model, proving deliberate faults are detected.
3. **Exact analytical interchange:** correct generic typed Arrow decimal support with round-trip
   fixtures while preserving current invariant-text ledger exports and read-only SQL boundaries.
4. **Typed data acquisition:** after overlapping evidence PRs, select one SDMX dataset or narrow
   H.15 adapter, retaining units, source structure, availability, effective dates and raw evidence.
5. **Financial workflow expansion:** add a practical HiGHS tax-lot/collateral template or a narrow
   Fineract loan-schedule comparison, according to actual operator demand and artifact readiness.
6. **Risk, research and execution breadth:** only after data/model prerequisites, add equivalent
   QuantStats/Riskfolio checks, frozen Alphalens/Optuna research and coordinated engine-drift/L2
   experiments. Defer ORE exposure and broader worker services until their inputs justify them.

The next implementation agent should start from the exact candidate and opportunity IDs,
refresh upstream and active-PR evidence, close the recorded prerequisites, and select one
reviewable batch. No item in this dated portfolio changes current roadmap completion or bypasses
independent human review.
