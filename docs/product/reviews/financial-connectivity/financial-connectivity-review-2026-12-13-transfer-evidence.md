# Which bank evidence supports a transfer?

**Review date** 2026-12-13 · **Baseline** `origin/main` at `f593a2ec6e33f8254b24acc531f591ed67e2e2c7` · **Scope** Level 2, development with synthetic evidence.

Meridian Brainstorm used architecture, role and evidence review. The first three items form one delivery.

| Audience | Decision | Reason |
| --- | --- | --- |
| OPS, ACCT | Select bank revisions and disclose conflicts | A corrected debit can still explain the wrong broker credit. |
| INV, EXEC | Next, check which broker account and currency supplied a figure | The same external ID can outlive a connection. |
| ADMIN, GOV | Make discovery failures and limits visible | An empty list can hide an adapter failure. |
| STAKE | Keep transfer review independent of book balances | A match supplies evidence for the reviewer. Only an authorized posting changes the ledger. |

## What changed since the earlier reviews

The [December 6 trace](financial-connectivity-review-2026-12-06-cash-in-transit.md) already handles
duplicates across deliveries, timing differences and explicit case creation. The
[December 10 bank review](financial-connectivity-review-2026-12-10-plaid-balance-evidence.md) concerns
deposit balances. Merges #4127 and #4129 added admission and statement comparison, #4164 showed
daily funding gaps, #4161 added exact Arrow acquisition and #4184 documented account sync and
execution. None selects revised bank activity for the transfer endpoint. A delivery ID cannot tell
a corrected statement from a second genuine transaction.

At the reviewed commit, `src/Meridian.Ui.Shared/Endpoints/WorkstationEndpoints.CashTransfers.cs`
called `GetBankStatementLinesAsync(accountId, firstDate, lastDate, ct)` and passed every row to
`CashTransferTracer`. Both `InMemoryFundAccountService` and `PostgresFundAccountStore` filter on
booking date. A revision moved out of range disappears before selection. Within range, a changed
amount gives a different content key. Even the same amount can appear twice under different
feed and statement references. In contrast, `FundStructureCashFlowReadService` already uses
`BankStatementClosingBalanceAuthority` before calculating flows. The distinction between value
date for that read and booking date for transfer matching is material.

Open work checked during review included #4108 (provider simulation), #4173 (declarative
corporate actions), #4174 (export rights), #4185 and #4192 (engine evidence), #4147 (investor
capital), and #4195 (financing evidence). Recheck the financing work after integration before
changing fee checks. Issues #2612 (store parity), #2636 (break lineage), #2649 (credential
ownership), #2813 (account identifiers), #2653 (order truth) and #2744 (provider health) affect
follow-up priorities. The roadmap registry lists W13-CONNECT-001, W13-OMS-001, W1-DATA-OBS-001
and W1-DATA-PROVCFG-001 in progress. W9-INGEST-009 is accepted. These are planning states.

## How a connection reaches a financial decision

Paths below are relative to `src`. These findings are source inspections unless a test result is
reported in the PR. All external institution behavior remains live-untested.

