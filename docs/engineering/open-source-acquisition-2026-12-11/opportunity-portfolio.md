# Prioritized implementation opportunity portfolio — 2026-12-11

**56 distinct opportunities** were consolidated from 57 independently proposed records. The overlapping Arrow/SQL precision proposal was merged into PO01; SQL extension and union-schema behavior are outside the selected implementation. Every remaining item has a simpler competing alternative and source-linked financial acceptance requirements. Full scores and evidence are in [opportunities.json](opportunities.json); component records are in [the acquisition register](acquisition-register.md).

## Ranking and selection

The score is `sum(weight × score / 5)`, with nine integer judgments from 1 to 5. Weights, in order, are acceleration 20%, user/operator value 20%, financial correctness/reliability 15%, strategic expansion 10%, architectural compatibility 10%, maintainability 10%, dependency/licensing simplicity 5%, readiness 5%, performance/resource efficiency 5%. These are subjective prioritization judgments, not benchmark results or quantified financial benefits. Hard prerequisites and active-development overlap can override ranking.

**PO01, exact Arrow financial export (95/100), is the selected coherent batch.** It reuses the installed Apache.Arrow 23.0.0 implementation, fixes a demonstrated data-loss path and can be checked using independently decoded integer coefficients. Its limited runtime and licensing scope makes it practical to validate in the current environment. The reviewed execution passed 93 focused C# tests and 13 native producer-to-PyArrow conformance checks, including a deliberately corrupted amount; see the [validation record](validation.md) for remaining platform and independent human review gates. Higher capability breadth alone would not justify simultaneously adding new workers, brokers or valuation authorities. PO02 is partially delivered as PO01's native producer-to-consumer validation; broader reusable certification remains proposed. The other opportunities remain proposals.

Current SQL rendering already has exact-decimal protection. The selected change preserves that owner and focuses on export. Mixed numbers are admitted over the complete column within a strict schema, not a union of later fields. Generalized arbitrary-precision JSON support, a new financial database and native DuckDB changes are not claimed.

## Strategic programs

| Program | Coherent batches | Decision |
|---|---|---|
| P1 — Institutional instrument analytics | B02 | Extend existing QLNet conformance before new pricing engines; analytical results remain separate from accounting valuation. |
| P2 — Contract lifecycle and financing | B03 | Preserve existing decimal cash-flow engine; add independent fixtures/oracles, subject to ACTUS license and source-access limits. |
| P3 — Financial optimization | B04 | Use existing HiGHS and Math.NET owners first; build specific feasible templates and independently checked certificates. |
| P4 — Typed economic and fundamental data | B06 | Extend ProviderSdk with a selected dataset; retain FRED vintage and EDGAR availability evidence already implemented. |
| P5 — Institutional connectivity | B07 | Extend existing read-only FIX and brokerage adapters; select one concrete new venue rather than another connector framework. |
| P6 — Risk and exposure analytics | B05 | Start with financial-definition conformance; defer ORE service complexity until positions, curves and scenario contracts are ready. |
| P7 — Independent financial verification | B08, B14 | Calibrate external journal verification with intentionally corrupted cases; retain Meridian as ledger and reconciliation authority. |
| P8 — Performance and attribution | B09 | Compare timing, fees, currency and annualization conventions before adding external metric outputs. |
| P9 — Local financial analytics | B01, B13 | Selected Arrow exact export reuses the installed package; later views extend existing guarded DuckDB without a competing financial store. |
| P10 — Reproducible quantitative research | B10 | Require point-in-time features and retained experiments before Alphalens, skfolio, Optuna or MLflow workers. |
| P11 — Reliability and synthetic financial worlds | B11 | Expand existing FsCheck and seeded scenarios; add focused Coyote or crash models only after sequential invariants are explicit. |
| P12 — Execution research and engine continuity | B12 | Build on existing LEAN/Nautilus interoperability; HftBacktest needs queue/book replay semantics and cannot treat modeled fills as observations. |

## Batch sequencing

| Batch | Stage | Acceptance gate |
|---|---|---|
| B01 — Exact analytical interchange | Selected: PO01; PO02 partially delivered as native consumer validation; broader certification and diagnostics remain follow-ups | Strict schema, exact Int64/CLR-decimal admission, independent coefficient checks, explicit rejection and atomic publication. |
| B02 — Instrument and calendar conformance | Near-term follow-up | Governed calendars, date conventions and supported financial models; discrepancies cannot overwrite Security Master. |
| B03 — Contract and financing conformance | Staged follow-up | Independent principal/interest checks, fixture notices, accessible exact runtime source and license review. |
| B04 — Financial optimization templates and certificates | Near-term follow-up | Explicit objectives/constraints/units, independent feasibility, dual or gap evidence when meaningful, no automatic trade submission. |
| B05 — Risk-model conformance | Staged follow-up | Frozen positions, dated valuation inputs, documented model/scenario definitions and finite tolerance budgets. |
| B06 — Typed economic and fundamental acquisition | Select one data product | Source rights, request limits, exact units, publication/vintage semantics, schema normalization and complete missing outcomes. |
| B07 — Governed institutional connectivity | Near-term FIX; new venues conditional | Reviewed pinned transport, certificates, restart/recovery, bounded quotas and read-only capability enforcement. |
| B08 — Independent accounting verification | Near-term engineering follow-up | Strict admitted journal format, no automatic repair, mutation-calibrated discrepancy detection and distribution review. |
| B09 — Performance and research-metric conformance | Near-term definition follow-up | Timing, frequency, compounding, fees and FX conventions reconciled before comparisons are called equivalent. |
| B10 — Reproducible quantitative research | Prerequisite-dependent | Feature availability, holdouts/walk-forward discipline, deterministic seeds and optional runtime readiness. |
| B11 — Stateful financial reliability | Near-term FsCheck; focused experiments later | Independent state model, meaningful shrinking, retained failing seeds, fault visibility and restart invariants. |
| B12 — Advanced execution comparability | Coordinate with existing external-engine work | Pinned engines, observable versus modeled data distinction, fee/fill semantics and read-only replay. |
| B13 — Governed analytical workbench | Follow exact interchange | Existing dataset/access owners, immutable inputs, read-only SQL and exact decimal/quantity units. |
| B14 — Reconciliation assistance | Optional bounded workflow | Suggestions remain explainable and reviewable; no automatic merging or authoritative posting. |

