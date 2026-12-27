# Fund capital architecture and development opportunities

**Status:** draft opportunity assessment
**Owner:** core-team
**Reviewed:** 2026-12-22

> Indexed in the [brainstorm register](README.md), which tracks the state of this document's "next"
> opportunities (`CAP-1`…`CAP-5`) at its latest source baseline.

Review basis: Git source tree at `e6a5f794be583abea1ecffafd88c94f31b9f84e2`. The scenarios below are source inspections and independent financial expectations. Executed test evidence belongs in the pull request. Paths are relative to the indicated project under `src/` or suite under `tests/Meridian.Tests/`.

## Capital lifecycle and authority

| Stage | Authority, inputs and output | Consumer, evidence and boundary |
| --- | --- | --- |
| Set up vehicle and relationships | Application/FundStructure, Entities/FundStructure and Storage/FundStructure validate scoped entities, relationships and account/book mappings. Entity lifecycle has revision and tenancy contracts. | WPF FundStructureSetupViewModel and shared setup endpoints. Multiple accounts and books can belong to a structure. An account link alone supplies no beneficial ownership percentage. |
| Specify participation | Ledger/ShareClass, PartnershipInvestor and InvestorCommitment describe distinct participation terms. | ShareClassUnitRegisterProjector uses dated transactions and class-specific dealing prices. A partnership allocation uses an applicable basis and agreement. |
| Commit, call, fund | Ledger/PrivateCapitalCommitments and FinancialOperations/PrivateCapital/CommitmentRollForwardCalculator represent obligation and recall terms. CapitalCallPlanBuilder plans draws. Ui.Shared/Services/CapitalCallIssuanceIntake and CapitalCallFundingIntake address governed intake. | Capital-calls workspace and posted journal evidence. Reconcile the bank receipt and currency before recognizing cash. Uncalled and called-unpaid remain distinct. |
| Subscribe or redeem | Ledger/FundDealingStrike consumes valuation lines, existing units, prior order identities, cash status and orders for a class strike. | Ui.Shared/Endpoints/FundCapitalEndpoints exposes this as a tenant-scoped, permission-gated, non-mutating preview. A pure calculation alone cannot authorize a transfer or guarantee concurrent exactly-once settlement. |
| Allocate to strategies | Contracts/FundStructure/SleeveCapitalReservationPlanner consumes settled parent cash, virtual budgets, prior reservations, transfers and requests. | FundCapitalEndpoints exposes a non-mutating reservation preview. Execution/OrderManagement/OrderApprovalReservations addresses a separate OMS responsibility. Atomic cross-service reservations require separate evidence. |
| Recognize results and fees | Ledger journals, dimensions, pricing, FundEconomicsJournalFactory, PartnershipInvestorAccountingProjector and EuropeanDistributionWaterfall supply financial primitives. | Financial statements, investor allocations and period close require scoped posted entries, valuation and contractual terms. Intercompany fee previews have separate legal authority. |
| Determine NAV and ownership | FundDealingStrike values assets and liabilities at a class strike. ShadowNavValidator deals with independent validation. ShareClassUnitRegisterProjector reconstructs class holdings to an effective date. | Register fallback to last dealing price is useful for inspection. A current approved class valuation needs current pricing evidence. |
| Distribute and reconcile | PrivateCapitalActivityProjectionBuilder and PrivateCapitalCapitalAccountSubledgerBuilder group event activity by capital account, investor and currency. LedgerCapitalAccountReconciliationResolver and partners' capital statements supply tie-out evidence. | CapitalAccountWorkbenchService links investor rows, applied rules, approvals, payments and statement lineage. Net activity alone omits opening balances and financial allocations necessary for a closing capital balance. |
| Report and close | LedgerReportPackLifecycle, FundStructureEndpoints.CapitalAccountPassports and PrivateCapitalCloseCockpitService expose reporting evidence and close issues. | Browser accounting capital-account panel renders certified statement amounts, restatement evidence and performance measures. FundAdministrationControlService documents its in-memory control boundary and separate durable period authority. |
| Reconstruct history | Effective dates, ledger book, event and posting identities, report revisions and scoped evidence support different historical questions. | An as-of unit fold is economically dated. Reconstructing what was known requires recording-time or retained revision evidence. No historic investors can be inferred for an ordinary portfolio. |

