# Security Master correction evidence review · 2026-12-14

**Status:** Level 2 draft for independent review
**Owner:** core-team
**Reviewed:** 2026-12-14
**Scope:** Engineering

Reviewed clean origin/main 10888868c4a28cbfff8e108c4e1267c12ff03af1. Read alongside the
[December 13 review](security-master-review-2026-12-13.md) and
[remediation plan](security-master-review-remediation-plan.md). The previous comparison work
(96d9037d3e) already shows signed timing, accrual bounds and observed factors. Recovery of
pool restatement cases has since landed (a679c467ce). Preserve both. December 11's lot and
source-assignment questions concern different evidence. Open work on fixing and call
scenarios (#4275), ISO codes (#4276), and funding (#4253) does not own this comparison.
The open schedule, schema, alias and Passport issues remain separate coordination points.

## Decision record and alternatives

Read the rows below as small proposals. Cost is implementation / ongoing upkeep assuming
the named inputs exist. Default is a derived read without migration. Each last column gives
a test of value and a reason to stop. Outside the selected scope these are hypotheses.
Paths below use class names under src/Meridian.Application/SecurityMaster or
src/Meridian.Contracts unless qualified.

| Order and beneficiary | Evidence, owner and smallest change | Cost and decision test |
|---|---|---|
| 1 Now · Show offsetting coupon changes to accounting | SecurityCashFlowReceiptDiffCalculator.ByPaymentDate loses amounts by window. Group scheduled interest by retained interval within each UTC payment date. | Medium/low. Two windows change despite equal total. Reject if row order drives the result. |
| 2 Now · Compare earning balances for pool operations | SecurityMasterAmortizationLedgerBridge.RetainedAccrual uses exact segments. Show both sets, including closing factors, on that same comparison. | Medium/low. Surface a different paydown date even at zero interest. Reject invented segment history. |
| 3 Now · Share segment checks for developers | Move existing SecurityCashFlowScheduleRowCodec checks to Contracts for replay, ledger and read validation. | Small/low. Same malformed interval refused across paths. Stop if it changes historical bytes. |
| 4 Next · Expose coverage before first valid terms to close owners | SecurityMasterCashFlowService.ValidTime extends first terms. Return coverage dates alongside projection through the application query. | Medium/medium. Flag a pre-onboarding period while preserving the close. Stop if provenance cannot distinguish fallback. |
| 5 Next · Batch recorded identifier investigation for research | SecurityMasterQueryService.GetRecordedByIdentifierAsOfAsync replays pages per lookup. Share a bounded cutoff scan and expose ambiguous matches. | Medium/medium. Compare with individual results and count page reads. Reject mixed snapshots. |
| Next · Reconcile retired crosswalks for stewards | SecurityMasterExchangeReconciler and ImportIdentifierComparison could return interval gaps by provider. | Medium/low. Show a missing retired ID separately from current coverage. Stop if package lacks namespace. |
| Next · Trace historical source switches for audit | Receipt retains source, live lookup may differ. Inventory consumers then version assignments in storage. | Large/medium, additive history. Replay before switch. Never fabricate earlier history. |
| Next · Explain import retry boundaries for operations | SecurityMasterImportService plus import status could mark rows safe to retry by input digest. | Medium/medium, may need durable row keys. Interrupt after commit and prove no duplicates or defer. |
| Next · Compare reset units at provider boundary for stewards | Extend conflict diagnostics using RateUnitNormalizer on declared units only. | Medium/medium. Match 500 bp to 5 percent. Reject ambiguous units and coordinate #4275. |
| Next · Inspect unpriced holdings for portfolio managers | Join scoped open lots to SecurityMasterPricingService.ClosePrices refusal reasons in portfolio reads. | Medium/low. Missing quote stays missing. Reject scope leakage or duplicated stale-mark policy. |
| Later · Explain collateral revaluation for treasury | Financing could bind a dated price and factor to a collateral review using retained observations. | Large/medium, retained policy version. Distinguish haircut from face. Stop without approved eligibility rules. |
| Later · Trace successor discontinuities for quant researchers | Join corporate-action evidence to HistoricalSymbolTimelineResolver as flagged gaps. | Medium/medium. A spin-off shows two distinct successors. Reject inferred continuity from ticker. |
| Later · Separate guarantor concentration for risk | Entity links plus dated guarantee scope could support a risk-owned secondary view. | Large/high, new relationship history. Test capped coverage. Reject inferred exposure from parentage. |
| Later · Identify excluded universe members for strategy | Retain reason counts with research snapshots by cutoff and eligibility version. | Medium/low, additive artifact. Reproduce delisting exclusions. Stop without historical membership. |
| Later · Distinguish unused from funded revolving credit for lending | Pair contract limits with lending-owned draw events. | Large/high, typed version and event history. Test redraw after repayment. Reject conflating capacity with principal. |
| Experiment · Benchmark interval lookup for production | Compare PostgresSecurityMasterStore identifier history plans at two synthetic history depths. | Small/low. Require measured gain before adding indexes. Reject added write cost without evidence. |
| Experiment · Test two-currency leg schedules for derivatives engineers | SecurityVanillaSwapProfile plus separate typed leg schedules. | Large/high, versioned payload. Verify independent calendars and directions. Reject netting without FX authority. |
| Experiment · Generate family fixtures for maintainers | Reuse SecurityAssetClassModules descriptors to enumerate missing negative tests. | Small/medium. Detect one untested unit rule. Reject generated financial oracles. |

Priorities 1–3 form one independently useful workflow. A warning alone still makes a reviewer
reconstruct the allocation manually. A new ledger preview requires lot ownership, recognition
and close policies and would imply more than the receipt proves. Share the existing validation
rule rather than maintaining two notions of complete segments. Financial, accounting and API
review should verify the more inclusive changed-date semantics, row versions and exact decimals.
For 4, disclose gaps before deciding whether to block close. A posting rule requires an accounting
decision and historical cutoff tests. For 5, measure a shared scan before maintaining a second
index. A snapshot contract and alias-correction policy come first. Both are strategically important
but have higher coordination costs and weaker immediate proof than the retained comparison.

## Acceptance contract

The authoritative input is the tenant-scoped, digest-checked impact receipt. Compare only existing
eligible single-schedule bond and structured credit calculations. USD 10 + 20 becoming 15 + 15
must show both windows and zero date delta. Changing the exact earning basis with equal rounded
cash must remain visible. Equal split rows in one window must not create a cash change.
Expose absent evidence separately from zero, preserve decimal precision and decline malformed
segments. Preserve model, source, identity, cutoff and currency checks. Exercise the scoped GET
and dashboard. No receipt rewrite, schema, migration, live lookup, new calculation, entitlement,
effective-date allocation, ledger entry, approval, execution authority or settlement assertion.

Keep ADR-024 payload compatibility and ADR-027 economic ownership. ADRs 025, 026 and 034
describe schedule, valuation and temporal directions under review. A hybrid of typed economics,
immutable corrections and small derived reads fits this change. A generic payoff language or
table per feature would multiply migrations and historical codecs. Independent contract/listing
keys become worth migration only when dated cross-listing reconciliation requires them.
No external standard, licensed source, new dependency or market convention is needed here.

## Ownership and verification boundaries

| Owner and location | Authoritative facts and derived uses | Boundary and evidence |
|---|---|---|
| Meridian.Entities and ADR-033, ReferenceData and Contracts/SecurityMaster | Legal entity, instrument ID, provider identifier and listing have different lifetimes. Class modules supply terms and identity rules. | Do not turn a symbol or issuer into a position key. Historical symbol retrieval and recorded identifier replay have different guarantees below. |
| FSharp/Domain/SecurityMaster.fs and Application/SecurityMaster/SecurityMasterService | Commands and typed definitions feed events, then current projections and class-specific stores. | Storage/SecurityMaster/Migrations 057, 059, 062 and 068 cover capability floor, event protection, identifier revisions and terms backfill. Preserve legacy reads. |
| SecurityMasterConflictDetection, PostgresSecurityMasterRevisionStore, WorkbenchCommandService | Candidate assertions, governed drafts and resolved facts have distinct authority. | See migrations 060, 069, 072, 073 and 075 for field bases, review context, conflict decisions, held amendments and delivery. See contention, attribution and restart traces below. |
| SecurityMasterCashFlowService.Context and FactorAccrual | Frozen source, model, context and calculation rows belong to the calculation. Factor observations have their own recorded history in migration 078. | The comparison reads FileSecurityMasterImpactPreviewStore, with tenant and digest checks. A content digest detects accidental change. It grants no permission. |
| SecurityMasterAmortizationLedgerBridge and Valuation/SecurityValuationService | Actual lots, accrual day ownership and postings require book evidence. Discounting and curve availability belong to valuation. | A retained coupon is insufficient for either. Research lineage is a separately permissioned route in WorkstationEndpoints.SecurityMasterImpact.cs. Risk and execution eligibility cannot be inferred. |
| Ui.Shared/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs, browser SecurityImpactPreview and WPF SecurityMasterViewModel.EditWorkflow | GET uses the existing scoped lookup and ViewSecurityMaster or ModifySecurityMaster. Browser consumes a derived comparison. Desktop retains its own edit authorization. | No change to approval, posting or trading. No claim of rendered desktop comparison parity. |

**Delta to the baseline matrix.** Bond and StructuredCredit operator review now exposes
interest per retained interval and exact segment evidence through the shared comparison
and web view. New tests target these two rows only. Their broader readiness remains limited.
The read cannot distinguish coincident offsets within one identical window without finer
evidence, validate a vendor statement or identify the lots that earned a coupon. It neither
recomputes rates nor proves the supplied calculations economically correct. Use the retained
calculation and downstream review process when source inputs differ.

## Cross-asset evidence at 10888868c4

This is a static assessment of Security Master paths, including tests read as specifications. The validation log separately identifies executed tests. D means demonstrated for a specific example in source or assertions, L implemented with limits, P partial or inherited from a broader class, X unsupported in the inspected path, – inapplicable and ? unverified. A question mark carries no negative conclusion. Where the class label covers multiple variants, credit extends only to their common path. D for registration means a compiled class exists, L includes a declared variant or alias. L for persistence credits a codec with a shared persistence path, P for history credits generic events without variant replay proof. L for operator access credits a targeted workflow, P the shared form or read surface. Neither certifies desktop parity. Execution requires a separate authority check for every row.

|Family or variant|Reg|ID|Terms|Checks|Store|History|Schedule|Events|Feed|Flow/value|Books/portfolio|Risk/research|Execution|Operator|Financial tests|
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
|Common equity|D|D|D|L|L|L|L|D|L|L|L|?|?|L|D|
|Preferred and convertible equity|L|L|D|L|L|L|P|P|?|P|P|?|?|P|L|
|Depositary receipts and rights as distinct classes|X|?|?|?|?|?|?|?|?|?|?|?|?|?|?|
|Warrant|D|L|L|P|L|P|?|?|?|P|?|?|?|P|?|
|Fixed coupon bond|D|D|D|L|D|D|D|L|?|D|L|L|?|L|D|
|Zero coupon bond|L|L|D|L|L|P|D|P|?|L|P|?|?|L|D|
|Floating and inflation-linked bonds|L|L|D|L|L|L|L|P|?|L|P|L|?|L|L|
|Call and put features|L|L|D|L|L|P|D|L|?|L|P|?|?|L|L|
|Municipal, sovereign and private placement debt via Bond|P|P|P|P|P|P|P|?|?|P|?|?|?|P|?|
|Convertible debt, distinct conversion economics|?|?|?|?|?|?|?|?|?|?|?|?|?|?|?|
|Fixed and floating term or amortizing DirectLoan|D|L|D|L|L|P|L|P|?|L|P|?|?|P|L|
|Syndicated, revolving or mezzanine features via DirectLoan|P|P|P|?|?|?|?|?|?|?|?|?|?|?|?|
|Repo|D|L|L|P|L|P|L|?|?|P|?|?|?|P|?|
|StructuredCredit including MBS and ABS|D|L|D|L|L|L|L|L|P|L|L|?|?|L|D|
|CMO waterfall and PO or IO strips|L|P|P|P|P|P|P|?|?|?|?|?|?|P|?|
|StructuredNote, contingent payoff|D|L|L|P|L|P|X|?|?|P|P|?|?|P|?|
|Listed option and future|D|L|L|P|L|P|–|?|?|P|P|?|?|P|?|
|FX spot, deliverable and non-deliverable forwards|D|L|L|P|L|P|?|P|?|P|?|?|?|P|?|
|General non-FX forward as dedicated class|X|?|?|?|?|?|?|?|?|?|?|?|?|?|?|
|Two-leg vanilla interest-rate swap|D|L|D|L|L|L|L|P|?|L|?|P|?|P|L|
|Cross-currency swap in vanilla netting path|P|P|L|L|P|P|P|?|?|X|?|?|?|P|L|
|CDS, swaption, cap or floor|D|L|L|P|L|P|?|P|?|P|?|?|?|P|?|
|Mutual fund and ETF via InvestmentFund, MMF|D|L|L|P|L|P|L|L|?|L|P|?|?|P|L|
|Certificate of deposit|D|L|D|L|L|D|L|?|?|L|?|?|?|P|D|
|Deposit, commercial paper and Treasury bill|D|L|L|P|L|P|L|?|?|P|?|?|?|P|P|
|Cash sweep|D|L|L|P|L|P|P|?|?|?|?|?|?|P|?|
|CryptoCurrency and Commodity|D|L|L|P|L|P|–|?|?|P|?|?|?|P|?|
|Private fund, real estate and guarantee|D|L|L|P|L|P|P|?|?|?|P|?|?|P|?|

### How to reproduce or challenge the classifications

* Start in `src/Meridian.Contracts/SecurityMaster/` with `SecurityAssetClassDeclarations.cs`, `AssetModules/*AssetModule.cs` and `SecurityCanonicalAssetHomes.cs`. Compare the field sets, required identifiers, underlying roles and actual calculation behavior against `src/Meridian.FSharp/Domain/SecurityMaster.fs`. Default quoted-price dispatch in `SecurityAssetClassCatalog.cs` earns at most partial valuation credit on its own. Readiness requirements in `SecurityAssetPackRegistry.Readiness.cs` are evidence demands, never proof of delivery.
* Test names here resolve under `tests/Meridian.Tests/SecurityMaster/` unless qualified. `SecurityAssetTermsSchemaEncodeSweepTests`, `SecurityMasterAssetClassSupportTests`, `SecurityMasterReplayCorpusTests` and `BondProjectionGoldenTests` distinguish codec, creation, replay and actual projected rows. Shared form support comes from `SecurityAssetTermFormModel.cs` and the browser's `components/meridian/security-create-draft.tsx`. Most descriptors turn off basic creation. WPF has `Models/SecurityMasterChangeHistoryRow.cs`. No per-family UI parity is inferred.
* `SecurityIncomeCashFlowProjectorTests` separates declared dividends from return of capital and folds cancellations. `SecurityMasterPreferredEquityAmendmentTests` and `SecurityMasterConvertibleEquityAmendmentTests` cover amendments, without establishing actual exercise. `NasdaqTraderIngestCreateValidationTests` covers the listing intake boundary.
* `SecurityMasterCashFlowValidTimeTests`, `SecurityMasterAmortizationLedgerBridgeTests`, `../Application/SecurityMasterCashFlowServiceTests.PrincipalConventions.cs`, `../FixedIncome/BondWorkflowServiceTests.InflationCutoff.cs`, `../FixedIncome/BondWorkflowServiceTests.FinalExercise.cs` and `../FixedIncome/BondPortfolioCombinedStressPricingTests.cs` cover different economic questions. An unchanged booked accrual after correction is distinct from a revised projection. `CertificateOfDepositCalculationProfileTests` protects legacy replay.
* `DirectLoanAndSwapEconomicRuleTests` includes warnings for invalid dates, amounts and collars. A warning alone does not prove write refusal. `SecurityVanillaSwapProfile.cs` requires two opposite fixed/floating legs, explicit currency and no principal exchanges. `ForwardCurveCashFlowTests` includes refusals for ambiguous units and missing resets. `OtcExposureServiceTests` covers the separate exposure service, without proving each class is linked to an OTC contract.
* `SecurityFactorObservationKnownAtTests`, `SecurityFactorRecoveryTests` and `FactoredAmortizationLedgerBridgeTests` support factor-specific claims. The labels in ADR-022's canonical home do not establish tranche waterfall execution. `StructuredNoteAssetModule.cs` explicitly chooses fair value through profit or loss and excludes the coupon posting path. A participation ratio cannot be normalized as annual coupon interest.

### Extension economics

**Floating amortizing syndicated facility.** Reuse DirectLoan borrower, spread in basis points, index, reset frequency, dated principal rows, identifiers, version envelope and existing replay. Financial specialization requires a facility and tranche relationship, draw limits, agent allocation rules, effective participation changes, floors and fixing conventions. Keep actual draws, ownership and allocations in lending. A missing extension is binding a dated share and fixing source to the relevant schedule revision. First expose one tranche with a dated participation change through the existing terms query, projection and form, with lending showing gross versus allocated principal. Keep historical missing shares unknown. Add a versioned optional block, F# binding, schema and round-trip tests. Check normalized projection columns and indexes before deciding whether relational migration is needed. Provider adapters must distinguish agent-level notices from lender amounts. Test a 40% share of a 1,000 unit gross repayment as 400 units, duplicate notice replay and a change effective after repayment. Document ex-date entitlement policy before enabling allocation. Bulk syndicate dashboards are optional. Cost is high because entitlement policy crosses domains.

**Cross-currency interest-rate swap.** Reuse stable leg IDs, per-leg currencies, schedule conventions, OTC lifecycle and revision evidence. Keep the vanilla profile narrow. Specialization includes independent calendars, principal exchanges, FX resets, collateral currency and discount curves. The missing consumer contract is a set of dated, signed amounts by currency with retained valuation inputs. Start with a read-only per-leg schedule API and two native-currency tables in the clients. Keep FX translation in valuation and collateral in OTC. Extend versioned terms and F# codec only for new exchange or reset conventions. Audit stored receipt rows and projection keys for leg and currency identity, introducing an additive version if absent. Provider adapters need timestamped FX fixing and curve identifiers. Test that USD 100 receivable and EUR 100 payable never become zero and that missing FX blocks conversion without erasing native amounts. Document timing and sign conventions. Combined reporting is optional. Cost is high even without posting.

In both cases extending the existing module avoids a second registry. Duplicate hand-written field mappings are avoidable through the existing `SecurityClassPlumbingGenerationTests` and codec generation for mechanical changes. Neither generation nor a generic schedule array can supply allocation policy or FX economics.

## Twelve scenario traces at 10888868c4

These are code and test-source findings, independent of the execution results. Read each row left to right. A read consumes the named evidence without creating a revision or implying approval. Inspection names identify API or service seams, with no claim of rendered client parity.

Paths use A for `src/Meridian.Application/SecurityMaster/`, U for `src/Meridian.Ui.Shared/`, S for `src/Meridian.Storage/SecurityMaster/` and T for `tests/Meridian.Tests/SecurityMaster/`. Names denote C# file stems or symbols. Within T, SM expands to SecurityMaster and each listed stem ends in Tests.cs unless a suffix follows Tests. Routes below belong to U/Endpoints/SecurityMasterEndpoints.cs unless otherwise identified.

| Challenge and required outcome | Ingress, identity, normalization and control | Persistence, revision or correction | Projection, inspection and downstream use | Test evidence in T and residual question |
|---|---|---|---|---|
| Two providers claim one identifier on distinct securities. Keep both. | A/SecurityMasterConflictDetection groups eligible normalized values, excludes issuer-only and unknown kinds from ambiguous pairing. | A/PostgresSecurityMasterConflictService.GetOpenConflictsAsync detects pairs and persists conflicts. Resolution records the winner and resolver. | SecurityMasterConflicts exposes the queue. Reading it can trigger detection writes. A winner does not prove a duplicate merger. | SMConflictService, PostgresSecurityMasterConflictService. Measure high-cardinality pair generation before changing it. |
| A third source replaces both candidate values. Never attribute the replacement to a loser or winner. | A/PostgresSecurityMasterConflictService compares the canonical field to candidates using declared field type. | ResolveAsync can supersede a stale conflict. Winning field provenance uses the locked version. | SecurityMasterConflictResolve supports review. The canonical projection remains the economic input to consumers. | PostgresSecurityMasterConflictService covers stale attribution and changed candidates. No proof that arbitrary vendor units are equivalent. |
| Reused ticker and retroactive alias correction. Reconstruct ownership at both dates. | A/SecurityMasterQueryService.GetRecordedByIdentifierAsOfAsync normalizes kind, value and provider, tests half-open validity, ignores disabled aliases. | Latest eligible stream version by recorded timestamp plus alias revisions. Multiple security IDs yield null. | U/Services/CorporateActionCashDividendReconciliationSupport uses recorded lookup for ticker input. Missing and ambiguous results are indistinguishable at this boundary. | SMRecordedIdentifierQuery, SMRecordedIdentifierPostgres. Delayed commits can change the result at the same cutoff. Preserve the actual selected evidence for exact replay. |
| Pre-rename history requested under today's symbol. Avoid concatenating unrelated instruments. | A/SecurityMasterHistoricalSymbolTimelineResolver resolves at chunk start, then now, and chooses a primary era ticker from the projection. | Uses available identifier windows. No retained recording cutoff in this request. | src/Meridian.Application/Backfill/HistoricalBackfillService asks per chunk. An unknown ticker passes through. This is retrieval assistance, insufficient for proof of historical universe membership. | SMHistoricalSymbolTimelineResolver covers rename and unknown cases. Verify reuse and changes inside one chunk. |
| Migration package has equal counts but divergent currency or identifier claims. Withhold completion. | A/SecurityMasterExchangePackageReader verifies payload. A/SecurityMasterExchangeReconciler compares stable ID and live claimants without selecting ambiguous matches. | Verified package, current projections and package digest support read-only review. Current importable IDs have narrower scope than the crosswalk. | U/Endpoints/SecurityMasterEndpoints.Exchange.cs exposes review. Currency totals and differing field paths support remediation before import. | SMExchange covers currency, replacement, ambiguous ID and unavailable projection. Current matches alone cannot prove historical identity coverage. |
| Import cancelled after one create. Preserve committed rows and distinguish retry from revision. | A/SecurityMasterImportService iterates parsed rows, calls CreateAsync and classifies already-mastered failures separately. | Cancellation propagates and clears active status. This loop supplies no batch rollback or durable resume cursor. | SecurityMasterImportPlan supports replanning. Check guarded route availability before applying. The before/after open-conflict count delta cannot attribute conflicts under concurrent imports. | SMImportEvidencePostgres covers repeated ID without revision, SMImportGovernancePostgres covers governed staging. Interrupted restart still needs a controlled fixture. |
| Two edits combine to invalid dates. Revalidate after contention. | A/SecurityMasterWorkbenchCommandService handles governed field edits. The PostgreSQL composition binds overlay and draft writes. | A/PostgresSecurityMasterRevisionStore and governed transaction support rollback on failed draft insert or cancellation. | U/Endpoints/WorkstationEndpoints.SecurityMasterWorkbench.cs exposes review. Operators should reload after conflict before another proposal. | SMGovernedConcurrencyPostgres exercises two instances and rollback. No guarantee inferred for mixed durability or unrelated stores. |
| Stale coupon proposal after close review. Refuse outdated evidence. | A/SecurityMasterImpactPreviewService.CreateAsync checks revision identity and field baseline. A changed edited field blocks approval even if the value looks plausible. | ValidateAsync checks proposal fingerprint and canonical version. FileSecurityMasterImpactPreviewStore retains scoped evidence. Period lock changes can invalidate it. | U/Endpoints/WorkstationEndpoints.SecurityMasterImpact.cs exposes potential impacts. Missing prior flows cannot establish zero change. No restatement follows from preview alone. | Workbench/SMImpactPreview, Workbench/SMWorkbenchCommandServiceTests.ApprovalStaleness. Unchanged field approval and whole-receipt currency are distinct checks. |
| Backdated bond coupon change inside an accrual period. Protect prior accruals. | A/SecurityMasterCashFlowService.ValidTime.cs combines valid-time segments by accrual start, rejecting incompatible leg signatures. | The composed schedule reads terms as known now. Without a valid-time reader the latest projection is returned. | Compare projected rows with retained evidence. A/Valuation/SecurityValuationService can refuse historical DCF spanning multiple periods even when a schedule exists. | SMCashFlowValidTime, SecurityValuationValidTime. Validate consumer-specific cutoff and composition before using for accounting. |
| MBS factor corrected after a projection. Recover the case without replaying a paydown. | A/SecurityFactorObservationService.RecordAsync uses security ID and observation date. Missing wire factor must not become zero. | Ordered evidence supports RecoverAsync by observation ID after case-delivery failure. Cutoff governs visible factor. | SecurityMasterFactorHistory and SecurityMasterFactorDrift support inspection. A receipt can reproduce prior inputs. Realized principal still requires separate accounting evidence. | SecurityFactorRecovery, SecurityFactorObservationKnownAt. Test deployed case delivery and closed-period policy separately. |
| Spinoff providers disagree on successor and ratio. Preserve both. | A/CorporateActions/CorporateActionIngestOrchestrator retains provider terms and raw evidence separately. | Provider revision handling is distinct from declared and terms-derived links in S/PostgresSecurityUnderlyingGraphStore. Declared edits retain actor and replaced state. | Corporate action operations and SecurityMasterUnderlyings support inspection of different facts. A link does not establish distribution entitlement or an exposure amount. | CorporateActionIngestOrchestratorTests.RetainedEvidence, SecurityUnderlyingGraphPostgres. Automatic successor propagation across these systems is unverified. |
| Projection replay commits before conflict processing fails. Recover without reverting newer facts. | A/Rebuild/SecurityMasterRebuildOrchestrator reads retained changes or a warm set on a cold cache. | Projection batch and checkpoint persist before cache update. Conflict work can fail separately. | A/SecurityMasterProjectionChangeHandler refreshes remote changes from durable state. An up-to-date detail view alone cannot prove queue completeness. | SMRebuildOrchestrator covers retry and cancellation, SMProjectionChangeNotification covers remote refresh. Verify crash recovery across actual process loss before claiming delivery guarantees. |
