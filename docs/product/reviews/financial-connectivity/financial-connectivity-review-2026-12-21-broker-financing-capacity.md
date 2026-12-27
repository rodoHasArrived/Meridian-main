# External financial connectivity review: what is borrowed, and how much room is left

**Status:** Strategic review and implementation record
**Owner:** core-team
**Reviewed:** 2026-12-21
**Baseline:** `53660307` on `origin/main`. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [14 December review](financial-connectivity-review-2026-12-14-declared-account-capabilities.md). Its item 14 (broker sync drops figures the adapters already read) and part of its items 15 and 21 (borrowing visible to treasury and risk, across accounts) are implemented in the accompanying pull request, together with the provider-alias limit that review recorded.

Evidence labels: **verified** means read in source at this baseline during this review; **carried** means taken from an earlier review and spot-checked only; **hypothesis** means a product idea with no defect behind it.

## What the source showed

Every item in the 14 December table was rechecked against `53660307`. About 570 commits had landed since; none closed an item from that table.

| Area | State at the baseline |
|---|---|
| Broker balances | **verified:** `BrokerageAccountSnapshotDto` carries settled and unsettled cash, initial margin, Regulation T buying power, the special memorandum account and long and short market value. The Interactive Brokers and Alpaca gateways fill them. `BrokerReportedAccountState.From` kept cash, equity, buying power, margin debit, maintenance margin and excess liquidity, and dropped the rest. |
| Borrowing across accounts | **verified:** margin debit was shown per connection in Settings, and summed per currency into `CashFinancingSummary.MarginPositions`, which no browser or desktop screen renders. No read set borrowing beside the margin requirement, and nothing listed it across brokers. |
| Environment | **verified:** the account link records paper or live; the reported state did not. A read over all linked accounts could not tell a paper debit from a live one. |
| Freshness | **verified:** the sync has a staleness limit (30 minutes by default) and applies it to amount passports, the household view and statement cash. The reported account state and the entitlement report applied none. |
| Provider names | **verified:** `ProviderIdentity` maps `ib` and `interactivebrokers` to `ibkr` and `ibflex` to `ib-flex`, and about 150 call sites use it. The account capability catalog and the entitlement join compared the name as written, so a connection saved as `ib` was reported as assumed and its sync evidence as belonging to another provider. |
| Financing costs | **verified:** `FinancingCostReadService` reads charged margin interest and borrow fees from statements. Nothing joins it to a balance or to the New York Fed rates the reference-rate provider retrieves. |
| Liabilities other than margin | **verified:** no typed observation for a credit line, a facility drawing or a repurchase agreement. Financial arrangements are stateless previews. Plaid credit and loan accounts are refused. |
| Collateral contracts | **verified:** `CollateralPositionDto`, `CollateralAgreementDto` and `CollateralEligibilityDto` still have no store, service or endpoint. |
| Cash ladder | **verified:** opens from ledger cash in USD only. |
| Custom REST sources | **verified:** the credential reference is validated and never sent; paging other than a cursor is refused. |
| Declarative connectors | **verified:** daily bars and corporate actions over REST only. No rate or valuation series and no local-file transport. |
| Statements | **verified:** CAMT.053 and BAI2 connectors are registered, tested and reachable from upload and CLI. Mapping profiles still accept CSV and OFX only. MT940 is not supported. No read says which account lacks a statement for a period. |
| Entitlement history | **verified:** only the latest reported state is typed. Raw snapshots are retained per sync and nothing reads them back or compares one with the next. |
| Credential health | **verified:** rotation due dates are shown. Token-expiry events have no subscriber and raise no inbox item. |

## Institutions, connections, accounts and capabilities