`docs/roadmap/data/roadmap-items.yml` is the roadmap authority. W12-CAPITAL-001 is in progress under Accounting and Ledger, with AccountingRecords, PortfolioLedgerReview and GovernedReportPack stage gates. Its historical snapshot explicitly identifies commitment-to-cash, W9 unit economics and reporting, and dependencies on book/FX and close work. The browser workbench's planned-capabilities list includes full cap-table administration and LP self-service. These are poor candidates for a parallel platform.

## Financial challenge cases

| Case and independent expectation | Existing evidence, required authority and failure handling |
| --- | --- |
| USD 200k confirmed subscription at 10 issues 20k units. Fund price stays 10. | FundDealingStrikeTests and NavPerUnitAndEqualizationTests cover the pricing primitives. Require class, cutoff and confirmed cash. Separate journal and settlement authority controls booking. |
| After appreciation to 11, a 110k entrant receives 10k units and earns none of the earlier rise. | ShareClassUnitRegisterTests exercise dated investor movements. Preserve the specific strike and opening holdings when reconstructing participation. |
| Partial redemption of 10k units at 11 owes 110k. | FundDealingStrike and class register distinguish unit reduction and cash amount. Inspect the payable separately until settlement. |
| Pending receipt at cutoff or unknown asset valuation | Cash state and nullable valuation lines on a strike distinguish unresolved orders. Recover by supplying eligible evidence at an applicable strike. Never backfill a confirmed receipt at an earlier cutoff. |
| A 500k commitment, 100k call and 80k funded leaves 400k uncalled, 20k payable and 420k unfunded before amendments. | CommitmentRollForwardCalculatorTests and CapitalCallFundingIntakeTests provide separate rollforward and intake coverage. Require same commitment, denomination and confirmed funding link. |
| EUR 50 and USD 70 across investor accounts | At baseline CapitalAccountWorkbenchService sums rows and labels the result with a selected or first currency. There is no valid native 120. Keep the two source totals or require governed FX. |
| Two sleeves each request 60k from a 100k settled parent | SleeveCapitalReservationPlannerTests exercise analytical contention. Include prior reservations. Concurrent durable reservation and release need a shared version authority before execution. |
| Internal transfer of 10k from income to tactical | SleeveCapitalTransfer moves budget. Parent settled cash and legal ownership must remain unchanged. Duplicate transfer identities merit review at persistence boundaries. |
| Loss followed by performance recovery | EqualizationCalculator and per-class high-water state supply primitives. Require actual crystallization dates, rates, loss treatment and class method. Defer pricing or fees on missing terms. |
| USD 0.01 distributed equally across three investors | Eligibility snapshot and rounding rule must identify one recipient of the residual. FundAmountAllocator and the permission-gated FundCapitalEndpoints allocation preview already compute allocations. Tie proposed amounts to posted source lines before booking. Reject independent rounded outputs totaling zero. |
| Correct valuation after retained report publication | ReportPackRestatementCandidateResolver and workbench lineage support review. Link successor to original and show changed amounts. An effective-date replay alone cannot recreate the original knowledge cutoff. |
| Duplicate funding evidence or interrupted workflow | CapitalCallFundingIntakeTests and PrivateCapitalCommitmentTimelineTests are starting points. Enforce source identity and atomic journal/intake linkage in durable authority, then reconcile persisted state before retry. |
| Unresolved capital event in closed period | PrivateCapitalCloseCockpitServiceTests cover scoped readiness. Escalate unresolved evidence and retain locked-period control. A workflow projection cannot post a balancing entry. |

## Opportunity portfolio and prioritization

Ordered shortlist reflects independently checkable financial outcomes, consumer reach, authority reuse, maintenance and migration cost. The remaining entries are hypotheses requiring operator and contract evidence. Effort is relative development / recurring maintenance. An unmet acceptance condition is grounds to defer the indicated slice.