| Service and delivery | Authority, access and evidence | Consumers and limits |
| --- | --- | --- |
| Discovery, templates and credentials | `Meridian.Core/Config/ProviderConnectionsConfig.cs` holds tenant connections, provider family, credential reference, bindings, policies, certifications and host defaults. Ownership requirements survive deletion. `Meridian.Ui.Shared/Services/ProviderConnectionLifecycleService.*` separates probes, draft verification and retained history. | `Meridian.Application/Commands/ProviderCapabilitiesCommand.cs` checks build and environment. `ProviderConnectionCapabilityService` reports configured and assumed support per unique tenant connection. Settings shows this alongside broker reports. None establishes reachability, subscription or action approval. |
| Market and reference information | Provider SDK contracts, `Meridian.Infrastructure/Adapters`, declarative historical JSON, WebSockets and vendor SDKs. Backfill uses coverage and quotas. Options chains, OpenFIGI identity, FRED vintages, NY Fed index fixings and ECB FX have distinct meanings. | Research, Security Master, strategy, valuation and backtests need instrument, session, price basis, units, event time and knowledge time. A successful equity request establishes no access to depth, derivatives, bond evaluations, MBS factors or redistributed data. Verify each subscription and reuse right. |
| Brokerage and drop copy | `Meridian.Execution.Sdk/IBrokerageAccountSync.cs` separates catalog, portfolio and activity. `Meridian/HostedBrokerageGatewayServiceCollectionExtensions.cs` wires them. Alpaca supports several services, IB account reads depend on the SDK build, Robinhood has a read path and FIX drop copy supplies activity. | `BrokeragePortfolioSyncService` retains scoped projections, link records and activity. The household, treasury and accounting snapshot consumers have different freshness needs. Catalogs are keyed by provider and the first adapter wins. Multiple configured relationships do not prove per-connection dispatch. |
| Execution | `Meridian.Risk/Rules/AccountEntitlementRule.cs`, pre-trade rules, gateway-specific order support and `Meridian.Execution/OrderManagement/BrokerageOrderRecoveryJournal.cs`. | Account status, options level and order terms constrain eligibility. Operator authority, risk, dispatch and broker acknowledgement remain separate. Preserve uncertain exposure and reconcile fills before retry. Paper charges and modeled fills are simulations. |
| Deposits and aggregators | Plaid Item consent, environment and bank-account mapping, balances and cursor-based activity in `Meridian.Ui.Shared/Services/PlaidWorkstationService*`. A posted transaction feed is incremental. Complete statements carry batch, header and revision. | `Meridian.PortfolioRecords/FundAccounts` owns retained bank rows and balances. Bank review compares eligible current balances with same-date closing evidence. Investment observation counts do not demonstrate durable custody positions. Bank current, available, restricted, pending and settled need separate fields. |
| Custody, clearing and local delivery | `Meridian.FinancialOperations/Reconciliation/Connectors` includes profiles, OFX, IB Flex, camt.053 and BAI2. `StatementCanonicalEvidenceReader` supplies retained external evidence. File access and fund ownership still matter with no vendor token. | Position, cash, income and fee investigations use the supplied account, statement and instrument identity. A confirmation or matching transfer does not settle a trade, create a tax lot or approve a journal. Reconciliation and investment accounting own those decisions. |
| Financing, collateral and counterparties | `FinancingCostReadService` separates charged, accrued and unknown basis. `TreasuryMarginBasis` groups reported debit by currency. `CollateralExposureService` calculates coverage. OTC collateral has its own Security Master store. | Distinguish debit principal, capacity, maintenance, buying power, borrow fees, pledged amounts and derivative notional. Haircut assumptions require agreement evidence. No lending, collateral substitution or repayment authority follows. |
| Contract and analytical services | `Meridian.Contracts/CashFlows/Arrangements/FinancialArrangementModels.cs`, direct lending servicing, reference fixings, scenario services and `PortfolioCashLadderReadService` model contractual or projected effects. | Stress and expected liquidity are analytical outputs. Revolver availability, repo closeout, securities loans, secured facilities, portfolio margin and embedded leverage each need their own terms. A schedule alone cannot establish actual drawdowns, collateral release or legal netting. |

An institution can correspond to several adapter families. Connections can be repeated within
a family. Their tenant, environment and credential generation matter. A catalog or Plaid Item can
identify several accounts. An internal fund account and a broker account are linked identities.
A portfolio, household, company and ledger book can each group accounts differently. Avoid a
global join on institution name, ticker or external account code. Preserve the original link and
statement when rotating a connection. Exclude retired links from current decisions. Full historical
reconstruction across all these paths is unverified.

The host is a modular monolith (ADR 017). Statement profiles (ADR 018) address a narrower problem
than a remote execution adapter. Keep security economics in their existing home (ADR 027).
Operation history, runtime ownership and bitemporal terms in ADRs 021, 023 and 034 are proposals.
No new persistence, identity or authority policy is introduced here.

## Ten challenges to the design

These are evidence questions and acceptance examples. Only the selected transfer scenarios are
claimed as new regression coverage. Existing test names identify where to extend the proof.

