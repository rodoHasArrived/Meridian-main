# External financial connectivity review: what a connection can do

**Status:** Strategic review and prioritization input
**Owner:** core-team
**Reviewed:** 2026-12-07
**Baseline:** `ca3d065e8a9304c7dc8a97adc335fed414d6aa14`, origin/main. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [6 December review](financial-connectivity-review-2026-12-06-cash-in-transit.md), which ranked "make declared capability match what runs" as the next batch (its items 13, 14 and 15). Those three are implemented in the accompanying pull request. No pull request was open at the baseline, and #3949, #3954 and #3962, which the earlier review waited on, have merged.

Evidence labels: **verified** means read in source at this baseline during this review; **carried** means taken from an earlier review and spot-checked only; **hypothesis** means a product idea with no defect behind it.

## What the source showed

### Institution, connection, account, capability, entitlement, authorization

| Concept | Where it lives | State at the baseline |
|---|---|---|
| Institution | `ProviderConnectionConfig.InstitutionId`; Plaid institution on its item | A label. Two connections to one institution are unrelated records. |
| Adapter | `IProviderFamilyAdapter`, built by `ProviderFamilyCatalogService` from market-data registries | **verified:** no adapter registers any account capability. Order execution, balances, positions, cash transactions and statements are never adapter-declared. |
| Connection | `ProviderConnectionConfig`: family, type, mode, one external account, tenant, production-ready | One external account per connection. Retired connections are kept as tombstones (#3962). |
| Capability | `ProviderCapabilityKind` (23 kinds), attached by `ProviderBindingConfig` | **verified:** `ProviderRoutingService` decided support in a private method; for brokerage, bank and custodian connections it came from the connection type alone. |
| Mode | `ProviderConnectionMode`: ReadOnly, Research, Paper, Live | **verified:** the router never read it. A brokerage connection in ReadOnly mode, which is the default, produced an order-execution route. The template catalog already required Paper or Live for order execution, so the two disagreed. |
| Entitlement | Broker-reported flags on `BrokerageAccountSnapshotDto`, enforced at order admission by `AccountEntitlementRule` (#3954) | Enforced for orders. Only Alpaca produces the snapshot. |
| Authorization | Policy per capability (`ProviderSafetyPolicy`), production-ready gate, order approval flows | Present. Not visible per connection anywhere. |
| Operator view | `ProviderConnectionRowDto.Capability`: Data, Brokerage, DataAndBrokerage, AccountingSystem | **verified:** four coarse values. No screen answered "what is this connection set up to do, and why not". |

Who consumes an order-execution route: the route preview API and the desktop fund-accounts insight. Order submission itself selects its gateway elsewhere. So the mode gap misinformed the operator; it did not by itself place an order.

### Custom REST sources

**Verified.** `EndpointPaginationDto.Type` has five values (None, PageNumber, Offset, Cursor, NextUrl). `ProviderIntegrationRestDryRunService` follows a next page only when the type is Cursor and a cursor path is set. For every other declaration it fetched page one and stopped without an issue. `ProviderIntegrationRunCompleteness.HasCompletePageChainAsync` uses the same test, so the one-page capture was accepted as a complete population and could be promoted. A holdings or transactions source that pages by offset would have loaded its first page as the whole account.

Cursor paging with a cursor path but no cursor parameter re-requested page one until the page limit and then failed closed, after duplicate fetches.

The built-in templates and the OpenAPI import all emit Cursor with both fields, so no shipped template is affected.

### Carried findings, spot-checked

- `MarginBalance: 0m` is still a literal in both treasury read paths (`FundOperationsWorkspaceReadService.Accounts.cs`, WPF `CashFinancingReadService.cs`).
- The six optional `ProviderSdk` contracts (news, scanner, P&L stream, market rules, instrument discovery, trading calendar) still have no implementation in `src`.
- Manifest sync is still run only by an endpoint call; there is no hosted runner.
- Only the Alpaca gateway produces a brokerage account snapshot.

## Extension cost for four integrations

| Integration | Unavoidable | Reusable today | Accidental cost found |
|---|---|---|---|
| Market-data-only API | Request and response mapping, rate limits, symbol mapping | Attribute discovery, registry, family catalog, backfill routing, credential catalog | None new. The best-served case. |
| Multi-capability brokerage | Gateway, account sync, activity mapping, entitlement mapping | Execution SDK, statement connectors, reconciliation, transfer trace | No adapter can declare an account capability, so the connection type speaks for it. A new broker gains five capabilities by being typed "Brokerage". Now reported as *assumed*. |
| Read-only bank | Statement or feed mapping | Statement intake, bank lines, cash reconciliation, Plaid path | Same assumption by type. Mode was ignored; a bank is unaffected because it never offered order execution. |
| File or REST-delivered financing, custody or valuation source | Field mapping, identifiers | Manifest runtime: dry run, staging, quarantine, promotion | Declared paging the runtime did not follow. Now refused. |

## Opportunities considered

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 1 | One rule for "does this connection offer this capability", shared by router and report | Operator, developer · provider routing | verified | Extract the private rule. **Implemented.** |
| 2 | Refuse order execution on a ReadOnly or Research connection | Security, operator · provider routing | verified | One check in the shared rule. Changes route previews for brokerage connections left in the default mode. **Implemented.** |
| 3 | Per-connection capability report: offered because, bound, policy, blocked why | Operator, new user · provider routing | verified | Read service, endpoint, browser panel. **Implemented.** |
| 4 | Refuse REST runs whose declared paging is not followed | Data engineer, accountant · provider integrations | verified | Refuse before any request; mark earlier captures incomplete. **Implemented.** |
| 5 | Follow page-number, offset and next-URL paging | Data engineer · provider integrations | verified gap | Needs page and offset parameter names on the manifest, which changes manifest identity hashes. Design first. |
| 6 | Let an adapter or connection declare account capabilities, then retire the type assumption | Developer, security · ProviderSdk | verified | Add a declaration seam; report already distinguishes declared from assumed. Compatibility-sensitive. |
| 7 | Reject unsupported paging and integration types at manifest save | Data engineer · provider integrations | verified | Server rule plus the mirrored browser rule. |
| 8 | Desktop view of the capability report | Desktop operator · WPF | verified: endpoint is shared | Read-only view; needs a Windows run. |
| 9 | Put broker-reported entitlements beside configured capability | Trader, risk · brokerage sync | verified: snapshot exists for Alpaca only | Join the latest account snapshot into the report, labelled as the broker's statement with its date. |
| 10 | Account snapshot for Interactive Brokers and Robinhood | Trader · gateways | verified | Per-gateway work; without it entitlement rules have nothing to read. |
| 11 | Broker balances: unknown is not zero | Portfolio manager · brokerage sync | carried | Nullable amounts with completeness issues. |
| 12 | Margin balance in the treasury summary | Treasury · shared read model | verified literal `0m` | After item 11. |
| 13 | Several external accounts under one connection | Operator · provider routing | verified: one account per connection | Model change; Plaid already has item and account. |
| 14 | Group connections by institution | Operator · provider routing | hypothesis | Institution is a free-text label today. |
| 15 | Capability report as a first-run checklist | New user · setup | hypothesis | "No binding" rows link to the binding action. |
| 16 | Scheduled manifest sync | Data engineer · provider integrations | verified | Hosted runner. |
| 17 | Remove or implement the six unimplemented `ProviderSdk` contracts | Maintainer · ProviderSdk | verified | Removal needs the open-branch check. |
| 18 | Reconcile broker financing charges to ledger expense | Accountant · reconciliation | carried | Fee taxonomy and chart mapping. |
| 19 | Cash in transit as a close-readiness advisory | Controller · close governance | hypothesis | Policy decision. |
| 20 | Pair fee-netted transfers | Treasury · reconciliation | hypothesis | Fee-bearer rule. |
| 21 | Bank-to-bank transfer typing | Treasury · statement intake | carried | Retain the bank transaction code. |
| 22 | Pending Plaid transactions as a pending lane | Treasury · bank feeds | carried | Must never count as settled. |
| 23 | Balance snapshot bounded by an as-of date | Accountant · PortfolioRecords | carried | Two storage implementations. |
| 24 | Reference FX and SOFR sources | Treasury, research | carried | Prerequisite for any converted total. |
| 25 | Treat transfers, borrowing and collateral movement as instruction capabilities | Security · provider routing | hypothesis | No such capability kinds exist yet; the instruction test is written to take them. |
| 27 | Stop defaulting imported and template endpoints to cursor paging; require the operator to state it | Data engineer · provider integrations | verified in review | Import as undeclared and refuse until stated. |
| 26 | Safety mode `SameInstitutionOnly` does not filter by institution | Security · provider routing | verified: a code comment says so | Implement or rename. |

## Ranking

| Horizon | Items | Why here |
|---|---|---|
| Now | 1, 2, 3 | One rule, one behaviour correction, one screen. Each is small and they are only meaningful together: the report is trustworthy because the router reads the same rule. |
| Now | 4 | A partial population accepted as complete is the most direct financial-integrity gap found. Independent of the rest and small. |
| Next | 9, 10, 11, 12 | Entitlements and balances beside capability: what the broker says, next to what Meridian is set up to do. |
| Next | 7, 5 | Earlier feedback on a manifest, then real support for other paging. |
| Later | 6, 13, 14, 26 | Model changes. Item 6 is the foundation for removing the type assumption. |
| Later | 16, 18, 21, 22, 23 | Each needs a policy or a retained field. |
| Experiment | 8, 15, 19, 20, 24, 25 | Parity and product hypotheses. |
| Leave unchanged | Connection-type inference of account capabilities; order admission; statement intake | Removing the inference today would remove every account route. It is now labelled instead. Order admission already enforces entitlements. |

## What was implemented

### One capability rule, and the mode it now honours

`ProviderConnectionCapabilitySupport.Evaluate` answers whether a connection offers a capability and on what basis: declared by the adapter, assumed from the connection type, not supported, not requested by the template, or refused by the connection mode. The router calls it for primaries and fallbacks.

Order execution is refused on a ReadOnly or Research connection even when an adapter declares it. Read capabilities on the same connection are unaffected.

### Capability report

`ProviderConnectionCapabilityService` reports each connection the tenant owns. A row exists for every capability the connection offers or is bound to. Each row states the basis, the number of enabled bindings and how many are for one account, the policy in force and whether it is the default, and one of: Configured, NotBound, BlockedByConnectionMode, NeedsAccountScopedBinding, NotProductionReady, ConnectionDisabled, BoundButNotSupported. The retained certification is shown with an expired flag; none retained is shown as none, not as failed.

`GET /api/provider-routing/connection-capabilities` serves it under the same permission and tenant scope as the connection list. The browser shows it in Settings under the selected owned connection.

The report reads configuration and the adapter catalog. It contacts nothing, and says on its face that it is not evidence of what the institution permits and not a health check.

### Paging on custom REST sources

`ProviderIntegrationPaginationSupport` states which declarations a run follows: None, or Cursor with both a cursor path and a cursor parameter. A REST run on any other endpoint, or one with no pagination block, is refused before a sync run is claimed or a request sent. The completeness check rejects a capture whose declaration gives no way to read "no further page" from the response: anything but None or a cursor with a path.

### Review

An agent review of the first draft found eight points. Fixed with tests: the report called an account capability set up when only a workspace-wide binding existed and the router would gate it; a disabled template connection lost its rows; a retained cursor capture with no cursor parameter was wrongly marked incomplete; a manifest with no pagination block failed after evidence was retained; the refusal text advised declaring cursor paging. Fixed in wording: the mode refusal is a routing rule, not the order gateway's control. Recorded as limits below: a wrongly declared cursor, and the remaining differences between report and router. That review is not human review.

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| Brokerage connection, ReadOnly, bound to order execution and balances | Balances route; orders refused, naming the mode | `ProviderConnectionCapabilityTests` |
| Adapter declares order execution, connection is ReadOnly | Still refused | same |
| Paper brokerage, not production ready | Orders: blocked, not production ready. Balances: configured. Positions: no binding | same |
| ReadOnly brokerage listed as an order-execution fallback | Not offered as a fallback | same |
| Bank connection | Cash transactions, statements, balances, reconciliation feed; no trading row; order execution never offered, even in Live mode | same |
| Binding points order execution at a bank | Shown as binding skipped | same |
| Data vendor with an adapter | Only what the adapter declared | same |
| Another tenant's connection, or one configured twice | Never reported | same, and endpoint test |
| REST source declaring offset paging | Refused before any request; nothing retained | `ProviderIntegrationRestDryRunServiceTests` |
| The same one-page capture under cursor and under offset paging | Complete under cursor, not under offset | same |

## Limits

- The report is configuration. It does not include broker-reported entitlements (item 9), health, or whether credentials verify.
- "Configured" means a binding exists and nothing in configuration blocks it for some request. The report does not evaluate a particular account, workspace or fund: a binding's own scope, a connection's scope, a template's allowed workspace and a binding's tighter safety mode are applied by the router per request and are not shown per row.
- The mode refusal governs routing. `ProviderRuntimeCredentialService` decides host credential binding for a brokerage without reading the connection mode, and order submission does not consult the router.
- Meridian cannot tell how a source really pages. An endpoint that declares cursor paging against an offset-paged source is still read to one page and accepted. Imported OpenAPI definitions declare cursor paging by default (opportunity 27).
- Two policies configured for one capability make the router fail every route for it; the report uses the first.
- Account capabilities are still assumed from the connection type. The report labels them; it does not verify them.
- Order execution is the only capability treated as sending instructions, because no transfer, borrowing or collateral capability kind exists.
- A brokerage connection created with no environment is ReadOnly and now shows order execution as blocked until its mode is changed. Only the connection API changes a mode; there is no control for it on the panel.
- Unsupported paging is refused when a run starts, not when the manifest is saved (item 7).
- Captures made earlier under unsupported paging now read as incomplete, including ones where the source truly had a single page. They need a fresh fetch after the manifest is corrected.
- There is no desktop view of the report (item 8).