| Rank and horizon | Beneficiary, problem and smallest useful increment | Reuse and domain owner | Acceptance, dependency or rejection condition | Effort |
| --- | --- | --- | --- | --- |
| 1 Now | Capital accountant reviewing multi-currency activity needs a native-currency summary and reproducible drill-through. | Workbench and scoped private-capital subledgers | USD and EUR remain individually traceable on the unfiltered route. Add no FX assumptions. | S/S |
| 2 Next | Controller needs activity tied to posted status and evidence for exceptions. Show per-currency posted and pending populations. | Subledger entries, ledger readiness | Explain scope and signs for every included event. Defer ambiguous classifications. | M/S |
| 3 Next | Treasurer needs dated outstanding calls beside expected settlement. Present linked obligations with confidence and partial receipts. | Commitment timeline, AccountCashForecastEngine | 20k outstanding is visible independently of available cash. Requires linked receipts and currency. | M/M |
| 4 Next | Administrator needs a class strike-to-journal tie-out. Display an accepted order's units, priced cash and posted journals side by side. | FundDealingStrike, register and posted books | Explain each discrepancy by source ID. Require immutable strike identity. | M/M |
| 5 Next | Reporting reviewer needs original and corrected knowledge cuts side by side. | ReportPackWorkflowService, statement passports | Reopen both retained versions after restart and identify changed lines. Require retained source revisions. | M/M |
| 6 Experiment | Portfolio manager needs budget usage explained by cash, working reservations and parent constraint. | Sleeve planner and OMS reservations | Show same-currency, same-scope measured utilization. Defer binding trades without atomic authority. | M/M |
| Later | Allocator needs historical participation for income allocation. Snapshot eligible units at record date. | Unit register and ledger dimensions | Allocations conserve income with a traceable residual. Requires policy approval. | M/M |
| Next | Operations needs a duplicate-event review queue across funding evidence and posted records. | Funding intake and journal references | Distinguish retries from legitimate equal payments using durable identity. | M/S |
| Later | Controller needs a common-expense allocation workpaper. | Partnership projector and posted expense lines | Sum to source expense in its denomination and post no duplicate expense. Require agreed basis. | M/M |
| Later | Manager needs class-specific fee exceptions visible before accrual. | ShareClass economics and governed agreement terms | Identify effective waiver and beneficiary. Defer where side-letter terms unavailable. | M/H |
| Later | Administrator needs period-specific fee reversal evidence. | Reversal journals and locked periods | Match one reversal to accrual and preserve payment history. | M/M |
| Later | Reviewer needs cash vs. return-of-capital classification visibility. | Distribution journals and report lines | Show source classification or unknown. Tax classification requires external instruction. | S/S |
| Experiment | Risk officer wants ownership-aware exposure by vehicle. | Scoped holdings, unit register | Use a common valuation date and explain unpriced participation. No legal look-through inference. | M/M |
| Later | Investor needs cashflow-timing explanation for a reported return. | Browser fund/investor performance and posted dated flows | Reproduce reported IRR inputs and unavailable reasons. Require reliable residual value. | M/S |
| Next | Operator needs cutoff exceptions for late evidence. | Effective dates and retained report cuts | Show economic date and first known revision with source. Reject invented recorded times. | M/S |
| Experiment | Strategy owner wants to compare alternative budgets before reservation. | Sleeve planner | Compare two deterministic proposals on identical parent input without OMS side effects. | S/S |
| Later | Treasury needs liquidity impact of proposed redemptions. | Strike proceeds and cash forecast | Show due date and confidence separately from settled balance. Requires payable terms. | M/M |
| Later | Controller needs a native-to-reporting-currency proof. | MultiCurrencyLedgerTranslator and reporting amount passports | Show rate, fixing time, source, conversion residual. Missing FX blocks translation. | M/M |
| Experiment | IC needs utilization and financing expense attributed to sleeves. | Journal dimensions and dated sleeve evidence | Sum attributed interest to posted charge. Reject approximations without approved basis. | H/M |
| Leave unchanged | Portfolio owner may have no external investors. Keep portfolio and account records valid without investor registration. | PortfolioRecords and legal-entity mapping | No fabricated opening interests or automatic migration. | None |
| Leave unchanged | Compliance and accounting reviewers require separate approval, posting, certification and external execution. | Period authority, scoped intake, retained reports and OMS | A planning or inspection action cannot post cash, move units, close a period or release an order. | None |

