# Implementation opportunity portfolio — 2026-12-14

This portfolio carries forward the 56 ranked opportunities of the [2026-12-11 portfolio](../open-source-acquisition-2026-12-11/opportunity-portfolio.md). It refreshes the status of the top-ranked entries against current source and adds four opportunities that follow from this batch, for **60** entries. Each carried-forward entry keeps its full proposal, acceptance criteria, simpler alternative and evidence in [opportunities.json](../open-source-acquisition-2026-12-11/opportunities.json).

Scores are subjective 1–5 judgments weighted 20/20/15/10/10/10/5/5/5: acceleration, operator value, correctness, expansion, architectural fit, maintainability, licensing simplicity, readiness and efficiency. They are prioritisation, not measured return.

## New opportunities (batch B15, tax-aware relief follow-through)

| ID | Opportunity | Score | Simpler competing alternative |
| --- | --- | ---: | --- |
| NO01 | Pending-disposal relief comparison read model for W10-TAX-001 (shared contract → browser and WPF) | 90 | Show FIFO/LIFO/HIFO only, without optimisation. |
| NO02 | Feed retained wash-sale replacement-window state into lot relief as restricted or provisional lots | 81 | Ask the operator to list restricted lots manually. |
| NO03 | Approved optimised plan → governed `TaxLotSelectors.SpecificId` relief with retained plan evidence | 77 | Have the operator copy lot IDs into a SpecificId request. |
| NO04 | Character-netting tax model (short-term and long-term netting) as a piecewise-linear MIP | 78 | Keep the linear per-character rate model and disclose it. |

## Ranked portfolio with 2026-12-14 status

