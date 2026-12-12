# Financial arrangement economics at the reviewed baseline

**Baseline** — `origin/main` at `e6a5f794be583abea1ecffafd88c94f31b9f84e2`. This assessment describes source and regression expectations at that commit. The implementation PR supplies the executed checks and the change in supported behavior.

## Architecture and ownership

PR #4028 introduced four templates, a single-stream builder, fee lines, comparison, amendment preview and a browser workflow. Roadmap item W10-ARRANGE-001 is in progress under DEC-FOUNDATION-BOUND-001. It calls for bounded templates, shared engines, governed amendment handling and WPF parity or sequencing. Registering the roadmap item did not close the PortfolioLedgerReview gate. [Roadmap registry](../roadmap/data/roadmap-items.yml) · [Arrangement methodology](../domain/financial-arrangement-builder.md)

| Question | Authoritative owner and evidence at baseline |
| --- | --- |
| What instrument or financing exists? | Security Master owns security identity and stamped asset-family payloads. Direct Lending owns loan identity, origination and servicing events. A hypothetical arrangement has a template ID, name and definition hash. Its hash identifies inputs and does not register an instrument. [Security Master architecture](../architecture/security-master-extensibility-review.md) · [Direct Lending contract aggregate](../../src/Meridian.FSharp.DirectLending.Aggregates/ContractAggregate.fs) |
| Which terms apply? | Version-gated Security Master companions decode only at their declared stamp. Existing writes have independent ceilings. The lending adapter resolves loan terms and rejects insufficient balance history. A supplied override is marked hypothetical. [SecurityContractualCashFlowTerms](../../src/Meridian.Contracts/CashFlows/SecurityContractualCashFlowTerms.cs) · [ContractualCashFlowPreviewService](../../src/Meridian.Application/SecurityMaster/CashFlow/ContractualCashFlowPreviewService.cs) |
| Who computes obligations? | The builder validates typed components and normalizes explicit units. The calendar/schedule kernel provides periods. The engine walks dated balances, fixings and elections. The arrangement builder adds fees after the engine returns. At baseline a retained engine contract therefore omits arrangement-level fees. [Builder](../../src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementBuilder.cs) · [Engine timeline](../../src/Meridian.Contracts/CashFlows/ContractualCashFlowEngine.Walk.cs) |
| Who computes price, risk and liquidity? | Arrangement comparison derives signed cash lines, totals, principal timing, optional analytical discounting and effective cost. Security Master has a separate discounted-cashflow valuation model. The portfolio cash ladder consumes supported position evidence. Neither route demonstrates fair value or treasury eligibility for an arbitrary draft. [Comparison](../../src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementAnalysis.cs) · [Valuation](../../src/Meridian.Application/SecurityMaster/Valuation/DiscountedCashFlowValuationModel.cs) · [Cash ladder](../../src/Meridian.Instruments/AssetOperations/PortfolioCashLadderEngine.cs) |
| What actually happened? | Servicing commands, recognized events, external remittances and reconciliation remain under lending and accounting authority. The builder grants only a calculation outcome. A matching amount and date alone cannot fulfill an obligation. [Fulfillment reader](../../src/Meridian.Application/DirectLending/LoanObligationFulfillmentReader.cs) · [Accounting projector](../../src/Meridian.Application/DirectLending/LoanAccountingProjector.cs) |
| What can replay establish? | A caller can retain a versioned arrangement definition. Security/loan runs separately retain actor, subject, source version, assumptions, hashes, curve pins and calendar snapshots. Write-once run IDs protect retries. A run hash covers its engine inputs/results. Fee-level reproduction needs the arrangement definition and applicable builder methodology. [Run store](../../src/Meridian.Application/SecurityMaster/CashFlow/FileContractualCashFlowRunStore.cs) · [Projection and replay](../domain/contractual-cash-flow-projection.md) |

## Lifecycle at baseline

The boundaries below apply to the hypothetical builder. Existing loan operations have separate permissions, state and evidence. The endpoint fixtures exercise view-permission checks and as-of curve pinning. The financial fixtures cover building, calculation, comparison, amendment and serialization. [API](../../src/Meridian.Ui.Shared/Endpoints/FinancialArrangementEndpoints.cs) · [Endpoint fixtures](../../tests/Meridian.Tests/Ui/FinancialArrangementEndpointTests.cs) · [Financial fixtures](../../tests/Meridian.Contracts.UnitTests/FinancialArrangementBuilderTests.cs)