The first priority uses financial information already present in the workbench response and has an independently verifiable failure case. The next four priorities require progressively stronger evidence across domains. Durable strategy contention, new share-class equalization methods, master-feeder consolidation and live investor servicing carry greater concurrency, contractual or operational costs and require separate mandates.

## Workbench implementation contract

The workpaper answers “what activity does the selected capital-account population explain in each subledger currency?” The fund, book, investor, account and event filters define the population. An event filter selects the full accounts containing that event. The projection includes submitted activity and posted evidence. Operators can inspect the source rows and posted-event counts before relying on the amounts.

For each denomination, the service sums decimal opening activity, signed net movement and ending activity. A positive difference means the ending amount exceeds opening plus net movement. The group difference and the number of accounts outside the ledger balance tolerance answer different questions. Equal and opposite account differences can yield a zero group difference. Amounts stay in source precision through the calculation. Currency grouping introduces no FX rate, fee, rounding allocation or ownership assumption.

API clients reading the workbench should accept a nullable headline amount and currency. A scalar requires one evidenced denomination across the entire selected population. An explicit currency filter can be echoed even when no account matches. The scoped HTTP endpoint retains its existing missing-selection response. Clients can use the currency summary collection and the associated routes to inspect the underlying population.

A subledger denomination is only as reliable as its input. The existing activity builder can default absent currency evidence to USD and can select one book currency for a posted event spanning several journal currencies. Independent denomination verification remains a prerequisite for certified balances or conversion. An arithmetic tie establishes consistency within the supplied activity projection. Certifying investor capital still requires posted accounting records, the applicable accounting basis, dated ownership or allocation terms and retained review evidence.

This read projection introduces no migration, stored balance, historical reclassification or posting command. Rebuilding it reads current source records. Historical publication and restatement remain the responsibility of the existing report-pack workflow. Rollback consists of deploying the previous application version and its matching clients.

## 2026-12-13 follow-up: holders of record and investor outcomes

Review basis: `origin/main` at `f593a2ecc` after #4131 (currency-grouped capital activity). Open
#4147 (posted and pending investor capital by currency) and #4181 (partners' capital evidence
indexing) were left untouched.

The unitized lane could strike a dealing (`FundDealingStrike`), fold a class register
(`ShareClassUnitRegisterProjector`) and reconcile it to a hard close
(`PrivateCapitalUnitRegisterPreview`), but two investor-facing questions still needed a
spreadsheet: who is entitled to a declared distribution, and what each investor earned in a period
once capital flows are taken out. Neither had any code (`RecordDate`, distribution-per-unit and
investor statement searches returned nothing in the ledger or fund-capital surfaces). The existing
fund-capital previews also had no browser consumer.

| Challenge case | Independent expectation | Result |
| --- | --- | --- |
| 10,000 distributed to holders of 60,000 and 40,000 units, net assets 1,000,000 | 6,000 / 4,000; NAV per unit 10.00 → 9.90 | Implemented and tested |
| 100.00 over three equal holders; 0.01 over three | 33.34 / 33.33 / 33.33; one holder receives the cent | Implemented and tested |
| Subscription on vs after the record date; redemption after it | On: entitled; after: not; redeemer keeps entitlement | Implemented and tested |
| Same distribution declared twice | Second allocation blocked | Implemented and tested |
| Holder of 100,000 units at 10 redeems 10,000 at 11; 200,000 subscriber at 10; 110,000 entrant at 11; NAV 11 | Results 100,000 / 20,000 / 0; class 120,000 | Implemented and tested |
| Same with 12,000 distributed and closing NAV 10.90 | Results unchanged | Implemented and tested |
| Closing NAV unavailable | Values and results null, units and flows shown | Implemented and tested |
| Closing NAV corrected 11.00 → 10.95 after retention | −4,500 / −1,000 / −500 named; retained statement unchanged | Implemented and tested |
| Three 1-unit holders at 10.005 | Each 10.01, class 30.02, residual −0.01 reported | Implemented and tested |

