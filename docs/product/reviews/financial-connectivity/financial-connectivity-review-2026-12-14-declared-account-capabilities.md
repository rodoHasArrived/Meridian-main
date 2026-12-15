# External financial connectivity review: what a connection can do, by whose word

**Status:** Strategic review and implementation record
**Owner:** core-team
**Reviewed:** 2026-12-14
**Baseline:** `9e6cb407` on `origin/main`. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [13 December review](financial-connectivity-review-2026-12-13-institution-relationships.md), which ranked "adapters declare account capabilities; retire the type assumption" (its item 12) in Next. That item is implemented in the accompanying pull request, together with a report that sets each capability's configuration beside what the institution last reported.

Evidence labels: **verified** means read in source at this baseline during this review; **carried** means taken from an earlier review and spot-checked only; **hypothesis** means a product idea with no defect behind it.

## What the source showed

Four statements can be made about one capability on one connection. At the baseline only two had a source, and they were shown in different places.

| Statement | Where it lived | State at the baseline |
|---|---|---|
| The adapter implements it | `ProviderFamilyCatalogService` registers market-data capabilities from registered providers | **verified:** no family registered order execution, execution history, balances, positions, cash transactions, bank statements or the reconciliation feed. `ProviderConnectionCapabilitySupport.EvaluateOffer` assumed all of them from the connection's type. |
| Configuration would route it | `ProviderConnectionCapabilityService`, the router | **verified:** sound, and shared by the router and the report. |
| The institution allows it on the account | `BrokerReportedAccountStateDto` from the last account sync | **verified:** retained per fund account, with the connection it was synced through. The browser listed it under the capability table; nothing compared it with any capability. |
| The operator authorized it | `ProviderConnectionMode`, user permissions, `ExecutionAccountGrant` | **verified:** unchanged by this review. |

Consequences of the type assumption, each **verified**:

- An Interactive Brokers Flex connection is typed Brokerage because it reaches a brokerage account. In Paper or Live mode it was reported as offering order execution, and a binding sending orders to it was reported as set up. Flex is a statement feed (`IbFlexStatementConnector`); the `ibkr` gateway is a different family.
- A Plaid item typed Brokerage was assumed to offer order execution, positions and execution history. `ProviderConnectionTemplateCatalog.Supports` special-cased the string `"plaid"` and offered positions and execution history in templates. Plaid holdings are fetched and counted, not retained (carried from 13 December).
- Alpaca and Robinhood read cash activity through `IBrokerageActivitySync`, but a brokerage connection never offered `CashTransactions`, because the type table did not list it.
- Every account capability on every connection read "Assumed from the connection type" with the note that nothing had checked it, including the ones whose adapter is in the build.