| Concept | Where it lives | Note |
|---|---|---|
| Institution | A label on a connection; `ProviderInstitutionRelationshipService` groups by it | Reports no balances. |
| Adapter | Gateway, sync adapter, statement connector, Plaid client | Declares account capabilities through `ProviderAccountCapabilityCatalog`. |
| Connection | `ProviderConnectionConfig` | Names one external account; several linked accounts are handled by the joins. |
| External account | `WorkstationBrokerageAccountLinkDto` to a fund account, with environment | The reported state now carries the link's environment. |
| Capability | `ProviderCapabilityKind`, routed by `ProviderConnectionCapabilityService` | No kind for borrowing, short selling or options. |
| Entitlement | `BrokerReportedAccountStateDto` | Now also the balances behind borrowing and margin room. |
| Authorization | Connection mode, user permissions, `ExecutionAccountGrant` | Unchanged. |
| Internal domain | Ledger, risk rules, treasury summary, margin control | Unchanged; the new read is an observation beside them. |

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| A broker reports settled cash, initial margin and Regulation T buying power | Each is retained as reported; none replaces cash or buying power | `From_SettledCashAndMarginFigures_AreRetainedAsReported` |
| A broker omits them | They stay unknown and are not derived from cash | `From_FiguresTheBrokerOmitted_StayUnknown_AndAreNotDerivedFromCash` |
| A broker reports zero settled cash | A reported zero | `From_ReportedZeroSettledCash_IsAReportedZero` |
| The account has no reported currency | Every amount that needs one is withheld | `From_AnAccountWithNoReportedCurrency_WithholdsEveryAmountThatNeedsOne` |
| Buying power differs materially from cash and from borrowing | Borrowed 12,500 beside buying power 400,000; the total is 12,500 | `AMarginAccount_ShowsBorrowingBesideHeadroom_AndBuyingPowerAsNeither` |
| Several accounts with different requirements, one below maintenance | The deficit is the smallest headroom; another broker's room is not netted against it | `AnAccountBelowMaintenance_IsCountedAndSaid_AndTheSmallestHeadroomIsTheDeficit` |
| A broker's figures cannot show a loan | Unknown, counted as unknown, never zero | `UnreportedBorrowing_IsNeverZero_AndAReportedZeroIsCounted` |
| Accounts in two currencies | One total each, no conversion | `Currencies_AreTotalledSeparately_AndNeverConverted` |
| A paper account beside a live one | Never added together; an unstated environment is its own group | `PaperAndLiveAccounts_AreNeverAddedTogether_AndAnUnstatedEnvironmentIsItsOwnGroup` |
| A report older than the limit | Marked stale, counted, still the last known figure | `AStaleReport_IsMarked_CountedAndStillTheLastKnownFigure`, `AReportDatedInTheFuture_IsNotCurrent` |
| An account never synced, or synced without a currency | In no total; shows no amount | `AnAccountWithNoRetainedReport_IsInNoTotal_AndShowsNoAmount` |
| One broker account linked to two fund accounts, one under an alias | One debt; the newer report represents it | `OneBrokerAccountLinkedTwice_IsOneDebt_AndTheNewerReportRepresentsIt`, `ADuplicateWhoseNewestReportHasNoCurrency_IsRepresentedByTheOneThatCanBeTotalled`, `ALinkWithNoStatedEnvironment_AndAnotherLinkToTheSameNumber_AreOneAccount` |
| Two accounts synced; the caller may see one | The route returns that account and totals nothing from the other | `BrokerFinancingCapacityRoute_ReturnsSyncedFiguresForVisibleAccountsOnly` |
| A caller without trade viewing, or without a company scope | Forbidden | `BrokerFinancingCapacityRoute_ShouldRequireTradeViewing`, `…ShouldRequireTenantAndCompanyScope` |
| A connection saved as `ib`; the sync recorded `ibkr` | Declared, and the evidence is used | `Evaluate_AConnectionSavedUnderAnAlias_IsDeclaredAndNoLongerAssumed`, `EvidenceSyncedAsIbkr_IsUsedForAConnectionSavedAsIb_AndNotForAFlexConnection` |
| The same evidence against a Flex statement connection | Still set aside: `ibflex` is not `ibkr` | same test |