Ranked opportunities after this batch: (1 Next) retain struck dealings and statements as immutable
evidence with the report-pack workflow, so the restatement compare reads retained inputs instead of
caller-supplied ones; (2 Next) post distribution payables and payments through the governed journal
path with the allocation digest as the source identity; (3 Next) feed the register from posted
dealing journals (the hard-close reconciliation already ties them) so the statement panel needs no
pasted CSV; (4 Later) a class time-weighted return from dated NAV marks beside the investor
Modified Dietz figure; (5 Later) multi-class statements once class NAV allocation has an approved
method; (6 Experiment) reinvestment elections as subscriptions dealt at the ex-distribution price.
Leave unchanged: the strike, register projector and hard-close reconciliation; ordinary portfolios
stay valid with no investor register.

## 2026-12-14 follow-up: capital liquidity and class return

Review basis: `origin/main` at `4c14a3ee`. No open pull request touched the fund-capital previews.
A search for liquidity forecast, capital-activity forecast and class time-weighted return found
nothing; `AccountCashForecastEngine` forecasts account cash from instrument events, not investor
capital activity.

| Challenge case | Independent expectation | Result |
| --- | --- | --- |
| 500,000 commitment, 100,000 called, 80,000 received | Uncalled 400,000; called-unpaid 20,000; unfunded 420,000; none in any balance | Implemented and tested |
| Settled 50,000; 12,000 distribution 31 Dec; 110,000 dealt redemption 10 Jan; 20,000 call due 15 Jan; 200,000 unconfirmed subscription 5 Jan | Confirmed-only 50,000 → 38,000 → −72,000; contractual −72,000 then −52,000; anticipated 238,000 → 128,000 → 148,000 | Implemented and tested |
| Call due before the as-of date and still unpaid | Moved to the as-of date as anticipated, not contractual; an overdue payable stays contractual | Implemented and tested |
| Settled cash unavailable | Every balance null, flows listed | Implemented and tested |
| Redemption request with no estimate | Anticipated balance unstated; contractual unchanged | Implemented and tested |
| EUR 5,000 with a EUR 7,000 payable beside USD 50,000 | EUR shortfall 2,000; USD unchanged; no conversion | Implemented and tested |
| Receipt dated after the as-of date, repeated receipt, call on unknown commitment | Refused | Implemented and tested |
| NAV per unit 10 → 11 → 10.90 with 0.10 ex on the last mark | Sub-periods 10% and 0%; cumulative 10% | Implemented and tested |
| 10 → 12 → 9 | −10% (chain-linked), not −5% | Implemented and tested |
| Investor who entered at 11 | Class 10%, investor Modified Dietz 0% | Implemented and tested |
| Mark unavailable | Adjacent sub-periods and cumulative null | Implemented and tested |

Ranked opportunities after this batch: (1 Next) feed the ladder from the commitment register,
funding intake and struck dealings so it needs no pasted CSV; (2 Next) retain ladders and class
returns with the report-pack workflow by input digest; (3 Next) WPF parity for the fund-capital
previews; (4 Later) notice periods and gates on redemption requests once terms are governed;
(5 Later) an FX-translated consolidated ladder once a governed rate authority is named;
(6 Experiment) sleeve reservations drawn against the contractual ladder balance rather than spot
settled cash.

## 2026-12-22 follow-up: retained unit register

Review basis: `origin/main` at `7c90d53f`. No open pull request touched fund capital, private capital
or the unit register. The calculators for dealing, distribution and statements existed, but each took
its register from the caller and kept nothing, so the spreadsheet remained the ownership record.

