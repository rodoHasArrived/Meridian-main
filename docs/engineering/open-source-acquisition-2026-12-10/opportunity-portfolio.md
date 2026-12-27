# Prioritized implementation opportunity portfolio

**Status:** active
**Placement:** supporting
**Owner:** core-team
**Reviewed:** 2026-12-10

The **53 opportunities** below are a dated planning portfolio, not an alternate roadmap registry. Full objectives, evidence, nine-dimensional scores, acceptance requirements, simpler alternatives, source references and effort estimates are in [opportunities.json](opportunities.json). Candidate IDs resolve through the [acquisition register](acquisition-register.md) and [complete candidate records](candidates.json).

## Ranking method

Scores are subjective judgments from 1 (least favorable) to 5 (most favorable). The weighted score is `sum(score × weight / 5)` out of 100. Scores do not measure financial performance, engineering productivity, security or correctness. Ties are ordered by stable ID for reproducibility. Scope, prerequisites, active development and coherence govern sequencing alongside score.

| Dimension | Weight |
| --- | ---: |
| Development acceleration | 20% |
| User value | 20% |
| Financial correctness | 15% |
| Strategic expansion | 10% |
| Architectural compatibility | 10% |
| Maintainability | 10% |
| Licensing simplicity | 5% |
| Implementation readiness | 5% |
| Performance efficiency | 5% |

## Selected coherent batch

**B01 — Numerical admission and verification** combines OA01, OA02 and OA19: acquire Math.NET's managed symmetric EVD, reject non-finite original-model verification arithmetic, and expose retained numerical evidence in the current QuantScript workflow. These are one consequential correctness change in the existing HiGHS integration, not three disconnected feature additions. **Focused validation passed: 75 tests; see [validation.md](validation.md) for exact scope and remaining gates.**

OA03 and REL-OP-01 rank highly but extend different financial owners. They are subsequent batches, not a reason to spread this PR across calendar semantics and ledger recovery. There is no new solver, ledger, database, generic worker framework or trading authority in B01.

OA01's performance score was reduced from 4/5 to 2/5 after the measured 200-asset admission cost was 25.6 ms versus 2.1 ms for the old check (about 12.2 times slower). Its weighted score is now 93/100; the list is re-sorted. This is an explicit correctness/resource tradeoff. The coherent B01 batch remains selected because it addresses a demonstrated defect in one existing owner.

## Ranked opportunities

