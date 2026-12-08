# External financial connectivity review: the order terms a broker connection accepts

**Status:** Strategic review and prioritization input
**Owner:** core-team
**Reviewed:** 2026-12-07
**Baseline:** `b1df6b4b8c4398cefe26d8601fe37b4b2deb6033`, origin/main. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [capability review of 7 December](financial-connectivity-review-2026-12-07.md). That review made *what a connection is set up to do* and *what its broker reports* visible. This one covers the third statement a brokerage connection makes: what Meridian's own adapter for that broker can send.

Open pull requests at the baseline that touch connectivity: #4012 (reference rate publishers), #3988 (margin stress), #4004 and #3984 (statement lineage and holdings migration), #4003 (Setup Assistant). None touches order admission, the execution SDK or the order ticket. #3969 edits `BaseBrokerageGateway.cs`, which this change does not.

Evidence labels: **verified** means read in source or reproduced by a test during this review; **carried** means taken from an earlier review and spot-checked only; **hypothesis** means a product idea with no defect behind it.

## Three statements about a brokerage connection

| Statement | Who makes it | Where it lives | Consumed by, at the baseline |
|---|---|---|---|
| Set up to do | The operator's configuration | `ProviderConnectionCapabilitySupport`, the capability report | Router, Settings panel |
| Permitted on the account | The broker | `BrokerageAccountSnapshotDto`, `OrderAccountPermissions` | Order admission, `AccountEntitlementRule`, Settings panel |
| Can be sent | Meridian's adapter | `BrokerageCapabilities` on each `IBrokerageGateway` | **Nothing before dispatch** |

**Verified.** Every brokerage gateway declares its order types, times in force, and whether it accepts order amendment, short sales, fractional shares and extended hours. At the baseline:

- The only code comparing an order with `SupportedOrderTypes` or `SupportedTimeInForce` was `BrokerageGatewayAdapter.ValidateOrderAsync`, which has no production caller. The order manager routes through `IExecutionGateway`.
- `SupportsShortSelling`, `SupportsFractionalShares` and `SupportsExtendedHours` were copied into a string dictionary and read by nothing.
- `GET /api/execution/capabilities` had no caller in either workstation.

### What that cost

**Verified, reproduced by `Submit_SameOrderOnAGatewayThatDeclaresNothing_ReachesTheGatewayAndIsLeftUncertain`.** The Interactive Brokers and Robinhood adapters map four order types and throw `NotSupportedException` for the rest from inside `SubmitOrderAsync`. `OrderManagementSystem` sets its dispatch flag immediately before that call. So a trailing-stop or on-close order sent to either broker passed admission and risk, consumed its approval, then failed inside the adapter. The order manager could not tell that from a lost acknowledgement. It committed the rate-limit slot, kept the order as `PendingNew`, marked it for recovery and audited it as `OrderSubmissionUncertain`. No order had been sent. (The Robinhood adapter makes two authenticated reads before it throws.)

**Verified in source.** The Robinhood adapter declares no extended session and does not read the order's session intent. An order asking for extended-hours execution was sent as an ordinary order. The session policy had already accepted it as an extended-hours order.

**Verified in source.** Robinhood declares no short sales. Admission checked only the account's short-selling flag as the broker reports it, never the adapter's. This review does not change that: see *Short sales* below.

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| Trailing stop to a gateway declaring four basic types | Refused, naming the accepted types; no broker call; nothing to recover | `BrokerOrderTermsAdmissionTests` |
| The same order where the gateway declared nothing | Reaches the gateway as before and is left uncertain | same |
| Extended-hours intent, gateway without an extended session | Refused | same |
| Sell on a gateway that declares no short sales | Not compared with the declaration | `BrokerOrderTermsTests` |
| Gateway whose declaration is missing | Not refused on terms; dispatched | `BrokerOrderTermsAdmissionTests` |
| Fractional quantity on an order that states its own instrument class | Warning, not refused, whatever the ticker resolves to | same (preview) |
| Brokerage gateway in a paper session | The read states Paper, as the gateway does | `ExecutionOrderTermsEndpointTests` |
| Half a share of a known US equity, gateway without fractions | Blocked in preview | `BrokerOrderTermsAdmissionTests` (preview) |
| Half a unit of an instrument Security Master has not classified | Warning, not refused | same |
| Dollar-sized or face-value order with a fractional quantity field | Fractional term does not apply | `BrokerOrderTermsTests` |
| Order within every declared term | Dispatched unchanged | `BrokerOrderTermsAdmissionTests` |
| Paper simulator | No broker term rows; flags shown as not declared | same, `ExecutionOrderTermsEndpointTests` |
| Operator without trade-view permission asks for the terms | 403 | `ExecutionOrderTermsEndpointTests` |