| User outcome | Baseline evidence and limit | Control, recovery and additional proof |
| --- | --- | --- |
| First broker login, one failing catalog | `DiscoverAccountsAsync` catches provider failures. A scoped list may look empty. | Only expose diagnostics for authorized catalogs. Repeat read after renewal. Test empty, denied and failed responses without secrets or hidden counts. |
| Relink the same account code from paper to another connection | `BrokeragePortfolioSyncService.AccountState.cs` compares provider and account in `IsForActiveLinkAsync`. Link history exists. | Require matching connection and nested state before using retained cash. Re-sync and retain the older record. Extend `BrokerReportedAccountStateTests` with relink and restart. |
| Authenticated account cannot trade options | `AccountEntitlementRuleTests` covers stale and disabled permissions. Build support is separate. | Fail closed at live admission. Reverify account and instrument, retain rejection and prove no submit after entitlement loss. |
| Disconnect after order acceptance | `BrokerageOrderRecoveryTests` exercises refusal to retry and partial fill replay. | Recover dispatched ID and broker status, retain exposure until known. Venue-specific reconnect certification remains open. |
| Deposit current balance missing, available present | `PlaidWorkstationServiceTests` and `FundAccountEndpointAuthorizationTests` cover typed admission and scope. | Re-read with valid consent. Show individual outcomes. Do not replace current with available or zero. Test restored cursor and expired consent together. |
| Bank debit revised after reporting date | Baseline trace can still pair the old debit. The new HTTP tests change amount and move booking outside the window. | Use authorized retained rows, newest declared revision and reported dates. Keep the credit unpaired, preserve coverage and recheck after new evidence. |
| Plaid feed overlaps a statement and two top revisions compete | Prior deduplication is content-based. The new tests distinguish covered and additive rows, including case requests after a competing delivery. | Withhold that fund and disclose batches. Re-import a verified higher revision and rerun. No case for the stale key. A separate fund stays usable. |
| Short borrow and securities lent in one report | `IbFlexStatementConnector.BuildBorrowPosition` is reached for both directions. `IbFlexStatementConnectorTests` covers borrowing. | Validate a mixed vendor sample, retain direction and re-import legacy evidence before using it for short coverage. Never infer a liability from the lender's side. |
| Pledged bond with unknown haircut | `CollateralExposureService.ResolveHaircut` can fall back to zero. `CollateralExposureServiceTests` is the existing fixture. | USD 100 nominal against 95 required does not prove sufficiency. Show unknown, obtain agreement and valuation, then recompute. No release instruction. |
| Raw and adjusted bars happen to agree | `CrossSourceBackfillReconciliationService` considers close and volume. `HistoricalBar.PriceBasis` is available. | Require compatible basis and unambiguous sequence before closure. Extend `CrossSourceBackfillReconciliationServiceTests`, retain both revisions and reacquire explicitly. |

## Four extension experiments

These are source walkthroughs of the changes required, not implemented adapters. Effort is relative
to one maintainer using deterministic fixtures. All four require a documented account or instrument
scope, permission checks at the consumer, identifiable failures and a replay example.

| Trial | Vendor work | Domain work | Reuse and avoidable cost | First proof and recurring cost |
| --- | --- | --- | --- | --- |
| Daily market API, low if the profile fits | Configure GET, JSON paths, credential reference, paging, session and quota key. No account discovery for public prices. | Declare raw or adjusted prices, instrument mapping, units and correction order. | `DeclarativeConnectorDefinition`, `DeclarativeConnectorCatalogService`, retained evidence store and Data workspace. Avoid another HTTP client for supported formats. Streaming needs a separate decoder. | Import two sessions and one revised session, replay receipt and compare sources. Monitor quota, missing receipts and schema drift. |
| Brokerage, high | Discover environment, aliases, per-account scopes and refresh. Map snapshots, stream gaps, fills and order lookup separately. | Preserve source time, cash components, positions, restrictions, eligible instruments, supported terms and unknown outcomes. | Use catalog, portfolio and activity interfaces independently, link histories, Settings and sync inbox. Provider-only lookup and repeated identity checks complicate multiple connections. | Two accounts with unequal grants and a disconnect. Start with read sync. Execution needs independent risk, acknowledgement, restart and venue tests. High ongoing certification cost. |
| Read-only deposit bank, medium to high | Consent lifecycle, Item equivalent, account list, exact bindings, cursor, pending removal and corrections. | Current versus available, currency, precision, booking versus value date, delta versus complete statement. | Reuse fund snapshots, bank batches, balance review and transfer trace. Factor out admission rules only after a second source proves equivalence. | Two currencies, missing current and cursor replay. Show per-account failure, renew consent, re-check statements. Bank changes and regional access dominate maintenance. |
| Custodian or stock-loan file, medium | Configure profile or implement `IStatementConnector` with format detection, delivery IDs, account and direction. Import requires file authority. Automated fetch adds secrets and transport support. | Preserve borrower/lender side, fees versus rebates, pledged assets, day count, settlement and correction semantics. | Register in `StatementConnectorRegistry`, retain canonical evidence, consume in financing and exception review. Missing direction cannot be recovered from a generic cost field. | Mixed sides, duplicates and partial pages through import and Margin Control. Monitor mapping version, unmatched references and statement completeness. |