| Rank | ID and opportunity | Score | Batch | Estimated implementation effort | Simpler competing alternative |
| ---: | --- | ---: | --- | --- | --- |
| 1 | **OA03** — Extend QLNet checks to governed adjusted bond schedules and payment lags | 94 | B02 | 1–2 engineer-weeks | Keep unsupported label and use hand schedule fixtures only. |
| 2 | **OA01** — Reject scale-dependent non-convex covariance with managed Math.NET EVD **Selected.** | 93 | B01 | 2–4 engineer-days | Retain custom Cholesky and remove its unit floor; simpler but leaves ownership of decomposition edge cases and poor diagnostic visibility. |
| 3 | **REL-OP-01** — Seeded journal/posting/restart invariant suite | 93 | B08 | 4–7 days | Add ten hand-authored examples |
| 4 | **OA09** — Add tax-lot constrained allocation using existing HiGHS mixed-integer support | 92 | B04 | 2–4 engineer-weeks | Greedy lot selection with explicit unsupported constraints. |
| 5 | **OP-P01** — Governed exchange-session comparison snapshots | 92 | B02 | 2–4 person-weeks | Add a small hand-curated calendar fixture table only. |
| 6 | **OA19** — Retain numerical admission evidence with solver feasibility evidence **Selected.** | 90 | B01 | 2–4 engineer-days | Return a single InvalidProblem string. |
| 7 | **OA02** — Fail verification explicitly on non-finite original-model arithmetic **Selected.** | 88 | B01 | 1–3 engineer-days | Check only solver status and finite candidate elements; insufficient to establish original financial constraints. |
| 8 | **OP-P02** — Typed SDMX economic dataset acquisition | 87 | B06 | 4–6 person-weeks | Add a bespoke CSV endpoint for one series. |
| 9 | **REL-OP-15** — Governed multi-dataset analytical views | 87 | B09 | 6–10 days | Bespoke screen aggregation |
| 10 | **REL-OP-02** — Exact financial Arrow round-trip contract | 86 | B09 | 3–5 days | Continue CSV and existing scalar tests |
| 11 | **OP-P03** — Direct H.15 Treasury curve evidence | 85 | B06 | 2–3 person-weeks | Declare individual FRED series through the existing typed provider. |
| 12 | **OP-P04** — ECB cross-rate evidence with leg provenance | 85 | B06 | 3–5 person-weeks | Acquire only EUR crosses and ask callers to supply a reviewed conversion. |
| 13 | **OA04** — Add retained QLNet yield-curve calibration and repricing diagnostics | 84 | B02 | 2–4 engineer-weeks | Continue accepting externally supplied discount factors with no local calibration. |
| 14 | **OA20** — Detect financial assumption drift across independently priced contract revisions | 84 | B02 | 3–5 engineer-weeks after adapters | Compare only final price or cash totals. |
| 15 | **OP-P16** — Exact numeric worker interchange conformance | 84 | B09 | 1–2 person-weeks | Use .NET decimal with a small independent rational-number fixture oracle. |
| 16 | **OA13** — Create a tail-risk definition conformance suite | 83 | B05 | 1–2 engineer-weeks | A handful of hand-sorted tail-loss examples. |
| 17 | **OP-P06** — Filing-aware statement and event research | 83 | B06 | 4–6 person-weeks after #4107 | Extend existing Meridian concept arrays and add a small deterministic rule set. |
| 18 | **OP-P13** — Independent technical-indicator conformance | 83 | B02 | 1–3 person-weeks | Add hand-computed short-series indicator fixtures only. |
| 19 | **REL-OP-06** — Crash-replay financial corruption corpus | 83 | B08 | 8–15 days | Random stress loop |
| 20 | **OA05** — Offer callable-bond model valuation distinct from contractual YTW | 82 | B02 | 3–5 engineer-weeks | Expose deterministic exercise-scenario prices and YTW only. |
| 21 | **REL-OP-03** — QuantStats independent metric conformance | 82 | B05 | 5–8 days | More examples against current formulas |
| 22 | **REL-OP-14** — External-engine version drift conformance | 82 | B11 | 8–15 days | Upgrade and run smoke test |
| 23 | **OP-P14** — FIX drop-copy operator diagnostics | 81 | B07 | 1–2 person-weeks | Document existing status API and a CLI read command. |
| 24 | **OA07** — Use Fineract's embeddable schedule module as loan conformance oracle | 80 | B03 | 3–6 engineer-weeks | Add manually derived loan fixtures only. |
| 25 | **OP-P05** — Offline XBRL financial-fact verification | 80 | B06 | 3–5 person-weeks | Validate only SEC companyfacts JSON shape and selected monetary units. |
| 26 | **OP-P07** — ALFRED revision differential suite | 80 | B06 | 1–2 person-weeks after #4106/#4107 | Hand-author a larger set of two-revision fixtures. |
| 27 | **OP-P08** — Ken French factor dataset import | 80 | B06 | 2–3 person-weeks | Support manual CSV upload for one chosen factor table. |
| 28 | **OP-P15** — Broker execution correction differential replay | 80 | B07 | 2–4 person-weeks | Add native IB adapter unit tests with directly authored corrected-execution fixtures. |
| 29 | **REL-OP-16** — Synthetic contract-to-ledger discrepancy laboratory | 80 | B03 | 12–20 days | Independent unit fixtures per subsystem |
| 30 | **OA12** — Build point-in-time portfolio model selection around skfolio WalkForward | 79 | B10 | 4–6 engineer-weeks | Fixed train/test split and current native optimizer. |
| 31 | **OA14** — Add explicit conic robust-allocation templates using Clarabel | 79 | B04 | 3–6 engineer-weeks | Restrict user to LP/QP-compatible constraints. |
| 32 | **OA16** — Add CDS analytical valuation using Strata before official ISDA-source incorporation | 79 | B05 | 4–6 engineer-weeks | Retain externally observed credit valuations with provenance. |
| 33 | **OA18** — Add explicit integer-scaled collateral assignment with OR-Tools CP-SAT | 79 | B04 | 3–5 engineer-weeks | Use existing HiGHS MIP where logical constraints can be represented simply. |
| 34 | **REL-OP-04** — Currency-separated exported-ledger audit | 79 | B08 | 5–10 days | Native trial-balance assertions |
| 35 | **REL-OP-08** — Frozen factor IC and turnover research | 78 | B10 | 10–15 days | Ad-hoc rank correlations |
| 36 | **REL-OP-09** — Adaptive walk-forward parameter search | 78 | B10 | 10–15 days | Existing grid search |
| 37 | **OA06** — Introduce separately implemented Strata bond verification | 77 | B02 | 2–4 engineer-weeks | Keep QLNet alone and add hand-computed examples. |
| 38 | **OA15** — Add ORE counterparty exposure sandbox on frozen Meridian positions | 77 | B05 | 6–12 engineer-weeks | Deterministic exposure stresses with no PFE/XVA claim. |
| 39 | **OP-P11** — Shared weighted quota conformance | 77 | B07 | 2–3 person-weeks | Keep independent endpoint rate limits and a conservative global ceiling. |
| 40 | **REL-OP-10** — Training/inference availability audit | 77 | B10 | 15–25 days | Handwritten train/test transform code |
| 41 | **REL-OP-13** — Queue-model assumption experiment | 77 | B11 | 10–18 days | Bar participation model |
| 42 | **OA10** — Cross-check convex allocation with OSQP on retained inputs | 76 | B04 | 2–4 engineer-weeks | Analytic KKT fixtures against only HiGHS. |
| 43 | **OA11** — Add risk-budget portfolio experiments through Riskfolio | 76 | B04 | 3–6 engineer-weeks | Inverse-volatility allocation with declared limits. |
| 44 | **REL-OP-05** — Return convention comparison evidence | 75 | B05 | 4–7 days | Manually compare against Excel |
| 45 | **OP-P10** — Native exchange adapter through a reviewed venue plugin | 74 | B07 | 3–5 person-weeks | Use the read-only CCXT worker from OP-P09. |
| 46 | **OP-P09** — Read-only crypto venue observations | 73 | B07 | 4–8 person-weeks | Implement one venue's REST balance and trade-history endpoints directly. |
| 47 | **REL-OP-07** — Controlled accounting concurrency pilot | 73 | B08 | 10–18 days | Task.WhenAll stress tests |
| 48 | **REL-OP-11** — Advisory data-quality anomaly classifier | 73 | B10 | 10–15 days | Fixed threshold rules |
| 49 | **OP-P17** — Read-only FinTS bank statement worker | 71 | B07 | 4–6 person-weeks | Import bank-provided camt/MT940/OFX files through existing reconciliation. |
| 50 | **OA08** — Map ACTUS PAM/ANN/LAM events to existing cash-flow replay evidence | 70 | B03 | 3–6 engineer-weeks after access | Keep current engine and curated fixtures. |
| 51 | **OA17** — Use finmath for seeded stochastic swaption verification | 70 | B05 | 4–8 engineer-weeks | Deterministic swap cash-flow scenarios only. |
| 52 | **OP-P12** — OFX semantic differential corpus | 70 | B07 | 2–3 person-weeks | Add more independent hand-derived OFX fixtures to current native parser tests. |
| 53 | **REL-OP-12** — Versioned research-run export | 70 | B10 | 4–7 days | Existing JSON evidence only |