Order submission does not consult the router (carried, and re-verified: no reference to `ProviderConnectionMode` or `ProviderConnectionConfig` in `Meridian.Execution`, `Meridian.Risk` or `Meridian.Strategies`). The assumption therefore misdescribed and misrouted; it did not by itself send an order.

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| A brokerage connection exposes orders, balances, positions, history, cash activity and the reconciliation feed | Each is offered because the gateway implements its contract, and the row names the type | `Evaluate_AlpacaPaperBrokerage_OffersWhatTheGatewayDeclares`, `Report_AlpacaPaperBrokerage_NamesTheAdapterBehindEachDeclaredCapability` |
| A statement feed typed as a brokerage, in Live mode, bound to order execution | Not offered; the router refuses and says why; the report shows the binding as skipped | `Evaluate_FlexStatementConnectionTypedAsBrokerage_NeverOffersOrderExecution`, `Route_OrderExecutionBoundToAFlexStatementConnection_IsRefusedAndSaysWhy`, `Report_FlexConnectionBoundToOrders_ShowsTheBindingAsSkipped_AndListsNoOrderCapabilityOtherwise` |
| The same statement feed bound to the reconciliation feed | Routed | `Route_ReconciliationFeedBoundToAFlexStatementConnection_IsSelected` |
| A bank feed exposes balances and transactions, no trading | Cash capabilities declared; no brokerage capability even when mistyped | `Evaluate_PlaidBank_OffersItsDeclaredCashCapabilities`, `Evaluate_PlaidTypedAsBrokerage_OffersNoBrokerageCapability` |
| Market-data keys for a provider that also has a broker | The data-vendor connection gains no account capability | `Evaluate_DeclaredCapability_IsStillBoundedByTheConnectionType` |
| A provider advertises order execution; the operator made the connection read-only | Refused by mode; the declaration stays visible | `Evaluate_DeclaredOrderExecution_StillYieldsToAReadOnlyConnection`, `Report_ReadOnlyAlpaca_KeepsTheDeclarationVisibleWhileTheModeBlocksOrders` |
| A provider Meridian has no adapter for | The older assumption, still marked as assumed | `Evaluate_AFamilyTheCatalogDoesNotKnow_KeepsTheAssumptionFromItsConnectionType`, `Report_UnknownBrokerFamily_IsStillMarkedAssumed` |
| Orders are set up; the broker reports trading blocked | Conflict raised; configuration unchanged | `ConfiguredForOrders_AndTheBrokerReportsTradingBlocked_IsAConflict` |
| The broker reports no block flags at all (an Interactive Brokers gateway summary) | Not reported; never allowed | `AnUnreportedBlock_IsNeverReadAsAllowed` |
| The adapter filled an omitted flag with "not blocked" and marked the read incomplete | Not reported; a block from the same read still counts | `NotBlockedFlagsFromAnIncompleteRead_AreNotReliedOn_ButABlockStillCounts` |
| An old link names no connection but matches a connection's provider and account number | Not attached to any connection | `EvidenceNamingNoConnection_IsNeverGuessedOntoAConnection_EvenWhenProviderAndAccountMatch` |
| A gateway implements the activity contract but returns no cash activity | Cash transactions not declared | `InteractiveBrokersGateway_DoesNotDeclareCashTransactionsItNeverReturns` |
| One connection, two accounts, different permissions | Reported per account; mixed overall | `TwoAccountsThroughOneConnection_WithDifferentPermissions_AreReportedMixed` |
| The broker allows trading; the connection is read-only | Shown as allowed by the broker and still blocked by mode | `AReadOnlyConnection_ShowsTheBrokerAllowsTrading_WithoutBecomingConfiguredForIt` |
| Sync evidence names this connection but another account or provider | Set aside, used for nothing | `EvidenceForAnotherAccountOrAnotherProvider_IsSetAside_AndUsedForNothing` |
| A caller with credential administration but no trade viewing | Forbidden | `ConnectionEntitlementsRoute_ShouldRequireBothCredentialAdministrationAndTradeViewing` |

## Extension cost for four integrations

| Integration | Unavoidable | Reusable today | What this change alters |
|---|---|---|---|
| Market-data-only API | Request and response mapping, rate limits, symbols | Attribute discovery, registry, family catalog, backfill routing | Nothing. It declares no account capability and is never described by the account catalog. |
| Multi-capability brokerage | Gateway, account sync, activity and entitlement mapping | Execution SDK, adapter catalog, capability report | Implementing `IBrokeragePortfolioSync` or `IBrokerageActivitySync` on the gateway is the declaration. No routing, report or template code changes; a new brokerage capability does not touch data-only families. |
| Read-only bank | Client, transaction and balance mapping | Bank lines, cash reconciliation, Plaid path | Four lines in the account catalog naming the client and contract. Order execution is then not offered whatever type the operator picks. |
| File-delivered custody or financing source | Field mapping, identifiers | Statement connectors, mapping profiles | The same: list the connector with the capabilities its records carry. Financing observations are still untyped (Later). |

Accidental complexity that remains: account capabilities live in a static catalog in `Meridian.Application` while market-data capabilities are registered on `IProviderFamilyAdapter` from live provider instances. Registering account declarations on the family adapter was considered and rejected for now: it would make `plaid` and `ib-flex` non-null families and change what certification does for them.