## Extension cost for four integrations

| Integration | Unavoidable | Reusable today | What this change alters |
|---|---|---|---|
| Market-data-only API | Request and response mapping, rate limits, symbols | Attribute discovery, registry, family catalog, backfill routing, declarative connector for daily bars | Nothing. |
| Multi-capability brokerage | Gateway, account sync, activity and entitlement mapping | Execution SDK, adapter catalog, capability and entitlement reports | An adapter that fills `SettledCash`, `InitialMargin`, `MaintenanceMargin` or `MarginLoan` on the snapshot appears in the borrowing read and the account report with no further code. A broker that omits them reads "Not reported". |
| Read-only bank | Client, transaction and balance mapping | Bank lines, cash reconciliation, Plaid path | Nothing. A bank has no margin figures and is not a brokerage link. |
| Financing, custody or file-delivered source | Field mapping, identifiers | Statement connectors, mapping profiles | Nothing yet. A credit line or facility has no typed observation (item 6 below), so it cannot appear beside margin borrowing. |

Accidental complexity that remains: there are at least a dozen provider-name normalizers besides `ProviderIdentity`, and three of them read `ibkr` as the Flex statement feed. This change uses the shared one in two more places and removes none.

## Opportunities considered

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 1 | Broker sync retains the balances adapters already read | Treasury, risk · brokerage sync | verified | Seven nullable fields on the reported state. **Implemented.** |
| 2 | Borrowing beside margin room, across every linked broker account | Risk, treasury, portfolio manager · shared read model | verified: no such read | Pure join, one route, one panel. **Implemented.** |
| 3 | Paper and live figures never combined | Risk · brokerage sync | verified | Environment on the reported state. **Implemented.** |
| 4 | Freshness on reported account figures | Operator · brokerage sync | verified | The sync's own limit, applied per account. **Implemented** for the borrowing read. |
| 5 | Provider aliases on the capability and entitlement path | Operator, maintainer · provider routing | verified | Compare through `ProviderIdentity`. **Implemented.** |
| 6 | Typed liability observations: credit lines, facility drawings, repurchase agreements | Treasury, risk · financial domains | verified: none exist | Principal, limit, rate basis, maturity and collateral with explicit unknowns. Needs a domain decision on ownership. |
| 7 | Charged financing against a benchmark rate | Treasurer · financing | verified: charges and rates both exist, unjoined | Needs average balances; an inferred rate must be labelled as inferred. |
| 8 | Borrowing read on the desktop Margin Control page | Desktop operator · WPF | verified: the route is shared | Needs a Windows run. |
| 9 | Treasury summary's scalar margin balance stops falling back to zero | Treasury · reporting | verified: `?? 0m` remains | A contract change read by browser and desktop. |
| 10 | Freshness on the entitlement report | Operator · provider routing | verified | Same limit, another DTO field and column. |
| 11 | Entitlement and balance history, with an inbox item when a permission narrows or headroom turns negative | Risk, security · connection lifecycle | verified: raw snapshots are retained and unread | Needs a retention decision and a tenant-scoped inbox producer. |
| 12 | Cash ladder opens from broker settled cash | Treasury · cash ladder | verified: ledger cash only | Settled cash is now retained; basis and double-count rules first. |
| 13 | Counterparty cash and borrowing by institution | Treasury, risk · shared read model | carried | The institution label is free text; needs an authoritative link. |
| 14 | Order admission keeps "not reported" apart from "not blocked" | Risk · execution | carried | Level 3; same path as open trading-safety work. |
| 15 | Custom REST sources send their credential | Data engineer · provider integrations | verified | Secret handling; Level 3. |
| 16 | Custom REST page-number and offset paging | Data engineer · provider integrations | verified | Manifest identity changes. |
| 17 | Declarative connector for a rate or valuation series | Researcher · declarative connectors | verified: bars and corporate actions only | A second family with its own semantics. |
| 18 | File import for bond marks and fixings | Operations · fixed income | verified: JSON POST only | A CSV parser over the existing import validation. |
| 19 | Conformance kit for brokerage account sync | Developer · tests | verified: none | Would have caught the dropped fields here. |
| 20 | Mapping profiles for CAMT and BAI2; MT940 | Operations · statements | verified | Format-specific path grammar. |
| 21 | Expected-statement calendar | Close operator · reporting | verified: none on main | An open pull request (#4382) covers source coverage for close; build on it. |
| 22 | Collateral contracts get a producer or are removed | Maintainer · risk | verified: still orphaned | Removal needs the open-branch check. |
| 23 | Plaid balance carries the institution's timestamp and credit limit | Treasury · Plaid | verified | An open Plaid pull request (#4487) touches the same client. |
| 24 | Retire the competing provider-name normalizers | Maintainer · cross-cutting | verified: a dozen | Three disagree about `ibkr`; each needs its own check. |
| 25 | Host test of the entitlement route with a synced account | Maintainer · tests | verified: still absent | The borrowing route now has one; the same fixture serves. |
| 26 | Sum headroom across brokers into one "available capital" figure | Treasurer | hypothesis | **Rejected:** room at one broker meets no requirement at another without a transfer, and requirements move with prices. |
| 27 | Exclude stale reports from the totals | Risk | hypothesis | **Rejected for now:** the total would fall when a sync is late, which reads as repayment. Stale figures are counted and said. |

## Ranking

| Rank | Horizon | Items | Why here |
|---|---|---|---|
| 1 | Now | 1, 3 | The figures were read from the broker on every sync and thrown away. Nothing downstream could use them. |
| 2 | Now | 2, 4 | The first read that answers "what do we owe our brokers, and how close is any account to its requirement" in one place. |
| 3 | Now | 5 | A recorded limit with a shared fix already in the tree. |
| 4 | Next | 8, 10, 9 | Parity and the same honesty rules on two neighbouring reads. |
| 5 | Next | 6, then 7 and 13 | Borrowing that is not broker margin has no home. Everything consolidated depends on it. |
| 6 | Next | 11, 19 | History and a conformance kit make the retained figures dependable. |
| 7 | Later | 12, 15, 16, 17, 18, 20, 21, 23, 24, 25 | Each needs a policy, a security decision or another pull request to land first. |
| – | Leave unchanged | 14 (its own Level 3 lane), 22 until the branch check, 26, 27; order admission; the mode rule; the ledger | Sound as they are, or unsafe to widen here. |

## What was implemented

### Retained balances

`BrokerReportedAccountStateDto` gains `SettledCash`, `UnsettledCash`, `InitialMargin`, `RegTBuyingPower`, `SpecialMemorandumAccount`, `LongMarketValue`, `ShortMarketValue` and `Environment`, all nullable and all optional in the retained file. `BrokerReportedAccountState.From` copies each amount as the adapter supplied it, and withholds all of them when the broker reported no currency. The environment is the one the account link states; a view retained before this change takes it from its link when read. The browser's broker account report shows the five cash and margin figures.

### Borrowing and margin room

`BrokerFinancingCapacity.Build` is a pure function over the reported states. Per account it gives borrowed, equity, cash, settled and unsettled cash, initial and maintenance margin, buying power, and maintenance headroom with its basis: the excess-liquidity figure the account sync supplied, or reported equity less reported maintenance margin, calculated and labelled. It gives headroom and borrowing as a share of equity when equity is positive. Per environment and currency it totals borrowed, equity and settled cash over the accounts that reported each, with the count that did not; it gives the smallest headroom and the number of accounts below maintenance, and never sums headroom. A broker account number linked more than once in one environment, or with a link that states no environment, is counted once, and the newest report that has a currency stands for it. A report older than the sync's limit, or dated more than five minutes ahead, is marked stale and still counted.

`GET /api/portfolio/broker-financing-capacity` serves it with the same permission, scope and fund-account access rule as the broker-reported accounts read. The browser shows it on Margin Control Center as **Borrowing and margin room by broker account**.

### Provider aliases

`ProviderAccountCapabilityCatalog.ForFamily` tries the family as written, then its canonical identity. `ProviderConnectionEntitlementReportBuilder` accepts evidence whose provider is the connection's family under `ProviderIdentity`. A connection saved as `ib` now reads the gateway's declarations and uses evidence synced as `ibkr`; `ibflex` reads the Flex declarations and is still not the gateway.

### Review

A separate agent reviewed the draft and found no blocker and five points to fix. Fixed with tests: a headroom figure the Alpaca adapter calculates was labelled as supplied by the broker (the basis is now "excess liquidity from the account sync"); a duplicate's newest report with no currency could stand for the account and drop its debt from every total; a link with no stated environment and a paper link to the same number were totalled twice; a report dated in the future read as current; the smallest headroom did not say how many accounts had none. Also changed: the single-account read now carries the link's environment, a limit under a minute is not shown as zero, and the panel is exposed as a named region. Recorded as limits below: duplicate links under different identifiers, and the alias rule in connection templates. That review is not human review.

## Limits

- Everything is `synthetic-verified`. No broker was contacted. Whether a given broker reports each figure, and in which currency, is the adapter's mapping and is not certified here.
- The read shows the last retained sync. It triggers none.
- Headroom is equity above the maintenance requirement at the broker's report time. It is not the broker's liquidation threshold, and it is not a forecast: the requirement moves with prices.
- "Excess liquidity from the account sync" is Interactive Brokers' own figure (equity with loan value less maintenance) and the Alpaca adapter's calculation (equity less maintenance). The label does not tell the two apart, and "below maintenance" on an Interactive Brokers row is measured on equity with loan value.
- Interactive Brokers reports one net cash figure in base currency. A net credit can hide a debit in another currency, so its borrowing reads "Not reported" unless cash is negative.
- Borrowing here is broker margin debit only. Short stock borrow, credit lines, facilities and repurchase agreements are not in it (item 6). It is not a consolidated liability figure.
- Totals include stale figures and say how many. A reader who needs present figures must sync.
- An account's environment is what its link states. A link that states none is grouped as "Unknown" and is never merged with paper or live.
- The duplicate rule keys on provider, account number and environment. Two links to one account in different stated environments are two accounts. Two links that name one account by different identifiers (an Alpaca account number and its UUID) are counted twice; the household view's alias check is not applied here.
- Connection templates read declarations through the same alias rule. A credential-catalog entry filed under an alias of a declaring family would be offered that family's account read capabilities. No such entry was found, and the router still applies the connection-type ceiling.
- The read authorizes nothing and no control reads it. Order admission, `AccountEntitlementRule` and the risk rules are unchanged.
- The treasury summary's scalar margin balance still falls back to zero (item 9), and its per-currency margin positions are still rendered by no client. The new panel shows the same debits from the same source, by account and by currency.
- There is no desktop view (item 8).
- Views retained before this change show the new figures as not reported until the next sync.
- Behaviour change: a connection saved under an accepted alias of a declaring family is now reported as declared and no longer as assumed, and its bindings are judged by that family's declarations. For `ib` the offered capabilities are the same as before and only the basis changes. For `ibflex` typed as a brokerage, order execution is no longer offered, as for `ib-flex` since 14 December.

## Expansion shortlist

Unchanged from the [10 December review](financial-connectivity-review-2026-12-10-plaid-balance-evidence.md). With balances retained, the cheapest gain is a broker or custodian whose account read already carries margin figures: its adapter fills the snapshot and the borrowing read needs no change. A lender or credit-line source still needs item 6 first.