## Coherent implementation batches

Batch grouping consolidates overlapping investigative proposals. It is not an authorization to implement all members simultaneously. The [strategic program decisions](README.md#strategic-program-dispositions) explain which broader programs are retained, consolidated or deferred.

| Batch | Scope | Opportunity IDs | Sequencing condition |
| --- | --- | --- | --- |
| B01 | Numerical admission and verification | OA01, OA19, OA02 | Selected; targeted numerical, missing-runtime and resource evidence before review. |
| B02 | Instrument and reference conformance | OA03, OP-P01, OA04, OA20, OP-P13, OA05, OA06 | After the numerical batch; preserve governed calendar/curve terms and explicit convention mapping. |
| B03 | Contract and financing conformance | OA07, REL-OP-16, OA08 | Fineract minimized-artifact review; ACTUS exact core source and licensing; keep projections nonpostable. |
| B04 | Practical optimization templates | OA09, OA14, OA18, OA10, OA11 | Start with one real financial objective; reuse HiGHS until another solver family is justified. |
| B05 | Risk and performance definitions | OA13, REL-OP-03, OA16, OA15, REL-OP-05, OA17 | Define metric/model conventions first; CSA/netting and market-data prerequisites precede full exposure engines. |
| B06 | Typed economic and issuer research | OP-P02, OP-P03, OP-P04, OP-P06, OP-P05, OP-P07, OP-P08 | Coordinate current FRED/SEC PRs; pin data structures, availability and underlying dataset permissions. |
| B07 | Connectivity and statement conformance | OP-P14, OP-P15, OP-P11, OP-P10, OP-P09, OP-P17, OP-P12 | Coordinate FIX/account workflows; read-only interfaces and source correction semantics before extra venues. |
| B08 | Accounting invariants and recovery | REL-OP-01, REL-OP-06, REL-OP-04, REL-OP-07 | Use existing FsCheck and synthetic generators; deliberate faults and deterministic replay first. |
| B09 | Exact analytical interchange | REL-OP-15, REL-OP-02, OP-P16 | Preserve existing decimal text ledger exports; target generic typed decimal and governed read-only views. |
| B10 | Reproducible quantitative research | OA12, REL-OP-08, REL-OP-09, REL-OP-10, REL-OP-11, REL-OP-12 | Frozen point-in-time populations, feature availability and bounded trial protocols required. |
| B11 | Execution and engine drift | REL-OP-14, REL-OP-13 | Coordinate external-engine PRs; retained L2 inputs and pinned-runtime drift controls required. |

## Estimation limits and decision hygiene

Original engineering avoided is recorded separately from integration effort. Estimates are based on the named parser, solver, numerical routine, schedule generator or test infrastructure that would otherwise need implementation and maintenance. They do not include all upstream development, imply that Meridian needs every upstream feature, or establish actual time saved in this session. Different researchers used days or person-weeks; those units are preserved rather than silently converted into a false precision.

Architectural reference work is labelled as such. A new Meridian domain adapter or independently recreated algorithm is not counted as copied upstream implementation. Package installation alone does not deliver a user capability. Every proposal must preserve units, source identity, missing-data semantics and a reproducible acceptance path before it can become an implementation batch.