## Extension cost for four integrations

| Integration | What this change adds | Still accidental |
|---|---|---|
| Market-data-only API | Nothing; unaffected | None new |
| Multi-capability brokerage | The declaration a new gateway must already supply is now the admission rule, the preview rows and the ticket panel. No extra code per broker. | Asset classes are declared but not enforceable (see limits). Account capabilities are still assumed from the connection type. |
| Read-only bank | Nothing; a bank has no gateway | Unchanged |
| Financing, custody or file-delivered source | Nothing | Unchanged |

## Opportunities considered

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 1 | Refuse an order outside the gateway's declared terms at admission | Trader, operator · order admission | verified | One pure comparison called before risk. **Implemented** for order type, time in force, extended hours and fractional shares. |
| 1a | Refuse an uncovered sell on a gateway that declares no short sales | Trader · order admission | verified: no source of available units outside Alpaca | Account sync for Robinhood and Interactive Brokers first (earlier review, item 10). |
| 2 | List every refused term in the order preview | Trader · order preview | verified | Rows from the same comparison. **Implemented.** |
| 3 | A read of the declared terms, and a ticket panel showing them | Trader, new user · execution API, browser | verified: endpoint had no caller | Typed read plus one panel. **Implemented.** |
| 4 | Have the Interactive Brokers adapter honour extended-hours session intent | Trader · IB adapter | verified in source: it reads only `outside_rth` metadata | One mapping line; the file compiles only with the vendor SDK, so it cannot be built here. |
| 5 | Correct declared asset classes, then enforce them | Trader · gateways | verified: Alpaca and Robinhood route options but do not declare them | Correct declarations first; enforcing today would refuse valid option orders. |
| 6 | Per-symbol eligibility at admission (shortable, fractionable, minimum size, price increment) | Trader · order admission | verified: `SymbolTradingEligibility` is filled by one provider and read by nothing | Needs a retained, dated lookup per symbol. |
| 7 | Treat a gateway's local refusal as provably unsent | Operator · order manager | verified | Gateways would throw `BrokerageRequestNotSentException`; the order manager would have to trust it after the dispatch flag. Recovery-sensitive. |
| 8 | Check amendment against `SupportsOrderModification` before the replace path | Trader · order manager | carried | Small; needs the replace path traced. |
| 9 | Desktop view of the declared terms | Desktop operator · WPF | verified: endpoint is shared | Read-only view; needs a Windows run. |
| 10 | Show declared order terms beside the capability report in Settings | Operator · provider routing | hypothesis | The read covers the routed gateway only; needs a per-connection read. |
| 11 | Order submission consults the connection mode | Security · order admission | carried: the read-only refusal governs routing only | Needs a gateway-to-connection binding the execution layer does not have. |
| 12 | Adapter-declared account capabilities, retiring the type assumption | Developer, security · ProviderSdk | carried | Declaration seam; compatibility-sensitive. |
| 13 | Several external accounts under one connection | Operator · provider routing | carried | Model change. |
| 14 | Institution as a grouping, and `SameInstitutionOnly` that filters by it | Operator, security · provider routing | carried | Institution is a free-text label. |
| 15 | Instruction capabilities for transfers, borrowing and collateral movement | Security · provider routing | carried | No such capability kinds exist. |
| 16 | Reconcile broker financing charges to ledger expense | Accountant · reconciliation | carried through four reviews | Needs charge identity on the ledger side. |
| 17 | Borrow cost for one security compared across accounts | Portfolio manager · financing | carried | Rates are per account and dated; indicative rates must not read as executable. |
| 18 | Liquidity view joining reported cash, pending settlement and the cash ladder | Treasury · shared read model | carried | Needs a freshness rule for balances, which is an owner decision. |
| 19 | Collateral exposure screen | Risk · browser | verified: endpoint has no caller | Inputs lack currency and agreement identity; fix inputs first. |
| 20 | Follow page-number, offset and next-URL paging on custom REST sources | Data engineer · provider integrations | carried | Next-URL fits the manifest today; the other two change manifest identity hashes. |
| 21 | Reject unsupported paging at manifest save | Data engineer · provider integrations | carried | Server rule plus the mirrored browser rule. |
| 22 | Plaid: stop falling back to USD; a pending lane for pending transactions | Treasury · bank feeds | verified: three `?? "USD"` fallbacks remain | Unknown currency must be held, not guessed. |
| 23 | Credential and consent expiry per connection in one place | Operator · provider setup | hypothesis | Expiry is modelled separately for credentials and Plaid consent. |
| 24 | Borrower-side credit facility: principal, availability, rate resets, maturity | Treasury · financing | verified absent | A new domain model; begin read-only from statements. |
| 25 | Compare what two brokers accept for the same draft order | Trader · execution | hypothesis | Follows from item 10. |