## Opportunities considered

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 1 | Adapters declare account capabilities; the declaration is complete for a declaring family | Developer, security · provider routing | verified | Catalog read from adapter types; one rule. **Implemented.** |
| 2 | A declaration never widens the connection type | Security · provider routing | verified in design | Data-vendor connections gain nothing; orders need a brokerage connection. **Implemented.** |
| 2a | A contract implemented without delivering a capability is not a declaration | Accountant · provider routing | verified: the Interactive Brokers gateway returns no cash activity | Per-family exclusion with the reason. **Implemented.** |
| 3 | The report names the adapter and contract behind a declared capability | Operator, developer · provider routing | verified | `DeclaredBy` on each row. **Implemented.** |
| 4 | Templates offer what the family declares, not what a provider-name check says | New user · setup | verified: `"plaid"` special case | Read the catalog. **Implemented.** |
| 5 | Set the institution's last report beside each capability; raise a conflict when set up but blocked | Operator, trader, risk · provider routing | verified | Pure join, endpoint, browser column and alert. **Implemented.** |
| 6 | Use sync evidence for a connection only when provider and account agree | Security, accountant · provider routing | verified | Mismatches listed, used for nothing. **Implemented.** |
| 7 | Desktop view of declarations and the institution column | Desktop operator · WPF | verified: endpoints are shared | Needs a Windows run. |
| 8 | The risk rule keeps "not reported" apart from "not blocked" for the trading block | Risk · execution | verified: `AggregatePortfolioExposureProvider` maps a null trading block to not blocked | Behaviour change in order admission; Level 3; the open Trading safety pull request (#4250) touches the same path. |
| 9 | Interactive Brokers paper accounts carry their environment into entitlements | Risk · execution | verified: no `environment` attribute is set | Adapter attribute plus a risk-path test; same lane as 8. |
| 10 | One options-permission rule for order admission and the risk rule | Trader, risk · execution | verified: the two checks differ | Needs a broker-specific level scheme; Level 3. |
| 11 | Retain entitlement history and raise an event when a permission narrows | Security, operations · connection lifecycle | carried | Retention and tenant scoping first. |
| 12 | Several external accounts under one connection as a first-class model | Operator · provider routing | carried | The join already handles several linked accounts; configuration still names one. |
| 13 | Coarse credential capability for Flex says "data and brokerage" | Maintainer · credentials | verified: `ProviderCredentialCatalog` | `ProviderRuntimeCredentialService` decides on that flag; needs its own tests. |
| 14 | Broker sync retains settled and unsettled cash, initial margin, Reg T buying power and SMA that adapters already read | Treasury, risk · brokerage sync | verified: dropped in `BrokerReportedAccountState.From` | Overlaps open brokerage sync work (#4233, #4258). |
| 15 | Margin debit appears in the treasury view and never as zero when unreported | Treasury · reporting | verified: `MarginPositions` is rendered by no client; a missing balance falls back to zero | Bounded; next batch candidate. |
| 16 | Family-office balance sheet groups by currency and keeps unknown apart from zero | Accountant · reporting | verified: `?? 0m`, cross-currency sum | Reporting semantics; own review. |
| 17 | Plaid balance carries the institution's own timestamp and the credit limit | Treasury · Plaid | verified: as-of is retrieval time; `limit` not parsed | Plaid response fields; `live-untested`. |
| 18 | Plaid liabilities and credit accounts as typed borrowing observations | Treasury, risk · financing | verified: refused today | Needs item 19. |
| 19 | Typed liability and secured-financing observations | Treasury, risk · financial domains | carried | One principal and one limit with explicit unknowns. |
| 20 | Compare charged financing against a published benchmark rate | Treasurer · financing | verified: statement charges and NY Fed rates both exist, unjoined | Needs average balances; an inferred rate must be labelled as such. |
| 21 | Consolidated financing exposure: margin debit, short borrow, facilities | Risk · financing | verified: separate models only | Needs 19. |
| 22 | Collateral contracts have a store and a producer, or are removed | Maintainer · risk | verified: DTOs with no store, service or endpoint | Removal needs the open-branch check. |
| 23 | Cash ladder opens from bank and broker settled cash as well as ledger cash | Treasury · cash ladder | verified: ledger cash only, USD assumed | Basis and double-count rules first. |
| 24 | Custom REST sources send their credential | Data engineer · provider integrations | verified: `CredentialSecretRef` is validated and never read by the transport | Secret handling; Level 3. |
| 25 | Custom REST sources follow page-number, offset and next-URL paging | Data engineer · provider integrations | carried, re-verified | Manifest identity change; design first. |
| 26 | Declarative connectors for a rate or valuation series | Researcher · declarative connectors | verified: bars and corporate actions only | A second data family with its own semantics; not a bar. |
| 27 | A conformance kit for brokerage account sync | Developer · tests | verified: kits exist for historical bars and streaming only | Scripted transport for the account contracts. |
| 28 | Statement mapping profiles for CAMT and BAI2 | Operations · statements | verified: profiles accept csv and ofx only | Format-specific path grammar. |
| 29 | Expected-statement calendar | Close operator · reporting | carried | One required statement per account and period. |
| 30 | Counterparty cash by institution | Treasury, risk · shared read model | carried | The fund-account link to connections must be authoritative first. |
| 31 | Register account declarations on the family adapter and remove the type assumption entirely | Maintainer · provider routing | hypothesis | **Rejected for now:** changes certification for families that have no adapter object today, and unknown families would lose every account capability. |
| 32 | Block or unbind a capability automatically when the institution reports it blocked | Operator · provider routing | hypothesis | **Rejected:** a stale report would change configuration; order admission already has its own check. |

## Ranking

| Rank | Horizon | Items | Why here |
|---|---|---|---|
| 1 | Now | 1, 2, 3, 4 | The report told operators that a statement feed could take orders and that nothing vouched for the capabilities whose code is in the build. One catalog fixes the rule for the router, the report, the institution view and templates. |
| 2 | Now | 5, 6 | Declared and configured still say nothing about the account. The evidence was already retained; it only had to be compared. |
| 3 | Next | 15, 14 | Treasury sees no margin debit although it is computed, and a missing figure becomes zero. Coordinate with open brokerage sync work. |
| 4 | Next | 8, 9, 10 | Entitlement handling in the order path. Level 3; build on the open Trading safety work rather than beside it. |
| 5 | Next | 19, 18, 21, 20 | Typed financing observations, then exposure and cost comparison. |
| 6 | Later | 11, 12, 13, 17, 23, 24, 25, 27, 28, 29, 30 | Each needs a policy, a retained field or a security decision. |
| 7 | Experiment | 7, 26 | Parity and a second declarative family. |
| – | Leave unchanged | 31, 32, 16 for its own review; order admission; health-aware failover; the mode rule | Sound as they are, unsafe to widen, or outside connectivity. |

## What was implemented

### Declarations

`ProviderAccountCapabilityCatalog` lists what each provider family's adapters declare about accounts. For a family with a brokerage type in `ProviderCapabilityDescriptorCatalog`, the declarations are read from the contracts that type implements: `IBrokerageGateway` declares order execution; `IBrokeragePortfolioSync` declares balances, positions and the reconciliation feed; `IBrokerageActivitySync` declares execution history and cash transactions. The Interactive Brokers gateway is excluded from cash transactions, because it returns executions only. Robinhood's read-only sync adapter is listed beside its gateway. Plaid (`PlaidHttpClient`, `IPlaidClient`) declares balances, cash transactions, bank statements (its transactions are retained as bank lines) and the reconciliation feed. Interactive Brokers Flex (`IbFlexStatementConnector`, `IFetchingStatementConnector`) declares balances, positions, execution history, cash transactions and the reconciliation feed.

### The rule

`ProviderConnectionCapabilitySupport.Evaluate` applies them. A family with at least one declaration offers an account capability only when it declares it. The connection's type is a ceiling on the result, for a catalog declaration and for an adapter object alike: the capabilities a type allowed before are the most it allows now, with one addition, cash transactions on a brokerage connection when declared. The connection mode, the template and the binding rules are applied as before. A family with no declaration keeps the assumption from its type and stays marked as assumed. The router, the capability report and the institution view read this rule. Connection templates read the declarations; they do not know the connection's type, so the router still applies the ceiling to a connection made from one.

### The report

Each capability row carries `DeclaredBy`, the adapter type and contract behind a declaration. `GET /api/provider-routing/connection-entitlements` returns, per owned connection and capability, the declaration, the configuration state, and what the institution last reported: for order execution, whether trading or the account is blocked on each linked account, with the time; for balances, positions and the reconciliation feed, when an account read was last answered. It marks a conflict when configuration would route order execution while the institution reports it blocked. It requires credential administration and trade viewing, a tenant and company scope, and it uses only fund accounts the caller may see.

`ProviderConnectionEntitlementReportBuilder` is a pure join over the capability reports and `BrokerReportedAccountStateDto`. Sync evidence is used for a connection only when it names that connection and its provider and account agree with the connection's own. Evidence that names the connection but disagrees is listed as unmatched. A link made before connections were recorded names none and is left out: guessing a connection from an account number could attach an account to a connection that does not own it. "Not blocked" counts only from a read the institution's adapter certified complete, because an adapter may fill a flag the institution omitted.

### Review

An agent review of the draft found nine points. Fixed with tests: "not blocked" was accepted from an incomplete read, although the Alpaca adapter fills a missing account-block flag with "not blocked"; the Interactive Brokers gateway was declared for cash transactions it never returns; evidence naming no connection was matched by provider and account number; read capabilities widened by connection type beyond cash transactions on a brokerage connection; an adapter object's declaration skipped the type ceiling. Fixed in wording: the "no linked account" text now says it covers only accounts the caller may see, and the panel no longer blames permissions alone when the institution's side does not load. Recorded as limits below: the rest. That review is not human review.

The browser's **What this connection is set up to do** panel shows the adapter under **Offered because**, a column **Institution last reported**, and an alert for each conflict.

## Limits

- A declaration says code exists in this build. It is not a connection test and not the institution's permission. All of it is `synthetic-verified`; no provider was contacted.
- The entitlement report reads the last retained sync. It can be out of date, and it shows no staleness threshold: it shows the time and leaves the judgement to the reader.
- The report authorizes nothing and order admission does not read it. A conflict changes no configuration and blocks no order; `AccountEntitlementRule` and `OrderAdmissionPolicy` remain the order-time controls, with the differences listed as items 8 to 10.
- Only the trading and account blocks are compared with a capability. Short selling, options level, margin type and the transfer block are shown as the broker reported them and are not mapped to capabilities, because no capability kind exists for them.
- For balances, positions and the reconciliation feed the report shows when a portfolio read was last answered. It says nothing about the activity feed, so execution history and cash transactions show no time.
- Interactive Brokers gateway summaries carry no block flags, so order execution reads "Not reported" for every Interactive Brokers account.
- The reconciliation feed is declared from the portfolio-sync contract. A family that syncs positions but not activity still declares it.
- Plaid's bank-statement declaration means synced transactions retained as bank lines. Plaid's statement documents are not fetched.
- Behaviour change: an Interactive Brokers Flex or Plaid connection no longer offers order execution, and Plaid no longer offers positions or execution history. A binding that relied on the assumption is skipped and reported as such. Brokerage connections for Alpaca and Robinhood newly offer cash transactions; the default policy for it requires an explicit account binding and no failover.
- A declaring family typed Bank or Custodian offers only what it declares within that type's ceiling. An Alpaca connection typed Bank no longer offers bank statements; one typed Custodian still offers positions, execution history and the reconciliation feed.
- Provider identifiers are matched as written. A connection saved as `ib` or `interactivebrokers` has no declaration, stays assumed, and its sync evidence (provider `ibkr`) is listed as unmatched.
- A declaration says nothing about whether a connection's runtime path is enabled. The operator guide still lists owned Plaid activity and Flex remote retrieval as blocked for tenant-owned connections.
- The Robinhood bridge payload carries a non-nullable account block. A payload that omits it reads "not blocked" unless the read is marked incomplete.
- The endpoint uses the same fund-account access rule as the broker-reported accounts read. That rule's handling of an administrator across tenants is inherited, not changed here.
- A saved template that requested a capability the family does not declare keeps the request; the router skips it.
- The join's happy path through the HTTP endpoint is not tested end to end: the endpoint tests cover its permissions and scope, and the join is tested directly over real capability reports. A host test with a synced account is still to add.
- There is no desktop view (item 7).
- The coarse credential capability for Flex is unchanged (item 13).

## Expansion shortlist

Unchanged from the [10 December review](financial-connectivity-review-2026-12-10-plaid-balance-evidence.md). With declarations in place, the cheapest additions are second capabilities on providers Meridian already reaches: an activity sync for a provider that has only a portfolio sync, and a statement connector listed for a custodian. Each still needs an eligible account, the vendor's reporting access and its service terms.
