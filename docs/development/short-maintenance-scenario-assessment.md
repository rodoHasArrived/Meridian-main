# Financial scenario assessment and short maintenance decision

## Scope and evidence

Reviewed `origin/main` at `189f8ef339b37dd35317ffb4db38dbdb31b71aa2`. The decision concerns a brokerage account whose operator wants to compare price moves and changing maintenance assumptions on a mixed long/short book. The financial examples below are synthetic acceptance questions. Opportunity rankings express engineering judgment. Demand, financial performance and time savings have not been measured.

| Owner and evidence in this revision | Financial information and maturity |
|---|---|
| `src/Meridian.Ui.Shared/Services/MarginControlStressBaselineSource.cs` | Adapts the visible Margin Control Center account read and records contributing evidence owners. Each account has its own as-of date. Cross-account simultaneity requires separate evidence. |
| `src/Meridian.Risk/Scenarios/MarginStressScenarioService.cs` | Builds and fingerprints baselines, selects accounts, evaluates named scenarios, groups by currency and verifies retained executions. |
| `src/Meridian.Risk/Scenarios/LinearAccountStressModel.cs` | Owns model v1 validation, linear price changes, maintenance, horizon interest and the inverse uniform price shock. Reported equity anchors the result. Options, foreign positions and missing marks have explicit treatments. Symbol-based identification and absent instrument economics limit coverage. |
| `src/Meridian.Contracts/Workstation/MarginStressDtos.cs` and `src/Meridian.Risk/Scenarios/MarginStressRunStore.cs` | Carry baseline, assumptions, per-position results, warnings and version. Optional JSON run artifacts support historical inspection. Underlying statements and accounting records remain authoritative. |
| `src/Meridian.Ui.Shared/Endpoints/ReconciliationWorkstationEndpoints.MarginStress.cs` and `src/Meridian.Ui/dashboard/src/screens/margin-control-center-screen.stress.tsx` | Tenant-scoped run, inspection and verification. Browser comparison, account drill-down and retained-run access already exist. The baseline browser editor exposes the long-side override only. |
| `src/Meridian.Contracts/FixedIncome/BondPricingMath.cs` and `src/Meridian.Instruments/FixedIncome/Verification/QlNetBondPricingCheck.cs` | Schedule-level pricing, duration, convexity and DV01 have separate owners. The account stress baseline does not carry sufficient schedule, convention or settlement evidence to invoke those methods for every holding. |
| `src/Meridian.Strategies/Services/CashFlowProjectionService.cs`, `src/Meridian.FSharp/Domain/CashFlowProjection.fs` and `src/Meridian.Ui.Shared/Services/TreasuryCashBasis.cs` | Cash-flow schedules and treasury cash classification are relevant inputs to a future liquidity ladder. An expected receipt requires dated settlement and availability assumptions. |
| `src/Meridian.Ui.Shared/Services/CollateralExposureService.cs` and `src/Meridian.Storage/SecurityMaster/PostgresOtcCollateralStore.cs` | Contract collateral evidence belongs to its own agreement and scope. Reuse requires matching agreement, currency, eligibility, restriction and exposure timing. |
| `src/Meridian.Ui.Shared/Services/DesignerBacktestService.cs` and `src/Meridian.Ui.Shared/Endpoints/ExecutionEndpoints.Workflows.cs` | Strategy replay and execution have separate state and authorization. A comparison of retained stress runs requires neither a strategy replay nor an order intent. |

## Decision workflow

The investor or risk manager chooses a loss or headroom question. The margin service resolves visible account evidence. The browser provides named alternative price and maintenance assumptions, financing rates, horizon and day count. The risk service validates and normalizes those inputs, evaluates the same baselines, and returns per-account and native-currency comparisons. The user inspects coverage and position contributions before interpreting a breach. Retaining a run writes a separate results artifact. Opening it retrieves the original assumptions and values. Verification compares the retained calculation and checks for current evidence drift. A revised question should produce another run. An investment proposal requires independent creation in the governed workflow.

A portfolio manager can compare a market rally under two short requirements immediately. A financing specialist also needs the loan and horizon to interpret interest expense. An auditor needs to see which rates were supplied versus inherited. A treasury manager needs settlement dates and unrestricted cash for funding decisions. A fixed-income analyst needs cash-flow schedules and quoted yield conventions for rate shocks. An options analyst needs contract identity, underlying, multiplier, expiry and volatility inputs. For accountants, risk P&L alone supplies insufficient information about recognition. These are different decision inputs even when the investor owns all the positions.

## Financial challenges

| Synthetic question | Expected behavior and evidence boundary |
|---|---|
| Long assets 150,000, debt 50,000, price falls 20% | Equity falls from 100,000 to 70,000. Loan remains 50,000. Covered by `LinearAccountStressModelTests`. |
| Assets 150,000, debt 50,000, maintenance 30% | Solve 0.70 × assets = 50,000. Zero headroom near 71,428.57. Existing inverse model. |
| Equal long and short market values, both prices rise | Net equity change can be zero while gross maintenance rises. Evaluate each signed leg with its side-specific rate. |
| Short requirement rises with no price move | Changing a requirement changes maintenance and headroom, with zero price P&L. Existing backend accepts this input. |
| 200,000 loan reprices from 5% to 7.5% over one year | Additional simple interest 5,000 if principal and day-count fraction are fixed. Missing loan evidence must leave expense unknown. |
| An option sits beside a linear position | Preserve the option row and partial coverage. Nonlinear valuation requires separate inputs. |
| USD account contains a EUR mark | No implicit conversion. Model suppresses unsupported headroom and aggregates accounts by reporting currency. |
| A one-year zero-coupon bond's yield rises 100 bp | Discount the contractual principal using the specified yield convention. Aggregate only after matching holding and valuation basis. |
| Yield curve steepens with unchanged short rate | A parallel-yield DV01 cannot uniquely determine the new price. Require dated curve nodes, interpolation and term mappings. |
| USD cash 100,000 and EUR cash 50,000 face 30,000 USD and 60,000 EUR payments | USD 70,000 and EUR deficit 10,000 under immediate settlement. Cross-currency funding requires an explicit transaction assumption. |
| Retained source mark changes | Reopen original result and inspect evidence drift. Covered by `tests/Meridian.Tests/Ui/MarginStressScenarioServiceTests.cs`. |
| A modeled requirement is breached | Show advisory modeled headroom. Broker house policy and actual interventions remain outside this model. |