| Stage | User outcome, required evidence and failure behavior |
| --- | --- |
| 1–2. Select template and establish scope | Choose a declared template, currency, perspective and name. The workbench accepts a hypothetical definition. Unknown template or incompatible inputs produce diagnostics. No Security Master or loan identity is minted. |
| 3–5. Enter principal, rate and schedules | Provide positive original principal, dates, cadence, repayment, day count and rate unit. Select fixed or indexed terms. Explicit schedule and calendar availability govern calculation. Missing inputs block affected calculations. |
| 6–7. Attach fees and options | Fixed-amount or original-principal fees have explicit timing. Issuer calls are bounded by template. Commitment fees and unsupported option configurations return diagnostics. Call eligibility alone creates no exercise. |
| 8–9. Validate terms and combinations | Builder checks individual units, dates and row IDs, then template compatibility and cross-row relationships. Over-repayment fails. A permitted residual becomes a disclosed maturity balloon. |
| 10–11. Preview obligations and inspect gaps | Preview returns the definition hash, component lines, capabilities, assumptions and calculation diagnostics. A missing required fixing or curve blocks complete cash. The browser displays the shared result. |
| 12–13. Retain draft or approve revision | Baseline browser draft and alternatives live in component state. Caller-managed serialization can preserve inputs. The arrangement endpoints provide no durable draft registration or approval. Separate subject run retention requires write permission and immutable run identity. |
| 14–15. Calculate and analyze | Preview and comparison consume the same normalized engine output. Comparison checks currency and perspective. PV requires an explicit rate. No generic fair-value, risk or ledger mapping exists for drafts. |
| 16–17. Observe and reconcile | Actual borrower activity belongs to Direct Lending, which has separate obligation fulfillment and cash reconciliation services. A draft does not create an expected-to-actual match or settlement identity. [Loan reconciliation](../../src/Meridian.Application/DirectLending/LoanCashReconciliation.cs) |
| 18–19. Amend and preserve history | Amendment preview takes effective date, reason and supported changed terms. It returns original and amended projections and refuses changes to past cash. No recorded-time revision journal exists for hypothetical drafts. |
| 20. Reconstruct | Recalculate from the preserved definition, software methodology and same dated assumptions. For subject-bound runs use the retained packet. Missing original definitions or dependencies leave reconstruction unverified. |

## Component capability matrix

Ratings describe the **hypothetical arrangement** boundary at baseline. **D** means demonstrated by source plus an identifiable regression assertion, **P** partial, **U** unsupported by the builder, **?** unverified and **–** inapplicable. Storage means durable server-side draft persistence. Financing means borrower/lender analytical comparison. Browser means first-party graphical authoring. Paired columns retain their indicated order. Every row has **U** for portfolio, treasury, accounting and transaction consumption of hypothetical obligations. WPF subject-run inspection exists independently. Dedicated arrangement CLI/MCP or WPF authoring was not verified. [Templates](../../src/Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementTemplates.cs) · [Browser](../../src/Meridian.Ui/dashboard/src/components/meridian/financial-arrangement-builder.tsx) · [Projection engine](../domain/contractual-cash-flow-projection.md)

| Component | Definition / validation | Schedule / cash | Storage / revision | Fair value / financing | Browser / regression | Boundary or adjacent owner |
| --- | --- | --- | --- | --- | --- | --- |
| Original principal, outstanding balance, bullet maturity | D/D | D/D | U/P | U/D | D/D | Opening and closing are modeled balances. |
| Equal principal, level payment, interest-only periods | D/D | D/P | U/P | U/D | P/D | Formula methods and permitted lead-in periods depend on template. |
| Scheduled repayments, residual balloon | D/D | D/D | U/P | U/D | U/D | Explicit schedule via structured API. |
| Drawdown, revolving balance, principal factors | U/U | U/U | U/U | U/U | U/– | Loan events and structured-credit terms have separate owners. Incomplete history blocks the retained projection adapter. |
| Fixed simple interest, effective-dated rate steps | D/D | D/D | U/P | U/D | P/D | Revisions carry a date and reason. |
| Reference rate, spread, reset, all-in cap/floor | D/D | D/D | U/P | U/D | P/D | Dated sourced fixings or pinned forwards. Scope excludes reference-only bounds. |
| Compounding, PIK coupon elections | U/U | U/U | U/U | U/U | U/– | The engine supports cash/PIK splits. Compound discounting in comparison is a separate calculation. |
| Periodic payment and separate accrual, reset, payment dates | D/D | D/D | U/P | U/D | P/D | Calendar source and defined observations must cover projected dates. |
| Irregular schedule, short/long first or final stub | P/P | P/P | U/P | U/P | U/? | Kernel has stub policies and explicit periods. Builder does not expose every engine stream convention. |
| Upfront/origination, periodic fixed, maturity/exit, original-principal percentage charges | D/D | D/D | U/P | U/D | P/D | Browser exposes upfront percentage only at baseline. Fee lines bypass the normalized stream. |
| Commitment and undrawn fees | P/D | U/U | U/U | U/U | U/D | Commitment kind can be specified and explicitly refused. Undrawn state is missing. |
| Declining opening-principal fee | U/U | U/U | U/U | U/U | U/– | Selected extension. Original-principal percentage cannot represent it. |
| Call, exercise restriction and contingent payment | P/P | P/P | U/P | U/P | U/D | Bullet issuer-call eligibility. Maturity projection does not price the right. |
| Put, prepayment, early repayment penalty | U/U | U/U | U/U | U/U | U/– | Separate engine requests can model explicit exercise and permitted voluntary prepayment/penalty assumptions. |
| Extension, conditional threshold or linked obligation | P/P | P/P | U/P | U/P | U/P | Bullet maturity amendment preview only. A contingent extension election needs separate terms. |
| Multiple currencies/legs, counterparties, collateral, guarantees, seniority and tranches | U/U | U/U | U/U | U/U | U/P | One currency and stream. Security Master separately defines guarantee and structured-credit modules and a bounded swap profile. Currency comparison refusal has a fixture. |