## Ranking

| Horizon | Items | Why here |
|---|---|---|
| Now | 1, 2, 3 | One comparison, three consumers. The refusal is trustworthy because the preview and the panel read the declaration that admission enforces. Removes an uncertain outcome for an order that was never sent. |
| Next | 1a, 4, 5, 8 | Make the declarations true and complete; each is small once it can be built and checked against the broker. |
| Next | 6, 7 | Per-symbol eligibility and provably-unsent refusals extend the same idea. 7 touches recovery and needs the owner's review. |
| Next | 16, 18 | Financing reconciliation and the liquidity view are the largest remaining financial gaps; each waits on one decision. |
| Later | 10, 11, 12, 13, 14, 15 | Model changes to connection, account and institution. |
| Later | 20, 21, 22, 24 | Each needs a retained field or a policy. |
| Experiment | 9, 17, 19, 23, 25 | Parity and product hypotheses. |
| Leave unchanged | The gateways' own refusals; the account-permission check; `GET /api/execution/capabilities` | The gateways remain the last line for anything the declaration does not cover. Account permissions answer a different question and stay separate. The older read is kept for compatibility. |

## What was implemented

### One comparison

`BrokerOrderTerms.Assess` (`Meridian.Execution.Sdk`) compares an order with a `BrokerageCapabilities` declaration and returns one finding per term the declaration speaks to, each `Accepted`, `NotAccepted` or `NotAssessed`:

| Term | Not accepted when | Not assessed when |
|---|---|---|
| Order type | The type is not in the declared set | The declared set is empty |
| Time in force | The value is not in the declared set | The declared set is empty |
| Extended hours | The order's session intent is extended hours and the gateway declares no extended session | — |
| Fractional quantity | The gateway declares no fractional shares, the quantity has a fraction, and the ticker is a known US equity | The ticker is not classified, or the order states its own instrument class |

Option and multi-leg orders, and dollar-sized or face-value orders, are outside the fractional term.

### Admission

`OrderAdmissionPolicy` runs the comparison after the order is validated and its sizing resolved, and before session, quote, authority, account-permission and risk checks. The first term not accepted refuses the order with the term's code (`BROKER_ORDER_TYPE_NOT_ACCEPTED`, `BROKER_TIME_IN_FORCE_NOT_ACCEPTED`, `BROKER_EXTENDED_HOURS_NOT_ACCEPTED`, `BROKER_FRACTIONAL_QUANTITY_NOT_ACCEPTED`) and source `broker order terms`. A term not assessed refuses nothing.

The check applies when the routed gateway is a brokerage gateway, in paper and live modes. The local paper simulator is not one and keeps its own coverage rule. A gateway with no declaration is not checked.

