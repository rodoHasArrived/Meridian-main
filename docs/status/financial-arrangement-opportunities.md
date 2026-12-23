# Financial arrangement development opportunities

**Decision at baseline `e6a5f794be583abea1ecffafd88c94f31b9f84e2`.** Extend the existing fixed-rate loan templates with a fee accrued on opening principal and carry that obligation through comparison. A 1% fee on original principal every year and a 1% annual fee on declining principal give different answers even when principal, interest and payment dates match. The open balance, accrual boundaries and repayment events already have a calculation owner. This makes the difference testable without introducing an account balance, a settlement event or another valuation model.

## Existing commitments and active work

PR #4028 introduced `FinancialArrangementBuilder` at commit `99817effa7`. PR #4017 contributed cashflow scenarios. PR #4020 contributed asset-liability analysis. Roadmap decision `DEC-FOUNDATION-BOUND-001` registered these under W10-ARRANGE-001, W10-CFSCEN-001 and W10-ALM-001. The arrangement row remains in progress with a PortfolioLedgerReview gate. Its exit criteria include template restrictions, amendment preview, identity integration and shared workstation contracts. W8-WPF-PARITY-001 provides the desktop sequencing path. These are roadmap commitments. They require separate source and consumer evidence before being treated as complete. [Roadmap items](../roadmap/data/roadmap-items.yml) · [Decision log](../roadmap/data/decision-log.yml)

A baseline GitHub scan returned 34 open PRs and 82 open issues. No returned PR file matched `FinancialArrangement`, `financial-arrangement`, `/CashFlows/` or `ContractualCashFlow`. Adjacent PRs included #4112 on treasury projection reuse, #4114 on servicer remittance identity and #4118–4119 on Security Master identity and import currency. Open issues #3126, #3127, #3128 and #3129 cover schedule validation, payload families, alias corrections and shared economic schemas. Keep their ownership intact. This scan used `gh pr list --state open --limit 400 --json number,title,files` and `gh issue list --state open --limit 400 --json number,title`. It describes the files returned at investigation time. Publication needs a fresh project-level overlap check.

## Architecture choices

| Approach | Financial correctness, compatibility and engineering cost | Decision |
| --- | --- | --- |
| Add a loan subtype for every fee | Names one combination precisely, but repeats repayment, fixing and fee logic across economically equivalent contracts. Existing JSON gains new families for a change affecting one charge. | Reserve family types for differences in authoritative state or lifecycle. |
| Extend typed definitions only | Additive enum values are inexpensive. A descriptor alone cannot ensure that fee lines and opening balances agree. | Use explicit terms plus economic validation and computation. |
| Allow arbitrary combinations of primitives | Reuse is possible across products. Every new pair of interacting terms expands the support and test surface, especially with unpaid interest, prepayments and balance changes. | Limit combinations to templates that have independent calculations. |
| Introduce a financial DSL | Requires parser, evaluator, unit system, versioned execution semantics and authoring tools. Existing deficiencies center on specific terms and evidence. | Defer. No demonstrated requirement justifies this cost. |
| Extend the bounded hybrid | Templates own combination rules, the engine owns balances and periods, the arrangement layer owns fees, and existing comparison consumes the resulting lines. Work scales with contractual periods and fees. | Selected. Retain the existing rate, principal and calendar implementations. |

## Candidate increments

Each row gives a smallest useful increment and a way to disqualify it. Effort estimates are relative engineering judgments. The final column gives initial delivery effort followed by recurring maintenance, each rated low, medium or high. “Builder” means the typed arrangement layer. “Engine” means the shared contractual cashflow engine. The following sources locate the reusable contracts, owners and tests used in screening. [Arrangement builder](../../src/Meridian.Contracts/CashFlows/Arrangements) · [Cashflow calculation](../../src/Meridian.Contracts/CashFlows) · [Schedule kernel](../../src/Meridian.Contracts/SecurityMaster/Schedules) · [Workbench service](../../src/Meridian.Application/SecurityMaster/CashFlow/FinancialArrangementWorkbenchService.cs) · [Direct lending](../../src/Meridian.Application/DirectLending) · [Regression fixtures](../../tests/Meridian.Contracts.UnitTests/FinancialArrangementBuilderTests.cs)

| Opportunity and beneficiary | Problem, owner and smallest useful implementation | Acceptance, dependency and reason to decline | Effort |
| --- | --- | --- | --- |
| 1. Accrue fees on opening principal for lending analysts | Original principal overstates a balance-based fee after repayment. Builder uses engine opening principal × explicit annual rate × period fraction for two fixed loan templates. | Five annual opening balances from 100,000 to 20,000 yield fees totaling 3,000 at 1%. Refuse ambiguous periods, revolving drawdowns and average-daily-balance quotations. | Medium / low |
| 2. Explain each fee for reviewers | A total hides the contractual base and timing. Carry the period ID, accrual dates, opening balance, rate unit and fraction through the preview to the browser. | A reviewer can reproduce a 90/360 fee of 250 on 100,000 at 1%. Withhold an incomplete calculation if its period cannot be identified. | Low / low |
| 3. Protect exports for downstream developers | The engine contract has principal and interest while some arrangement obligations are computed outside it. Gate the override capability on economic completeness. | A fee-bearing response cannot advertise a complete engine override. Preserve eligible fee-free behavior. Reject transfers that depend on silent component loss. | Low / low |
| 4. Reopen a portable draft for analysts | Only the caller retains the hypothetical definition. Add a structured local file round trip with schema version, decimal terms and server validation. | Reopened supported terms produce identical cashflows with pinned inputs. Reject unknown revisions and unsafe expressions. Does not establish registered identity. | Medium / low |
| 5. Explain comparison differences for borrowers | Existing comparison reports aggregate deltas. Compare two supported offers by component and period, retaining fees, principal and interest separately. | Detailed deltas reconcile to total delta under common perspective, currency and as-of. Refuse invalid alternatives, currency mixing and misleading period alignment. | Medium / low |
| 6. Replay an arrangement evidence package for reviewers | A definition hash alone cannot supply external calendars or fixings. Bundle definition, cutoff, recorded assumptions, calculation version and exact component results. | Replay independently verifies both fee lines and engine lines. Refuse unverifiable historical dependencies. Requires version dispatch and bounded data retention. | Medium / medium |
| 7. Author explicit principal installments for loan analysts | The contract supports explicit principal. The browser needs dates and amounts to express a sculpted schedule. Bind a payment-date editor to builder validation. | Supported rows plus residual balloon conserve principal. Reject dates outside the schedule and repayments exceeding available principal. | Medium / low |
| 8. Compare fee quotations on a common basis for borrowers | Lump-sum and declining fees obscure cost timing. Reuse preview lines and the existing effective annual cost calculation for matched full-life offers. | Show the inception fee, later charges, cost and disclosed assumptions. Suppress yield if proceeds are nonpositive or no solution exists. | Low / low |
| 9. Quantify maturity concentration for portfolio managers | Principal totals alone hide timing. Bucket dated principal from a governed position projection by maturity month and native currency. | Bucket totals reconcile to the included position principal. Reject hypothetical ownership, missing quantity and implicit FX. Needs portfolio lineage. | Medium / medium |
| 10. List missing floating observations for operators | A failed cashflow run can require several pieces of market evidence. Group engine blockers by index, fixing date and source requirement. | For one reset show historic observation versus future curve requirement as of cutoff. Decline extrapolation and filling gaps with zero. | Medium / low |
| 11. Show a rate collar stress grid for lenders | Current all-in cap and floor can mask underlying rate sensitivity. Run independent hypothetical scenarios over a common reset period using the existing rate convention. | A 4% floor and 7% cap clip the all-in rate at the stated bounds. Exclude option value and observed-fixing replacement. Requires comparable assumptions. | Medium / low |
| 12. Inspect payment-date collisions for schedule authors | Adjustments can put different accrual periods on one payment date. Display affected period IDs and adjustment evidence. | Two periods remain inspectable and amounts add exactly on the payment date. Refuse unresolvable calendars. Keep aggregation separate from accrual. | Low / low |
| 13. Validate explicit stubs before authoring for structurers | Short and long periods need a reference schedule for some day counts. Use schedule diagnostics to show supported first/final stub constructions. | Reproduce a short Actual/360 stub and refuse conventions requiring missing reference periods. Depends on kernel support per convention. | Medium / medium |
| 14. Compare amendments by effective date for credit reviewers | Existing previews restrict rate and maturity changes. Add an amendment to future fee terms with an explicit period-boundary election. | Prior obligations match bit for bit. Reject mid-period changes without a split-accrual method. Requires revision identity and an unchanged original. | Medium / medium |
| 15. Retain editable drafts for teams | Browser state and caller-retained files do not provide authorized team access. Store scoped hypothetical draft revisions with optimistic concurrency. | Concurrent edits yield explicit conflicts and prior drafts reopen. Defer pending scope, retention and write-permission ownership. | High / medium |
| 16. Project committed credit availability for treasury | A commitment charge needs an undrawn base. Model one non-revolving facility with explicit limit, dated draws and reductions. | Opening undrawn plus commitment changes less draws reconciles every period. Refuse revolving or ambiguous same-day event precedence. Requires financing state owner. | High / high |
| 17. Match expected fees to remittances for servicing teams | A generated fee does not confirm payment. Extend the lending fulfillment reader for an authorized obligation identifier and actual remittance allocation. | Partial settlement leaves a visible residual. A duplicate confirmation has no new effect. Defer until authoritative obligation mapping exists. | High / medium |
| 18. Preview a contingent redemption for investment analysts | A call right alone cannot specify payment. Feed explicit hypothetical exercise selection and eligible notice terms to the engine from an arrangement preview. | Maturity survives in the base case. A valid hypothetical selection changes only the scenario. Reject unsupported notice, exercise basis or valuation. | Medium / medium |
| 19. Overlay obligations on a treasury scenario for treasurers | Offers cannot be treated as available cash. Reuse a treasury scenario read model with hypothetical payments tagged by source and currency. | Scenario cash changes by exactly the signed modeled amounts. Posted cash and base forecast are identical before and after. Depends on treasury ownership and overlap review. | Medium / medium |
| 20. Price eligible cashflows on a governed curve for valuation analysts | A comparison discount rate supplies an analytical PV. A separately owned valuation adapter would need curve date, currency, spread basis and discount method. | Reconcile a fixed deterministic bullet PV to independent discount factors. Refuse embedded options, incomplete fee legs and unresolved credit assumptions. | High / medium |
| 21. Screen fees for accounting readiness for controllers | Contractual fee lines have amounts but lack policy and recognition evidence. Report missing policy, instrument classification and event evidence to accounting. | A synthetic fee yields a readiness report and zero journals. Reject any implementation that automatically selects a recognition convention. | Medium / medium |
| 22. Group linked legs by native currency for structured-finance analysts | Linked USD and EUR receipts cannot be meaningfully summed at par. Create a read-only grouping of separately supported obligations. | Both legs reconcile in their native currencies. Refuse a reporting total absent dated FX methodology and a pinned rate. Depends on durable linked identities. | High / medium |
| 23. Share literal financial fixtures across clients for engineers | Competing numerical conventions are hard to see in serialized definitions. Maintain immutable inputs and hand-derived expected outputs read by API/client tests. | One fee scenario checks component amounts, sign, period identity and source version. Reject expectations generated from the production engine. | Low / low |
| 24. Locate a break-even fee rate for credit analysts | Two proposals can have materially different fee bases. Solve the annual fee that equalizes two modeled PVs at a disclosed discount rate. | One fixed schedule with a positive discounted fee base yields a unique solution which reproduces both PVs. Reject nonlinear contingencies, incompatible currencies or a zero base. | Medium / low |