Prefer typed financial capabilities, account-scoped consumers and small declarative mappings.
A vendor-specific vertical adapter preserves wire semantics cheaply for one vendor but repeats
policy. A universal account interface forces providers to advertise unrelated methods. A manifest
can describe a declared capability but cannot prove access. Dedicated external processes may
justify isolation for an unstable SDK, at the price of versioning, IPC, supervision and secret
handling. Keep REST, asynchronous WebSockets/FIX, SDK and batch transports distinct. SQL persistence
and Arrow interchange are not evidence of general vendor ingestion. Arbitrary GraphQL, Excel,
webhook and script execution would each need a trust model. Defer those and unattended SFTP
expansion pending concrete demand and certification. Keep mutation routing explicit. Cost, quota
and coverage can rank only observations already compatible in economics, rights and scope.

## Opportunity portfolio

The first column identifies the beneficiary and the smallest useful experiment. The second
identifies the owner, existing seam and expected decision. The last records cost or reason to defer.
Items without a code finding are product hypotheses.

| # and first experiment | Evidence, reuse and decision | Cost or challenge |
| --- | --- | --- |
| 1 OPS – correct one revised wire | Portfolio Records selects complete revisions before the booking window. Avoid a false transfer. | Read full account history until both stores can supply complete candidate batches. |
| 2 ACCT – withhold a disputed fund | Financial Operations excludes the matching population on tied authority. Preserve independent funds and refuse stale cases. | A conflict can suppress unrelated transfers in that fund. |
| 3 OPS – inspect one transfer's evidence | Cash Ladder shows excluded lines, batch, source and recovery. Distinguish gaps from no activity. | Keep exports honest on partial reads. |
| 4 PM – change one brokerage link | Bind active state, activity and household reads to one verified connection generation using link history. | Legacy projections might require fresh sync. |
| 5 Treasury – compare USD and CAD cash flows | `GetCashFlowAsync` selects one currency for filtered transactions. Group flows and block unsupported single-currency performance. | Define legacy response compatibility. |
| 6 Accountant – remove cash from a snapshot | Expose field presence from IB, Alpaca and Robinhood to `ValidatePortfolioSnapshot`. Protect enrichment from placeholder zero. | Audit each nullable value and existing incomplete rows. |
| 7 First user – investigate an empty list | Return sanitized catalog outcomes from scoped discovery. Suggest retry where appropriate. | Avoid a hidden account oracle. |
| 8 Trader – review one options refusal | Show the configured, reported, fresh and risk-admitted levels separately in the order preview. | Do not cache approvals or widen permissions. |
| 9 Operator – rehearse lost order acknowledgement | Replay recovery journal through read-only order lookup and show remaining exposure. | Venue-specific guarantees and overlap with simulation work. |
| 10 Controller – omit final running balance | Align `AccountReconciliationChecks` with strict final-row evidence. | Check forecast and legacy unsequenced statements first. |
| 11 Custody – separate stock lent and borrowed | Retain side in Flex mapping and restrict short coverage. | Vendor validation and historical re-import. |
| 12 Financing – challenge one daily fee | Block comparisons on missing currency, uncertain direction or ambiguous lots in `BorrowFeeChecker`. | Reassess #4195 first and agree net fee treatment. |
| 13 Risk – demonstrate a haircut gap | Flag unpriced non-cash collateral in `CollateralExposureService`. | Agreement-specific eligibility and valuation dates. |
| 14 Treasurer – inspect a liquidity low | Show unrelated outstanding one-sided transfers beside the cash ladder low date. | Keep informational amounts out of confirmed cash. |
| 15 PM – compare facility resets | Use arrangement schedules and fixing evidence to attribute spread versus benchmark for one loan. | Need confirmed principal, fees, rate floor and day count. |
| 16 Risk – inspect concentrated collateral | Group pledged amounts by verified counterparty, agreement and currency. | Legal netting and duplicate pledge identifiers. |
| 17 Research – compare equal closes | Check price basis and conflicting sequence in cross-source backfill before closing an exception. | Unknown legacy basis may reduce apparent coverage. |
| 18 Controller – review one FX basket | Extend same-date `ReferenceFxPairResolver` with one source digest and blocked legs. | Validate ECB series keys and permitted reuse. |
| 19 Data engineering – test quota fallback | Explain rejected alternatives by instrument, basis and usage rights in backfill preview. | Need effective-dated license declarations. |
| 20 Adapter author – upgrade a statement profile | Replay two retained fixtures against both profile revisions, show changed economic fields. | Secure fixture retention and mapping compatibility. |
| 21 Security – rotate a credential | Correlate verification generation with stale capability reports, suppress secret details. | Coordinate with #2649 and host credential ownership. |
| 22 Operator – replace a connection | Explain last successful reads by capability across supersession in Settings. | Require exact historical identity before joining. |
| 23 Developer – estimate SDK isolation | Run one fake read-only vendor adapter out-of-process and measure failure containment. | Reject unless crashes or dependency conflicts warrant IPC. |
| 24 Accountant – revisit a prior case | Diff two retained transfer selections by batch and case key after a correction. | Needs durable run identity and #2636 alignment. |
| 25 Product – trace one strategy's cost | Bind simulated borrow assumptions to comparable reported fees at decision time. | Attribution is unsafe without account, lot and time lineage. |