### Preview

`OrderPreviewService` lists every term not accepted as a blocked check, not only the one admission stopped at, and each term not assessed as a warning. A warning does not make the preview unsubmittable, because submission does not refuse on it either. When every term is accepted the preview records `BROKER_ORDER_TERMS_CHECKED`.

### Read and ticket panel

`GET /api/execution/order-terms` returns the declaration of the gateway orders are routed through: order types, times in force, amendment, extended hours, fractional shares, short sales, asset classes and markets. It lists the terms admission enforces (`termsEnforcedAtAdmission`), which never include short sales, asset classes or markets. For a gateway that is not a brokerage gateway, the three session and quantity flags are null and nothing is enforced. The mode is the one the gateway itself states. It requires the trade-view permission.

The browser order ticket shows it as **What this connection accepts**, above the server checks, and warns when the draft's order type or session is outside it. The warning is advisory; the server check decides.

### Short sales

A first draft also refused a sell that exceeded the units available on a gateway declaring no short sales. An agent review showed it could never fire: the only source of available units (`LiveBrokeragePortfolioSyncService`) synchronizes Alpaca accounts only, and Alpaca declares short sales. It was removed instead of shipped as a rule with no data behind it. The declared flag is shown on the panel, labelled as not enforced.

### Behaviour changes to expect

- A trailing-stop, on-open or on-close order sent through the Interactive Brokers or Robinhood gateway is now refused at admission with a reason. It was previously retained as an uncertain submission. The Alpaca gateway declares every order type, so nothing changes there. Every gateway declares all four times in force, so that refusal cannot occur today.
- A Robinhood order asking for extended hours is refused, in any session. It was previously sent as an ordinary order.
- A fractional quantity of a ticker Security Master holds as a US equity, sent through Interactive Brokers, is refused, because that adapter declares no fractional shares. **Decision for the owner:** Interactive Brokers offers fractional shares to some accounts, and the adapter passes a decimal quantity through. If it should send them, its declaration is what to change.
- The template gateway (obsolete, not for production) accepts any order while declaring four order types and no fractional shares or extended hours. Orders outside that declaration are now refused on it.
- These refusals happen before the paper-ticket, session, quote and placement checks. An order that is outside the terms and also fails one of those reports the term first.

## Limits

- The declaration is Meridian's adapter speaking. It is not the account's entitlement and not the broker's current rule book. An order inside the declared terms can still be refused by the broker.
- Asset classes and markets are shown and not enforced. The Alpaca and Robinhood adapters route option orders while declaring only equity (and bonds), so enforcing the list would refuse orders that work today.
- The Interactive Brokers adapter declares extended hours and does not read the order's session intent; it reads `outside_rth` metadata only. An order with extended-hours intent is accepted here and rests until the regular session. Not changed: that file compiles only with the vendor SDK.
- The fractional term is enforced when the order's ticker resolves to a US equity in Security Master and the order does not state its own instrument class. The classification is by ticker, so a non-equity instrument sharing a ticker with a US equity, sent without a stated class, would be refused. Anything unclassified is a warning in preview and is not refused.
- Short sales are not enforced. Doing so needs units available to sell for the brokers that declare none, which no source reports.
- The check also runs for a brokerage gateway in simulation mode, where the account-permission check does not.
- Order amendment is not checked against the declaration.
- Rules a gateway applies beyond its declaration (Alpaca's extended-hours limit-only rule, option time-in-force rules, fixed-income rules) still surface from inside the gateway after dispatch is flagged.
- A gateway refusal after dispatch is still treated as uncertain, including one that provably sent nothing (opportunity 7).
- The read describes the single routed gateway. It is not per connection or per account.
- The ticket panel covers order type and session. The ticket has no time-in-force control, so that term is shown but never warned on.
- There is no desktop view.
- The earlier `GET /api/execution/capabilities` is unchanged and still returns the three flags as strings.
- Everything was exercised against fake gateways and the Robinhood adapter's declaration. No broker was contacted.