## Ranking and sequencing

Scores are judgments on a 1–5 scale. Higher is better. The columns cover financial defensibility, user value, extensibility, downstream usefulness, infrastructure reuse, delivery ease, maintenance ease and confidence in that order. Ranking favors an observable user outcome and completion of its dependencies. It does not count the same work twice.

| Rank | Candidate | Scores | Reason |
| --- | --- | --- | --- |
| 1 | Accrue fees on opening principal | 5 / 5 / 4 / 5 / 5 / 4 / 4 / 5 | Changes the answer for an identifiable class of hypothetical loans, with independent arithmetic and an existing comparison consumer. |
| 2 | Protect exports from partial economics | 5 / 4 / 5 / 5 / 5 / 5 / 5 / 5 | A downstream caller could otherwise receive a loan projection missing its charges. Include with the fee increment. |
| 3 | Explain each fee | 5 / 5 / 4 / 4 / 5 / 5 / 5 / 5 | Period-level evidence lets a reviewer check the charge, date and rate. Include with the fee increment. |
| 4 | Reopen a portable draft | 5 / 4 / 4 / 4 / 5 / 4 / 5 / 4 | Next independent batch. Use the source-generated definition and existing validation before adding shared storage. |
| 5 | Replay an arrangement evidence package | 5 / 4 / 5 / 4 / 4 / 3 / 3 / 4 | Pair with portable drafts once dependency snapshots and builder-level output verification are specified. |
| 6 | Author explicit principal installments | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 4 | Unlocks an already modeled repayment structure after the draft workflow can retain all rows. |

The selected increment uses existing comparison for candidate 8 and literal regression examples from candidate 23. A dedicated break-even solver remains an experimental idea. Revolving facilities, commitment fees and tranches require balance and event semantics beyond this increment. Treasury, servicing and accounting integrations require authoritative sources in their own domains before their outputs can influence actual cash, receivables or journals.

## Decision at baseline `9e6cb407` (2026-12-14): contingent and observation-dependent economics

The opening-balance fee, portable evidence and replay increments above have landed. Two gaps remained
in the [scenario review](financial-arrangement-economics-assessment.md): a retained call right could
not be examined at all (the projection always runs to maturity), and a blocked floating projection
reported one engine refusal rather than the set of observations the analyst must supply. The shared
engine already prices hypothetical exercise selections (`SelectedCashFlowExercise`) and owns reset
selection, so both are reachable without a new calculation path.

| Rank | Candidate | Scores | Decision |
| --- | --- | --- | --- |
| 1 | 18. Preview a contingent redemption | 5 / 5 / 4 / 4 / 5 / 4 / 4 / 5 | Selected. One whole call per eligible date through the engine's exercise path, premium as its own line, deltas against maturity, PV and effective rate. Periodic/exit fees refused. |
| 2 | 10. List missing floating observations | 5 / 4 / 4 / 4 / 5 / 5 / 5 / 5 | Selected. Per-reset status from the engine's accrual periods and curve-selection rules; tests prove agreement with the engine's blockers. |
| 3 | 5. Explain comparison differences by period | 5 / 4 / 3 / 4 / 5 / 4 / 4 / 4 | Next. Aggregate deltas exist; per-date reconciliation is additive. |
| 4 | 11. Rate collar stress grid | 4 / 4 / 3 / 3 / 5 / 4 / 4 / 4 | Deferred. Needs comparable curve assumptions per shift. |
| 5 | 7. Author explicit principal installments in the browser | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 4 | Deferred to a browser-focused batch. |
| 6 | 19. Overlay obligations on a treasury scenario | 4 / 5 / 4 / 5 / 3 / 2 / 3 / 3 | Deferred. Needs treasury ownership; open PR #4253 touches asset-liability funding. |

Rejected for this batch: partial calls and puts (no builder terms or lot evidence), notice-period
modeling (no notice terms in the definition), option value or yield-to-worst labelling (no volatility
or price input; the effective rate is an analytical measure from a par advance), and assuming periodic
or exit fee treatment on early redemption (the agreement is unspecified).

## Run at baseline `47605037`: explain timing and lay obligations on one ladder

**Decision.** Add a period-level comparison and a multi-arrangement obligation ladder. Both read the previews that already produce the summary totals, so neither adds a second calculation path.

**Active work considered.** #4275 (open at this run's baseline; merged before this PR) adds hypothetical call scenarios and a fixing-requirement inventory. It touches the builder, models, templates and engine. This run therefore avoided those files, apart from additive routes and one panel mount. #4253 (asset-liability funding proposals) owns account-level treasury use. The ladder here stays a hypothetical, arrangement-only read and does not enter account forecasts.

### Opportunities considered this run

| # | Opportunity | Smallest useful increment | Reason to decline or defer |
| --- | --- | --- | --- |
| 1 | Explain comparison deltas by payment date | Per-date component amounts and deltas from the summary previews, reconciled to the total deltas | Selected |
| 2 | Show when an alternative overtakes the baseline | Running net delta, first divergence date, sign changes, largest excess and shortfall | Selected with 1 |
| 3 | Lay several arrangements on one obligation ladder | Native currency × month, quarter or year × certainty, with lender and borrower directions | Selected |
| 4 | Distinguish curve-dependent from contractual interest | Classify from the builder's existing rate-basis provenance (`Fixing:` vs `ForwardCurve:`) | Selected with 3 |
| 5 | Include the forward-start principal advance | One advance line on a start date on or after the as-of date | Selected with 3; the builder emits no disbursement line |
| 6 | Treasury overlay on account cash forecasts | Hypothetical lines tagged by source in the treasury read model | Defer to #4253 and treasury ownership |
| 7 | Call scenarios in evidence packets | Retain selected scenarios beside the base preview | Depends on #4275 |
| 8 | Browser authoring of explicit principal installments | Dated repayment editor bound to builder validation | Touches the builder form that #4275 also edits |
| 9 | Rate collar stress grid | Hypothetical reference shocks under the existing all-in floor and cap | Depends on #4275's fixing inventory |
| 10 | Reporting-currency ladder | Dated FX pins and a stated conversion method | Needs an FX methodology owner; refused for now |
| 11 | Maturity concentration over governed holdings | Bucket principal from portfolio projections | Needs portfolio lineage, not hypothetical definitions |
| 12 | Break-even fee or rate solver | Solve one term equalizing two PVs | Experimental; analytical PV only |
| 13 | Prepayment amendment preview | Partial prepayment through the engine's prepayment path | Needs a recast or preserve-payments election in the arrangement contract |
| 14 | Amortizing maturity amendment | Recast remaining installments | Needs an explicit recast methodology |
| 15 | Shared literal fixtures across clients | One JSON fixture read by C# and browser tests | Low value until a second client (WPF) consumes the routes |
| 16 | WPF parity for arrangement analysis | Desktop view over the same endpoints | Windows-only validation; follow-up |