| Challenge case | Independent expectation | Before | After |
| --- | --- | --- | --- |
| Two investors subscribe, one after appreciation | 200,000 at 10 is 20,000 units; no part of an earlier gain | Calculated from pasted units | Retained and tested |
| Partial redemption at 11 | 10,000 units owe 110,000; price unchanged | Calculated | Retained and tested |
| Subscription cash not confirmed | No units; deals later at the later price | Status in one response, then lost | Pending list, tested |
| Same order or same cash receipt twice | Refused | Caller supplied the prior IDs | Register supplies them, tested |
| Missing valuation | No price, no proposal | Blocked preview | Proposal refused, tested |
| Proposer approves own dealing | Refused, nothing stored | No approval existed | Tested over HTTP |
| Two operators propose at once | One succeeds | Not applicable | Tested on files and PostgreSQL |
| NAV corrected after a statement is retained | Retained figures unchanged; −1,000 for one investor named | Caller supplied both versions | Tested |
| Earlier dealing corrected, later ones already dealt | Later prices kept and flagged | Not covered | Tested |
| Distribution of 11,000 over 90,000 and 20,000 units | 9,000 and 2,000 | Calculated | Retained and tested |
| Partly funded call (500,000 / 100,000 / 80,000) | 400,000 uncalled, 20,000 unpaid, 420,000 unfunded | Already covered | Unchanged |
| Two sleeves want 60,000 each of 100,000 | One is refused | Already covered as a preview | Unchanged |

### Opportunities considered

| # | Opportunity and smallest useful increment | Owner and reuse | Main tradeoff or rejection test | Effort | Horizon |
| --- | --- | --- | --- | --- | --- |
| 1 | Retained unit register with approval | Ledger; dealing, distribution and statement calculators | Reject if it stores money balances | M | Now, built |
| 2 | Corrections that flag later activity | Unit register | Must not reprice dealt orders | S | Now, built |
| 3 | Retained statements compared with today's register | Statement comparer | Publication stays with report packs | S | Now, built |
| 4 | Order-to-journal comparison | Ledger journal store | Never adjusts either side | S | Now, built |
| 5 | Feed the liquidity ladder from the register and commitments (`CAP-1`) | Liquidity ladder | Needs payment terms for redemptions | M | Next |
| 6 | Payment evidence for redemption and distribution payables | Reviewed bank observations | Needs a source-line link | M | Next |
| 7 | Prefill subscription and redemption journal drafts from an approved dealing | Manual journal workbench | Drafts only; approval unchanged | M | Next |
| 8 | Publish a retained statement through the report pack | Report-pack workflow | Needs recipient policy | M | Next |
| 9 | WPF unit register (`CAP-3`) | Shared endpoints | Needs Windows validation | M | Next |
| 10 | Suggest dealing valuation lines from a hard-closed ledger period | Close snapshots | Reject if dates differ from the dealing | M | Next |
| 11 | Management fee accrual on class net assets | Existing fee journals | Needs signed rate, basis and day count | M | Later |
| 12 | Class high-water-mark state from retained dealings | Share-class economics | Needs crystallisation terms | L | Later |
| 13 | Equalisation or series accounting | Equalisation blueprint | Contract-specific; do not infer | L | Later |
| 14 | Several classes sharing one portfolio | Amount allocator | Needs an approved class allocation method | L | Later |
| 15 | Transfers between investors | Unit register | Needs price and tax treatment | M | Later |
| 16 | Distribution reinvestment as a later dealing | Dealing and distribution | Needs an election record | M | Later |
| 17 | Redemption notice periods and gates | Dealing | Needs governed fund terms | M | Later |
| 18 | Shared expense workpaper tied to posted lines | Amount allocator, journals | Must not post a second expense | M | Later |
| 19 | Capital close checklist from register and comparison | Close cockpit | Must not close periods | M | Next |
| 20 | Investor concentration and redemption impact | Unit register, ladder | Inspection only | S | Experiment |
| 21 | Durable sleeve budgets for a personal portfolio | Sleeve planner | Needs one authority shared with orders | L | Experiment |
| 22 | Sleeve statement using the unit method | Unit register | Must be labelled virtual, not legal ownership | M | Experiment |
| 23 | Allocate financing cost to sleeves | Journal dimensions | Must sum to the posted charge | L | Experiment |
| 24 | Master-feeder and umbrella structures | None | No demonstrated need | L | Leave unchanged |
| 25 | Investor portal or transfer agency | None | Outside product scope | L | Leave unchanged |