| Rank | ID | Opportunity | Batch | Score | Simpler alternative | 2026-12-14 status |
| ---: | --- | --- | --- | ---: | --- | --- |
| 1 | PO01 | Exact financial decimal Arrow export | B01 | 95 | Export invariant text only; easier but loses typed numeric analysis. | Implemented on main (merged 2026-12-11). |
| 2 | OA03 | Extend QLNet checks to governed adjusted bond schedules and payment lags | B02 | 94 | Keep unsupported label and use hand schedule fixtures only. | Implemented on main (payment lags present in QLNet schedule check). |
| 3 | OA21 | Retain HiGHS dual evidence and independently check continuous-model optimality | B04 | 94 | Keep truthful feasibility-only scope and hand-computed optimal examples. | Implemented on main (`ContinuousOptimality.cs`). |
| 4 | OA09 | Add tax-lot constrained allocation using existing HiGHS mixed-integer support | B04 | 92 | Greedy lot selection with explicit unsupported constraints. | **Implemented in this batch** (`LotRelief/LotReliefOptimizer.cs`). |
| 5 | PO12 | Native TLS for current FIX drop copy | B07 | 92 | Continue documented stunnel/VPN operational setup; no application integration, extra deployment component. | Proposed; not found on main. |
| 6 | PO10 | Versioned exchange-calendar discrepancy report | B02 | 91 | Hand-maintain known holiday fixtures only; fewer calendar rules but easier installed footprint. | Proposed; not found on main. |
| 7 | VOP-11 | Governed DuckDB cross-domain analytical views | B13 | 88 | Separate CSV exports and manual spreadsheet joins. | Proposed; no governed views found on main. |
| 8 | PO13 | FIX resend/recovery conformance against upstream session | B07 | 87 | Only extend pure FixDropCopyBook tests; faster but misses transport interaction. | Carried forward; status not re-checked. |
| 9 | VOP-03 | FsCheck shrinking over posting and replay histories | B11 | 87 | Handwritten deterministic sequence tests with a fixed fixture table. | Proposed; no state-machine histories found on main. |
| 10 | OA04 | Add retained QLNet yield-curve calibration and repricing diagnostics | B02 | 84 | Continue accepting externally supplied discount factors with no local calibration. | Carried forward; status not re-checked. |
| 11 | OA20 | Detect financial assumption drift across independently priced contract revisions | B02 | 84 | Compare only final price or cash totals. | Carried forward; status not re-checked. |
| 12 | OA23 | Expose explicit sample/population covariance diagnostics using installed Math.NET | B04 | 84 | Retain current covariance code and add explicit conventions only. | Carried forward; status not re-checked. |
| 13 | VOP-04 | Calibration suite for financial verification failure detection | B08 | 84 | One negative example per verifier in ordinary unit tests. | Carried forward; status not re-checked. |
| 14 | OA13 | Create a tail-risk definition conformance suite | B05 | 83 | A handful of hand-sorted tail-loss examples. | Carried forward; status not re-checked. |
| 15 | PO05 | FRED vintage-selection differential tests | B06 | 83 | Add hand-calculated fixtures in C# only; lower dependency cost, no independent selector. | Carried forward; status not re-checked. |
| 16 | PO06 | Structured filing availability and amendment evidence | B06 | 83 | Extend existing EDGAR provider only with one form; fewer supported forms, smaller scope. | Carried forward; status not re-checked. |
| 17 | PO07 | Dimensional XBRL fact worker | B06 | 83 | Continue SEC CompanyFacts only; lower footprint but narrower dimension and filing detail coverage. | Carried forward; status not re-checked. |
| 18 | PO16 | Linked quota conformance suite | B07 | 83 | Handwrite a few single-provider examples; cheaper but misses shared weighted/concurrent limits. | Carried forward; status not re-checked. |
| 19 | OA05 | Offer callable-bond model valuation distinct from contractual YTW | B02 | 82 | Expose deterministic exercise-scenario prices and YTW only. | Carried forward; status not re-checked. |
| 20 | OA22 | Add attributed ACTUS PAM fixtures without adopting the core runtime | B03 | 82 | Write a few hand-computed Meridian-only fixtures. | Carried forward; status not re-checked. |
| 21 | VOP-02 | Ledger CLI synthetic journal conformance oracle | B08 | 81 | Direct hand-calculated trial-balance fixtures without external engine. | Carried forward; status not re-checked. |
| 22 | VOP-05 | QuantStats return sampling and annualization comparison | B09 | 81 | Hand-derived formulas for five synthetic return vectors. | Carried forward; status not re-checked. |
| 23 | OA07 | Use Fineract's embeddable schedule module as loan conformance oracle | B03 | 80 | Add manually derived loan fixtures only. | Carried forward; status not re-checked. |
| 24 | PO02 | Independent cross-language Arrow conformance | B01 | 80 | Raw byte/BigInteger and Apache.Arrow.NET reader assertions only; smaller environment, less independent interoperability evidence. | Carried forward; status not re-checked. |
| 25 | PO19 | Indicator convention/precision drift fixtures | B09 | 80 | Only use closed-form monotonic/flat fixtures; simpler but limited real recurrence coverage. | Carried forward; status not re-checked. |
| 26 | VOP-12 | Alphalens point-in-time factor diagnostics | B10 | 80 | Simple rank-correlation plus quantile grouping implemented in current research layer. | Carried forward; status not re-checked. |
| 27 | OA12 | Build point-in-time portfolio model selection around skfolio WalkForward | B10 | 79 | Fixed train/test split and current native optimizer. | Carried forward; status not re-checked. |
| 28 | OA16 | Add CDS analytical valuation using Strata before official ISDA-source incorporation | B05 | 79 | Retain externally observed credit valuations with provenance. | Carried forward; status not re-checked. |
| 29 | OA18 | Add explicit integer-scaled collateral assignment with OR-Tools CP-SAT | B04 | 79 | Use existing HiGHS MIP where logical constraints can be represented simply. | Carried forward; status not re-checked. |
| 30 | PO09 | One DSD-aware economic dataset | B06 | 79 | Hand-author one CSV endpoint via existing declarative connector; simpler if only two dimensions and fixed schema. | Carried forward; status not re-checked. |
| 31 | PO14 | One read-only crypto exchange account worker | B07 | 79 | Build one native REST adapter from exchange docs; lower runtime dependency, more protocol maintenance. | Carried forward; status not re-checked. |
| 32 | PO15 | One native crypto venue client integration | B07 | 79 | Stay with no additional venue until operator demand; safest zero integration effort. | Carried forward; status not re-checked. |
| 33 | PO17 | IB callback/recovery differential harness | B07 | 79 | Extend native fixtures alone; no Python dependency but one implementation perspective. | Carried forward; status not re-checked. |
| 34 | PO08 | Independent XBRL admission report | B06 | 78 | Schema checks only in Meridian; cheaper but less independent standards coverage. | Carried forward; status not re-checked. |
| 35 | PO20 | Provider capability-to-authority acceptance matrix | B07 | 78 | Manually curated static capabilities; lower abstraction cost and sufficient for one adapter. | Carried forward; status not re-checked. |
| 36 | VOP-17 | HftBacktest queue-model conformance adapter | B12 | 78 | Current volume-participation bar model with explicit limitations. | Carried forward; status not re-checked. |
| 37 | OA06 | Introduce separately implemented Strata bond verification | B02 | 77 | Keep QLNet alone and add hand-computed examples. | Carried forward; status not re-checked. |
| 38 | OA15 | Add ORE counterparty exposure sandbox on frozen Meridian positions | B05 | 77 | Deterministic exposure stresses with no PFE/XVA claim. | Carried forward; status not re-checked. |
| 39 | PO03 | Export numeric schema and provenance diagnostics | B01 | 77 | Document types only; lower work, poorer operator diagnosis. | Carried forward; status not re-checked. |
| 40 | PO04 | Direct H.15 tenor observations | B06 | 77 | Add only extra FRED series mappings to existing adapter; simpler but one provider and different provenance. | Carried forward; status not re-checked. |
| 41 | VOP-13 | Optuna ask/tell strategy search | B10 | 77 | Current bounded grid or random parameter search. | Carried forward; status not re-checked. |
| 42 | OA10 | Cross-check convex allocation with OSQP on retained inputs | B04 | 76 | Analytic KKT fixtures against only HiGHS. | Carried forward; status not re-checked. |
| 43 | OA11 | Add risk-budget portfolio experiments through Riskfolio | B04 | 76 | Inverse-volatility allocation with declared limits. | Carried forward; status not re-checked. |
| 44 | PO11 | Intraday interruption and historical-hours evidence | B02 | 76 | Treat all short sessions as generic early closes; simpler but less diagnostic. | Carried forward; status not re-checked. |
| 45 | VOP-06 | Boundary-flow TWR and reporting-currency differential | B09 | 76 | Meridian-only known cash-flow worked examples. | Carried forward; status not re-checked. |
| 46 | VOP-08 | TigerBeetle-inspired storage fault world | B11 | 76 | Manual exception injection at a handful of persistence call sites. | Carried forward; status not re-checked. |
| 47 | VOP-18 | External engine version and metric comparability audit | B12 | 76 | Retain supported worker version and current narrow fee/fill profiles. | Carried forward; status not re-checked. |
| 48 | PO18 | OFX parser differential scenario pack | B08 | 75 | Independent expected dictionaries and xUnit fuzz tests only; lower license/runtime burden. | Carried forward; status not re-checked. |
| 49 | VOP-07 | Coyote retained-publication race exploration | B11 | 75 | Barrier-controlled Task.WhenAll races and deterministic fault injection. | Carried forward; status not re-checked. |
| 50 | VOP-10 | Suggestion-only bank transaction duplicate ranking | B14 | 74 | Exact provider-ID matches only; present all ambiguous rows equally. | Carried forward; status not re-checked. |
| 51 | OA08 | Map ACTUS PAM/ANN/LAM events to existing cash-flow replay evidence | B03 | 70 | Keep current engine and curated fixtures. | Carried forward; status not re-checked. |
| 52 | OA17 | Use finmath for seeded stochastic swaption verification | B05 | 70 | Deterministic swap cash-flow scenarios only. | Carried forward; status not re-checked. |
| 53 | VOP-09 | Formance per-commodity transfer comparison | B08 | 70 | Independent dictionary of signed amounts by account/currency. | Carried forward; status not re-checked. |
| 54 | VOP-16 | Native ML.NET cash-flow anomaly pilot | B10 | 69 | Rolling robust thresholds and seasonal descriptive statistics. | Carried forward; status not re-checked. |
| 55 | VOP-14 | One-way MLflow run export | B10 | 68 | Current JSON manifests plus local comparison report. | Carried forward; status not re-checked. |
| 56 | VOP-15 | Qlib contained point-in-time research prototype | B10 | 68 | Native deterministic factor scoring and linear model baseline. | Carried forward; status not re-checked. |