### Ranking

Scores use 1–5 for financial defensibility, user value, extensibility, downstream use, reuse, delivery ease, maintenance ease and confidence, in that order.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Explain comparison deltas by date (with 2) | 5 / 5 / 4 / 4 / 5 / 5 / 5 / 5 |
| 2 | Multi-arrangement obligation ladder (with 4 and 5) | 5 / 5 / 4 / 5 / 5 / 4 / 4 / 5 |
| 3 | Call scenarios in evidence packets | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 4 |
| 4 | Explicit principal installment authoring | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 4 |
| 5 | Treasury overlay | 4 / 5 / 4 / 5 / 4 / 3 / 3 / 3 |

**Next batch:** call scenarios in evidence packets plus explicit-installment authoring, once #4275 lands. Then the treasury overlay, if #4253 establishes the account forecast seam.

## Run at baseline `5d49f4b7` (2026-12-15): voluntary prepayment terms and scenarios

**Decision.** Add a contractual prepayment right with an optional early-repayment fee, and a hypothetical prepayment scenario beside the contractual schedule. The shared engine already applies dated `Amount` prepayments with an explicit `PreservePayments` or `Recast` policy and charges `PrepaymentPenaltyRate` on prepaid principal, so no new calculation path was needed. The previous run deferred a prepayment preview because the arrangement contract had no recast election; this run makes that election a required request field instead of a default.