## Scenario challenges

These are baseline source findings and independently checkable acceptance conditions. The fixture letters refer to methods in the financial test file above. Across these cases the caller retains definition, valuation date, rate unit and applicable calendar/market evidence. A blocked preview can be repeated after correcting the terms or supplying governed evidence.

| Scenario and owner | Financial invariant or failure to observe | Baseline evidence |
| --- | --- | --- |
| 1. Fixed bullet, engine | Two exact years at 6% on USD 100,000 produce 6,000 twice and 100,000 principal at maturity. | A |
| 2. Amortizing, engine | Five equal repayments of 20,000 give 18,000 aggregate interest at 6% and zero final principal. | B |
| 3. Floating, workbench and engine | Sourced 4% plus 200 bp on 200,000 over 90/360 gives 3,000. Preserve fixing date and source. | C and endpoint curve-pin test |
| 4. Missing or future fixing, workbench | No authorized observation or projection produces unavailable totals. Never use a future observation to fill an earlier cutoff. Caller-supplied fixing source alone is no proof of historical publication time. | D and endpoint curve-pin test |
| 5. Floor and cap, engine | Reference 2% or 8% plus 1%, bounded at 4% and 7% all-in, yields 2,000 or 3,500 for the preceding accrual. Reference-only semantics must fail. | E |
| 6. Interest-only lead-in, builder and engine | Principal stays constant through the declared initial periods, then reconciles to zero on the payment schedule. | F |
| 7. Calendar adjustment, kernel | Changing only the payment roll on a holiday must preserve unadjusted accrual inputs. Unresolvable required calendars prevent an amount. | Payment_dates_adjust_separately_from_accrual_dates |
| 8. Upfront versus recurring fee, builder | 1% upfront on 100,000 produces 1,000 at inception. Five full annual 1% fees on 100k/80k/60k/40k/20k require 3,000 over five dates. Legacy upfront and periodic-original-principal fees cannot express the latter. | G and selected new fixture |
| 9. Eligibility and unsupported valuation, engine and valuation | A permitted call leaves 100,000 due at maturity in the base case. No exercise or option value follows from eligibility. | H/K |
| 10. Invalid or incomplete repayment, builder | Scheduling 110,000 against 100,000 fails. Two explicit installments of 20,000 each leave a disclosed 60,000 maturity balloon. | I |
| 11. Amend and reopen, analysis and serialization | Effective rate change affects eligible future accrual only. Preserve original definition, reason, prior cash and source inputs. Exact round trip reproduces cash. A live rate lookup alone cannot reconstruct a prior packet. | J/M |
| 12. Cross-currency alternatives or attempted posting, workbench | Refuse incomparable currencies; hypothetical results carry no journal, cash or transaction authority. Real settlement requires separately authenticated operational events. | L/N and endpoint permission test |

## Why extend the native builder

A separate instrument class would duplicate the template's rate and principal calculations to implement one fee. Adding fee fields directly to every native security/loan would change recorded-terms and downstream compatibility contracts. A general contract language would require evaluation, validation and versioning across unexplored combinations. A bounded fee component can use existing periods and principal evidence, retain an explicit contractual rate unit, and reach preview and comparison together.

The difficult case is a fee determined at **accrual opening** and paid later. The baseline engine walks a timeline but emits public events only on dates with cash or balance movements. An event's opening balance is the balance before movements on its event date. It can differ from the opening for the accrual being paid. Two periods may also share a payment date. Independent tests should challenge lagged principal payments, zero-coupon periods and a mid-life as-of request. A reviewer should be able to derive the fee from the period, day-count fraction and applicable opening balance without reconstructing it from interest.

Keep instrument identity, actual loan servicing balances, pricing and ledger recognition with their existing owners. The scoped enhancement needs a synthetic projection consumer and independent financial review. A broader governed draft store, commitment-fee facility model or treasury consumer would each require additional identity, authorization and historical evidence decisions.