## Opportunity portfolio and implementation order

Estimates reflect relative development and recurring financial review burden. Each row describes the smallest decision-support increment and the condition for accepting or deferring it.

| Order | Opportunity and beneficiary | Owner, method and acceptance or rejection condition | Effort / upkeep |
|---|---|---|---|
| 1 Now | Author short-side requirements for mixed books, risk manager | Browser sends optional percentage override to existing risk service. Verify zero, omitted and positive inputs independently. Reject a second maintenance calculator. | Low / low |
| 2 Now | Inspect run assumptions, auditor | Read scenario parameters from the returned execution. Reopen with different editor contents and show the retained inputs. | Low / low |
| 3 Next | Qualify account coverage by instrument identity, portfolio manager | Match retained statement positions to Security Master revisions, mark ambiguous contracts unsupported. Reject guessed multiplier or instrument family. | Medium / medium |
| 4 Next | Explain collateral and maintenance changes across scenarios, financing specialist | Compare position contributions on matching account fingerprints. Show price, rate and interaction terms that reconcile to total change. Reject comparisons across unmatched scopes. | Medium / low |
| 5 Next | Forecast currency-specific settlement shortfalls, treasury | Join treasury unrestricted opening cash to dated signed obligations. Separate conditional receipts. Validate temporary intra-horizon gaps by account and currency. | Medium / medium |
| 6 Next | Reprice supported bonds at shifted yields, fixed-income analyst | Pass frozen schedules and conventions to BondPricingMath. Reconcile zero shock to baseline and reject callable or missing-term cases. | Medium / medium |
| Later | Compare provider-specific stress baselines, risk analyst | Pair matching as-of and identity evidence. Report sensitivity to marks and refuse misaligned dates. | Medium / medium |
| Later | Apply historical factor movements to current holdings, researcher | Freeze observed endpoints and mappings. Reject missing history and survivorship substitutions. | High / medium |
| Later | Delay a contractual receipt, operations | Shift a dated cash event after maturity and preserve principal over the full simulated horizon. Report the interim funding gap. | Medium / medium |
| Later | Compare proposed position sizes, portfolio manager | Preview signed exposure and cash overlays on a frozen baseline. Balance funding and isolate previews from orders. | Medium / medium |
| Later | Price refinancing at maturity, treasury | Use contractual outstanding principal, maturity, fees and reference-rate convention. Separate failed rollover from optional borrowing. | High / medium |
| Later | Stress eligible collateral haircuts, credit analyst | Apply agreement-specific restrictions and haircut to eligible market value. Reject double pledges and unavailable netting sets. | High / high |
| Later | Shift native FX marks and obligations together, treasury | Retain rate pair, direction and time, test inverse and unit equivalence. Require explicit conversion for reporting totals. | Medium / medium |
| Later | Attribute spread and curve shocks separately, fixed-income analyst | Reprice comparable cash flows under single and joint moves. Preserve interaction residual. Require spread convention and curve provenance. | High / high |
| Later | Estimate default recovery, credit analyst | Apply explicit recovery to eligible contractual principal on a dated event. Reject accounting journal creation from an economic estimate. | Medium / medium |
| Later | Compare hedge legs, trader | Require matched position identity, costs and multipliers. Measure residual exposure under basis changes before claiming hedge effectiveness. | High / high |
| Later | Identify stale observations before analysis, operations | Surface timestamps and material stale positions. Apply an explicit policy by instrument and trading calendar. | Medium / medium |
| Experiment | Compare option repricing with Greek approximations, quant | Restrict exercise and payoff types, retain volatility inputs, reconcile shocks to independent reference prices. Reject unsupported structures. | High / high |
| Experiment | Resample synchronized historical factors, quant | Version seed, data window, alignment and sample method. Check repeatability and tail stability before offering probabilities. | High / high |
| Experiment | Attribute provider corrections to exposure changes, auditor | Compare frozen observations and instrument revisions holding assumptions constant. Disclose unmatched rows and residual. | Medium / medium |

## Selection and exclusions

The first two priorities share one existing screen, DTO, model and retention path. Input validation and a numerical mixed-book regression make the user-facing changes independently reviewable. The short percentage applies to absolute short market value. A blank override delegates to the account regime assumption. Zero is an explicit assumption. Long and short requirements are independent. Price changes are instantaneous, financing spans the scenario horizon, and each account retains its reporting currency. Review exposed a foreign-option classification defect in v1. Model v2 checks retained currency at evaluation and excludes foreign marks from maintenance arithmetic. Existing artifacts remain accessible. Affected legacy results carry a warning, and verification compares account populations and currency totals. No migration is required.

For a solo maintainer, duplicating model calculations in the browser would increase validation work. A universal path engine would also require instruments, schedules and valuation choices beyond this baseline. Preserve risk calculation ownership, evidence-owner visibility checks, historical run storage, domain pricing owners and separation of accounting and execution authority. WPF parity, large-portfolio performance, funded portfolio adjustments and statistical calibration require separate validation. No throughput, prediction accuracy or usability claim follows from the synthetic workflow.