## Six decisions in priority order

This ranking weighs financial harm, operator reach, reuse across institutions, authority risk,
cost of proof and ongoing work. No new vendor subscription is necessary for the first five.

1. **Now, 1–3 together.** A user currently has to reconstruct which debit survived a correction.
   Select it once at the bank boundary for GET and case re-read. Withhold a whole affected fund
   because ignoring one competing account can create a false unique pair. Display the affected
   account and batches. A new matching engine or deduplication by reference misses moved dates.
   Moderate effort, low upkeep, additive response fields, no migration. Require revision, overlap,
   isolation, recovery and no-write tests. Reject any design that posts adjustments, suppresses
   unrelated funds or presents a partial result as complete. Review full-history read cost.
2. **Next, 6 and 4, integrity first.** Replace implicit trust in populated numeric DTOs with
   field-level evidence before enrichment and exact active-link checks before household reads.
   A generic incomplete flag would discard usable activity. Start with one adapter and a relink
   fixture. Missing cash must leave the prior observation visibly stale, explicit zero must survive,
   and paper evidence must never become live. Moderate implementation and adapter maintenance.
   Decide how to quarantine legacy records. Reject fallback by account code alone.
3. **Next, 5.** Give treasury transaction totals by currency before computing return. Keep
   unsupported single totals unavailable. Avoid implicit FX. Extend the brokerage cash-flow and
   performance APIs additively and review all clients. Test offsetting 100 USD and 100 CAD,
   unknown currency and single-currency parity. Medium cost, high confidence. Reject if legacy
   consumers can silently read a synthetic zero or if cash is inferred from buying power.
4. **Next, 7 and 8.** After a login, show which authorized account reads succeeded, failed or
   remain unverified, then explain limits using `AccountEntitlementRule`. Reuse the configured
   capability report and existing scoped discovery instead of a parallel permissions store.
   Low initial cost, moderate maintenance for redaction. Test one outage and two different grants.
   Reject if diagnostics leak hidden accounts, imply approval or require a live trade.
5. **Later, 11–13.** Prove direction before showing financing variance or collateral headroom.
   Validate a mixed Flex sample, retain separate lending, borrowing and unknown states and block
   comparisons with missing terms. A display rename cannot repair lost semantics. Higher cost
   because retained data may require replay, partner rights and agreement terms. Reject if legacy
   rows need guessed direction or an unsupported haircut. Reconcile with #4195 first.
6. **Experiment, 17 and 19.** Explain why two apparently identical bars cannot substitute for
   each other. Prototype a basis check in reconciliation before extending it to routing. A tighter
   numerical tolerance cannot establish equivalence. Low code cost, potentially high legacy review
   volume. Require raw versus adjusted refusal and compatible unchanged behavior. Reject automatic
   substitution without publisher rights or if missing metadata is treated as agreement.

Leave the existing account-specific interfaces, explicit order recovery, statement evidence store
and separate book authority intact. Keep untrusted scripts and automated borrowing or cash routing
outside this delivery.

## Delivery and limits

The operator path and recovery procedure are in [Reconciliation operations](../../../operators/reconciliation-operations.md#trace-transfers-between-a-funds-own-accounts).
A scoped read first resolves all retained fund-account bank batches, then counts selected bank
lines in the expanded booking window. The matcher still requires a declared leg, different
accounts in the same fund, equal and opposite amounts, one currency and a permitted date gap.
The trace can include later evidence. It answers what retained evidence now says about a date.
It cannot reconstruct exactly what was known then. Independent connector evidence remains a
separate source, with no invented supersession across stores.

Acceptance is demonstrated by the booking tests in `BankStatementClosingBalanceAuthorityTests`,
the retained-evidence HTTP scenarios in `WorkstationCashTransferTraceEndpointsTests.cs` and the
Cash in transit component tests. The PR records the actual run results. No WPF transfer panel,
persistence migration, account sync, ledger change, automatic case closure or bank instruction
is part of this change. A complete account history read trades memory and latency for intact
revision families. Measure this on large local histories before adding a narrower store query.
