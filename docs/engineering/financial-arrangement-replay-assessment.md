# Financial arrangement economics and portable replay assessment

**Status:** implementation and synthetic verification record

**Owner:** Security Master / Direct Lending (shared contractual cash-flow engine)

**Reviewed:** 2026-12-10

**Roadmap:** W10-ARRANGE-001; adjacent W10-CFSCEN-001 and W8-WPF-PARITY-001

**Risk:** Level 2; independent human financial-domain review required; do not merge automatically

## Decision and reviewed baseline

Retain Meridian's existing bounded hybrid architecture. Add portable, complete arrangement evidence
and dependency-independent replay to the existing calculation service and browser workflow. The
definition, shared engine, principal state, fee calculation and accounting owners remain distinct.
This is a calculation and structured exchange increment. It does not introduce a general contract
language, server draft database or authoritative instrument register.

The clean implementation checkout started from `origin/main` at
`c9cad46c210f6d324387c26e2ce2b04bb81ffbb9` after `git fetch origin main`. The branch is
`codex/arrangement-evidence-replay`. No material uncommitted user changes existed. Initial discovery
read a sibling checkout while the new clone completed; comparison confirmed the primary arrangement
source, tests and repository instructions were identical to the reviewed baseline. No sibling work
was changed. The first full-history clone was interrupted; the successful clone is shallow. Recent
merged work was checked through GitHub as well as the available local history.

