# Security Master institutional review · 2026-12-13

**Status:** draft for Level 2 human review
**Owner:** core-team
**Reviewed:** 2026-12-13
**Scope:** Engineering

## Decision and baseline

At `518d72c6673d34082ba6f8403da960270f5d0eb8`, the most useful increment is a safer correction
preview. The workbench already binds proposals to retained calculations. A past scheduled date
alone cannot establish settlement, and lifetime principal totals conceal timing changes. The
factor test wrapped a StructuredCredit calculation in another instrument's bond receipt. It did
not demonstrate operator access for a pool. Address these gaps on the existing read path.

This is a dated review alongside the [working plan](security-master-review-remediation-plan.md).
The baseline already includes class modules (#3744), unit repair (#3824), factor drift (#3901),
valuation windows (#3953), import evidence (#4118 and #4119) and lot identity (#4134). Keep those
investments. Open #4173 covers corporate-action ingestion and #4183 includes validation storage.
Neither owns receipt comparison. The following priorities are proposals, not roadmap commitments.

## Priorities after challenge

| Order | Decision and user outcome | Cost, alternatives and review |
|---|---|---|
| 1 · Now | Refuse comparisons across incompatible securities, versions, currencies, cutoffs, classes and calculation bases. Retain a specific explanation in the read result. Remove the payment assertion from the browser. | High confidence and low maintenance. A wording fix alone leaves invalid deltas. Keep the legacy date flag for readers and review financial interpretation and API compatibility. Reject any approach requiring new settlement facts. |
| 2 · Now | Show treasury and accounting the UTC timing split, distinct old and proposed row windows, and signed peak principal difference on the same receipt. A deferred maturity can move all principal even if its total is unchanged. | Moderate work. A ledger join needs book-specific recognition and settlement policy. A schedule comparison is independently useful today. Reject implied accounting consequences. Review date semantics and rounding. |
| 3 · Now | Admit comparable calculated StructuredCredit schedules and disclose retained factor differences and knowledge times. A steward can inspect a changed observation even when the schedule total is unchanged. | Moderate work. Re-querying current factors loses historical evidence. Do not rank sources or attribute all change to the proposed terms. Reject comparisons requiring live enrichment. Review pool conventions and retained inputs. |
| 4 · Next | Recover missing factor restatement cases from immutable observations. Test two writers and a case-sink failure after the observation commit. | High operational value, medium confidence pending reproduction. Prefer idempotent replay by observation identity over a distributed event bus. Verify case ownership, replay permissions and existing uniqueness before choosing schema changes. Stop if the sink already guarantees catch-up. |
| 5 · Next | Have accounting distinguish unavailable valid-time evidence from eligible current fallback at close. Show the basis and block only under an approved policy. | Strategically important but higher governance risk. Compare the same closed date at two recording cutoffs. Preserve prior calculations. A disclosure-only change can precede any policy migration. Defer posting decisions to accounting. |

Later, evaluate alias and identifier history for historical universes, operator recovery of partial
imports and paged drift. Experiment with separate swap-leg currency schedules only after per-leg
evidence is available. Preserve typed economic features, distinct identity scopes, source observations,
immutable releases and domain-owned accounting. A greenfield relational table per feature would
benefit some temporal joins but would duplicate codec, migration and audit responsibilities here.
Measure historical scans before materializing universes. No external data license, standard or
market convention is added by this change. Currency comparison is a lexical three-letter check,
without an ISO membership claim.

## Delivery contract and limits

Portfolio items 1–3 and the retained-calculation portion of 6 form one read-only change.
`SecurityCashFlowReceiptDiffCalculator.Compare` supplies the existing scoped cash-flow-diff route
and `SecurityCashFlowDiff` in the passport impact review. No change to receipt hashes, schema,
authorization, approval or historical calculations. Update server and browser together. An old
client can still mislabel the compatibility flag. A new browser with an old server withholds
amounts until the server returns timing evidence. WPF parity remains open.

- Require comparable base projections in instrument amounts. Check both sides against the
  envelope and each other. Keep an existing market-input refusal. A missing date on one complete
  schedule means an addition or removal. An absent calculation or empty schedule cannot supply a
  zero baseline. Refusal totals remain legacy placeholders and must never be interpreted.
- Group by UTC payment date. Subtract old from proposed in decimal, without rounding or FX.
  Compare distinct row intervals independently of row ordering, even when the amounts match.
  These are row windows, not a decomposition of intra-row interest segments. Partition by the
  economic date and retain the earliest signed maximum by absolute cumulative principal delta.
  A zero series has no peak date. This is not discounted value, liquidity at risk or a lot balance.
- Full calculations may differ before the proposed effective timestamp. Review date applicability
  separately. The production preview evaluates both sides using one capture cutoff. The inspector
  also distinguishes different retained cutoffs if supplied. It does not create a new historical
  run selector. A missing observed input does not imply a zero contractual factor.
- Synthetic checks in `SecurityCashFlowReceiptDiffTests`, `SecurityFactorObservationKnownAtTests`,
  `SecurityCashFlowDiffEndpointTests` and `security-cash-flow-diff.test.tsx` address the signed
  million-unit deferral, moved accrual boundary, mixed evidence, reopen, permissions, keyboard
  inspection and dated factor change. A 0.013 decrease on 1,000,000 face moves 13,000 of principal.
  Consult the PR validation record for execution scope.

**Matrix change since baseline.** For fixed bonds and calculated structured credit the scoped
API and browser add limited schedule comparison and timing inspection. Pool input differences
are visible when retained. This adds no valuation, settlement, posting or execution eligibility.
Historical instrument and schedule findings below refer to the pre-change tree.

## Security Master architecture and cross-asset assessment

Reviewed at `518d72c6673d34082ba6f8403da960270f5d0eb8`. These are baseline source and test observations. They do not certify a deployment, an asset class or a financial model. File references below use C for `src/Meridian.Contracts/SecurityMaster`, A for `src/Meridian.Application/SecurityMaster`, S for `src/Meridian.Storage/SecurityMaster` and T for `tests/Meridian.Tests`. Symbols generally correspond to filenames.

### Ownership and evidence

| Boundary | Authority and incoming evidence | Derived outputs, compatibility and controls |
|---|---|---|
| Entity and instrument | `Meridian.Storage/EntityMaster/Migrations/001_entity_master.sql` stores legal entities, parent and issuer links. `Meridian.FSharp/Domain/SecurityTermModules.fs` also carries issuer reference fields. | `Meridian.Application/EntityMaster/IssuerConcentrationService` groups supplied gross by dated issuer, accounting separately for unlinked symbols. A parent name or underlying link alone cannot establish exposure. Reproduction of what was known about a parent at an earlier time needs additional evidence. |
| Identity and venue | Internal SecurityId, identifier kind, provider, listing and dates have distinct meanings. See A/`SecurityResolver`, C/`SecurityListingIdentity`, S/migrations 016, 032, 038, 048, 049, 062 and 076. | Primary MIC, individual listing IDs and execution venue differ. Listing consistency checks may be advisory. Historical aliases, redirects and underlying links need separate query policies. A stable security need not have a stable ticker. |
| Terms and classification | `Meridian.FSharp/Domain/SecurityMaster.fs`, `SecurityMasterCommands.fs` and `SecurityEconomicDefinition.fs` hold typed cases, commands and economic definitions. C/`SecurityAssetClassDeclarations` feeds generated plumbing. C/`AssetModules` supplies class schemas, rate declarations, codec bindings and economic recovery. | A/`SecurityMasterMapping`, A/`Validation/Modules`, S/`AssetPacks` and `SecurityTermsProjectionRegistry` connect transport and projections. Preserve known format/version rules and opaque approved custom profiles. T/SecurityMaster/`SecurityAssetClassModuleTests`, `SecurityTermsStorageModuleTests` and 32 class fixtures in `tests/fixtures/security-master/terms-versions` check different boundaries. |
| Provenance, corrections and read models | A/`SecurityMasterImportPlanner`, `SecurityMasterConflictDetection`, `SecurityMasterWorkbenchCommandService` and `PostgresSecurityMasterRevisionStore` distinguish proposals, conflicts, field bases and approval. S/migrations 001, 027–028, 059–060, 069, 072–075 retain event, source and review evidence. | Events carry security, stream version, actor and recording time. A/`SecurityMasterValidTimeQuery` selects full assertions effective at V and recorded by T. The current `securities` row, projections and warm cache do not substitute for that query. Test anchor T/SecurityMaster/ValidTime/`SecurityTermsValidTimeTests`. Loading a stream per query warrants measurement before building a historical universe. |
| Observations and events | Price history, curves, factors, notices and corporate actions have distinct stores. See S/migrations 034, 052, 065, 066, 074, 078 and A/CashFlow/`FileBondObservedFixingStore`. | A/`SecurityMasterCashFlowService` builds schedules. A/CashFlow/`ContractualCashFlowPreviewService` resolves contracts and pins. A/Valuation/`SecurityValuationService` selects models. T/SecurityMaster/`SecurityFactorObservationKnownAtTests` and `SecurityValuationValidTimeTests` cover bounded histories. Future projected cash does not establish settlement. |
| Positions, accounting, exposure | Holdings, booked bases, financing state and executions remain consumer-owned. See `Meridian.Instruments/AssetOperations`, A/`SecurityMasterAmortizationLedgerBridge`, A/CorporateActions/`CorporateActionCaseAccountingService`, A/Otc/`OtcExposureService` and S/migrations 050, 054, 056. | Position marks need dated lots, scope, units and fresh price evidence. T/SecurityMaster/`AssetPositionMarketValuationServiceTests` explicitly refuses several contract classes and unproven scope. OTC legal contract events and collateral are separate from generic instrument valuation. |
| Operators | `Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.*`, `Meridian.Ui/dashboard/src/screens/accounting-screen.security-master*.tsx` and `Meridian.Wpf/ViewModels/SecurityMaster` consume service data. | Review inbox, held amendments and exceptions have client surfaces. Bond-specific desktop models include analytics and position valuation. An API route does not prove client parity, effective authorization in a particular host or guided creation for every family. |

ADRs 022 and 027 establish canonical class homes and economic model consolidation. ADR 024 is accepted with a proposed amendment. ADRs 025, 026, 033 and 034 are marked proposed even where code implements parts of the design. Treat their wording as design context and verify actual behavior at each consumer.

### Baseline capability matrix

D = demonstrated by a concrete source path or financial fixture, L = implemented within limits, P = partial foundation or adjacent support, X = explicitly unsupported in the named path, – = inapplicable to the stated scope, ? = unverified. Test fixtures were inspected here, not executed by this review lane. Shared class registration earns D for the class, L for a named variant and P for a possible classification or related model. Storage covers payload/codec and projection infrastructure. History covers the common revision mechanism. Neither column asserts live PostgreSQL replay of every variant.

| Family or variant | Reg | Identity | Terms | Validation | Storage | History | Schedule | Lifecycle | Ingest | Flows / value | Books / positions | Risk / research | Execution | Operator | Financial tests |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| Common equity | D | D | D | L | L | L | – | D | L | D | D | L | ? | L | D |
| Preferred / convertible equity | L | L | D | L | L | L | P | P | L | P | P | L | ? | L | L |
| Depositary receipts | P | P | L | ? | P | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? |
| Subscription rights | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? |
| Warrants | D | L | L | L | L | L | P | ? | ? | ? | ? | ? | ? | P | ? |
| Fixed / zero coupon bonds | D | D | D | L | L | D | D | L | L | D | D | L | ? | D | D |
| Floating bonds | L | L | D | L | L | L | D | L | P | D | P | D | ? | L | D |
| Inflation-linked bonds | L | L | D | L | L | L | L | P | P | D | ? | L | ? | L | D |
| Callable / putable bonds | L | L | L | L | L | L | L | L | P | L | P | P | ? | L | L |
| Convertible debt | L | L | P | P | P | P | P | ? | ? | ? | ? | ? | ? | P | ? |
| Municipal / sovereign bonds | L | L | L | P | L | L | L | P | ? | P | P | ? | ? | L | ? |
| Private placements | P | P | P | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? |
| Direct term loans, fixed / floating | D | L | L | L | L | L | L | L | L | L | L | P | – | L | L |
| Amortizing loans | L | L | L | L | L | L | L | L | P | L | P | ? | – | P | L |
| Syndicated facilities | P | L | P | ? | P | P | ? | ? | ? | ? | ? | ? | ? | ? | ? |
| Revolvers / mezzanine | P | P | P | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? |
| Repo | D | L | L | L | L | L | P | ? | ? | P | P | ? | ? | P | P |
| MBS / ABS | L | L | L | L | L | L | D | L | L | L | L | P | ? | L | D |
| CMO / CLO tranches | L | L | L | P | L | L | P | P | ? | ? | ? | ? | ? | P | ? |
| Interest-only / principal-only strips | L | L | P | P | P | P | ? | ? | ? | ? | ? | ? | ? | P | ? |
| Structured notes / contingent returns | D | L | L | L | L | L | P | ? | ? | P | L | ? | ? | P | L |
| Listed equity options | D | L | L | L | L | L | L | P | ? | P | P | P | P | L | L |
| Futures | D | L | L | L | L | L | L | P | ? | P | P | P | ? | L | P |
| Non-FX forwards | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? | ? |
| Deliverable FX / NDF | D | L | L | L | L | L | L | P | ? | ? | ? | P | ? | P | ? |
| Vanilla interest-rate swap | D | L | D | L | L | L | D | L | ? | L | ? | L | ? | L | D |
| Cross-currency swap, single projection | L | L | L | L | L | L | L | P | ? | X | ? | P | ? | P | D |
| CDS / swaptions / caps and floors | D | L | L | L | L | L | P | P | ? | ? | ? | P | ? | P | ? |
| Mutual funds / ETFs | L | L | L | L | L | L | P | P | ? | P | P | ? | P | P | L |
| Money market funds | D | L | L | L | L | L | P | P | ? | P | P | ? | P | P | L |
| Treasury bills / commercial paper | D | L | L | L | L | L | P | ? | ? | P | ? | ? | ? | P | L |
| Certificates of deposit | D | L | D | L | L | L | L | P | ? | L | P | ? | ? | L | D |
| Deposits / cash sweep / FX spot | D | L | L | L | L | L | P | P | ? | P | P | ? | ? | P | P |
| Digital assets / commodities | D | L | L | L | L | L | – | ? | ? | ? | ? | ? | ? | P | ? |
| Private funds / private equity / real estate | D | L | L | L | L | L | P | ? | ? | ? | P | ? | – | P | ? |
| Commitments / guarantees | D | L | L | L | L | L | P | ? | ? | ? | ? | ? | – | P | ? |

### Evidence that separates the rows

* Equity classification includes preferred and convertible terms. See `EquityAssetModule`, A/`SecurityEconomicDefinitionAdapter` for depositary ratios, `Meridian.Infrastructure/Adapters/NasdaqTrader/NasdaqSymbolDirectoryParser`, T/Ui/`SecurityMasterPreferredEquityEndpointsTests` and T/SecurityMaster/`CorporateActionGoldenLedgerTests`. These do not demonstrate convertible bond pricing or rights allocation.
* T/Application/`SecurityMasterCashFlowServiceTests.DeclaredConventions` and `.ScheduleCharacterization` document different outcomes for declared and legacy day counts. T/FixedIncome/`BondAnalyticsFloatingTests`, `BondWorkflowServiceTests.InflationCutoff` and `BondWorkflowServiceTests.FinalExercise` exercise fixings, forecast cutoffs and exercise. `BondSubclass` labels alone cannot establish tax or conversion treatment.
* See T/SecurityMaster/`DirectLoanAndSwapEconomicRuleTests` for warnings and T/Application/DirectLending/`DirectLendingServicerStatementLoanResolutionTests` for matching. LoanX and CLIP identify facilities. They cannot establish participant shares. A commitment balance cannot reconstruct revolving draws.
* C/`SecurityCanonicalAssetHomes` and `StructuredCreditAssetModule` identify securitized product types. Factor history and factor-based accrual tests establish neither a tranche waterfall nor correct separation of strip cash. T/Ledger/`StructuredNoteAccountingTemplateTests` covers evidenced mark adjustments and excludes bond accrual.
* T/SecurityMaster/`SecurityVanillaSwapProfileTests` exercises a USD 100,000 swap paying 3.65% ACT/365 and receiving 5% ACT/360 over 90 days. The analytical net is USD 350. A/CashFlow/`ContractualCashFlowPreviewService` refuses cross-currency aggregation. T/SecurityMaster/`OtcContractLifecycleRulesTests` covers the separate legal contract boundary.
* T/Execution/`PaperLotConventionTests` covers simulated contract and fund denominations only. T/Application/`SecurityMasterCashFlowServiceTests` distinguishes discount yield from coupon. Its `.RecordRateUnit` tests cover CD normalization. No asset row grants execution permission.

### Extension effort and architectural choices

| Work | Serviced floating amortizing loan | Cross-currency swap |
|---|---|---|
| Specialization | Reconcile dated draw lots, partial repayments, resets, caps, floors, and accrued interest at each event. `FromLoan` currently refuses custom schedules, IO transitions and changed balances. | Preserve separate leg currencies, signed payment streams, day counts, fixing conventions, holidays and principal exchanges. One currency per calculation contract currently bounds the engine. |
| Reuse and gaps | Reuse `DirectLoanAssetModule`, lending versions, servicing evidence and schedule kernel. Add a dated balance input bound to the loan version. Keep realized payments in lending. | Reuse `SwapAssetModule`, leg IDs, directions, reset schedules, per-leg conventions and curve pins. Add a multi-currency result contract with no implicit conversion. |
| Persistence and compatibility | Verify historical draw and servicing evidence before adding tables. Extend receipt version only where required. Round-trip old JSON and preserve legacy refusals when history is absent. | Version new receipt and API representations. Inspect swap projection migration 010 and decimal migration 071. Add SQL only if retained facts cannot be recovered. Preserve single-currency replay. |
| Provider and consumers | Map servicer payment IDs, effective and received dates. Preview in lending and treasury. Guard accounting separately. | Pin each fixing and curve source. Feed separate currency ladders to treasury. Any common-value risk view requires dated FX and valuation policies. |
| UX, tests and docs | Show balance segments and rejected rows in the preview. Test mid-period draws, duplicate payments, negative reset with a floor and backdated corrections. Document the servicing cutoff. | Display a stream per currency. Test holiday divergence, principal exchange signs, missing fixings and refusal of a scalar total. Update profile documentation and shared client contracts. |
| Cost and stop rule | Medium to large assuming dated servicing exists. Start with one draw and one partial repayment. Stop if only today's balance survives. | Large. Start with fixed legs and no FX conversion. Defer a new class unless legal terms diverge beyond the existing swap model. |

Avoid duplicating class registration or introducing another event store. Reuse generated plumbing for mechanical mapping and keep bespoke financial decisions in the consuming engine. A generic schedule editor is optional. The more immediate maintenance saving is a shared fixture per profile spanning admission, projection, refusal, receipt and replay.

## Financial scenario appendix

Baseline `518d72c6673d34082ba6f8403da960270f5d0eb8`. This independent pass traced source and test definitions. The validation report lists actual executions. Each case below describes the baseline, including any behavior corrected by the accompanying change.

### How to read the traces

Paths below use `A` for `src/Meridian.Application/SecurityMaster`, `C` for `src/Meridian.Contracts`, `S` for `src/Meridian.Storage/SecurityMaster` and `U` for `src/Meridian.Ui.Shared/Endpoints`. Class names identify corresponding files. Test names resolve under `tests/Meridian.Tests` in SecurityMaster, Application, Strategies or Ui.

Three common paths connect the cases.

* Identity intake goes through provider or file mapping, identifier-kind and provider-scope matching, then Security Master creation or amendment. Canonical claims resolve to a SecurityId. Operator conflicts and held amendments are exposed through `U/SecurityMasterEndpoints.cs` and `.HeldAmendments.cs`. Resolving ambiguity, correcting a field and merging identities have different effects.
* For an existing ID, workbench changes pass through a revision, review and publication path. `A/SecurityMasterImpactPreviewService.cs` binds canonical version, proposed terms, dependency fingerprint, ledger and released-report evidence to a scoped receipt. `A/SecurityMasterWorkbenchCommandService.ImpactPreview.cs` checks revision state and locks the source. Preview by itself publishes nothing. `SecurityMasterImpactPreviewTests` covers changed lock state, canonical changes, retries, isolation and digest integrity. This workflow cannot be assumed for every provider write.
* For reads, `C/SecurityMaster/StructuredCashFlowTermsResolver.cs` interprets declared terms. `A/SecurityMasterCashFlowService.Context.cs` binds selected terms, source, curves, observations and model to calculation receipts. `U/WorkstationEndpoints.SecurityMasterImpact.cs` exposes retained impact evidence. The cases distinguish source-recorded time, economic date, effective terms and actual settlement. Read-only calculations do not themselves approve amendments. Where tests begin with an already mastered fixture, upstream ingestion and database durability remain unproven by that fixture.

### Twelve scenarios

#### 1. Two issuers use the same ticker

For overlapping validity and distinct SecurityIds, `A/SecurityMasterConflictDetection.cs` separates scoped provider symbols from shared tickers. `A/SecurityResolver.ResolveCanonicalAsync` requests claims at the specified time. An ambiguous canonical lookup returns no ID through ResolveAsync. An exact-provider lookup has a separate contract. The open-conflict queue supports investigation. `SecurityMasterConflictServiceTests` covers three-way collisions and distinct scopes. `PostgresSecurityMasterConflictServiceTests` covers durable winner and resolver retention. Keep positions keyed to their original ID. Check that each execution adapter actually takes the canonical path before claiming universal protection.

#### 2. A retired symbol is reused and an alias corrected

`A/SecurityMasterService.Aliases.cs` requires a persisted result and refreshes cached aliases. `S/PostgresSecurityMasterStore.Aliases.cs` appends material corrections, preserves creation facts and disallows repointing an alias ID. `A/SecurityMasterQueryService.GetRecordedByIdAsOfAsync` consults recorded revisions. `SecurityMasterAliasEndpointsTests` covers conflict reporting and `SecurityMasterAliasSnapshotCacheTests` protects newer snapshots during rebuild. Separately, `A/SecurityMasterHistoricalSymbolTimelineResolver.cs` tries the chunk date, then today's lookup, then the current projection's interval-qualified ticker. Unknown symbols can pass through. This supports renames but does not prove what was known historically. Exercise ambiguity followed by reuse in backfills before using those results for point-in-time universes. See `SecurityMasterHistoricalSymbolTimelineResolverTests`.

#### 3. Providers submit 5 Percent and 0.05 Fraction

Both mean 5% annually. `C/SecurityMaster/StructuredCashFlowTermsResolver.cs` carries raw coupon and unit separately. `A/SecurityMasterConflictDetection.DetectFieldConflictsCore` compares the numeric coupon directly and can use field-level incumbent provenance. That numeric comparison alone cannot establish economic agreement. Equal numbers with different units also warrant review. Check other declaration-level conflicts and adapter normalization before inferring an actual missed or spurious case. Preserve both inputs for governed adjudication. `SecurityMasterFieldConflictDetectionTests` and `DeclaredRateUnitParityTests` separately exercise conflicts and consumer conversion. A paired ingestion-to-resolution fixture would close this gap.

#### 4. An elapsed floating reset has no fixing

For a mastered floating leg with declared resets or a current fixing dated later than the applicable reset, `A/SecurityMasterCashFlowService.cs` raises HistoricalFixingMissing when the historical rate is absent. A later quote cannot replace it. `ForwardCurveCashFlowTests.FloatingLeg_DeclaredResetWithoutObservedFixing_BlocksInsteadOfSubstitutingTheLatestFixing` covers this branch. A separate unit blocker can precede it. Compare reset evidence with the observed-fixing surface in `U/SecurityMasterEndpoints.ObservedFixings.cs`. Automatic reconciliation of a subsequently received observation into every leg, approval and replay is unverified. Preserve blocked evidence.

#### 5. A negative index meets a floor

`C/FixedIncome/BondFloatingRateEvidence.TryCoupon` supports the distinction between a negative reference rate and negative interest. With 1,000,000 principal, a quarter-year, −0.5% fixing and +1% spread, contractual interest is 1,250. A further −1% shift makes the coupon negative. An explicit zero floor yields zero, whereas unsupported signed interest is blocked without the floor. `DeclaredRateUnitParityTests` also checks legacy receipt replay and signed accounting refusal. Check source units and floor provenance before a governed correction. This evidence begins at the calculation contract and does not certify provider ingestion or posting.

#### 6. An amortizing schedule exceeds par or runs beyond maturity

`A/Validation/Modules/DirectLoanAssetValidationModule.cs` diagnoses repeated dates, nonpositive amounts and late payments. `DirectLoanAndSwapEconomicRuleTests` establishes warning severity. Separately, `A/SecurityMasterWorkbenchCommandService.PrincipalSchedule.cs` checks the effective staged and canonical bounds when a projection store is composed. Clearing a par override can itself make a schedule invalid. `SecurityMasterWorkbenchCommandServiceTests` covers retained bond terms and staged overrides. Preserve the prior revision on failed edits. Verify direct-loan import, retained loan revisions and servicing integration independently before assuming bond edit controls cover every loan.

#### 7. EUR payable and USD receivable on different schedules

`A/SecurityMasterCashFlowService.cs` checks distinct leg currencies and refuses MixedCurrencyLegs. A single net amount lacks an FX basis. `.Context.cs` retains compatibility for older receipts. `.ValidTime.cs` separately rejects changes in direction even with stable leg IDs. `SecurityMasterCashFlowServiceTests.CapturedReceiptOfMixedCurrencyLegs_RetainsTheRefusalAndReplaysIt` and `SecurityMasterCashFlowValidTimeTests` cover separate risks. Inspect the typed refusal. A usable extension would display per-currency schedules and assign conversion to valuation. A valid OTC record alone cannot justify a translated cash flow.

#### 8. A coupon correction after close changes scheduled interest

A proposed 5% to 5.25% quarterly 30/360 change on 1,000,000 increases each full coupon from 12,500 to 13,125 with unchanged principal. `SecurityCashFlowReceiptDiffTests` compares retained sides. Baseline `C/Workstation/SecurityCashFlowReceiptDiff.cs` equates payment dates through the UTC economic date with Paid. `src/Meridian.Ui/dashboard/src/components/meridian/security-cash-flow-diff.tsx` says “already paid” without a settlement source. A maturity extension can move all principal with zero lifetime principal delta. Inspect affected dates, locked periods and report evidence before approval. The preview expressly records LotImpactUnverified. It cannot establish cash receipt, exact lot exposure or authority to restate.

#### 9. October's pool factor is restated in November

`S/SecurityFactorObservations.cs` and `A/SecurityFactorObservationService.cs` separate observations from declared terms. The context calculation overlays eligible observations and retains dated factors. On 1,000,000 face a change from 0.874 to 0.861 advances 13,000 of principal, leaving total repayment unchanged in the StructuredCredit fixture. `SecurityFactorObservationKnownAtTests` contrasts November 1 and 5 cutoffs and checks replay. Its baseline diff helper wraps the calculations in an unrelated bond envelope, so that assertion alone cannot establish a valid structured-credit impact workflow. `SecurityFactorDriftTests` separately covers the capped StructuredCredit report. An observation discrepancy alone need not be schedule drift. Verify specific source lineage against the store and reconcile paydown actions before changing holdings. These tests do not establish realized MBS remittances.

#### 10. Two operators edit a superseded field

Submitted proposals with stale base values are refused before approval. `A/ApprovedFieldEditCanonicalMergeHandler.cs` checks again during merge. Unrelated edits may survive, and a field already at the target can converge. `SecurityMasterWorkbenchCommandServiceTests.ApprovalStaleness.cs` and `ApprovedFieldEditCanonicalMergeHandlerTests.StaleProposal.cs` cover aliases, convergence and the legacy exception for missing base snapshots. Refresh the draft and dependency receipt after conflicts. These deterministic tests alone do not establish multi-process lock behavior on PostgreSQL.

#### 11. A mixed file is cancelled after one write

`A/SecurityMasterImportService.cs` applies server attribution, imports individual rows and distinguishes file refusals, skips and row failures. `SecurityMasterImportServiceTests` covers a prior completed status surviving cancellation while active progress clears. That status is insufficient to infer which records remain. Reconcile source IDs against committed SecurityIds and conflicts before retrying. A tested duplicate skip does not guarantee restart from a durable cursor, atomic batch rollback or automatic approval of differing terms.

#### 12. A historical close predates a correction

`A/Valuation/SecurityValuationService.cs` checks recorded cutoff, identity, version and effective lifetime, and refuses historical DCF across multiple economic periods. `SecurityValuationValidTimeTests` and `SecurityMasterValidTimePostgresTests` address these boundaries. In contrast, `src/Meridian.Strategies/Services/SecurityMasterAccountingEventSourceAdapter.cs` requests a timeline as known now, uses terms before the exclusive end and can fall back to the latest projection without validity. `SecurityMasterAccountingValidTimeTests` covers fallback and in-period warnings. `A/SecurityMasterCashFlowService.ValidTime.cs` selects by accrual start. A mid-period amendment can therefore affect these consumers differently. Retain the original close inputs and expose a missing-validity exception before using an accounting rerun as historical proof. Splitting accruals requires an accounting policy decision.

## Institutional opportunities and critical screen

Baseline `518d72c6673d34082ba6f8403da960270f5d0eb8`. This appendix records candidate work **before selection**. Current delivery status belongs to the implementation report. The findings come from source inspection. A reachable branch in source does not establish a production incident, volume bottleneck or frequency of use.

### Professional perspectives

| Perspective | Work and evidence needed | Cost of leaving the gap | Candidate |
|---|---|---|---|
| Operations | Retry interrupted instrument imports against the same authorized source | Reconcile skipped rows by hand and risk double entry | 11 |
| Financial architect | Decide whether amounts, units and evidence permit a numerical comparison | False netting or unsupported claims of settlement | 1–3 |
| Engineer | Carry a new family through registration, validation and historical decode | Relearn multiple module contracts with each addition | 14 |
| Auditor | Reconstruct what an operator could have known and trace exceptions | A corrected observation may not explain the original decision | 5–6 |
| Accountant | Distinguish changed contractual amounts from posted adjustments | A past date may be mistaken for a paid coupon | 2, 4 |
| Portfolio manager | Identify dependencies supported by stable identity | Symbol coincidences may be read as confirmed holdings | 10 |
| Risk analyst | Investigate clustered factor discrepancies and unresolved underlyings | Missing source conflicts or overclaiming direct exposure | 7, 15 |
| Data steward | Review prior and successor observations, events and exceptions | Manually reconstruct paydown discrepancies across screens | 5–7 |
| Quant researcher | Reconstruct the ticker and terms available to a run | Current identity could leak into an old universe | 9 |
| Treasury | Separate earlier from upcoming contractual changes, by currency | Net totals hide timing mismatches and unfunded amounts | 2, 16 |
| Production operator | Resume observation cases, page scans and detect stranded projections | Repeated full scans or silent gaps after interruption | 5, 8, 13 |
| Product architect | Explain why a previously usable input can no longer support a workflow | Repeated re-selection of ineligible fixing evidence | 12 |
| Solo developer | Bound extension and operations cost with reusable fixtures and existing stores | Extra maintenance of parallel registries, engines or state | 13–16 |

### Evidence and scope

Paths use project names under `src/`. Unless qualified, application symbols are under `Meridian.Application/SecurityMaster/`, contract symbols under `Meridian.Contracts/SecurityMaster/`. Each row names an owner, an existing dependency and the smallest useful change. Effort assumes existing scoped services and synthetic fixtures, with no new provider licenses. Small means one projection or test slice, medium spans multiple contracts or consumers, large needs transactional or methodology work. Upkeep describes recurring burden. A read-only view or test requires no data migration unless stated. New transport fields should be additive. Never rewrite retained evidence to make a comparison possible.

| Candidate and category | Evidence, beneficiary and proposed slice | Acceptance and expected value | Tradeoff, critical rejection condition and cost |
|---|---|---|---|
| 1. Refuse incompatible receipt comparisons · integrity | `Meridian.Contracts/Workstation/SecurityCashFlowReceiptDiff.cs` checks one class and issue codes. The correction reviewer needs both retained calculations to describe the same security and currency under compatible models. Check on read in the comparison, keeping old digests intact. | A currency change produces a reason and no actionable delta. A supported coupon correction still compares. Eliminates accidental cross-unit subtraction. | Older ambiguous receipts may have less detail. Reject inferred FX, defaults or blanket refusal of valid historical versions. Small, low upkeep. |
| 2. Split payment-date impact by economic cutoff · treasury | That calculator sets `Paid` by date. `Meridian.Ui/dashboard/src/components/meridian/security-cash-flow-diff.tsx` prints “already paid”. Show scheduled earlier, same-day and later movements in the existing impact panel. Retain wire compatibility for legacy readers. | Offset a past increase with a later decrease. Both changes stay visible even when their sum is zero, with no settlement assertion. | More columns or summary lines. Reject a settlement classification without a ledger or custodian match. Small, low upkeep. |
| 3. Expose equal-amount accrual changes · audit | `ByPaymentDate` summarizes boundaries with min/max. The comparison owner can retain old and proposed component windows from `SecurityCashFlowScheduleRowCodec` versions where present. | Same total and outer range with a shifted internal split shows a timing change or explicit lack of evidence. No false inference of identical accrual. | More receipt detail. Reject synthetic segment boundaries for old rows or diffing raw JSON order. Medium, version fixtures maintained. |
| 4. Route changed dates to period review · accounting | `Meridian.Contracts/Workstation/SecurityMasterImpactPreviewDtos.cs` retains books, periods and completeness. Accounting can cross-reference changed dates to the retained book windows in the read view. | A date in a closed window raises a review lead for that book. Partial coverage stays partial. Fewer manual date comparisons. | Cash date alone cannot identify posting or recognition date. Reject automatic restatement or treating unmatched dates as open. Medium, period-policy upkeep. |
| 5. Recover missed factor restatement cases · resilience | `SecurityFactorObservationService.RecordAsync` reads a predecessor, records, then separately calls case sync. The observations owner should establish deterministic per-date order in the store and reconcile missing cases by existing observation-specific keys. | Simultaneous first submissions with different factors generate one transition. Failure after append followed by retry restores one case without reopening resolved ones. Protects review evidence. | Requires proven ordering, case lifecycle and transaction boundaries. Inspect existing append log before any additive index or outbox. Reject if ordering is unknowable or recovery already proven. Large, database and replay upkeep. |
| 6. Inspect the factor vintage used · provenance | `Meridian.Ui.Shared/Services/SecurityFactorHistoryReader.cs` reads current effective observations and reduces them to dates and factors. Steward view can query the existing known-at overload for an observation-only comparison with current data. | October factor 0.874, corrected in November to 0.861, shows two vintages and sources. Separates later knowledge from the historical calculation. | Full history also needs term and action cutoffs. Reject branding current actions as historical or joining by ticker. Medium, cutoff fixtures. |
| 7. Flag paydown disagreements independently of terms · reconciliation | `SecurityFactorDriftAnalyzer` explicitly excludes disagreements without a schedule. Reuse projected conflict points for a separate observation-versus-paydown lens for stewards. | A paydown at 0.88 and observation at 0.87 with no schedule show a 0.01 factor gap and action reference. Schedule drift counts stay unchanged. | Distinct dates and principal bases can make a match invalid. Reject one-sided or misaligned comparisons and automatic source selection. Medium, source-mapping upkeep. |
| 8. Page structured-credit scans by stable ID · scale | `Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.cs` calls LoadAllAsync, sorts and takes before per-security history reads. A store-backed keyset page plus one lookahead can give operators continuation. | On a frozen synthetic book, traverse all pages once, match full scan findings and measure rows read, query count and latency. | Live writes require explicit scan semantics. Add an index only with plan evidence. Reject extra infrastructure if measurements show little benefit and capped coverage suffices. Medium, query-plan upkeep. |
| 9. Disclose historical ticker fallback · research | `SecurityMasterHistoricalSymbolTimelineResolver` tries chunk date then current resolution and can return input unchanged. Market data can return the chosen path and identity evidence alongside the old string contract, with strict opt-in for replay. | A retired or reused symbol yields dated proof or explicit unresolved status. Current rescue never counts as historical proof. | Lower apparent coverage. Reject breaking ordinary backfill or asserting knowledge history beyond retained aliases. Medium, historical fixtures. |
| 10. Separate confirmed from candidate impact matches · portfolio | `Meridian.Ui.Shared/Services/SecurityMasterWorkbenchQueryService.Conflicts.cs` uses ID then normalized text when ID absent. DownstreamImpact passes null IDs for some rows. Split counts by evidence path in that view. | Two securities sharing a symbol cannot both claim a confirmed match from a symbol-only row. ID mismatch remains excluded. Avoid false exposure certainty. | Smaller confirmed counts and UI explanation. Reject deleting investigative leads or substituting string equality for identity. Small, low upkeep. |
| 11. Preview interrupted import recovery · onboarding | `SecurityMasterImportService` has per-row handling and rethrows cancellation. Reuse `SecurityMasterImportPlanner` and current resolution to classify a resubmitted file as matched, conflicting or unverified, showing source and line. | After cancellation at row two, show committed matches separately from actionable rows. No automatic retries, duplicate writes or invented original run state. | Current matches do not prove original writes. Reject if existing planning already supplies equal evidence. A durable restart cursor would need a separate schema decision. Medium, parser parity. |
| 12. Explain invalidated fixing selections · valuation | `Meridian.Instruments/FixedIncome/BondAnalyticsService.ObservedFixings.cs` checks security version, index, currency and cutoffs. Let the bond workflow explain which retained resets require re-evidence after a proposed change, reusing its eligibility predicate. | Version drift and publication after cutoff are separately visible. No silent substitution of a curve for an observed rate. Saves repeated failed requests. | Duplication risks inconsistent rules. Reject independent eligibility logic or automatic rebinding. Medium, analytics version upkeep. |
| 13. Surface interrupted rebuild stages · operations | `Rebuild/SecurityMasterRebuildOrchestrator` already coordinates checkpoint, durable readback and cancellable conflict scans. Add stage counters and deterministic failure-injection cases before considering new infrastructure. | Cancellation after durable persistence yields verified cache contents and separately observable conflict-scan status on retry. | Avoid security-ID metric labels and unbounded logs. Reject another checkpoint without a proven missed stage. Small, monitoring upkeep. |
| 14. Generate extension probes from module inventory · engineering | `SecurityAssetClassModules` already guards schema ordering and opaque codecs. Derive a test inventory for one selected economic field per family and pair it with independently authored financial expectations. | A missing consumer refusal or dropped field in a frozen historical fixture fails with module and version. Reduces extension discovery cost. | Registry-derived outputs cannot independently validate economics. Reject if equivalent mutation tests already exist. Small, one fixture per version. |
| 15. Trace unresolved dependencies to a review queue · relationships | The underlying graph in `Meridian.Ui.Shared/Endpoints/SecurityMasterEndpoints.cs` includes unmastered references. Reuse graph results in a scoped steward view grouping unresolved references by namespace and distinct dependents. | Same text in different namespaces remains separate. A cycle cannot inflate counts. Prioritize fixes by dependent count without exposure claims. | Requires access checks and bounded graph reads. Reject automatic merges, unscoped counts or equating dependence to risk magnitude. Medium, mapping upkeep. |
| 16. Preview two currencies without netting · extension experiment | `SecurityVanillaSwapProfile` explicitly refuses cross-currency legs. In an isolated Instruments test corpus, explore per-leg contractual schedules with explicit exchange rules and currencies. | A USD/EUR example shows distinct dated obligations with no combined total. Vanilla profile continues to refuse it. | Full support needs principal exchange, reset, FX, valuation and reporting policies plus governed versioning. Reject production enablement without these. Large, high ongoing methodology cost. |
| 17. Distinguish cancellation from absent report enrichment · reporting | `Meridian.Reporting/SecurityMasterReportingLookup.SwallowAsync` catches all exceptions. Preserve caller cancellation, distinguish outages from no match in report diagnostics, and retain existing legacy fallback markers. | A cancelled lookup stops work. An outage remains visible with no invented economic terms. Best-effort handling survives ordinary no-match. | Callers must handle cancellation explicitly. Reject a global hard failure for optional enrichment. Small, low upkeep. |

### Independent challenge

The strongest immediate evidence is the date-based settlement assertion and incomplete comparison guard. Items 1–3 share a retained evidence boundary. Group only demonstrably supported aspects and test old receipts first. Item 4 needs accounting policy even if its date join is simple. The factor stream offers greater operational leverage across instruments, but items 5–8 have separate atomicity, cutoff, reconciliation and measurement requirements. The observed read/write split motivates a failure fixture, not a claim of lost production data. Investigate 5 before relying on an exception count as exhaustive. A current-only view can ship independently under item 7.

Keep active ticker ambiguity rejection in `Meridian.Execution/SecurityMasterGate.cs`, existing valid-time leg signature guards, the ADR-025 capability check and frozen row codecs. A single eligibility score would erase the difference between identity resolution, economics, evidence and trading permission. A second master, universal payment engine or distributed replay service has no demonstrated cost advantage here. Alias supersession, nested schema and schedule work should be coordinated with issues #3128, #3129 and #3126. Verify actual code against old backlog text, especially payload formats (#3127) and governed workbench writes (#2001).