Items 1 to 4 were chosen together because each is weak alone: a register nobody can correct is a
trap, and one nobody can compare with the ledger is a second book. They ranked above fees and
equalisation, whose contractual terms are not available, and above durable sleeves, which need an
authority shared with order management.

The recommended next batch is 7, 6 and 5: draft journals from approved dealings, evidence of payment,
then the ladder fed from both. Ordinary portfolios stay valid without a register, and the preview
routes, commitment workflow and hard-close reconciliation remain as they were.

## 2026-12-22 second follow-up: from approved capital to settled cash

Review basis: `origin/main` at `d160bebb`. No open pull request touched the unit register, the capital
journals or the liquidity ladder. Items 5, 6 and 7 above were still open. Reading the code also found
that the ledger comparison left distributions out, so a class could read as tied while a distribution
had never been posted.

| Challenge case | Independent expectation | Before | After |
| --- | --- | --- | --- |
| 11,000 distributed, never posted | Not tied; 9,000 and 2,000 unpaid | Read as tied | Tested |
| Approved dealings posted | Capital 1,000,000 + 200,000 − 110,000 − 11,000 = 1,079,000; no income or expense line | Each order retyped as a manual journal | Tested through approval and posting |
| Redemption of 110,000 paid 60,000 then 50,000 | 50,000 then 0 unpaid; capital unchanged by payment | Not tracked | Tested |
| Payment of 50,000.01 while 60,000 waits for approval | Refused | Not covered | Tested |
| Dealing corrected while its draft waits | The draft cannot be approved | Would have posted | Tested |
| Draft edited to another amount, key removed, marked as a reversal | Still held to the register | Not applicable | Tested |
| Posted journal reversed | Order reads as not posted; one replacement posts | Read correctly, nothing to replace it | Tested |
| Same request or bank reference twice | One draft | Not applicable | Tested |
| Payment on 5 October, plan as of 1 October | Still owed on 1 October | Pasted by hand | Tested |
| No bank balance, no payment terms, no commitment authority | No balance stated; refused; named as missing | Pasted by hand | Tested |
| Two investors, one overpaid by 9,000, one owed 2,000 | 2,000 unpaid, not a net credit | Not tracked | Tested |

### Decisions

- **The ledger holds what is owed and paid.** The register stores no payment. Unpaid is the approved
  amount less cash posted against the same fund event.
- **A draft answers to the register until it posts.** The journal workbench checks it at submission,
  approval and posting, because a correction can arrive between any two of those.
- **A redemption goes through a payable.** Dealing and payment fall on different dates, and often in
  different periods. A redemption already posted straight to cash still reads as paid.
- **Book cash never stands in for bank cash.** The plan shows both.

Rejected: storing settlement status in the register, which would be a second money balance; importing
outgoing bank lines through the capital-call observation importer, whose contract accepts incoming
credits only; and assuming redemption terms.

### What remains

| # | Opportunity | Owner and reuse | Main tradeoff or rejection test | Effort | Horizon |
| --- | --- | --- | --- | --- | --- |
| 1 | Match payments and subscription receipts to bank lines | Bank observations, three-way reconciliation | Needs an outgoing-payment observation contract | M | Next |
| 2 | Capital close checklist from the comparison and cash plan | Close cockpit | Must not close periods or post | M | Next |
| 3 | Unit register, comparison and cash plan in WPF (`CAP-3`) | Shared endpoints | Needs Windows validation | M | Next |
| 4 | Dealing valuation lines from a hard-closed period | Close snapshots | Reject if the dates differ | M | Next |
| 5 | Subscriptions received in advance | Capital journals | Needs an accounting policy | S | Later |
| 6 | Retained redemption terms, notice periods and gates | Register terms | Needs governed fund terms | M | Later |
| 7 | Payable-aware hard-close preview | Hard-close unit preview | Must keep its settled-only rule explicit | S | Later |
| 8 | Class management fee accrual | Existing fee journals | Needs signed rate, basis and day count | M | Later |

The recommended next batch is 1 and 2: once payments tie to bank lines, a close checklist can rely on
the comparison. Fees, equalisation and durable sleeves keep the reasons given above.