**Active work considered.** The open PRs at this baseline (#4229, #4311, #4312, #4337–#4341) touch brokerage discovery, treasury settlement evidence, repository consolidation and decision studies. None touches `src/Meridian.Contracts/CashFlows/`, the arrangement endpoints or the builder components.

### Opportunities considered this run

| # | Opportunity | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | State a prepayment right and early-repayment fee | Optional definition term mapped onto the engine's existing stream fields; omitted from JSON when absent | Selected |
| 2 | Project a voluntary prepayment | Dated amounts on scheduled payment dates through the engine's amount prepayment, with a required preserve/recast election | Selected with 1 |
| 3 | Refuse clipped prepayments | Compare the engine's applied amount with the request; refuse instead of reporting a smaller prepayment | Selected with 2 |
| 4 | Browser authoring of the right and the scenario | Builder fieldset plus a scenario panel over the new route | Selected with 1–2 |
| 5 | Prepayment between payment dates | Needs an accrued-interest settlement election (paid with the prepayment or on the next date) | Deferred: the definition carries no such term |
| 6 | Periodic and exit fees under prepayment | Needs stated truncation or acceleration | Refused, as for calls |
| 7 | Behavioural prepayment speeds on arrangements | CPR/SMM/PSA assumptions through the same engine path | Deferred: assumption governance and evidence versioning |
| 8 | Make-whole or step-down prepayment fees | Dated fee schedule or discounted make-whole | Deferred: needs separate fee methodology |
| 9 | Prepayment scenarios in evidence packets | Retain elections and scenario output beside the base preview | Next; the packet format retains the base preview only |
| 10 | Explicit principal installment authoring in the browser | Dated repayment editor bound to builder validation | Still deferred |
| 11 | Treasury overlay of hypothetical obligations | Tagged hypothetical lines in a treasury scenario | Still deferred to treasury ownership |
| 12 | WPF parity for arrangement scenarios | Desktop view over the same routes | Windows-only validation; follow-up |

### Ranking

Scores use 1–5 for financial defensibility, user value, extensibility, downstream use, reuse, delivery ease, maintenance ease and confidence, in that order.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Prepayment right and scenario (1–4) | 5 / 5 / 4 / 4 / 5 / 4 / 5 / 5 |
| 2 | Scenarios in evidence packets | 5 / 4 / 4 / 4 / 5 / 3 / 4 / 4 |
| 3 | Explicit installment authoring | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 4 |
| 4 | Accrued-interest election for mid-period prepayment | 4 / 4 / 4 / 3 / 4 / 3 / 4 / 3 |
| 5 | Treasury overlay | 4 / 5 / 4 / 5 / 3 / 2 / 3 / 3 |

**Next batch:** retain call and prepayment scenarios in evidence packets, then explicit-installment authoring.


## Run at baseline `0c2a2b73` (2026-12-16): holder puts and the floating-rate shift grid

**Decision.** Add holder put rights to the fixed-rate bullet template, with hypothetical put scenarios. Also add a floating-rate shift grid that separates the floor and cap effect period by period. Neither adds a calculation path. The engine already prices `Put` exercises the same way as calls and already shifts projected resets by ±100/200/300 bp. Call and put scenarios now share one side-generic implementation in `FinancialArrangementScenarios.RunExerciseScenarios`. The floor and cap effect is the engine's own interest with and without the stated bounds, so no rate arithmetic is duplicated.

**Active work considered.** Open PR #4410 (this routine's previous run) retains call and prepayment scenarios in evidence and adds explicit-installment authoring. It touches the evidence files, the endpoints file, the workbench service, the builder component, the shared browser types and this document. This change adds new files for its contracts, API client, types and panel. It makes additive edits to the shared files, so the two can merge in either order. Separately, #4377 owns revolving facility preview in Lending, #4374 owns CD accrual comparison and #4408 owns brokerage decision studies. None of them touches the builder contracts.

**Scenario findings.**

| Scenario | Finding at baseline | Consequence |
| --- | --- | --- |
| A bond carries a holder put | The engine has a `Put` side; the builder had no term for it, so a put could not be represented | Add `puts` (omitted when absent) mapped to engine `Put` entries |
| A put exists but has not been exercised | Must not change the contractual projection | Base case unchanged; capability `PutOptionality: Partial`; ladder lists it as a contingency |
| A put below par | The engine's premium is clean price less principal, which is negative below par | Report it as a negative `RedemptionPremium` line, not netted into principal |
| A bond is callable and puttable | Exercise entries are per side | Scenarios filter by side; a call scenario never shows a put and vice versa |
| A floater has an all-in floor that binds only under downward shifts | The single preview and `RateScenario` show interest but not which bound changed it | Grid reports `unboundedInterest` and `boundEffect` per period from a bounds-removed engine run |
| A rate exactly at the floor | A difference-based label would otherwise be ambiguous | Zero effect is reported as `None`; documented with the −100 bp fixture |
| A floater has no pinned curve | Engine blocks `ForwardCurveMissing` | Grid refused with `BaseCaseNotCalculated`; zero never substituted |
| Every period in view is observed | Shifts cannot change interest | `NoProjectedResets` info; all deltas zero |

### Opportunities considered this run

| # | Opportunity (beneficiary) | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | Represent holder puts (fixed-income analysts) | Optional `puts` term mapped to the engine's Put side | Selected |
| 2 | Project hypothetical puts (investment analysts) | Side-generic scenario path shared with calls | Selected with 1 |
| 3 | Floating-rate shift grid (lenders, treasury) | All engine parallel shifts in one response | Selected |
| 4 | Floor and cap attribution (credit reviewers) | Bounded less unbounded engine interest per period | Selected with 3 |
| 5 | Browser authoring of puts, put scenarios and the grid with a curve pin | One new panel reusing `ExactCurveInputs` | Selected |
| 6 | Retain put scenarios and shift grids in evidence packets | Extend #4410's v2 packet | Next, after #4410 lands |
| 7 | Opening-balance fees in portable evidence | Fee-complete engine contract or fee-line replay | Deferred (named next by #4410) |
| 8 | Accrued-interest election for mid-period prepayment | New contractual term | Deferred: contractual term owner |
| 9 | Puts on loan templates (lender acceleration rights) | Put entries on amortizing streams | Deferred: partial-balance semantics on amortizing schedules |
| 10 | Notice periods for calls and puts | Engine notice bounds through builder terms | Deferred: needs a business-day notice election in the definition |
| 11 | Make-whole calls | Engine make-whole terms with a pinned benchmark | Deferred: benchmark governance and valuation owner |
| 12 | Explicit-path rate stress (`Stress`) | User rate path per reset | Deferred: assumption governance |
| 13 | Reference-rate-only floors | Engine bound on the reference before spread | Deferred: needs an engine change and its own methodology |
| 14 | Rate-shift grid on the obligation ladder | Shifted interest by bucket | Deferred: needs a ladder per scenario and aggregation rules |
| 15 | Break-even spread solver | Solve the spread equalizing two analytical PVs | Experimental |
| 16 | Put-adjusted yield ("yield to worst" for holders) | Min/max over scenario effective rates | Rejected: implies exercise behaviour the builder does not model |
| 17 | Amendment preview of floating spread | Effective-dated spread revision | Deferred: engine has no spread steps |
| 18 | WPF parity for builder panels | Desktop views over the same routes | Deferred: Windows-only validation |
| 19 | Treasury overlay of hypothetical obligations | Tagged lines in a treasury scenario | Deferred to treasury ownership |
| 20 | Governed-curve valuation adapter | Discount eligible cash on a pinned discount curve | Deferred: valuation ownership and credit basis |
| 21 | Accounting readiness for fees | Missing policy report, zero journals | Deferred: accounting policy owner |
| 22 | Server-side drafts | Scoped hypothetical drafts with concurrency | Deferred: retention and permission ownership |

## Run at baseline `12b147e5` (2026-12-16): recorded revision history

**Decision.** Add a recorded revision history over the existing amendment preview. Each amendment
keeps its recording date beside its effective date. Terms can be reconstructed as known on any
recording date, and each cash line names the revision that set it. An amendment cannot restate cash
already due when it was recorded. Before this run an amendment could be previewed once against the
original only. Nothing retained a sequence of changes or when each change became known, and the
browser had no amendment surface. The shared engine and `PreviewAmendment` already owned the
calculation and the history-rewrite rule, so no new calculation path was needed.

**Active work considered.** #4410 covers retained call and prepayment scenarios in evidence and
explicit installment authoring. #4415 covers holder puts, put scenarios and a rate-shift grid.
#4377 covers the revolving facility preview in Direct Lending. #4410 and #4415 edit the builder,
models, templates, evidence and builder form, so this run uses new files. It adds one route, one
interface member, one form mount and additive documentation.

### Opportunities considered this run

| # | Opportunity | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | Record a sequence of amendments with recording dates | Apply recorded amendments in order through the amendment preview | Selected |
| 2 | Reconstruct terms as recorded on a date | Select the latest revision recorded on or before the date | Selected with 1 |
| 3 | Refuse restatement of cash already due | Reject deltas dated before the recording date | Selected with 1 |
| 4 | Attribute each cash line to its governing revision | Latest revision whose dated change touched the line | Selected with 1 |
| 5 | Idempotent resubmission of a revision | Identical identifier and content applied once; a conflicting identifier refused | Selected with 1 |
| 6 | Browser amendment and history authoring | Panel below a calculated preview over the new route | Selected with 1–4 |
| 7 | Amend fee terms at a period boundary | Fee change with an explicit boundary election | Deferred: touches the fee model #4410 and #4415 also edit |
| 8 | Recast an amortizing schedule on a maturity change | Stated recast election and engine recast | Deferred: no recast methodology for maturity changes |
| 9 | Floating spread amendment | Dated spread step in the engine | Deferred: no dated spread step in the engine contract |
| 10 | Revision history in portable evidence | Retain revisions in a packet version | Next: after #4410's version-2 packet lands |
| 11 | Server-side retained revision drafts | Scoped store with optimistic concurrency | Deferred: needs write permission, retention and scope ownership |
| 12 | Compare two recording dates | Deltas between two terms-in-force views | Low value; two calls already answer it |
| 13 | Accounting readiness for a backdated amendment | Report affected accrual periods with zero journals | Deferred: needs accounting policy ownership |
| 14 | Accrued-interest election for mid-period prepayment | Definition term for settlement timing | Deferred: edits the definition #4410/#4415 also edit |
| 15 | Treasury overlay of hypothetical obligations | Tagged lines in a treasury scenario | Still deferred to treasury ownership |
| 16 | WPF parity for arrangement analysis | Desktop view over the same routes | Windows-only validation; follow-up |
| 17 | Multi-currency linked legs | Grouped legs per native currency | Ladder already separates currencies; durable links still missing |
| 18 | Commitment fee on a non-revolving facility | Undrawn base from dated draws | Defer to #4377's facility model |
| 19 | Break-even rate or fee solver | Solve one term to equalize two PVs | Experimental; analytical PV only |
| 20 | Shared literal fixtures across clients | One JSON fixture read by C# and browser tests | Low value until WPF consumes the routes |

### Ranking

Scores use 1–5 for financial defensibility, user value, extensibility, downstream use, reuse, delivery ease, maintenance ease and confidence, in that order.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Holder puts and put scenarios (1–2) | 5 / 4 / 5 / 4 / 5 / 5 / 5 / 5 |
| 2 | Shift grid with floor/cap attribution (3–4) | 5 / 5 / 4 / 4 / 5 / 4 / 4 / 5 |
| 3 | Browser panel with curve pin (5) | 5 / 4 / 3 / 4 / 5 / 4 / 4 / 4 |
| 4 | Retain put and shift results in evidence (6) | 5 / 4 / 4 / 4 / 5 / 3 / 4 / 4 |
| 5 | Opening-balance fees in evidence (7) | 4 / 4 / 4 / 4 / 4 / 3 / 3 / 3 |
| 6 | Notice periods for calls and puts (10) | 4 / 3 / 4 / 3 / 5 / 3 / 4 / 4 |

**Engineering economics.** Puts needed no new engine behaviour. The work was one optional term, one mapping, validation and a side parameter on existing scenario code. The marginal cost of the next exercise-style right (for example notice periods) is now a builder term, not a second scenario implementation.

**Next batch:** once #4410 lands, retain put scenarios and shift grids in evidence packets. Then decide the opening-balance fee export question #4410 deferred.

| 1 | Recorded revision history with terms as recorded (1–6) | 5 / 5 / 4 / 4 / 5 / 5 / 5 / 5 |
| 2 | Revision history in portable evidence | 5 / 4 / 4 / 4 / 5 / 3 / 4 / 4 |
| 3 | Fee amendment at a period boundary | 4 / 4 / 4 / 3 / 4 / 3 / 4 / 4 |
| 4 | Amortizing recast on maturity change | 4 / 4 / 4 / 3 / 4 / 3 / 3 / 3 |
| 5 | Treasury overlay | 4 / 5 / 4 / 5 / 3 / 2 / 3 / 3 |

**Next batch:** retain revision histories in portable evidence, after #4410 lands, then fee amendments at a period boundary.

## Run at baseline `c5390856` (2026-12-20): reference-rate floors and caps, and dated spread steps

**Decision.** Calculate a floor or cap on the reference rate alone, and dated contractual spread steps, through the shared engine. The builder already had a `floorCapBasis` election but refused `ReferenceRate`, so a SOFR-floor loan (a common leveraged-loan and private-credit term) could not be modeled. The two bases give different interest whenever the bound is reached. With a 2% fixing, 1% spread and 4% floor, the reference basis pays 5% and the all-in basis pays 4%. Spread steps (margin step-ups) were deferred because the engine had no dated spread. Both are engine terms on the floating stream, so every existing floating consumer picks them up without new calculation code: the preview, comparison, fixing inventory, rate-shift grid, obligation ladder, evidence replay and the account asset-liability analysis that previews arrangement definitions.

**Overlaps.** Open #4428 (PIK and break-even) and #4410 (retained scenarios, installment authoring) also edit `FinancialArrangementBuilder.cs`, `FinancialArrangementModels.cs`, `FinancialArrangementTemplates.cs` and `financial-arrangement-builder.tsx`. This batch edits different members of those files, and puts new tests in new files. #4377 (facility preview) and #4451 (backend rule consolidation) touch Direct Lending, not the arrangement engine.

**Compatibility.** The engine pins input hashes of serialized contracts, and the builder hashes definitions. `ReferenceFloor`, `ReferenceCap`, `SpreadSteps` (engine) and `spreadSteps` (definition) are written only when stated. The pinned-hash engine test still passes unchanged, and a new test asserts the members are absent from contracts and definitions that do not state them.

### Opportunities considered this run

| # | Opportunity | Methodology and owner | Disposition |
| --- | --- | --- | --- |
| 1 | Reference-rate floor/cap in the engine | Bound the reference before spread; engine owns rates | Implemented |
| 2 | Lift the builder's `FloorCapBasisUnsupported` refusal | Map the basis to engine all-in or reference bounds, never both | Implemented |
| 3 | Dated spread steps (margin step-ups) | Engine slices at step dates; builder requires accrual-start dates and a reason | Implemented |
| 4 | Fixing inventory: bound label and spread in force | Same order as the engine; `ReferenceFloor`/`ReferenceCap` labels | Implemented |
| 5 | Shift-grid attribution of reference floors | Existing unbounded-comparison run; methodology text updated | Implemented (no new code path) |
| 6 | Browser basis selector and one spread step row | Exact decimal text; absent when not entered | Implemented |
| 7 | Separate bounds on both the reference and the all-in rate | Needs a second floor/cap pair in the definition | Deferred: no requirement yet, and it doubles the attribution surface |
| 8 | Mid-period spread change | Needs a stated split-accrual method | Deferred: refused with `SpreadStepNotOnAccrualStart` |
| 9 | Ratings- or leverage-based margin grids | Spread selected by an observed covenant metric | Deferred: needs an observation source and governance; steps cover dated schedules only |
| 10 | Spread amendments as recorded revisions | Revision history over spread steps | Deferred: revisions are fixed-rate only; a spread amendment is still a new definition |
| 11 | Security Master floating bonds with a reference-floor basis | Declared bond legs bound the all-in rate | Deferred: payload has no basis term; ambiguous legacy floors must not be reinterpreted |
| 12 | Floor option value (the floor's fair value) | Caplet/floorlet pricing with a volatility surface | Rejected for this batch: valuation owner and volatility governance |
| 13 | WPF parity for the basis and step inputs | Desktop builder over the same route | Deferred: Windows-only validation |
| 14 | Retain spread steps in portable evidence | Already carried: the definition is the packet's term set | No change needed |
| 15 | Treasury overlay of hypothetical obligations | #4253 merged; account ALM previews arrangement definitions | Still deferred: governed forecast must not include hypothetical cash |

### Ranking

Scores use 1–5 for financial defensibility, user value, extensibility, downstream use, reuse, delivery ease, maintenance ease and confidence, in that order.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Reference-rate floors and caps (1–2, 4–5) | 5 / 5 / 4 / 5 / 5 / 5 / 5 / 5 |
| 2 | Dated spread steps (3–4) | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 5 |
| 3 | Browser inputs (6) | 5 / 4 / 3 / 3 / 5 / 5 / 4 / 5 |
| 4 | Margin grids on observed metrics (9) | 4 / 4 / 4 / 3 / 3 / 2 / 3 / 3 |
| 5 | Spread amendments as revisions (10) | 4 / 3 / 4 / 3 / 4 / 3 / 4 / 4 |

**Engineering economics.** The engine change is two helpers (`BoundReference`, `SpreadBpsOn`) and one validation block; every floating consumer reuses them. The next floating term, for example a margin grid, only has to choose which spread is in force on a date.

**Next batch:** once #4410 and #4428 land, retain shift grids and put scenarios in evidence packets. Then consider margin grids over a governed covenant observation.

## Run at baseline `d85b713d` (2026-12-16): payment-in-kind interest and break-even terms

**Decision.** Add a payment-in-kind (PIK) interest component to the existing bullet templates and a break-even term solver over the existing comparison. The shared engine already capitalizes a fixed share of each period's interest (`PikFraction`), but no arrangement could state it, so PIK notes and PIK bullet loans needed either a new instrument path or could not be described at all. The comparison already reports what two offers cost; it could not say what one offer would have to charge to match the other. Both reuse existing calculation owners: the engine owns accretion, and every break-even evaluation is a full builder preview discounted with the comparison's own present value.

**Active work considered.** Open PRs from this routine touch the arrangement layer: #4410 (scenarios in evidence, explicit installments), #4415 (holder puts, put scenarios, rate-shift grid) and #4421 (recorded revision history). #4377 previews revolving facilities in direct lending; #4378 traces cash forecast impacts. This run avoids their files apart from additive lines in the builder, models, templates, endpoints, routes, workbench and builder form, and puts its logic in new files (`FinancialArrangementCapitalizedInterest.cs`, `FinancialArrangementBreakEven.cs`, a new panel and new tests). It deliberately avoids puts, revisions, scenario evidence, rate shifts and installment authoring.

### Component capability matrix (changes this run)

| Component | Representation | Validation | Cash flows | Comparison / PV | Evidence replay | Accounting | Browser authoring |
| --- | --- | --- | --- | --- | --- | --- | --- |
| PIK interest (bullet, fixed or floored floating) | Demonstrated | Demonstrated | Demonstrated | Demonstrated (cash only) | Demonstrated | Unsupported (stated) | Demonstrated |
| PIK with amortization, calls, puts, prepayment or toggles | Refused | Demonstrated (refusal) | Unsupported | Unsupported | n/a | Unsupported | Hidden |
| Break-even fixed rate, spread or upfront fee | n/a (analysis) | Demonstrated | Uses preview | Demonstrated | Solved definition is replayable | Unsupported | Demonstrated |

### Opportunities considered this run

| # | Opportunity (beneficiary) | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | State payment-in-kind interest (credit analysts, private-credit lenders) | Optional share term mapped to the engine's PIK fraction; bullet only | Selected |
| 2 | Refuse ambiguous PIK combinations (reviewers) | Typed refusals for amortization, calls, prepayment, negative coupons, unfloored floaters | Selected with 1 |
| 3 | Solve a break-even coupon (borrowers comparing offers) | Bisection over full previews with the comparison PV | Selected |
| 4 | Solve a break-even spread (floating offers) | Same solver on the floating spread | Selected with 3 |
| 5 | Solve a compensating upfront fee (lenders pricing a lower coupon) | Start-date PV gap at the cent | Selected with 3 |
| 6 | Browser authoring of PIK and the break-even panel | Builder field plus a panel beside the obligation ladder | Selected with 1–5 |
| 7 | PIK toggle (borrower elects cash or PIK per period) | Dated elections as hypothetical scenarios | Deferred: needs an election model and evidence of elections |
| 8 | PIK with amortization | Stated treatment of capitalized amounts in installments | Deferred: contract term absent |
| 9 | Accreted-par call prices for PIK notes | Call price basis on accreted principal | Deferred: engine supports accreted value; builder has no basis term |
| 10 | Short or long first stubs in authoring | Expose `FirstRegularDate` with kernel diagnostics | Next: conventions already pass through to the engine |
| 11 | Delayed-draw term loans with commitment fees | Dated draws and an undrawn base | Deferred: overlaps #4377 facility preview; needs a drawdown owner |
| 12 | Break-even on two terms (rate and fee frontier) | A one-dimensional frontier of rate versus fee | Deferred: experimental |
| 13 | Break-even on a governed curve instead of one rate | Discount on a pinned curve | Deferred: valuation ownership |
| 14 | Treasury overlay of hypothetical obligations | Tagged hypothetical lines in a treasury scenario | Still deferred to treasury ownership |
| 15 | Accounting-readiness screen for PIK and fees | Report missing policy, classification and event evidence | Deferred: needs accounting owner sign-off on fields |
| 16 | Multi-currency linked legs | Native-currency grouping with dated FX pins | Deferred: FX methodology owner |
| 17 | Step-up coupon template | Dated rate steps as contractual terms rather than amendments | Deferred: overlaps revision semantics in #4421 |
| 18 | Mid-period prepayment with accrued-interest election | Election term on the prepayment right | Deferred: definition carries no such term |
| 19 | Make-whole prepayment fee | Engine make-whole terms through the builder | Deferred: needs benchmark curve governance |
| 20 | Maturity concentration over governed holdings | Principal buckets from portfolio projections | Deferred: portfolio lineage |
| 21 | Shared literal fixtures across clients | One JSON fixture read by C# and browser tests | Deferred until WPF consumes the routes |
| 22 | WPF parity for the builder | Desktop view over the same routes | Windows-only validation; follow-up |

### Ranking

Scores use 1–5 for financial defensibility, user value, extensibility, downstream use, reuse, delivery ease, maintenance ease and confidence, in that order.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | PIK interest with explicit refusals (1–2) | 5 / 5 / 5 / 4 / 5 / 5 / 5 / 5 |
| 2 | Break-even rate, spread and fee (3–5) | 5 / 5 / 4 / 4 / 5 / 4 / 4 / 5 |
| 3 | First-stub authoring | 5 / 4 / 4 / 3 / 5 / 4 / 4 / 4 |
| 4 | Accreted-par calls for PIK notes | 4 / 4 / 4 / 3 / 4 / 3 / 3 / 3 |
| 5 | Delayed-draw term loan | 4 / 5 / 4 / 4 / 3 / 2 / 3 / 3 |
| 6 | Accounting-readiness screen | 4 / 4 / 3 / 4 / 4 / 3 / 4 / 3 |

**Next batch:** first-stub authoring with kernel diagnostics, then accreted-par call pricing for PIK notes once a call price basis term is agreed.

**Merge note (2026-12-21).** Merged after the holder-put and reference-rate floor runs landed. PIK is also refused with holder puts (a put price in percent of par has the same original-or-accreted ambiguity as a call price), and a floating PIK with a reference-rate floor needs the floor plus the lowest stated spread to be at least zero.

## Run at baseline `973cb6c9` (2026-12-16): retained scenarios and explicit-installment authoring

**Decision.** Retain the hypothetical call and prepayment scenarios in portable evidence, and let browser users author explicit principal installments. Both were the previous run's recommended next batch. Neither adds a calculation path. Retention recalculates the existing scenario functions from the packet's own terms and dependencies. The installment editor feeds the builder's existing `ExplicitSchedule` validation and the engine's principal schedule.

**Active work considered.** A scan of the files in all 32 open PRs at this baseline found none touching `src/Meridian.Contracts/CashFlows/`, the arrangement endpoints, the workbench service or the builder components. Nearby PRs #4377 (revolving facility preview in Lending), #4375 (Security Master economic examples), #4374 (CD accrual comparison) and #4378 (cash forecast investigation) own their own domains and do not share files with this change.

**Scenario findings that shaped the batch.**

| Scenario | Finding at baseline | Consequence |
| --- | --- | --- |
| A call is analysed, then the file is reopened | The packet kept only the base preview. The call analysis had to be repeated by hand, against whatever calendars were installed. | Retain the call selection and results; replay recalculates them from retained calendars. |
| A prepayment proposal is shared with a reviewer | The election (preserve or recast), amount and resulting deltas were lost on export. | Retain the selection with its required election; refuse a scenario the engine would clip. |
| A floating arrangement with pinned curves retains calls | Call scenarios run without curves, so their to-maturity case can differ from a curve-dependent preview. | Require the scenario's base output hash to equal the preview's; refuse otherwise. |
| A forged scenario has a recomputed digest | A digest proves internal consistency of bytes only. | Recalculate every scenario on replay; refuse with `EvidenceScenarioMismatch`. |
| An older installation opens a new packet | Strict unmapped-member handling refuses unknown members. | Version 2 for scenario packets fails closed on older readers; version 1 bytes stay unchanged. |
| A sculpted loan is entered in the browser | The builder hid `ExplicitSchedule`; only API callers could use it. | Add a dated row editor bound to server validation. |
| An explicit repayment falls between payment dates | The engine splits the accrual and pays the accrued interest on the next payment date (5,020 in the fixture). | Document and lock the existing methodology with a hand-worked test; no new rule. |
| An opening-balance fee arrangement retains a prepayment | Its preview deliberately withholds the engine contract override, so export is refused. | Keep the refusal; retaining a scenario must not bypass it. |

### Opportunities considered this run

| # | Opportunity (beneficiary) | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | Retain call scenarios in evidence (credit reviewers) | Selection + results in a v2 packet, recalculated on replay | Selected |
| 2 | Retain a prepayment scenario in evidence (lending analysts) | Selection with required election + results | Selected |
| 3 | Refuse forged or drifting scenarios (auditors) | Full-JSON comparison after recalculation; base output hash binding | Selected with 1–2 |
| 4 | Author explicit principal installments in the browser (loan structurers) | Dated row editor; server validation unchanged | Selected |
| 5 | Show retained scenarios on reopen (reviewers) | Read-only tables after server reproduction | Selected with 1–2 |
| 6 | Opening-balance fees in portable evidence | Fee-complete engine contract or fee-line replay without an override | Deferred: needs a reviewed export-override decision |
| 7 | Several prepayment scenarios per packet | List of selections | Deferred: one scenario per packet answers the review need; grows file size |
| 8 | Prepayment between payment dates | Accrued-interest settlement election on the definition | Deferred: needs a contractual term |
| 9 | Make-whole and step-down prepayment fees | Dated fee schedule or discounted make-whole | Deferred: fee methodology owner |
| 10 | Behavioural prepayment speeds (CPR/SMM) on arrangements | Assumption set through the engine's speed path | Deferred: assumption governance |
| 11 | Rate collar stress grid | Hypothetical reference shocks under existing floor/cap | Deferred: comparable curve assumptions per shift |
| 12 | Treasury overlay of hypothetical obligations | Tagged lines in a treasury scenario | Deferred to treasury ownership (#4378 area) |
| 13 | WPF parity for builder, scenarios and evidence | Desktop views over the same routes | Deferred: Windows-only validation |
| 14 | Server-side draft retention | Scoped hypothetical drafts with concurrency | Deferred: retention and permission ownership |
| 15 | Amendment preview of fee terms | Effective-dated fee change at a period boundary | Deferred: revision identity for fees |
| 16 | Revolving facility drawdowns and commitment fees | Undrawn-balance model | Out of scope: #4377 owns facility preview in Lending |
| 17 | Multi-currency linked legs | Native-currency grouping without FX | Deferred: durable linked identities |
| 18 | Puts and partial calls | Holder-side exercise and partial amounts | Deferred: no builder terms or lot evidence |
| 19 | Break-even rate or fee solver | Solve one term equalizing two analytical PVs | Experimental |
| 20 | Shared literal fixtures across C# and browser | One JSON fixture read by both | Low value until WPF consumes the routes |
| 21 | Governed-curve valuation adapter | Discount eligible cash on a pinned curve | Deferred: valuation ownership and credit basis |
| 22 | Accounting readiness report for fees | Missing policy and evidence, zero journals | Deferred: accounting policy owner |
| 23 | Scenario comparison across two reopened packets | Diff two retained scenario sets | Next, once packets with scenarios exist in use |

### Ranking

Scores use 1–5 for financial defensibility, user value, extensibility, downstream use, reuse, delivery ease, maintenance ease and confidence, in that order.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Retained call and prepayment scenarios (1–3, 5) | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 5 |
| 2 | Explicit installment authoring (4) | 5 / 4 / 4 / 4 / 5 / 5 / 5 / 5 |
| 3 | Opening-balance fees in evidence (6) | 4 / 4 / 4 / 4 / 4 / 3 / 3 / 3 |
| 4 | Accrued-interest election for mid-period prepayment (8) | 4 / 4 / 4 / 3 / 4 / 3 / 4 / 3 |
| 5 | Scenario comparison across packets (23) | 4 / 3 / 3 / 3 / 5 / 4 / 4 / 4 |
| 6 | Treasury overlay (12) | 4 / 5 / 4 / 5 / 3 / 2 / 3 / 3 |

**Next batch:** decide how opening-balance fee arrangements can be exported. Either add a fee-complete engine contract, or allow fee-line replay without an override. Then add the accrued-interest settlement term that mid-period prepayment needs.

**Merge note (2026-12-21).** Merged after the holder-put, revision-history, reference-rate floor and payment-in-kind runs landed. Evidence packets retain call and prepayment scenarios only; put scenarios and the floating-rate shift grid are not retained. The explicit-installment draft field is optional, like the other fields added since, so drafts built before it existed stay assignable.

## Run at baseline `7572e5d5` (2026-12-22): delayed draws and commitment fees

**Decision.** Add a delayed-draw component: a non-revolving commitment advanced on stated dates, with a fee on the undrawn amount. One component serves a fixed and a floating template. Earlier runs ranked this work but deferred it to #4377. That PR has merged. It previews an actual Lending facility on one date and does not project a schedule, so it does not cover this need.

**Active work considered.** None of the open PRs at this baseline touches `src/Meridian.Contracts/CashFlows/` or the builder components. #4563 and #4545 change asset-liability analysis, so this run adds a separate test file there and leaves its source alone.

**Scenario findings that shaped the batch.**

| Scenario | Finding at baseline | Consequence |
| --- | --- | --- |
| A commitment fee is quoted | Representable, always refused: no undrawn balance existed | Compute the undrawn base from stated draws |
| Nothing is drawn at closing | The engine treated a zero balance as final repayment | A stream with a later advance is unfunded, not finished |
| A floating loan is unfunded in its first quarter | The fixing inventory listed every period | Leave out periods that end before the first draw |
| Several draws and fees precede repayment | The annual-cost solver assumed one advance, so its single answer was not guaranteed | Return a rate only when cumulative cash changes sign once |
| A delayed-draw loan is compared with a day-one loan | Lower total payments can hide a higher cost per amount borrowed | Warn, and point to effective annual cost |
| A draw follows the as-of date | Every fixed-rate amount was labelled contractual | Label draw-dependent amounts as resting on an assumed schedule |
| A repayment is dated on a draw date | No stated order | Refuse |
| An older file is reopened | New members could have changed its bytes | Every new member is omitted when absent |

### Component capability matrix (changes this run)

| Component | Representation | Validation | Cash flows | Comparison | Ladder | Evidence replay | Fair value / accounting | Browser authoring |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Dated draws, non-revolving | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Unsupported (stated) | Demonstrated |
| Commitment fee on undrawn amount | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Unsupported (stated) | Demonstrated |
| Draws with amortization formulas, prepayment, calls, puts or payment-in-kind | Refused | Demonstrated (refusal) | Unsupported | Unsupported | Unsupported | n/a | Unsupported | Hidden |
| Revolving re-borrowing, commitment reductions | Not represented | n/a | Unsupported | Unsupported | Unsupported | n/a | Unsupported | Hidden |

### Opportunities considered this run

| # | Opportunity (beneficiary) | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | Advance principal on dated draws (loan structurers) | Optional advances on the shared engine stream | Selected |
| 2 | Charge a fee on undrawn commitment (lenders, borrowers) | Day-count-weighted undrawn base from the engine's periods | Selected |
| 3 | Reconcile the commitment by period (reviewers) | Opening, drawn, expired and closing amounts | Selected with 2 |
| 4 | Share the component across fixed and floating loans (developers) | Two descriptors over one component | Selected |
| 5 | Solve annual cost with several advances (borrowers) | Uniqueness test before solving | Selected |
| 6 | Label draw-dependent obligations (treasury analysts) | A third certainty in the obligation ladder | Selected |
| 7 | Omit fixings for unfunded periods (operators) | Filter the inventory by first draw | Selected with 4 |
| 8 | Replay draws and fees (auditors) | Methodology version in the existing packet | Selected |
| 9 | Author draws in the browser (loan structurers) | Row editor and commitment table | Selected |
| 10 | Reduce or cancel a commitment on a date (treasury) | Dated reductions beside draws | Next |
| 11 | Compare draw schedules side by side (project finance) | Named schedules over one set of terms | Next: comparison already accepts them as separate definitions |
| 12 | Amortize after the draw period (construction lenders) | Equal principal from the first payment after termination | Next |
| 13 | Prepay a delayed-draw loan | Election on whether undrawn commitment also cancels | Deferred: contract term absent |
| 14 | Re-borrow repaid principal (corporate borrowers) | Revolving availability | Deferred: Lending owns facility state |
| 15 | Capitalize interest during construction | Interest funded from the commitment | Deferred: needs a funding-source term |
| 16 | Charge a fee on each draw | Percentage of each advance | Deferred: small; needs demand |
| 17 | Tier the commitment fee by utilization | Dated utilization bands | Deferred: test period undefined |
| 18 | Stub-period authoring | Expose the first regular date | Next: ranked third in the payment-in-kind run |
| 19 | Accreted-par calls on payment-in-kind notes | Call price basis term | Deferred: basis term absent |
| 20 | Overlay hypothetical draws on treasury cash | Tagged lines in a treasury scenario | Deferred: treasury ownership |
| 21 | Seed a hypothetical draw schedule from a serviced loan | Read-only copy of actual draws | Deferred: servicing history mapping |
| 22 | Desktop parity | WPF view over the same routes | Deferred: W8-WPF-PARITY-001 |

### Ranking

Scores use 1–5 for financial defensibility, user value, extensibility, downstream use, reuse, delivery ease, maintenance ease and confidence, in that order.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Draws with commitment fees and reconciliation (1–4) | 5 / 5 / 5 / 5 / 5 / 3 / 4 / 5 |
| 2 | Correct annual cost and ladder labels for draws (5–6) | 5 / 4 / 4 / 5 / 5 / 4 / 4 / 5 |
| 3 | Amortize after the draw period (12) | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 4 |
| 4 | Commitment reductions (10) | 5 / 4 / 4 / 4 / 5 / 4 / 4 / 4 |
| 5 | First-stub authoring (18) | 5 / 4 / 4 / 3 / 5 / 4 / 4 / 4 |
| 6 | Revolving re-borrowing (14) | 4 / 5 / 4 / 4 / 3 / 2 / 2 / 3 |

**Next batch:** amortization after the draw period and dated commitment reductions. Both extend this component without a new calculation path.

## Run at baseline `4d10abd3` (2026-12-22): amortization after the draw period and commitment reductions

**Decision.** Let a delayed-draw loan amortize once drawing ends, and let its undrawn commitment be cancelled on stated dates. This was the previous run's recommended next batch. Two smaller items complete the same loan: a floating loan can now be interest-only before it amortizes, and the browser can author a short first period. None adds a calculation path. The builder already turned interest-only periods into an explicit schedule, so the only change there is to divide what was drawn instead of the stated principal.

**Active work considered.** None of the open PRs edits `src/Meridian.Contracts/CashFlows/` or the arrangement components.

**Architecture check.** A new repayment kind for "after the draw period" was rejected. The existing interest-only kind already states when repayment starts, and one rule (start after the commitment terminates) makes it safe with draws. A reduction was not modeled as a negative draw, because a draw moves cash and a reduction does not.

**Scenario findings that shaped the batch.**

| Scenario | Finding at baseline | Consequence |
| --- | --- | --- |
| A construction loan converts to a term loan | Refused; the user had to work out every repayment by hand | Interest-only periods, then equal shares of the drawn total |
| Repayment would start while draws continue | Equal shares would depend on draws not yet made | Refuse, and state the smallest interest-only count that works |
| Part of the commitment is never drawn | Dividing the commitment would repay more than was lent | Divide the drawn total |
| The borrower cancels unused commitment | Not representable, so later fees were overstated | Dated reductions with a required reason |
| A draw and a cancellation share a date | Both lower the undrawn amount, so the order does not matter | Accept |
| Cancelling before a later draw leaves too little for it | Not representable | Refuse on the total of draws and reductions |
| Everything undrawn is cancelled before termination | The ladder would still have called repayments projected | Treat them as contractual once nothing can be drawn |
| A 30/360 period is split on the 31st by a reduction | The warning said interest uses the split too | State that interest does not split at a reduction |
| A loan closes mid-quarter | The API accepted the date; the browser could not enter it | A first regular payment date field |
| A file saved before this change is reopened | New members or wording could have changed its bytes | Omit the members and keep the old wording when no reduction is stated; checked with files written by the baseline build |

### Component capability matrix (changes this run)

| Component | Representation | Validation | Cash flows | Comparison | Ladder | Evidence replay | Account asset-liability | Fair value / accounting | Browser authoring |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Equal principal after the draw period | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Demonstrated | Demonstrated once drawn | Unsupported (stated) | Demonstrated |
| Commitment reductions | Demonstrated | Demonstrated | Demonstrated (fee only) | Demonstrated | Demonstrated | Demonstrated | Demonstrated once drawn | Unsupported (stated) | Demonstrated |
| Interest-only then equal principal, floating | Demonstrated | Demonstrated | Demonstrated | Partial (shared path) | Partial (shared path) | Partial (shared path) | Refused (floating) | Unsupported (stated) | Demonstrated |
| Short first period | Demonstrated | Demonstrated | Demonstrated | Partial (shared path) | Partial (shared path) | Demonstrated | Partial (shared path) | Unsupported (stated) | Demonstrated |
| Level payment, prepayment or payment-in-kind with draws | Refused | Demonstrated (refusal) | Unsupported | Unsupported | Unsupported | n/a | Unsupported | Unsupported | Hidden |

### Opportunities considered this run

| # | Opportunity (beneficiary) | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | Amortize after the draw period (construction lenders) | Reuse the interest-only component on the drawn total | Selected |
| 2 | Cancel undrawn commitment on a date (borrowers, treasury) | Dated reductions beside draws | Selected |
| 3 | Reconcile cancelled amounts by period (reviewers) | One more column in the commitment table | Selected with 2 |
| 4 | Show what a cancellation saves (borrowers) | Compare two definitions with the same draws | Selected; the comparison needed no change |
| 5 | Treat a fully cancelled commitment as closed (treasury analysts) | Available undrawn net of reductions | Selected with 2 |
| 6 | Interest-only floating term loans (loan structurers) | One more repayment kind on an existing template | Selected |
| 7 | Author a short first period (loan structurers) | Expose the first regular date | Selected |
| 8 | Suggest the interest-only count from the termination date | Fill the field in the browser from the refusal | Deferred: the count is a contract term |
| 9 | Author business-day calendars in the browser (operators) | Calendar picker over installed calendars | Next: conventions now reach the browser |
| 10 | Preview a cancellation as an amendment (borrowers) | Effective-dated reduction in the amendment preview | Next |
| 11 | Charge a fee on cancelled commitment (lenders) | Percentage of each reduction | Next: small |
| 12 | Charge a fee on each draw (lenders) | Percentage of each advance | Next: small, same shape as 11 |
| 13 | Capitalize interest during construction (project finance) | Interest funded from the commitment | Deferred: needs a funding-source term and a circularity rule |
| 14 | Level payment after the draw period | Level amount on the drawn balance | Deferred: needs an engine start date for the formula |
| 15 | Prepay a delayed-draw loan | Election on whether undrawn commitment also cancels | Deferred: contract term absent; reductions now provide half of it |
| 16 | Tier the commitment fee by utilization | Dated utilization bands | Deferred: test period undefined |
| 17 | Re-borrow repaid principal (corporate borrowers) | Revolving availability | Deferred: Lending owns facility state |
| 18 | Export annual opening-balance fees in evidence | Fee-complete engine contract | Deferred: needs a reviewed export decision |
| 19 | Accreted-par calls on payment-in-kind notes | Call price basis term | Deferred: basis term absent |
| 20 | Overlay hypothetical draws on treasury cash | Tagged lines in a treasury scenario | Deferred: treasury ownership |
| 21 | Seed a hypothetical schedule from a serviced loan | Read-only copy of actual draws | Deferred: servicing history mapping |
| 22 | Reopen a saved definition for editing | Map portable JSON back to the form, refusing unmapped terms | Next |
| 23 | Desktop parity | WPF view over the same routes | Deferred: W8-WPF-PARITY-001 |

### Ranking

Scores use the same eight criteria as the previous run.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Amortize after the draw period (1) | 5 / 5 / 4 / 5 / 5 / 5 / 5 / 5 |
| 2 | Commitment reductions with reconciliation (2–5) | 5 / 4 / 4 / 5 / 5 / 4 / 4 / 5 |
| 3 | Interest-only floating loans (6) | 5 / 4 / 3 / 4 / 5 / 5 / 5 / 5 |
| 4 | Short first period (7) | 5 / 4 / 4 / 4 / 5 / 5 / 5 / 4 |
| 5 | Reopen a saved definition for editing (22) | 5 / 5 / 3 / 3 / 4 / 3 / 3 / 4 |
| 6 | Event fees on draws and cancellations (11–12) | 4 / 3 / 4 / 4 / 4 / 4 / 4 / 4 |
| 7 | Capitalized construction interest (13) | 3 / 5 / 3 / 4 / 3 / 2 / 3 / 3 |

**Next batch:** reopen a saved definition in the browser form, then event fees on draws and cancellations.

## Run at baseline `82e7c596` (2026-12-22): floating and commitment amendments, event fees and reopening definitions

**Decision.** Let a recorded amendment change a floating spread or cancel undrawn commitment, charge fees on draws and cancellations, and reopen a saved definition in the browser form. The previous run recommended the last two. The first had been deferred twice because the engine had no dated spread step or commitment reduction. Both now exist, so an amendment only appends one. No calculation path was added.

**Active work considered.** None of the 14 open PRs edits `src/Meridian.Contracts/CashFlows/` or the arrangement components. #4600 and #4602 are the nearest: they cover asset-liability imports and bond screening.

**Architecture check.** A separate revision engine for floating loans was rejected, because the definition already states dated spreads and reductions. One event-fee component serves both triggers. A generic trigger language was rejected, because only two dated events exist. For reopening, a hand-kept list of supported fields was rejected. The form's own output is compared with the file instead, so a future term the form lacks is reported without anyone updating a list.

**Scenario findings that shaped the batch.**

| Scenario | Finding at baseline | Consequence |
| --- | --- | --- |
| A floating loan is repriced | Refused; its recorded history could not be calculated at all | Spread amendment, as-of date and pinned curves |
| A repricing is agreed after some rates are known | The history always started at origination, so later fixings were ignored | An as-of date up to the effective date |
| The as-of date hides a payment the amendment changes | Not possible before | Refuse, rather than report only part of the change |
| A repricing precedes a scheduled margin step-up | Whether the step-up survives is not stated | Refuse |
| A revision is refused because its new terms cannot be calculated | The history said only that it could not be calculated | Report the reason, for example a mid-period date |
| A borrower cancels commitment with a break fee | Cancellation was a new definition and the fee was not representable | Cancellation amendment and a per-cancellation fee |
| Commitment expires undrawn | Could be mistaken for a cancellation | No fee, and a note saying so |
| A saved loan needs one change | Every term had to be typed again | Reopen in the form |
| A saved definition holds a term the form lacks | Reopening could have lost it silently | Leave the form alone, name the term and offer to calculate the file as saved |
| Existing saved evidence is replayed | New wording could have changed its bytes | Six packets exported by the baseline and new builds are byte-identical |

### Component capability matrix (changes this run)

| Component | Representation | Validation | Cash flows | Comparison | Ladder | Evidence replay | Recorded history | Fair value / accounting | Browser authoring |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Floating spread amendment | Demonstrated | Demonstrated | Demonstrated | Partial (shared path) | Partial (shared path) | Partial (shared path) | Demonstrated | Unsupported (stated) | Demonstrated |
| Commitment cancellation amendment | Demonstrated | Demonstrated | Demonstrated | Partial (shared path) | Partial (shared path) | Partial (shared path) | Demonstrated | Unsupported (stated) | Demonstrated |
| Fee per draw or cancellation | Demonstrated | Demonstrated | Demonstrated | Demonstrated (annual cost) | Demonstrated | Demonstrated | Demonstrated | Unsupported (stated) | Demonstrated (percent only) |
| Reopened definition | n/a | Demonstrated | n/a | n/a | n/a | n/a | n/a | n/a | Demonstrated |

### Opportunities considered this run

| # | Opportunity (beneficiary) | Smallest useful increment | Decision |
| --- | --- | --- | --- |
| 1 | Reprice a floating loan (lenders, borrowers) | Spread amendment as a dated step | Selected |
| 2 | Reconstruct a floating loan's recorded terms (credit reviewers) | Curve pins and an as-of date on the history | Selected with 1 |
| 3 | Preview cancelling undrawn commitment (borrowers, treasury) | Cancellation amendment as a dated reduction | Selected |
| 4 | Name why a revision was refused (reviewers) | Report the amended terms' own reasons | Selected with 1 |
| 5 | Charge a fee on each draw (lenders) | Percent or fixed amount per draw | Selected |
| 6 | Charge a fee on cancelled commitment (lenders) | The same component with another trigger | Selected with 5 |
| 7 | Reopen a saved definition for editing (loan structurers) | Accept only an exact rebuild | Selected |
| 8 | Calculate a file the form cannot edit (reviewers) | Preview the saved terms unchanged | Selected with 7 |
| 9 | Enter several fixings and spread steps (floating-rate analysts) | Repeating rows | Selected with 7 |
| 10 | Amend a fee, floor or cap (lenders) | Dated bound or fee change at a period start | Added in the second part of this run |
| 11 | Retain a recorded history in evidence (auditors) | Revisions in a packet version | Next |
| 12 | Save the terms in force from a history (credit reviewers) | Exact-decimal download of the amended definition | Next: small |
| 13 | Edit dated rate revisions in the form (loan structurers) | Rows like the spread steps | Next: small |
| 14 | Author calendars in the browser (operators) | Picker over installed calendars | Deferred: needs a calendar list route |
| 15 | Amend the maturity of an amortizing loan (borrowers) | A stated recast election | Added in the second part of this run |
| 16 | Adjust the margin to an observed ratio (lenders) | Spread chosen by a covenant value | Deferred: observation source not owned |
| 17 | Withhold a fee from an advance (borrowers) | Net funding election | Deferred: contract term absent |
| 18 | Capitalize interest during construction (project finance) | Interest funded from the commitment | Deferred: circularity rule not stated |
| 19 | Re-borrow repaid principal (corporate borrowers) | Revolving availability | Deferred: Lending owns facility state |
| 20 | Compare actual loan amendments with a preview (servicing) | Read-only match against servicing events | Deferred: servicing history mapping |
| 21 | Overlay hypothetical obligations on treasury cash (treasury) | Tagged lines in a scenario | Added in the second part of this run |
| 22 | Report the accounting questions an amendment raises (controllers) | Missing policy list, no journals | Deferred: accounting owner |
| 23 | Desktop parity (desktop users) | WPF view over the same routes | Deferred: W8-WPF-PARITY-001 |

### Ranking

Scores use the same eight criteria as the previous runs.

| Rank | Opportunity | Scores |
| --- | --- | --- |
| 1 | Floating spread amendments with recorded history (1, 2, 4) | 5 / 5 / 5 / 5 / 5 / 4 / 5 / 5 |
| 2 | Reopen saved definitions (7–9) | 5 / 5 / 4 / 4 / 4 / 4 / 5 / 5 |
| 3 | Commitment cancellation amendment (3) | 5 / 4 / 4 / 5 / 5 / 5 / 5 / 5 |
| 4 | Event fees (5, 6) | 5 / 4 / 4 / 4 / 5 / 5 / 5 / 5 |
| 5 | Recorded history in evidence (11, 12) | 5 / 4 / 4 / 5 / 4 / 3 / 4 / 4 |
| 6 | Dated floor, cap and fee amendments (10) | 4 / 4 / 4 / 4 / 4 / 3 / 4 / 4 |

**Engineering economics.** Each new amendment kind is about ten lines that append an existing dated term. A new event-fee trigger is one case that lists its dated movements.

**Next batch:** retain a recorded history in evidence and let the terms in force be saved, then dated floor and cap changes.

### Follow-on: the form states nearly every saved term

A second session worked from the same baseline and independently built the event fees, the cancellation amendment and reopening above. That work was dropped in favor of this branch. Its unmodified test model was run against this branch instead: a day-by-day Python model of an irregular Actual/360 facility with three draws, two cancellations and five fees matched all 29 lines.

**Decision.** Close the gap that run left in the form. Reopening is only as useful as the set of terms the form can state, and a bond with an exit fee, a second call date or a rate change could be calculated but not edited. Opportunity 13 above is included.

| Opportunity (beneficiary) | Smallest useful increment | Decision |
| --- | --- | --- |
| Author periodic, exit and fixed fees (loan structurers) | Rows limited to the charges a template calculates | Selected |
| Author several calls, puts and dated rate changes (bond analysts) | The existing repeating-row component | Selected |
| Edit reproduced evidence terms (reviewers) | One action on verified evidence | Selected |
| Edit a copy of a compared or solved arrangement (structurers) | One action per alternative | Selected |
| Author calendars (operators) | Picker over installed calendars | Next: needs a calendar list route |
| Name the prepayment fee (loan structurers) | One field | Deferred: no reported need |

| Component | Browser authoring before | Browser authoring now |
| --- | --- | --- |
| Periodic and exit fees, fixed upfront fees | Hidden | Demonstrated |
| Event fees | Demonstrated (percent only) | Demonstrated |
| Several calls or puts | One of each | Demonstrated |
| Dated fixed-rate changes | Hidden | Demonstrated |
| Declared calendars | Hidden | Hidden (named when a file is opened) |

No calculation, contract or route changed.

### Second part of this run: remaining amendments, and value, risk, treasury and accounting

The owner asked for the items listed above as unsupported. They were built on existing owners, not on new engines.

| Need | Existing owner reused | What was added |
| --- | --- | --- |
| Fee, floor and cap amendments | Accrual schedule and rate bounds in the shared engine | Dated steps, omitted from JSON when absent |
| Maturity changes on amortizing loans | Builder schedules and engine level payments | A required choice: keep, recast or list the installments |
| Fair value | Pinned discount curves (`SecurityCurveRules`) | Discounting with a stated credit spread; missing option value is named |
| Risk | Shift, duration and key-rate methods (`AlmEconomics`) | Full revaluation and totals by currency |
| Treasury forecast | Retained account cash forecasts | A read-only overlay |
| Accounting | Registered loan account roles | An amortized-cost preview under stated elections; nothing is posted |

Three choices were left to the caller because no agreement or policy settles them here: how remaining principal is repaid, which credit spread applies, and how each fee is recognized.

| Component | Validation | Calculation | Browser | Limits |
| --- | --- | --- | --- | --- |
| Fee, floor and cap amendments | Demonstrated | Demonstrated | Demonstrated | From an accrual start; no new fee |
| Amortizing maturity amendment | Demonstrated | Demonstrated | Demonstrated | From a payment date |
| Discounted value and sensitivity | Demonstrated | Demonstrated | Demonstrated | Partial when options or undrawn amounts exist |
| Forecast overlay | Demonstrated | Demonstrated | Demonstrated | Currencies the account already forecasts |
| Amortized cost | Demonstrated | Demonstrated for fixed-rate loans | Demonstrated | No posting, impairment or modification test |

**Next batch (replaces the one above):** month-end accruals and a modification test for the accounting preview, then keeping recorded histories and valuations in evidence.