The next practical decisions are adjusted QLNet schedule checks and HiGHS evidence/templates using existing packages; pinned-version FIX TLS and calendar discrepancy checks; and calibrated journal/stateful testing. New XBRL/SDMX workers should follow a chosen dataset and licensing review. Broader stochastic risk, research frameworks and execution models remain conditional on explicit financial input contracts. These batches can proceed independently after overlap and review gates; they are not one oversized PR.

## Ranked opportunities

| Rank | ID | Opportunity | Score | Batch |
|---:|---|---|---:|---|
| 1 | [PO01](#po01) | Exact financial decimal Arrow export | 95 | B01 |
| 2 | [OA03](#oa03) | Extend QLNet checks to governed adjusted bond schedules and payment lags | 94 | B02 |
| 3 | [OA21](#oa21) | Retain HiGHS dual evidence and independently check continuous-model optimality | 94 | B04 |
| 4 | [OA09](#oa09) | Add tax-lot constrained allocation using existing HiGHS mixed-integer support | 92 | B04 |
| 5 | [PO12](#po12) | Native TLS for current FIX drop copy | 92 | B07 |
| 6 | [PO10](#po10) | Versioned exchange-calendar discrepancy report | 91 | B02 |
| 7 | [VOP-11](#vop-11) | Governed DuckDB cross-domain analytical views | 88 | B13 |
| 8 | [PO13](#po13) | FIX resend/recovery conformance against upstream session | 87 | B07 |
| 9 | [VOP-03](#vop-03) | FsCheck shrinking over posting and replay histories | 87 | B11 |
| 10 | [OA04](#oa04) | Add retained QLNet yield-curve calibration and repricing diagnostics | 84 | B02 |
| 11 | [OA20](#oa20) | Detect financial assumption drift across independently priced contract revisions | 84 | B02 |
| 12 | [OA23](#oa23) | Expose explicit sample/population covariance diagnostics using installed Math.NET | 84 | B04 |
| 13 | [VOP-04](#vop-04) | Calibration suite for financial verification failure detection | 84 | B08 |
| 14 | [OA13](#oa13) | Create a tail-risk definition conformance suite | 83 | B05 |
| 15 | [PO05](#po05) | FRED vintage-selection differential tests | 83 | B06 |
| 16 | [PO06](#po06) | Structured filing availability and amendment evidence | 83 | B06 |
| 17 | [PO07](#po07) | Dimensional XBRL fact worker | 83 | B06 |
| 18 | [PO16](#po16) | Linked quota conformance suite | 83 | B07 |
| 19 | [OA05](#oa05) | Offer callable-bond model valuation distinct from contractual YTW | 82 | B02 |
| 20 | [OA22](#oa22) | Add attributed ACTUS PAM fixtures without adopting the core runtime | 82 | B03 |
| 21 | [VOP-02](#vop-02) | Ledger CLI synthetic journal conformance oracle | 81 | B08 |
| 22 | [VOP-05](#vop-05) | QuantStats return sampling and annualization comparison | 81 | B09 |
| 23 | [OA07](#oa07) | Use Fineract's embeddable schedule module as loan conformance oracle | 80 | B03 |
| 24 | [PO02](#po02) | Independent cross-language Arrow conformance | 80 | B01 |
| 25 | [PO19](#po19) | Indicator convention/precision drift fixtures | 80 | B09 |
| 26 | [VOP-12](#vop-12) | Alphalens point-in-time factor diagnostics | 80 | B10 |
| 27 | [OA12](#oa12) | Build point-in-time portfolio model selection around skfolio WalkForward | 79 | B10 |
| 28 | [OA16](#oa16) | Add CDS analytical valuation using Strata before official ISDA-source incorporation | 79 | B05 |
| 29 | [OA18](#oa18) | Add explicit integer-scaled collateral assignment with OR-Tools CP-SAT | 79 | B04 |
| 30 | [PO09](#po09) | One DSD-aware economic dataset | 79 | B06 |
| 31 | [PO14](#po14) | One read-only crypto exchange account worker | 79 | B07 |
| 32 | [PO15](#po15) | One native crypto venue client integration | 79 | B07 |
| 33 | [PO17](#po17) | IB callback/recovery differential harness | 79 | B07 |
| 34 | [PO08](#po08) | Independent XBRL admission report | 78 | B06 |
| 35 | [PO20](#po20) | Provider capability-to-authority acceptance matrix | 78 | B07 |
| 36 | [VOP-17](#vop-17) | HftBacktest queue-model conformance adapter | 78 | B12 |
| 37 | [OA06](#oa06) | Introduce separately implemented Strata bond verification | 77 | B02 |
| 38 | [OA15](#oa15) | Add ORE counterparty exposure sandbox on frozen Meridian positions | 77 | B05 |
| 39 | [PO03](#po03) | Export numeric schema and provenance diagnostics | 77 | B01 |
| 40 | [PO04](#po04) | Direct H.15 tenor observations | 77 | B06 |
| 41 | [VOP-13](#vop-13) | Optuna ask/tell strategy search | 77 | B10 |
| 42 | [OA10](#oa10) | Cross-check convex allocation with OSQP on retained inputs | 76 | B04 |
| 43 | [OA11](#oa11) | Add risk-budget portfolio experiments through Riskfolio | 76 | B04 |
| 44 | [PO11](#po11) | Intraday interruption and historical-hours evidence | 76 | B02 |
| 45 | [VOP-06](#vop-06) | Boundary-flow TWR and reporting-currency differential | 76 | B09 |
| 46 | [VOP-08](#vop-08) | TigerBeetle-inspired storage fault world | 76 | B11 |
| 47 | [VOP-18](#vop-18) | External engine version and metric comparability audit | 76 | B12 |
| 48 | [PO18](#po18) | OFX parser differential scenario pack | 75 | B08 |
| 49 | [VOP-07](#vop-07) | Coyote retained-publication race exploration | 75 | B11 |
| 50 | [VOP-10](#vop-10) | Suggestion-only bank transaction duplicate ranking | 74 | B14 |
| 51 | [OA08](#oa08) | Map ACTUS PAM/ANN/LAM events to existing cash-flow replay evidence | 70 | B03 |
| 52 | [OA17](#oa17) | Use finmath for seeded stochastic swaption verification | 70 | B05 |
| 53 | [VOP-09](#vop-09) | Formance per-commodity transfer comparison | 70 | B08 |
| 54 | [VOP-16](#vop-16) | Native ML.NET cash-flow anomaly pilot | 69 | B10 |
| 55 | [VOP-14](#vop-14) | One-way MLflow run export | 68 | B10 |
| 56 | [VOP-15](#vop-15) | Qlib contained point-in-time research prototype | 68 | B10 |

## Evidence and alternatives

### PO01

**Exact financial decimal Arrow export** — 95/100; B01. Selected implementation; independent validation outcomes are recorded separately. Only this opportunity is implemented in this batch.

**Proposal:** Reuse Apache.Arrow 23.0.0 Int64, Decimal128 and Decimal256 builders and IPC writer for exact financial exports. Infer numeric precision/scale from the complete column within the first-record schema with explicit late-field rejection; reject extra columns appearing after the first record. Admit only exact CLR-decimal values, preserve missing/null versus zero, and keep existing text-journal policy and atomic retained publication.

**Source components:** [P24](acquisition-register.md#p24), [V-12](acquisition-register.md#v-12), [V-24](acquisition-register.md#v-24).

**Simpler alternative:** Export invariant text only; easier but loses typed numeric analysis.

**Acceptance:** Exact signed Int64 above 2^53; independently decoded scaled-integer Decimal128/256 coefficients for mixed-scale full CLR decimal values; row-order-independent numeric type selection; missing/null versus zero; reject later extra fields, numeric/text mixtures, malformed JSON records and nonrepresentable numbers; preserve atomic failure/cancellation and explicit optional assembly errors.

**Estimated effort / scores:** 3–5 engineer-days; 5, 5, 5, 3, 5, 5, 5, 5, 4 in the stated dimension order.

**Consolidation decision:** The overlapping exact Arrow/SQL proposal was consolidated here. Existing DuckDB raw decimal evidence informs consumer validation; a SQL integration, union schema, new analytical store or package upgrade is not part of the selected implementation.

### OA03

**Extend QLNet checks to governed adjusted bond schedules and payment lags** — 94/100; B02. Proposed.

**Proposal:** Map retained governed calendars into a QLNet calendar adapter; rebuild supported adjusted schedules and payment lags from declared terms, preserving NotComparable for unsupported semantics.

**Source components:** [A04](acquisition-register.md#a04).

**Simpler alternative:** Keep unsupported label and use hand schedule fixtures only.

**Acceptance:** Holiday/month-end examples and deliberate date shifts; mismatch vs unsupported distinguished; current Meridian calendars retain authority.

**Estimated effort / scores:** 1–2 engineer-weeks; 5, 5, 5, 4, 5, 4, 5, 4, 4 in the stated dimension order.

### OA21

**Retain HiGHS dual evidence and independently check continuous-model optimality** — 94/100; B04. Proposed.

**Proposal:** HighsSolution exposes coldual and rowdual; Meridian currently checks original primal feasibility/objective only. Retain unscaled native duals and test LP/QP stationarity, sign conventions and complementarity against original coefficients; distinguish unsupported MIP certificates.

**Source components:** [A22](acquisition-register.md#a22), [A01](acquisition-register.md#a01).

**Simpler alternative:** Keep truthful feasibility-only scope and hand-computed optimal examples.

**Acceptance:** Interior/bound-active/equality/redundant LP/QP fixtures, scaling, forged duals, NaN, wrong objective, and integer-model refusal.

**Estimated effort / scores:** 1–3 engineer-weeks; estimate; 5, 5, 5, 4, 5, 4, 5, 4, 4 in the stated dimension order.

### OA09

**Add tax-lot constrained allocation using existing HiGHS mixed-integer support** — 92/100; B04. Proposed.

**Proposal:** Shared model already supports integer variables and independently rechecked financial inputs; no new solver needed.

**Source components:** [A22](acquisition-register.md#a22).

**Simpler alternative:** Greedy lot selection with explicit unsupported constraints.

**Acceptance:** Exhaustive tiny lot universe; quantity/currency and relief restrictions; infeasible constraints; analytical proposal only.

**Estimated effort / scores:** 2–4 engineer-weeks; 5, 5, 4, 5, 5, 4, 5, 3, 4 in the stated dimension order.

### PO12

**Native TLS for current FIX drop copy** — 92/100; B07. Proposed.

**Proposal:** Use QuickFIX/n transport TLS in current configured initiator with certificate/revocation diagnostics and unchanged read-only guard.

**Source components:** [P13](acquisition-register.md#p13).

**Simpler alternative:** Continue documented stunnel/VPN operational setup; no application integration, extra deployment component.

**Acceptance:** Wrong-host/untrusted/expired cert refusal, no application sends, reconnect and missing certificate diagnostics.

**Estimated effort / scores:** 4–7 engineer-days; 5, 5, 5, 4, 5, 4, 4, 3, 4 in the stated dimension order.

### PO10

**Versioned exchange-calendar discrepancy report** — 91/100; B02. Proposed.

**Proposal:** Generate bounded external session calendar and compare with Meridian provider/backfill/session evidence.

**Source components:** [P09](acquisition-register.md#p09), [P10](acquisition-register.md#p10).

**Simpler alternative:** Hand-maintain known holiday fixtures only; fewer calendar rules but easier installed footprint.

**Acceptance:** Trading/settlement separation, DST, ad-hoc closures, upstream dependency correlation and governed promotion.

**Estimated effort / scores:** 4–7 engineer-days; 5, 5, 5, 4, 4, 4, 4, 4, 4 in the stated dimension order.

### VOP-11

**Governed DuckDB cross-domain analytical views** — 88/100; B13. Proposed.

**Proposal:** Add read-only views over explicitly retained portfolio/ledger/research exports with currency, identity, observation and schema provenance.

**Source components:** [V-12](acquisition-register.md#v-12), [V-24](acquisition-register.md#v-24).

**Simpler alternative:** Separate CSV exports and manual spreadsheet joins.

**Acceptance:** Access boundaries, retained snapshot replay, nulls, exact decimals and no implicit FX aggregation.

**Estimated effort / scores:** 5–10 engineer-days; 4, 5, 4, 4, 5, 4, 5, 4, 5 in the stated dimension order.

### PO13

**FIX resend/recovery conformance against upstream session** — 87/100; B07. Proposed.

**Proposal:** Exercise actual QuickFIX/n sequence/replay against synthetic duplicate, gap and correction reports and current journal projection.

**Source components:** [P13](acquisition-register.md#p13).

**Simpler alternative:** Only extend pure FixDropCopyBook tests; faster but misses transport interaction.

**Acceptance:** Gap does not create false completeness; duplicate corrected executions remain idempotent through restart.

**Estimated effort / scores:** 3–5 engineer-days; 4, 5, 5, 3, 5, 4, 4, 4, 4 in the stated dimension order.

### VOP-03

**FsCheck shrinking over posting and replay histories** — 87/100; B11. Proposed.

**Proposal:** Use FsCheck Machine/Operation to generate post/retry/reject/replay sequences and shrink failures against a separate per-currency expected-state model.

**Source components:** [V-19](acquisition-register.md#v-19), [V-23](acquisition-register.md#v-23).

**Simpler alternative:** Handwritten deterministic sequence tests with a fixed fixture table.

**Acceptance:** Command history repeatability and shrink validity; independently introduced duplicate/lost posting mutants must fail.

**Estimated effort / scores:** 5–10 engineer-days; 4, 4, 5, 4, 5, 4, 5, 5, 4 in the stated dimension order.

### OA04

**Add retained QLNet yield-curve calibration and repricing diagnostics** — 84/100; B02. Proposed.

**Proposal:** QLNet PiecewiseYieldCurve exposes bootstrap helpers/traits; existing governed curve records can own retained inputs.

**Source components:** [A05](acquisition-register.md#a05).

**Simpler alternative:** Continue accepting externally supplied discount factors with no local calibration.

**Acceptance:** Synthetic discount anchors and calibrated instrument repricing; explicit interpolation/extrapolation, version, currency and valuation date.

**Estimated effort / scores:** 2–4 engineer-weeks; 5, 4, 4, 5, 4, 3, 5, 3, 4 in the stated dimension order.

### OA20

**Detect financial assumption drift across independently priced contract revisions** — 84/100; B02. Proposed.

**Proposal:** Existing retained run comparer supplies a durable revision seam; upstream engines can identify whether changed schedules, convention or model produced divergence.

**Source components:** [A04](acquisition-register.md#a04), [A08](acquisition-register.md#a08), [A25](acquisition-register.md#a25).

**Simpler alternative:** Compare only final price or cash totals.

**Acceptance:** One changed day-count/calendar/reset assumption; show affected dated cash and valuation deltas without changing authoritative terms.

**Estimated effort / scores:** 3–5 engineer-weeks after adapters; 4, 5, 5, 5, 4, 3, 4, 2, 3 in the stated dimension order.

### OA23

**Expose explicit sample/population covariance diagnostics using installed Math.NET** — 84/100; B04. Proposed.

**Proposal:** ArrayStatistics.Covariance uses N−1 and returns NaN for fewer than two samples; PopulationCovariance uses N. Reuse these routines behind a point-in-time aligned-return contract with declared estimator, no implicit missing-value filling.

**Source components:** [A03](acquisition-register.md#a03).

**Simpler alternative:** Retain current covariance code and add explicit conventions only.

**Acceptance:** Two-asset hand covariance, constant returns, too-few observations, missing timestamps, extreme magnitudes, and estimator-version drift.

**Estimated effort / scores:** 3–7 engineer-days; estimate; 4, 4, 4, 3, 5, 5, 5, 4, 5 in the stated dimension order.

### VOP-04

**Calibration suite for financial verification failure detection** — 84/100; B08. Proposed.

**Proposal:** Generate deliberately corrupted journal/metric variants and retain which independent oracle detects each discrepancy.

**Source components:** [V-03](acquisition-register.md#v-03), [V-05](acquisition-register.md#v-05), [V-19](acquisition-register.md#v-19).

**Simpler alternative:** One negative example per verifier in ordinary unit tests.

**Acceptance:** Known defects all detected without treating expected mismatch as engine unavailable; false-positive controls on valid cases.

**Estimated effort / scores:** 4–8 engineer-days; 4, 4, 5, 4, 5, 4, 4, 4, 3 in the stated dimension order.

### OA13

**Create a tail-risk definition conformance suite** — 83/100; B05. Proposed.

**Proposal:** Riskfolio has explicit historical VaR/CVaR sign/alpha code; Math.NET supplies mature sample statistics.

**Source components:** [A17](acquisition-register.md#a17), [A03](acquisition-register.md#a03).

**Simpler alternative:** A handful of hand-sorted tail-loss examples.

**Acceptance:** Tie and interpolation cases, small samples, alpha boundaries, return-vs-loss sign; deliberate tail-sign error detected.

**Estimated effort / scores:** 1–2 engineer-weeks; 4, 4, 5, 4, 4, 4, 5, 3, 4 in the stated dimension order.

### PO05

**FRED vintage-selection differential tests** — 83/100; B06. Proposed.

**Proposal:** Compare vintage cutoffs on synthetic first/revised releases and detect intentionally dropped vintage metadata.

**Source components:** [P02](acquisition-register.md#p02), [P07](acquisition-register.md#p07).

**Simpler alternative:** Add hand-calculated fixtures in C# only; lower dependency cost, no independent selector.

**Acceptance:** Demonstrate negative-control look-ahead defect; compare selection separately from floating precision.

**Estimated effort / scores:** 2–3 engineer-days; 4, 4, 5, 3, 5, 4, 4, 4, 4 in the stated dimension order.

### PO06

**Structured filing availability and amendment evidence** — 83/100; B06. Proposed.

**Proposal:** Reuse filing discovery to map accession, acceptance time and amendment lineage into retained research inputs.

**Source components:** [P03](acquisition-register.md#p03), [P04](acquisition-register.md#p04).

**Simpler alternative:** Extend existing EDGAR provider only with one form; fewer supported forms, smaller scope.

**Acceptance:** Never substitute report date for availability; reject ambiguous issuer/dimensions and preserve incomplete pages.

**Estimated effort / scores:** 5–8 engineer-days; 4, 5, 5, 4, 4, 3, 4, 3, 3 in the stated dimension order.

### PO07

**Dimensional XBRL fact worker** — 83/100; B06. Proposed.

**Proposal:** Expose fact/context/unit tuples through a bounded optional EdgarTools worker for issuer research.

**Source components:** [P04](acquisition-register.md#p04).

**Simpler alternative:** Continue SEC CompanyFacts only; lower footprint but narrower dimension and filing detail coverage.

**Acceptance:** Co-registrants, security classes, nil/zero, precision, taxonomy identity, availability and worker-unavailable outcomes.

**Estimated effort / scores:** 8–15 engineer-days; 5, 5, 4, 5, 3, 3, 4, 2, 3 in the stated dimension order.

### PO16

**Linked quota conformance suite** — 83/100; B07. Proposed.

**Proposal:** Generate deterministic multi-bucket request scenarios from mature limiter behavior and exercise Meridian's existing limiter.

**Source components:** [P15](acquisition-register.md#p15), [P19](acquisition-register.md#p19), [P02](acquisition-register.md#p02).

**Simpler alternative:** Handwrite a few single-provider examples; cheaper but misses shared weighted/concurrent limits.

**Acceptance:** Cancellation, shared-key budgets, retries, weighted concurrency and partial-population outcomes.

**Estimated effort / scores:** 2–4 engineer-days; 4, 4, 5, 3, 5, 4, 4, 4, 4 in the stated dimension order.

### OA05

**Offer callable-bond model valuation distinct from contractual YTW** — 82/100; B02. Proposed.

**Proposal:** Upstream TreeCallableFixedRateBondEngine builds a short-rate lattice; existing economics already carry contractual exercise terms.

**Source components:** [A06](acquisition-register.md#a06).

**Simpler alternative:** Expose deterministic exercise-scenario prices and YTW only.

**Acceptance:** No-call and zero-volatility limits, step convergence, exact call schedule and calibration profile, advisory-only results.

**Estimated effort / scores:** 3–5 engineer-weeks; 5, 4, 4, 5, 4, 3, 5, 2, 3 in the stated dimension order.

### OA22

**Add attributed ACTUS PAM fixtures without adopting the core runtime** — 82/100; B03. Proposed.

**Proposal:** The pinned PAM corpus supplies explicit contractual terms and expected dated payoffs/state. Use a small supported test-only subset to add an independently authored oracle alongside retained self-replay.

**Source components:** [A30](acquisition-register.md#a30).

**Simpler alternative:** Write a few hand-computed Meridian-only fixtures.

**Acceptance:** Check 3000 × 10% × 31/365 first coupon, maturity principal, event ordering, zero initial IP, and injected date/rate errors.

**Estimated effort / scores:** 2–5 engineer-days after fixture-license review; estimate; 4, 4, 5, 3, 5, 4, 3, 3, 5 in the stated dimension order.

### VOP-02

**Ledger CLI synthetic journal conformance oracle** — 81/100; B08. Proposed.

**Proposal:** Export explicit synthetic journal legs and run pinned Ledger CLI to compare account/commodity balances against independent expectations.

**Source components:** [V-05](acquisition-register.md#v-05).

**Simpler alternative:** Direct hand-calculated trial-balance fixtures without external engine.

**Acceptance:** Missing fee, duplicated entry, wrong currency, reversed sign and forbidden virtual posting negative controls.

**Estimated effort / scores:** 5–10 engineer-days; 4, 4, 5, 4, 4, 4, 4, 3, 3 in the stated dimension order.

### VOP-05

**QuantStats return sampling and annualization comparison** — 81/100; B09. Proposed.

**Proposal:** Compare declared252/365-day Sharpe, Sortino, drawdown and CAGR profiles through an offline pinned statistics worker.

**Source components:** [V-10](acquisition-register.md#v-10).

**Simpler alternative:** Hand-derived formulas for five synthetic return vectors.

**Acceptance:** First-day loss, constant returns, zero downside, gaps, risk-free conversion and ddof agreement.

**Estimated effort / scores:** 4–8 engineer-days; 4, 4, 5, 3, 4, 4, 5, 4, 3 in the stated dimension order.

### OA07

**Use Fineract's embeddable schedule module as loan conformance oracle** — 80/100; B03. Proposed.

**Proposal:** New narrow Fineract facade uses no-op persistence and minimized shadow-JAR; full platform deployment is unnecessary for a schedule check.

**Source components:** [A25](acquisition-register.md#a25).

**Simpler alternative:** Add manually derived loan fixtures only.

**Acceptance:** Principal conservation, rounding, maturity residue, variable-rate reset and unsupported restructuring; no posting side effects.

**Estimated effort / scores:** 3–6 engineer-weeks; 5, 4, 5, 4, 3, 3, 4, 2, 3 in the stated dimension order.

### PO02

**Independent cross-language Arrow conformance** — 80/100; B01. Partially delivered as PO01 validation: native producer-to-PyArrow conformance and deliberate discrepancy detection executed. Broader reusable engine certification remains proposed.

**Proposal:** Read Meridian's synthetic IPC through a separately pinned Arrow consumer and assert field metadata, null bitmap and exact scaled integers.

**Source components:** [P23](acquisition-register.md#p23), [P24](acquisition-register.md#p24).

**Simpler alternative:** Raw byte/BigInteger and Apache.Arrow.NET reader assertions only; smaller environment, less independent interoperability evidence.

**Acceptance:** Consumer absence explicit; no passing claim from approximate double comparisons; no authoritative database.

**Estimated effort / scores:** 2–4 engineer-days; 4, 4, 5, 3, 4, 4, 4, 4, 3 in the stated dimension order.

### PO19

**Indicator convention/precision drift fixtures** — 80/100; B09. Proposed.

**Proposal:** Pin TA-Lib and existing Stock Indicators conventions to compare batch/stream RSI, warmups and upstream upgrade outputs.

**Source components:** [P11](acquisition-register.md#p11), [P12](acquisition-register.md#p12).

**Simpler alternative:** Only use closed-form monotonic/flat fixtures; simpler but limited real recurrence coverage.

**Acceptance:** Match warmup/unstable period; small price, zeros, gaps and no claim that decimal cast makes binary calculation exact.

**Estimated effort / scores:** 2–4 engineer-days; 4, 4, 4, 3, 5, 4, 4, 4, 4 in the stated dimension order.

### VOP-12

**Alphalens point-in-time factor diagnostics** — 80/100; B10. Proposed.

**Proposal:** Expose IC, quantile returns and turnover from retained date/security panels through a bounded offline worker.

**Source components:** [V-11](acquisition-register.md#v-11).

**Simpler alternative:** Simple rank-correlation plus quantile grouping implemented in current research layer.

**Acceptance:** Known rank vectors and shifted future-label negative controls; all missing/population filtering retained.

**Estimated effort / scores:** 10–20 engineer-days; 5, 4, 4, 5, 3, 3, 5, 2, 3 in the stated dimension order.

### OA12

**Build point-in-time portfolio model selection around skfolio WalkForward** — 79/100; B10. Proposed.

**Proposal:** Current builder aligns common daily dates; upstream WalkForward and estimator routing add reusable research validation.

**Source components:** [A19](acquisition-register.md#a19).

**Simpler alternative:** Fixed train/test split and current native optimizer.

**Acceptance:** Feature known-at cutoffs, non-overlapping folds, embargo, cost alignment, frozen parameter/solver versions.

**Estimated effort / scores:** 4–6 engineer-weeks; 4, 5, 4, 5, 3, 3, 4, 2, 3 in the stated dimension order.

### OA16

**Add CDS analytical valuation using Strata before official ISDA-source incorporation** — 79/100; B05. Proposed.

**Proposal:** Strata has price=protectionLeg-riskyAnnuity*spread with selectable accrual-on-default; official ISDA download has additional assent terms.

**Source components:** [A09](acquisition-register.md#a09), [A15](acquisition-register.md#a15).

**Simpler alternative:** Retain externally observed credit valuations with provenance.

**Acceptance:** Synthetic constant hazard/recovery; settlement/step-in dates; defaults and formula identity; official grid use subject to terms.

**Estimated effort / scores:** 4–6 engineer-weeks; 5, 4, 4, 5, 3, 3, 4, 2, 3 in the stated dimension order.

### OA18

**Add explicit integer-scaled collateral assignment with OR-Tools CP-SAT** — 79/100; B04. Proposed.

**Proposal:** CP-SAT supports logical constraints, best bounds and cooperative StopSearch beyond current LP/QP/MIP adapter.

**Source components:** [A21](acquisition-register.md#a21).

**Simpler alternative:** Use existing HiGHS MIP where logical constraints can be represented simply.

**Acceptance:** Lot eligibility and exact currency scaling, infeasible coverage, integer overflow and time-limited feasible-versus-optimal distinction.

**Estimated effort / scores:** 3–5 engineer-weeks; 4, 5, 4, 5, 3, 3, 4, 2, 3 in the stated dimension order.

### PO09

**One DSD-aware economic dataset** — 79/100; B06. Proposed.

**Proposal:** Acquire one SDMX dataset with structure identity, complete dimension key, unit multiplier and observation-status evidence.

**Source components:** [P06](acquisition-register.md#p06).

**Simpler alternative:** Hand-author one CSV endpoint via existing declarative connector; simpler if only two dimensions and fixed schema.

**Acceptance:** No dimensional collision; source revisions/status retained; dataset rights and worker limits clear.

**Estimated effort / scores:** 6–10 engineer-days; 5, 4, 4, 5, 3, 3, 4, 2, 3 in the stated dimension order.

### PO14

**One read-only crypto exchange account worker** — 79/100; B07. Proposed.

**Proposal:** Wrap selected CCXT balance/market/trade reads with allowlisted methods and canonical Meridian units/account semantics.

**Source components:** [P14](acquisition-register.md#p14).

**Simpler alternative:** Build one native REST adapter from exchange docs; lower runtime dependency, more protocol maintenance.

**Acceptance:** Spot/margin/inverse distinctions, fractional units, missing fees, pagination, precision and no generic trading invocation.

**Estimated effort / scores:** 8–15 engineer-days; 5, 4, 4, 5, 3, 3, 4, 2, 3 in the stated dimension order.

### PO15

**One native crypto venue client integration** — 79/100; B07. Proposed.

**Proposal:** Wrap a compatible native .NET client through current provider lifecycle and shared diagnostics after venue selection.

**Source components:** [P19](acquisition-register.md#p19), [P17](acquisition-register.md#p17).

**Simpler alternative:** Stay with no additional venue until operator demand; safest zero integration effort.

**Acceptance:** Compare candidate version graphs; exact runtime pin, duplicate data, identity, rate limits and all writes refused.

**Estimated effort / scores:** 5–9 engineer-days; 4, 4, 4, 4, 5, 3, 4, 3, 4 in the stated dimension order.

### PO17

**IB callback/recovery differential harness** — 79/100; B07. Proposed.

**Proposal:** Use read-only ib_async protocol behavior to compare synthetic contract qualification and request completion against Meridian native IB.

**Source components:** [P18](acquisition-register.md#p18).

**Simpler alternative:** Extend native fixtures alone; no Python dependency but one implementation perspective.

**Acceptance:** No stale complete snapshot after reconnect, no inferred identity, protocol version explicit and worker failure graceful.

**Estimated effort / scores:** 5–8 engineer-days; 4, 5, 5, 3, 3, 3, 4, 3, 3 in the stated dimension order.

### PO08

**Independent XBRL admission report** — 78/100; B06. Proposed.

**Proposal:** Run Arelle headless validation over retained structured filings; report unit/duplicate/calculation errors without posting facts.

**Source components:** [P05](acquisition-register.md#p05).

**Simpler alternative:** Schema checks only in Meridian; cheaper but less independent standards coverage.

**Acceptance:** Intentionally bad units, illegal calculation arcs, duplicate facts and missing taxonomy must fail visibly.

**Estimated effort / scores:** 6–10 engineer-days; 5, 4, 5, 4, 3, 3, 3, 2, 2 in the stated dimension order.

### PO20

**Provider capability-to-authority acceptance matrix** — 78/100; B07. Proposed.

**Proposal:** Use mature has/contract/gateway capability declarations as test inputs into Meridian's discovery/readiness contracts; distinguish available upstream method from authorized financial action.

**Source components:** [P14](acquisition-register.md#p14), [P18](acquisition-register.md#p18), [P20](acquisition-register.md#p20).

**Simpler alternative:** Manually curated static capabilities; lower abstraction cost and sufficient for one adapter.

**Acceptance:** Missing runtime/configuration, unsupported account/asset, user authority and read-only enforcement remain separate statuses.

**Estimated effort / scores:** 3–5 engineer-days; 3, 4, 5, 4, 4, 4, 4, 3, 4 in the stated dimension order.

### VOP-17

**HftBacktest queue-model conformance adapter** — 78/100; B12. Proposed.

**Proposal:** Run a supported L2 replay profile through conservative/probabilistic queue models and retain modeled assumptions beside execution comparisons.

**Source components:** [V-18](acquisition-register.md#v-18).

**Simpler alternative:** Current volume-participation bar model with explicit limitations.

**Acceptance:** Known queue depletion and cancel placement, partial fills, gaps and latency; reject bar-only claims of queue observability.

**Estimated effort / scores:** 15–25 engineer-days; 5, 4, 4, 5, 2, 3, 5, 1, 4 in the stated dimension order.

### OA06

**Introduce separately implemented Strata bond verification** — 77/100; B02. Proposed.

**Proposal:** QLNet/QuantLib share ancestry; Strata supports independently implemented US_STREET/GB_BUMP_DMO/DE_BONDS/JP_SIMPLE conventions.

**Source components:** [A08](acquisition-register.md#a08).

**Simpler alternative:** Keep QLNet alone and add hand-computed examples.

**Acceptance:** Single-period convention cases and clean/dirty identity; unsupported mappings explicit; no claim of independence for shared input bugs.

**Estimated effort / scores:** 2–4 engineer-weeks; 4, 4, 5, 4, 3, 3, 5, 3, 2 in the stated dimension order.

### OA15

**Add ORE counterparty exposure sandbox on frozen Meridian positions** — 77/100; B05. Proposed.

**Proposal:** ORE exposure and XVA calculators consume path cubes, collateral settings and survival curves.

**Source components:** [A10](acquisition-register.md#a10).

**Simpler alternative:** Deterministic exposure stresses with no PFE/XVA claim.

**Acceptance:** Zero-exposure/default anchors, exact netting/CSA and margin-period semantics, reproducible seeds, bounded cube memory.

**Estimated effort / scores:** 6–12 engineer-weeks; 5, 5, 4, 5, 2, 2, 4, 1, 2 in the stated dimension order.

### PO03

**Export numeric schema and provenance diagnostics** — 77/100; B01. Proposed.

**Proposal:** Expose retained Arrow type/scale and source-value admission result in current export receipts/diagnostics.

**Source components:** [P24](acquisition-register.md#p24).

**Simpler alternative:** Document types only; lower work, poorer operator diagnosis.

**Acceptance:** No false exactness after earlier rounding; diagnostics contain source column and version, no secret source payload.

**Estimated effort / scores:** 2–4 engineer-days; 3, 4, 4, 3, 5, 4, 5, 4, 4 in the stated dimension order.

### PO04

**Direct H.15 tenor observations** — 77/100; B06. Proposed.

**Proposal:** Reuse selected Federal Reserve CSV extraction for directly attributed yield observations admitted through current pricing/fixing evidence seams.

**Source components:** [P01](acquisition-register.md#p01).

**Simpler alternative:** Add only extra FRED series mappings to existing adapter; simpler but one provider and different provenance.

**Acceptance:** Validate headers/units/raw decimals, ND missingness, source timestamps, incompatible curve semantics and cancellation.

**Estimated effort / scores:** 3–5 engineer-days; 4, 4, 4, 4, 4, 3, 4, 3, 4 in the stated dimension order.

### VOP-13

**Optuna ask/tell strategy search** — 77/100; B10. Proposed.

**Proposal:** Keep backtest execution in Meridian and let an optional seeded worker suggest parameter vectors and consume explicit trial outcomes.

**Source components:** [V-16](acquisition-register.md#v-16).

**Simpler alternative:** Current bounded grid or random parameter search.

**Acceptance:** No future data, failed trials not promoted, deterministic single-worker replay, cancellation and objective-version drift.

**Estimated effort / scores:** 8–15 engineer-days; 5, 4, 3, 4, 3, 3, 5, 3, 4 in the stated dimension order.

### OA10

**Cross-check convex allocation with OSQP on retained inputs** — 76/100; B04. Proposed.

**Proposal:** OSQP provides distinct ADMM implementation, residuals, warm-start updates and time/interrupt outcomes.

**Source components:** [A24](acquisition-register.md#a24).

**Simpler alternative:** Analytic KKT fixtures against only HiGHS.

**Acceptance:** Original constraints and objective recomputed; differences beyond tolerances investigated; inaccurate result not marked certified.

**Estimated effort / scores:** 2–4 engineer-weeks; 4, 3, 5, 4, 4, 3, 5, 3, 3 in the stated dimension order.

### OA11

**Add risk-budget portfolio experiments through Riskfolio** — 76/100; B04. Proposed.

**Proposal:** Riskfolio rp_optimization explicitly models risk budgets and many tail-risk measures absent from the two inspected native workflows.

**Source components:** [A16](acquisition-register.md#a16).

**Simpler alternative:** Inverse-volatility allocation with declared limits.

**Acceptance:** Equal-risk anchors, inconsistent risk budgets, frequency mismatch, missing scenarios and original-model constraint audit.

**Estimated effort / scores:** 3–6 engineer-weeks; 5, 4, 4, 5, 3, 2, 4, 2, 2 in the stated dimension order.

### PO11

**Intraday interruption and historical-hours evidence** — 76/100; B02. Proposed.

**Proposal:** Reuse historical NYSE special-open/close/interruption rules to explain event gaps in current replay views.

**Source components:** [P10](acquisition-register.md#p10).

**Simpler alternative:** Treat all short sessions as generic early closes; simpler but less diagnostic.

**Acceptance:** Break boundaries, pre/post-market scope, historical Saturdays, coverage date and correlated upstream lineage.

**Estimated effort / scores:** 3–6 engineer-days; 4, 4, 4, 4, 4, 3, 3, 3, 4 in the stated dimension order.

### VOP-06

**Boundary-flow TWR and reporting-currency differential** — 76/100; B09. Proposed.

**Proposal:** Use Portfolio Performance calculation fixtures to check start/end-of-day contributions, withdrawals and currency conversion against independent exact results.

**Source components:** [V-06](acquisition-register.md#v-06).

**Simpler alternative:** Meridian-only known cash-flow worked examples.

**Acceptance:** Boundary investment with +10% return, same-day fee/flow, zero-day interval, reporting-currency mismatch.

**Estimated effort / scores:** 5–10 engineer-days; 4, 4, 5, 3, 4, 3, 3, 3, 3 in the stated dimension order.

### VOP-08

**TigerBeetle-inspired storage fault world** — 76/100; B11. Proposed.

**Proposal:** Adopt the fault taxonomy as architectural reference to generate lost/torn append, restart and pending-release sequences.

**Source components:** [V-01](acquisition-register.md#v-01).

**Simpler alternative:** Manual exception injection at a handful of persistence call sites.

**Acceptance:** Conservation, duplicate identity and incomplete write detection across seeded crashes.

**Estimated effort / scores:** 8–15 engineer-days; 3, 4, 5, 4, 4, 3, 5, 3, 3 in the stated dimension order.

### VOP-18

**External engine version and metric comparability audit** — 76/100; B12. Proposed.

**Proposal:** Expand retained conformance evidence before any Nautilus API transition and compare LEAN metrics only under explicit common input/fee conventions.

**Source components:** [V-21](acquisition-register.md#v-21), [V-22](acquisition-register.md#v-22).

**Simpler alternative:** Retain supported worker version and current narrow fee/fill profiles.

**Acceptance:** Missing version, changed fill result, incompatible conventions and removed Python entry point; no silent pin upgrade.

**Estimated effort / scores:** 10–20 engineer-days; 4, 4, 5, 3, 4, 3, 3, 3, 3 in the stated dimension order.

### PO18

**OFX parser differential scenario pack** — 75/100; B08. Proposed.

**Proposal:** Compare synthetic OFX1/2 transaction semantics and intentionally malformed records with a licensed external LibOFX tool.

**Source components:** [P22](acquisition-register.md#p22).

**Simpler alternative:** Independent expected dictionaries and xUnit fuzz tests only; lower license/runtime burden.

**Acceptance:** Currency, sign, date, precision, encoding, repeated statements, entry/node bounds and deliberate mutation detection.

**Estimated effort / scores:** 3–5 engineer-days; 4, 4, 5, 3, 4, 3, 2, 3, 3 in the stated dimension order.

### VOP-07

**Coyote retained-publication race exploration** — 75/100; B11. Proposed.

**Proposal:** Choose one small coordinator, rewrite test-only assemblies and systematically explore competing append/publication schedules.

**Source components:** [V-20](acquisition-register.md#v-20).

**Simpler alternative:** Barrier-controlled Task.WhenAll races and deterministic fault injection.

**Acceptance:** Known race detected; identical trace reproduced; unrewritten/uncontrolled operations disclosed.

**Estimated effort / scores:** 8–15 engineer-days; 4, 4, 5, 3, 3, 3, 5, 2, 3 in the stated dimension order.

### VOP-10

**Suggestion-only bank transaction duplicate ranking** — 74/100; B14. Proposed.

**Proposal:** Use Actual's inspected candidate tie-break as source reference/possible narrow port to avoid selecting already imported transactions on equal dates.

**Source components:** [V-09](acquisition-register.md#v-09).

**Simpler alternative:** Exact provider-ID matches only; present all ambiguous rows equally.

**Acceptance:** Same-date near duplicates, changed identifiers, account scoping and rejected fuzzy auto-merge.

**Estimated effort / scores:** 3–5 engineer-days; 3, 4, 4, 3, 4, 4, 5, 3, 4 in the stated dimension order.

### OA08

**Map ACTUS PAM/ANN/LAM events to existing cash-flow replay evidence** — 70/100; B03. Proposed.

**Proposal:** Current engine already covers amortization, rate resets and deterministic prepayment. ACTUS facade exposes batch events but core remains source-gated.

**Source components:** [A13](acquisition-register.md#a13), [A14](acquisition-register.md#a14).

**Simpler alternative:** Keep current engine and curated fixtures.

**Acceptance:** Replay seeded contracts; projected vs observed events stay separate; exact core version/license and allowed modifications reviewed.

**Estimated effort / scores:** 3–6 engineer-weeks after access; 4, 4, 5, 4, 3, 2, 1, 1, 3 in the stated dimension order.

### OA17

**Use finmath for seeded stochastic swaption verification** — 70/100; B05. Proposed.

**Proposal:** finmath Swaption.getValue values each path at exercise time and applies numeraire/probability scaling.

**Source components:** [A12](acquisition-register.md#a12).

**Simpler alternative:** Deterministic swap cash-flow scenarios only.

**Acceptance:** Zero volatility, exercise-time observability, confidence intervals, deterministic-basis limitation, seed/version replay.

**Estimated effort / scores:** 4–8 engineer-weeks; 5, 3, 4, 5, 2, 2, 4, 2, 2 in the stated dimension order.

### VOP-09

**Formance per-commodity transfer comparison** — 70/100; B08. Proposed.

**Proposal:** Run a bounded synthetic transfer profile against Formance volumes and Meridian, preserving asset precision.

**Source components:** [V-02](acquisition-register.md#v-02).

**Simpler alternative:** Independent dictionary of signed amounts by account/currency.

**Acceptance:** USD/EUR cannot offset, precision mismatch rejects, insufficient source balances and retries remain explicit.

**Estimated effort / scores:** 8–15 engineer-days; 4, 3, 5, 4, 3, 2, 4, 2, 3 in the stated dimension order.

### VOP-16

**Native ML.NET cash-flow anomaly pilot** — 69/100; B10. Proposed.

**Proposal:** Use a native SSA model only for analytical anomalies/forecasts, labeling assumptions and uncertainty and retaining original cash-flow inputs.

**Source components:** [V-15](acquisition-register.md#v-15).

**Simpler alternative:** Rolling robust thresholds and seasonal descriptive statistics.

**Acceptance:** Synthetic seasonal series, outliers, missing days, numeric scale and walk-forward errors; no accounting postings.

**Estimated effort / scores:** 8–15 engineer-days; 4, 3, 3, 4, 4, 3, 4, 2, 4 in the stated dimension order.

### VOP-14

**One-way MLflow run export** — 68/100; B10. Proposed.

**Proposal:** Publish explicitly requested research run metadata and dataset identity to an optional local MLflow destination with idempotent mapping.

**Source components:** [V-17](acquisition-register.md#v-17).

**Simpler alternative:** Current JSON manifests plus local comparison report.

**Acceptance:** Exact run/dataset hashes, duplicate export, destination absence, timeout and explicit authorization.

**Estimated effort / scores:** 5–10 engineer-days; 4, 3, 3, 3, 4, 3, 5, 3, 3 in the stated dimension order.

### VOP-15

**Qlib contained point-in-time research prototype** — 68/100; B10. Proposed.

**Proposal:** Support one pinned financial model on supplied synthetic/retained point-in-time data, with trusted artifact policy and isolated execution.

**Source components:** [V-14](acquisition-register.md#v-14).

**Simpler alternative:** Native deterministic factor scoring and linear model baseline.

**Acceptance:** Look-ahead injection, untrusted pickle rejection, seeds, model version, unavailable runtime and conservative missing data.

**Estimated effort / scores:** 15–30 engineer-days; 5, 3, 3, 5, 2, 2, 5, 1, 3 in the stated dimension order.

## Review and measurement requirements

Each selected follow-up needs its own exact package/license record, resource bounds, failure outcomes and financial conformance results. Source inspection and a plausible effort estimate do not establish measured speed, cost savings or numerical correctness. Reproduce intentionally wrong cases before calling a verifier effective; independently recompute original constraints before calling an optimization feasible; preserve data dates, currency, units and missingness before calling external results comparable. No proposal authorizes live orders, external account changes or replacement of Meridian’s authoritative records.