A publication-time fetch advanced `origin/main` to `56225036574dff2cc9522ec7ccd7361342f56f70`
(backtest allocation improvement #4122, legacy replay planning redirect retirement #4126, and
shared optional-text normalization #4148). None changed the selected arrangement, engine,
workbench service or browser builder paths.
The implementation branch was rebased onto that fetched commit before publication. Only the
generated documentation-health inventory conflicted and was resolved by its native producer.
The reviewed financial source baseline remains the explicit commit above; the selected Contracts,
application, endpoint and browser calculation sources were unchanged by the rebase.

Read `CLAUDE.md` before `AGENTS.md`, then the proportional workflow, shared AI contract, navigation,
MDIF architecture/domain spine, source-module guidance, contract domain pages and test-writer skill.
Deep Review mode used separate architecture, financing-consumer and financial-verification lanes;
the coordinator owns integration, validation and publication. Automated critique is not human review.

Relevant current work inspected:

| Work | Relationship to this increment |
| --- | --- |
| [#4028](https://github.com/rodoHasArrived/Meridian-main/pull/4028), existing arrangement builder | Already delivered bounded templates, calculation, comparison and amendment preview. A second builder would duplicate it. |
| [#4139](https://github.com/rodoHasArrived/Meridian-main/pull/4139), opening-principal annual fees | Open at final overlap refresh, head `44537bd95840ec6ee2fa714cf28586296fe54189`; owns new fee semantics and browser fee controls. This increment preserves current fee behavior and retains complete supported output. Coordinate the shared browser file at integration. |
| [#4082](https://github.com/rodoHasArrived/Meridian-main/pull/4082), QLNet schedule verification | Merged before baseline; independent schedule verification remains its own financial capability. Packet consistency is not QLNet comparison. |
| [#4114](https://github.com/rodoHasArrived/Meridian-main/pull/4114), servicer remittance identity | Open; owns real loan attribution. A portable hypothetical package is not an importable remittance or servicing instruction. |
| [#4142](https://github.com/rodoHasArrived/Meridian-main/pull/4142), dated funding shortfalls | Merged before baseline; creates an adjacent future consumer, but this change does not promote hypothetical receipts into treasury cash. |
| [#4133](https://github.com/rodoHasArrived/Meridian-main/pull/4133), capability prerequisites | Merged before baseline; runtime setup readiness remains separate from arrangement economics support. |
| [#4087](https://github.com/rodoHasArrived/Meridian-main/pull/4087), posted book scope and revisions | Merged before baseline; book identity and historical accounting policy remain authoritative outside the builder. |
| [#3126](https://github.com/rodoHasArrived/Meridian-main/issues/3126), typed schedule diagnostics | Open; shared legacy payload validation remains broader work. This packet does not reinterpret legacy terms. |
| [#2001](https://github.com/rodoHasArrived/Meridian-main/issues/2001), Security Master workbench | Governs reference-data writes; portable calculations do not bypass approval or register securities. |
| [#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625), desktop parity | Shared service/routes support a later desktop surface; native WPF evidence import is not delivered here. |

## Architecture and authoritative ownership

The arrangement model already composes bounded principal, interest, repayment, fee, call and rate
revision inputs. `FinancialArrangementTemplates` defines four supported families.
`FinancialArrangementBuilder.Validate/Build` rejects unsupported combinations and maps valid terms
to one `ContractualCashFlowContract`. `ContractualCashFlowEngine` owns dated principal and interest
arithmetic, calendars, fixings, forward assumptions and exercise evidence. The builder adds fee
lines and component totals after the engine returns. `FinancialArrangementAnalysis` owns analytical
comparison and hypothetical amendment previews.

The existing `FinancialArrangementWorkbenchService` resolves governed curve versions under the
as-of date, knowledge cutoff and currency checks. Its existing HTTP and browser consumers prove
this is a working bounded model, not just serializable fields. Source inspection is distinct from
executed regression evidence reported below.

| Concept | Current owner / evidence | Boundary |
| --- | --- | --- |
| Stable financial identity | Security Master `SecurityId`, typed terms envelopes and governed revisions | A definition name or content hash is not a canonical security identity. |
| Hypothetical contract definition | `FinancialArrangementDefinition`, schema v1 | Explicit economics with no origination or transaction authority. |
| Supported template | `FinancialArrangementTemplates.All` | Fixed bullet, fixed amortizing, interest-only then amortizing, floating loan. |
| Economic components | `FinancialArrangementModels.cs` | Rate unit, principal, repayment, fees, fixings, calls, dated rate changes remain typed. |
| Contractual schedule | `ContractualCashFlowStream`, `ScheduleConventionTerms`, schedule kernel | Accrual/payment conventions and native currency remain identifiable. |
| Economic state | Engine opening/closing principal for a projection; Direct Lending servicing for actual loan state | A calculated closing balance does not replace a servicing balance. |
| Contractual event | Engine projected events; actual lending lifecycle/servicer events under their existing services | Scheduled cash is distinct from confirmed settlement. |
| Revision | Builder `ArrangementRateRevision` and amendment preview; Security Master/Direct Lending revisions for authoritative records | Hypothetical change does not amend a registered instrument or rewrite a journal. |
| Projected cashflow | `ArrangementCashFlowLine` and engine events | Interest, principal, fee and capitalized interest retain component identity. |
| Capability assessment | Builder capability rows | Definition acceptance, calculation, valuation, treasury, accounting and authority are separate. |
| Retained engine run | `FileContractualCashFlowRunStore`, accepted Security/Loan subjects | Existing packet is insufficient for full arrangement fees; no artificial subject ID is introduced. |
| Portable arrangement evidence | New `FinancialArrangementEvidence` | User-held calculation snapshot with exact terms, request, dependencies and complete output; no approval claim. |

Important source paths are under `src/Meridian.Contracts/CashFlows/Arrangements/`,
`src/Meridian.Contracts/CashFlows/`, `src/Meridian.Application/SecurityMaster/CashFlow/`,
`src/Meridian.Ui.Shared/Endpoints/FinancialArrangementEndpoints.cs`, and
`src/Meridian.Ui/dashboard/src/components/meridian/financial-arrangement-builder.tsx`.
The [domain model](../architecture/meridian-domain-model.md),
[arrangement guide](../domain/financial-arrangement-builder.md),
[schedule guide](../domain/contractual-schedule.md) and
[cashflow projection guide](../domain/contractual-cash-flow-projection.md) own the enduring rules.

## Lifecycle assessment

| Stage | Existing behavior and required inputs | This increment / failure and history behavior |
| --- | --- | --- |
| Select family and identify scope | Four templates, display name, currency, perspective; no real account required | Preserved in the exact request. No fabricated SecurityId or account. |
| Define economics | Principal, explicit rate unit, day count, dates, cadence, repayments, supported fees and options | Same component validation; missing terms are not supplied by import. |
| Validate and preview | Builder maps accepted terms and resolves required dependencies | Export requires a calculated result; unsupported or incomplete inputs cannot become verified evidence. |
| Inspect limitations | Typed diagnostics, engine blockers and capability rows | Retained and compared alongside monetary output. Unsupported fair value/accounting stay unsupported. |
| Retain editable source | Form state and caller-retained definition only on baseline | Download complete calculated package. Its original request remains available as structured source. Imported rich terms are inspected without lossy conversion into the limited form. |
| Register/approve actual revision | Existing Security Master and lending governance | Not invoked. Export and import do not create an authoritative record. |
| Calculate downstream | Existing preview/compare/amendment consumers | Replay feeds a real financial preview in the browser, using retained dependencies only. |
| Observe actual events | Existing lending servicing, settlements, portfolio and ledger owners | Unchanged. No connection from package replay to command handlers. |
| Compare expected and actual | Existing subject-specific projection/reconciliation owners | Deferred: a hypothetical file has no established settlement subject. |
| Amend | Existing fixed-rate/bullet maturity preview with history guard | Original and amended definitions can be exported separately; no automatic revision chain or applied amendment. |
| Reconstruct history | Existing engine packet replay; builder definition-only round trip | Complete arrangement replay now includes fees, source assumptions, calendar/curve snapshots and supported method versions. |

## Component capability matrix

`D` means demonstrated in inspected implementation; `P` partial or bounded; `U` unsupported in the
arrangement path; `?` not established by this review; `N/A` not applicable. These are source
classifications, not production certification. Executed tests below establish narrower examples.
Persistence columns distinguish a user-held package from authoritative server history.

| Component | Represent / validate | Schedule / calculate | Portable retention / history | Valuation / risk | Financing / portfolio / treasury | Accounting | Application / regression source |
| --- | --- | --- | --- | --- | --- | --- | --- |
| Fixed bullet principal | D / D | D / D | D / P | P analytic / U | P hypothetical / U / U | U | D browser / D |
| Equal-principal amortization | D / D | D / D | D / P | P / U | P / U / U | U | D / D |
| Level-payment amortization | D / D | D / D | D / P | P / U | P / U / U | U | D / D |
| Interest-only periods then amortization | D / D | D / D | D / P | P / U | P / U / U | U | D / D |
| Explicit repayments and residual balloon | D / D | D / D | D / P | P / U | P / U / U | U | P API / D |
| Drawdown/revolver balances | U / U in builder; D in separate lending owner | U in builder | U | U | D separate servicing / ? / ? | P separate policies | U builder / separate tests |
| Principal factors and notional changes | P engine/typed security terms | P family-dependent | P subject runs | P family-dependent | P existing consumers | P policy-dependent | U builder / existing engine tests |
| Fixed interest and dated rate changes | D / D | D / D | D / P | P / U | P / U / U | U builder | D / D |
| Floating reference + spread | D / D | D / D with observations/curves | D / P supplied provenance | P / U | P / U / U | U builder | P UI / D |
| All-in floor and cap | D / D | D / D | D / P | P / U | P / U / U | U | D / D |
| Reference-only collar | D / explicit refusal | U / U | U calculated packet | U / U | U / U / U | U | P representation / refusal tests |
| Compounding / PIK | P engine capability; not general builder composition | P supported engine conventions | P subject run | P instrument-specific | P separate lending | P separate policies | U builder / engine tests |
| Calendar-adjusted payment dates | D / D | D / D with declared calendar | D snapshots / P | P / U | P / U / U | U | P API / D |
| Separate accrual/payment adjustment | D / D | D / D | D / P | P / U | P / U / U | U | P API / D |
| Explicit irregular coupon periods | P engine; limited builder surface | P / P | P subject run | P / U | P / U / U | U | U simple form / engine tests |
| Upfront/periodic/exit fees | D / D | D / D | D complete arrangement / P | P analytic / U | P / U / U | U recognition | P form / D |
| Opening-principal annual fees | Open #4139 | Outside this baseline increment | Requires supported builder version | Outside batch | Outside batch | U recognition | Open PR evidence only |
| Commitment/conditional fees | P / explicit refusal | U / U | U calculated packet | U / U | U builder | U | U / refusal tests |
| Calls and puts | P call builder; broader engine | D eligibility / P scenario | D call terms / P | U option value / U | P scenario / U / U | U builder | P API / D |
| Prepayment/extension | P engine and amendment seams | P explicit scenario | P retained subject run | P / U | P separate lending | P separately governed | U simple builder / engine tests |
| Multiple parties/collateral/guarantees/seniority | P typed security/lending relationships | U general composition | P owner-specific | ? / ? | P separate domains | P separate policies | U builder / unverified here |
| Multi-currency/multi-leg arrangement | U builder; P engine legs | U builder | U builder | U / U | U aggregation without FX | U | Refused comparison / D refusal |

## Independent investigative passes and challenged scenarios

The three automated lanes reviewed architecture, actual financing consumers, and financial tests
independently before implementation. This is independent automated investigation, not independent
human acceptance. The following groups cover the requested passes A–AA:

| Passes | Finding / decision |
| --- | --- |
| A–C, Z | Existing typed components plus four templates already form a bounded hybrid. Extend them; no universal algebra. |
| D–G, M | Principal, interest, schedules and validation are owned by existing code. Preserve component identities and reuse actual calculation. |
| H | Curves have immutable versions and cutoff checks; supplied fixing records lack independent publication/recording timestamps. Preserve that limitation. |
| I–J | Builder fee output is outside engine event hashes. Loan servicing and confirmed cash have separate owners. |
| K–L | Retain call rights without presumed exercise; multi-currency and broad multi-leg builder combinations remain unsupported. |
| N–O | Browser authoring and analytical comparison exist. Add complete file exchange and reproduced result inspection rather than a second form. |
| P–Q, V | Existing amendment preview is hypothetical. Packet replay preserves an original calculation, not a new authoritative balance or revision store. |
| R–U | No automatic fair-value, treasury, risk or accounting qualification follows from packet integrity. |
| W–Y | Retain capability statements, validate structured exchange, verify complete fee-inclusive output with independent fixtures. |
| AA | Ranked original follow-ons include dependency inspectors, amendment evidence pairs and scenario-only obligation ladders. |

| Scenario | Intended behavior, invariant and evidence | Acceptance / recovery |
| --- | --- | --- |
| 1. Fixed bullet | USD 100,000, 6%, two exact 30/360 years: interest 6,000 each, final principal 100,000. Builder tests already cover it. | Export/reopen produces the same separate components; no settled cash. |
| 2. Amortizing loan | Five opening balances 100,000/80,000/60,000/40,000/20,000 at 6% give 18,000 interest and conserve 100,000 principal. | File replay retains exact schedules and final zero balance. |
| 3. Observed floating loan | USD 200,000 at 4% reference + 2%, 90/360: 3,000 interest. | Retain reset date/source/units; historical publication time remains unproven. |
| 4. Missing fixing | Missing reference evidence is not zero. | Export refused; correct the input and recalculate before retaining a package. |
| 5. Floor/cap | All-in rate is bounded; 2% + 1% with 4% floor gives 4%; 8% reference with 7% cap gives 7%. | Preserve declared basis; reference-only bounds remain refused. |
| 6. Interest-only interval | No scheduled principal during declared leading periods; later repayments use engine schedule. | Same component dates and amounts after replay. |
| 7. Calendar and accrual separation | Payment roll may change due date while unadjusted accrual preserves coupon. | Replay after installed calendar changes must use retained snapshot; incomplete query coverage fails. |
| 8. Irregular initial period | Engine supports explicit periods, but simple builder authoring is narrower. | Do not infer a missing stub convention or claim arbitrary stub authoring. |
| 9. Fee-inclusive output | Upfront 1% of 100,000 is 1,000, distinct from principal; two-year 6% bullet totals 113,000. | Changing only a fee line or total invalidates complete evidence even if engine hash still matches. |
| 10. Optional call | A first permitted call date is an opportunity, not confirmed redemption. | Retain provision; maturity schedule remains; no option value claim. |
| 11. Incompatible components | Over-repayment 110,000 on 100,000 nonrevolving principal is invalid. | Refuse a calculated package; correction remains caller-owned. |
| 12. Contract amendment | A separately calculated dated rate change preserves earlier output; original terms stay inspectable. | Original file is unchanged; no implicit accounting adjustment or legal amendment. |
| 13. Multi-currency | USD/EUR definitions are different native-currency analyses. | No combined total or reporting currency without an explicit conversion methodology. |
| 14. Dependency/history drift | Installed curve/calendar changes must not alter the saved economics. | Retained snapshots reproduce output; unknown methodology blocks verification. |
| 15. Authority / malformed import | A well-formed file is neither an approved instrument nor an authorized command. | Reject duplicates, unknown properties, altered hashes/flags; replay exposes no origination/posting/settlement service. |

## Opportunity portfolio

The following 25 opportunities mix engineering extensibility, authoring and financial integration.
`S/M/L` effort refers to relative implementation and recurring maintenance, not a delivery promise.
Each row includes a smallest useful result, acceptance and a reason to reject or defer it.

| # / verb-first proposal and beneficiary | Evidence, methodology, reuse and owner | Supported scope, dependencies, tradeoff and effort | Smallest useful result; acceptance / rejection criteria |
| --- | --- | --- | --- |
| 1. Retain complete arrangement calculations — analyst/reviewer | Fees live outside engine digest. Reuse builder/engine evidence; Contracts + workbench own package. | Current four templates, single currency; requires calculated result. File persistence avoids a competing register. M / S. | Export request, full output and dependencies; replay all monetary components. Reject engine-only evidence or authority claims. |
| 2. Reopen exact economic definitions — analyst | Form exposes less than schema. Reuse original JSON and preview contracts; browser owns presentation. | All supported packet fields preserved, advanced imported terms inspected read-only. S / S. | Download/open/re-download without decimal or field loss. Reject lossy mapping into the limited form. |
| 3. Reproduce calculations without installed dependencies — auditor/developer | Existing engine replay retains calendar/curve snapshots. Reuse its calendar source; Contracts owns calculation. | Supported method versions and complete snapshots; no live lookups. M / S. | Replace/remove live sources and reproduce fees+interest+principal. Reject fallback to current observations. |
| 4. Record knowledge-time fixing evidence — quantitative analyst | ArrangementRateFixing lacks recorded-at/version. Extend typed observation semantics under Security Master/market-data ownership. | Observed floating fixings; explicit legacy compatibility required. M / M. | Reject post-cutoff observation; preserve earlier revision. Reject invented publication timestamps. |
| 5. Expose irregular coupon templates — fixed-income analyst | Engine CouponPeriods/schedule kernel already support explicit periods. | One bounded short-first-stub family first; reference periods and calendars required. M / M. | Hand-check short coupon and final maturity. Reject generic stub switches without day-count semantics. |
| 6. Explain per-period interest dependencies — reviewer | Engine retains dates/balances; RateBasis is concise text. Reuse calculation trace rather than a second calculator. | Fixed/observed/projected floating supported paths. M / M. | Display principal, fraction, rate evidence, spread/collar and rounding. Reject reconstructed provenance that never existed. |
| 7. Retain amendment evidence pairs — lender/borrower | PreviewAmendment already calculates deltas and guards history. | Fixed-rate changes and bullet maturity; separate original/amended packets. M / M. | Link exact before/after with effective date/reason. Reject automatic apply or journal rewrite. |
| 8. Compare retained financing alternatives — treasurer | Analysis.Compare already checks currency/perspective. | Same currency, scope, as-of and assumption policy; no fair-value claim. M / S. | Consume reopened requests with disclosed comparable dependencies. Reject silently comparing different knowledge horizons. |
| 9. Add scenario-only obligation ladders — liquidity analyst | Existing treasury/ALM projection owners are actual consumers. | Separate hypothetical scenario, native currencies; not cash availability. M / M. | Dated deficit changes from verified obligation lines. Reject posting expected receipts as settled cash. |
| 10. Add reference-rate collar semantics — lending developer | Builder represents ReferenceRate but refuses it. | Fixed spread; prove reference collar then spread versus all-in order. S / M. | Distinct reference/all-in fixture; reject ambiguous floor basis or unsupported compounding. |
| 11. Reuse principal conservation diagnostics — instrument developer | Builder and engine both validate repayment shape. | Existing nonrevolving schedules; keep revolving owner separate. M / S. | Shared actionable overpayment/residual explanation through current consumers. Reject broad abstractions without a second real consumer. |
| 12. Build an explicit balloon authoring workflow — loan analyst | ExplicitSchedule already discloses residual bullet. | Existing fixed/floating supported schedule; dates and quantities explicit. M / S. | Enter repayments, inspect residual and conserve principal. Reject implicit negative amortization or a hidden payoff assumption. |
| 13. Explain installment collisions — operator | Calendar-adjusted dates may coincide; schedule engine owns periods. | Supported generated/explicit schedule distinction. S / S. | Typed period identities and diagnostic before economics are lost. Reject collapsing economically separate installments by display date. |
| 14. Calculate opening-principal annual fees — borrower | #4139 substantially implements the opportunity. | Fixed amortizing templates, declared annual basis. Owned by that PR. | Adopt after separate review; reject duplicate implementation here. |
| 15. Model commitment fees on undrawn balances — financing analyst | Commitment is representable but refused; lending drawdown owner exists. | Requires explicit commitment, utilization timeline, day count and fee basis. L / M. | One fee-on-undrawn scenario reconciles to retained draws. Reject original-principal substitution. |
| 16. Separate forecast prepayment scenarios — portfolio analyst | Engine prepayment paths and nonpostable assumptions exist. | Explicit voluntary assumptions, current supported methods only. M / M. | Compare interest/principal timing while retaining unexercised base. Reject treating forecast as confirmed redemption. |
| 17. Surface call eligibility and valuation limits — bond analyst | Existing eligibility events and capability rows. | Represented issuer calls; no option optimization. S / S. | Show eligible dates and unchanged maturity schedule. Reject first-call automatic termination. |
| 18. Produce contract support explanations — operator/developer | Runtime registry and arrangement capability rows solve different layers. | Per-operation mapping to actual template/consumer tests. M / M. | Explain why calculation works but valuation/accounting does not. Reject one universal supported boolean. |
| 19. Reuse native-currency obligation grouping — portfolio analyst | Existing currency-specific treasury rules. | Single-currency packets grouped by currency, no FX. S / S. | USD and EUR subtotals remain distinct. Reject aggregation with missing exchange methodology. |
| 20. Attach authoritative identity explicitly — instrument steward | Security Master is canonical; hypothetical definitions currently need none. | Governed registration/mapping decision and exact revision references. L / M. | Explicit authorized link with revision evidence. Reject a hash masquerading as SecurityId. |
| 21. Establish accounting applicability profiles — accountant | Ledger policies and source event recognition already own treatment. | One supported economic event/basis at a time; human policy review. L / L. | Governed candidate uses existing financial owner and reconciles. Reject arbitrary journals from contract components. |
| 22. Add desktop evidence inspection — WPF analyst | Shared service/routes and co-equal workstation policy. | Same packet/replay output; Windows acceptance required. M / S. | Open and inspect exactly the same result on WPF. Reject a desktop calculator fork. |
| 23. Expose read-only CLI/MCP replay — developer/agent | Current APIs and pure package contract can be reused. | Bounded files and calculation only; normal permissions. S / S. | Exit nonzero on mismatch, print component totals and versions. Reject expression execution or automatic financial commands. |
| 24. Build reusable scenario fixture catalogs — financial reviewer | Existing A–N tests are strong but spread across layers. | Independently derived expected cash plus provenance invariants. M / S. | Same fixture exercised through pure engine and HTTP/file consumer. Reject expected values obtained from production helper. |
| 25. Evaluate external contract interchange — integration developer | ACTUS/FpML separate financial terms, observations and workflows. | A documented compatible subset with source-level methodology comparison. L / L. | One reversible mapping with loss diagnostics. Reject adopting a universal DSL or claiming complete interoperability without calculations. |

### Ranked strongest opportunities

Scores are an architectural judgment on a 1–5 scale; higher effort and maintenance scores mean
lower expected burden. They are not empirical performance measurements.

| Rank / proposal | Correctness value | User value | Extensibility | Downstream value | Reuse | Effort | Maintenance | Confidence | Decision |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 1. Complete portable evidence + retained replay (#1–3) | 5 | 5 | 4 | 4 | 5 | 4 | 4 | 5 | Selected coherent batch. |
| 2. Knowledge-time fixings (#4) | 5 | 4 | 5 | 5 | 4 | 3 | 3 | 4 | Next financial-semantics decision; needs legacy policy. |
| 3. Amendment evidence pairs (#7) | 5 | 5 | 4 | 4 | 5 | 3 | 3 | 4 | Natural next increment over packages. |
| 4. Retained financing comparison (#8) | 4 | 5 | 4 | 5 | 5 | 3 | 4 | 4 | Needs comparable snapshot policy. |
| 5. Period dependency explanation (#6) | 5 | 4 | 5 | 4 | 4 | 3 | 3 | 4 | Reuse engine trace; avoid duplicate arithmetic. |
| 6. Scenario obligation ladder (#9) | 4 | 5 | 4 | 5 | 4 | 2 | 3 | 3 | Experimental consumer integration; separate scenario scope. |
| 7. Irregular coupon authoring (#5) | 5 | 4 | 4 | 4 | 4 | 2 | 3 | 3 | Strong domain value, larger convention burden. |

## Financial implementation contract

Established before integrating the selected production changes:

| Dimension | Contract |
| --- | --- |
| Families and combinations | Existing four template families and their current validators only. Serialization cannot expand support. |
| Required terms | Complete FinancialArrangementPreviewRequest, including definition, optional explicit as-of/cutoff, scenario and immutable curve pins. |
| Units and currency | Preserve decimal amounts, explicit Fraction/Percent/BasisPoints, native three-letter currency and lender/borrower perspective. |
| Principal | Reuse current bullet/equal-principal/level-payment/interest-only/explicit schedule method and overpayment validation. |
| Interest | Existing fixed/dated revision or reference+spread method with declared all-in collars; existing day count and rounding. Portable evidence refuses negative fixed/revision terms or evaluated negative interest because baseline absolute totals do not establish signed-interest economics. Zero interest is supported. |
| Calendar and timing | Retain actual engine calendar snapshots, source coverage and query coverage; never fall back to current calendars during replay. |
| Fees | Retain complete definition and separately calculated fee lines/totals. No capitalization, amortization or expense policy inferred. |
| Contingency | Preserve represented calls and engine limitations; no presumed exercise or confirmed settlement. |
| Calculation ownership | Same FinancialArrangementBuilder and ContractualCashFlowEngine. No browser financial arithmetic or second balance store. |
| Missing information | Incomplete/unsupported preview cannot export as verified calculated evidence. Replay failure returns diagnostics and no trusted monetary result. |
| Dependencies | Exact retained curve definitions/versions and calendar snapshots; validate identity, currency, as-of/cutoff and required references. |
| Persistence/versioning | User downloads a versioned JSON packet. Digest covers full request/output and source calculation culture; supported builder/engine/schedule method versions required. No server store/migration. |
| Authorization | Existing ViewSecurityMaster or ViewDirectLending calculation permissions and rate limits. Package grants no permission. |
| Historical evidence | Preserve original bytes; full output reproduction includes fees, capability statements and assumptions. A digest is not a signature or independent source authentication. |
| Compatibility | Additive routes/package type. Existing schemas, API methods, source stores and generated engine hash contracts remain unchanged. Unknown future packets fail closed. |
| Acceptance | Exact independent bullet/amortization/floating fixtures; retained dependency replay; fee/totals/provenance tampering refusal; bounded strict import; browser byte fidelity and stale-result rejection. |
| Exclusions | Server-side draft storage, legal documents, live activity, OCR/term extraction, cross-currency aggregation, new fee math, fair value, accounting, risk certification, WPF UI, CLI/MCP and executable user formulas. |

Independent review found that baseline negative-interest lines are converted to absolute amounts
in aggregate totals and analytical comparison. Open #4139 owns the broader correction. The new
package boundary refuses those outcomes, including floating outcomes, instead of reproducing them
with a supported-package label. Existing builder arithmetic is unchanged.

The portable result supports inspection and deterministic recalculation. It does not authenticate
the author, prove legal enforceability, certify a fixing's publication time, or establish that a
calculation was approved. A caller can intentionally author a new internally consistent hypothetical
package; that is different from altering a package while retaining its prior identity.

Strict export admission rejects missing required economic members, unknown clauses, duplicate JSON
names and decimal values that cannot be represented exactly. It reuses `SecurityScheduleDecimal`
rather than introducing new numeric parsing. Explicit zero values remain valid when the contract
supports them. Input and package limits are 4 MiB measured as UTF-8 bytes.

The packet retains the calculation culture because existing engine identifiers and diagnostic
text can depend on calendar and number formatting. Replay scopes that culture to the synchronous
calculation and restores the caller's culture in `finally`; process/default-thread culture is never
modified. This preserves existing engine identifiers and previously retained subject-run formats.
The browser shows the source culture with retained diagnostics, warnings, assumptions and cutoff
policy beside the reproduced financial amounts.

## Architectural alternatives and external methodology

Extending each instrument class separately has low initial conceptual cost but repeats validation,
schedule and dependency handling. A universal contract algebra would increase combination and
verification obligations before a concrete consumer needs them. Existing typed components plus
bounded templates reuse proven paths and keep exclusions visible; that is the selected architecture.
The portable packet is an evidence boundary around that architecture, not another economic model.

[ACTUS's methodology](https://www.actusfrf.org/methodology) describes standardized contract types
with a separation between contractual rules and uncertain inputs. Its
[technical specification](https://www.actusfrf.org/techspecs) maps terms to contractual events.
These are useful design comparisons, not dependencies adopted here. FpML's
[official schema documentation](https://www.fpml.org/spec/fpml-5-4-1-wd-1/html/confirmation/schemaDocumentation/schemas/fpml-enum-5-4_xsd/schema-overview.html)
illustrates explicit units and settlement/exercise classifications. The old schema page is used as
a conceptual source, not a claim about the latest standard. No external library or financial code
was copied. Meridian's installed methodology remains the calculation authority for this batch.

## Validation and critical review

The Linux workspace has .NET SDK 10.0.100, Node, the restored NuGet cache and dashboard dependencies.
Full compilation is limited by available memory: the C# compiler was terminated with code 137;
controlled 384/768 MiB managed-heap attempts produced explicit `OutOfMemoryException`. The browser
TypeScript process was also terminated with code 137, including a 1 GiB heap attempt. These are
failed validation attempts, not passing tests. Build servers were shut down and validation status
confirmed no active repository-owned build. `AGENTS.md` section 7 of its development guidance
provides the hosted-validation path when local machine capacity prevents reliable proof.

| Command / evidence | Recorded outcome |
| --- | --- |
| `dotnet restore tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj -p:EnableWindowsTargeting=true` | Exit 0; baseline duplicate QLNet package warnings. |
| `dotnet restore tests/Meridian.Tests/Meridian.Tests.csproj -p:EnableWindowsTargeting=true --disable-parallel -m:1` | Exit 0, 45 projects restored. |
| `npm ci --prefer-offline --no-audit --no-fund` in dashboard | Exit 0, 266 packages installed. |
| Focused Vitest: evidence panel, evidence API, existing builder and loan-book screen | Exit 0; 4 files, 26 tests passed, zero failed/skipped; panel accessibility check included. |
| Focused ESLint over changed TypeScript files | Exit 0. |
| Supplemental strict TypeScript program with the seven changed roots and the three existing ambient/test setup roots | Exit 0, zero diagnostics across 555 source files; original `tsconfig.strict.json` options unchanged. Full configured dashboard scope is 2,093 roots and is not claimed passed. |
| `dotnet build src/Meridian.Contracts/Meridian.Contracts.csproj --no-restore -m:1 -nr:false -p:UseSharedCompilation=false --verbosity minimal` | Exit 1; compiler termination 137 or explicit heap exhaustion. Full project compilation not established locally. |
| `dotnet test tests/Meridian.Contracts.UnitTests/Meridian.Contracts.UnitTests.csproj --no-restore -m:1 -nr:false -p:UseSharedCompilation=false -p:RunAnalyzers=false --logger 'trx;LogFileName=arrangement-contracts-project.trx' --verbosity minimal` | Diagnostic attempt also exited 1 at compiler termination 137; no tests executed by this full-project attempt. Disabling analyzers was local to this diagnostic command, not a repository or CI change. |
| `npm run build` in dashboard | Exit 137 at TypeScript checking. Route generation, all 77 design assets and workstation governance passed before termination; complete bundle not established. |
| `python build/python/cli/buildctl.py regen --fix` | Exit 247 during browser phase; complete generation not established by this attempt. |
| `dotnet format whitespace Meridian.sln --verify-no-changes --no-restore --verbosity minimal` | Exit 1; MSBuild workspace named-pipe creation denied (`SocketException (13)`). |
| `dotnet format whitespace . --folder --include <11 changed C# paths> --verbosity minimal` | Exit 0; applied whitespace-only formatting. |
| `python build/scripts/schema-control.py inventory --base-ref c9cad46c210f6d324387c26e2ce2b04bb81ffbb9` | Exit 0; 13 modules, 222 migrations, zero errors. No migration introduced. |
| `git diff --check`; file-size, inline-SHA256 and test-skip ratchets | Exit 0 for each. Existing 28 declared test skips are registered; no skip added. |

### Validation infrastructure support correction

The original documentation-only regeneration also terminated with code 247 after its first producer
completed. The snapshot inventory contained approximately 300.6 MB of file content. The orchestrator
retained separate copies of unchanged bytes after each producer and at each convergence boundary.
A narrow support correction now rereads every visible file and shares an immutable byte buffer only
when the newly read bytes compare exactly equal. Path membership remains independent in each
snapshot. It retains the invocation-original content for rollback and the prior pass for convergence.
Producer scope, file/symlink/mode checks, protection rules, exact content checks and the successful
exact-tree stamp requirement are unchanged. No policy, instruction or hook was modified.

`python3 -m unittest tests/scripts/test_run_maintained_generation.py` exited 0: 29 tests passed,
zero failed or skipped. Four additional scenarios verify same-length edits with preserved timestamps,
empty/binary/add/delete behavior, buffer reuse across multiple producers and three convergence passes,
and rollback to invocation-original prose after a later protection violation. The existing refusal,
mode and symlink cases remain active. The first native documentation-only regeneration after this fix exited 0 and converged in one pass,
with no protection violations; only the optional Docker/PlantUML step was unavailable (127).
Final exact-tree regeneration and publication results are recorded with the pull request; build-tool owner review is required for this supporting change.

### Executed financial scenarios and reproduction

An isolated scratch project linked 327 actual production files and the three actual repository
test files. No financial types, calculations or dependencies were substituted. Its standalone
project disables analyzers to fit the available memory; it is supplemental evidence and does not
replace the complete repository projects, architecture gates or hosted CI.

With .NET 10.0.100, `DOTNET_PROCESSOR_COUNT=1` and `DOTNET_GCHeapHardLimit=0x30000000`:

```bash
dotnet build ArrangementVerification.csproj --no-restore -m:1 -v:quiet
dotnet test ArrangementVerification.csproj --no-build --no-restore -m:1 --logger 'trx;LogFileName=arrangement-linked-source-final.trx'
```

Build exited 0 in 30.60 seconds with four existing engine nullable warnings and zero errors.
Tests exited 0: **75 discovered/executed, 75 passed, zero failed and zero skipped**. The split is
25 existing builder cases, 32 evidence cases and 18 literal-input admission cases. Final folder
formatting changed whitespace only after this run.

| Financial scenario | Independent expected result, matched exactly |
| --- | --- |
| Five-year USD 100,000 equal-principal loan, 6%, USD 750 upfront | Interest 6,000 / 4,800 / 3,600 / 2,400 / 1,200; principal 20,000 each year; total 118,750; ending principal zero. |
| Two-year bullet, original 5% versus second-year 6% amendment | Original 110,750; amended 111,750; original terms retained and call right unexercised. |
| Synthetic Following calendar, unadjusted annual accrual, USD 25 periodic fee | Coupons 6,000 on 2027-01-04 and 2028-01-03; total 112,050. |
| Retained 4% forward reference + 1% spread + 100 bp scenario, Actual/360 | Interest 1,500 and 1,516.66666667; total 103,016.66666667. |
| USD 40,000 first repayment and USD 60,000 balloon | Interest 6,000 and 3,600; total 110,350 across German and Thai replay cultures. |
| Source Thai culture, rate revision to 6.25% | Coupons 6,000 and 6,250; total 113,000; exact original event identifiers retained under English replay. |
| Principal beyond JavaScript integer precision plus a 0.00000001 fee | Exact total 9,007,199,254,740,993.12345679. |
| Explicit zero spread/fee, 4% observed rate, 90/360 quarter | Interest 1,000; total 101,000; zero remains an explicit term. |
| Exactly representable fractional principal with extra trailing zeros | Principal 100,000.12345678; coupons 6,000.00740741; total 112,750.13827160. |

The executed file workflow writes a fee-bearing arrangement to an actual temporary file, reads it
back, verifies all components and retained terms, and regenerates the same complete package bytes.
Separate original/amended files reproduce their own terms. Calendar and curve cases reproduce
without installed dependencies. A test changes a total and independently recomputes its digest;
the package still fails specifically on `EvidenceReplayMismatch`. Negative-interest qualification,
missing fixings, malformed/duplicate/unknown terms, lost precision and authority-flag tampering are
refused. No numerical discrepancy was observed in these cases.

The supplemental TypeScript command was
`node --max-old-space-size=512 financial-arrangement-strict-check.cjs --include-project-ambient-context`
from the dashboard directory, using installed TypeScript 5.9.3. It retained existing ambient files
and strict options, checked the complete resolved import closure and filtered no diagnostics.

The 21 new HTTP/service cases are authored but remain unexecuted locally because their full build
graph is blocked. No Windows interaction, live external provider, production database or legally
operative workflow is part of this validation. Final documentation and publication checks follow
the recorded local evidence; hosted full-project checks remain required before merge.

Required review questions: Does the digest bind every financial component? Can a duplicate JSON
property or altered read-only flag disappear during parsing? Are cutoff/currency rules preserved
without a live store? Can unsupported method versions be mistaken for historical reproduction?
Does a changed form or late response download stale evidence? Does any path create financial
authority or use a JavaScript number to rewrite exact input? Separate automated review identified
and corrected hidden retained warnings, negative-interest qualification, missing/unknown request
terms, decimal rounding on admission, UTF-8 bounds and culture-dependent reproduction. Independent
human review remains required.

## Remaining roadmap and recovery

Next implement retained amendment evidence pairs and comparable financing alternatives on the
same packet boundary, with an explicit policy for dependency differences. In parallel, design
knowledge-time fixing records with legacy compatibility before claiming point-in-time observation
verification. Add WPF inspection under W8-WPF-PARITY-001 when Windows interaction validation is
available. A treasury scenario consumer should follow only after its hypothetical scope and
native-currency reconciliation are established.

No existing instrument is automatically reinterpreted. Rollback removes the additive routes and
browser panel together; existing builder preview/compare/amendment continue to function. Exported
files remain user-held and must be read by an implementation supporting their package and method
versions. No migration, backfill, actual agreement, issued instrument, production record change,
order, settlement or external transaction is part of this change.
