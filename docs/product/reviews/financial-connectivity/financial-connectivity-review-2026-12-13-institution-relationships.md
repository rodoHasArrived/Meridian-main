# External financial connectivity review: one institution, several connections

**Status:** Strategic review and implementation record
**Owner:** core-team
**Reviewed:** 2026-12-13
**Baseline:** `f593a2ec` on `origin/main`. Findings describe that revision and come from source inspection and synthetic tests. No institution, live account, entitlement or vendor service was contacted, and nothing here is live certification.

This review continues the [7 December review](financial-connectivity-review-2026-12-07.md), which left two items in "Later": group connections by institution (its item 14) and make the `SameInstitutionOnly` safety mode filter by institution (item 26). Both are implemented in the accompanying pull request, together with the operator view and the command needed to use them.

Evidence labels: **verified** means read in source at this baseline during this review; **carried** means taken from an earlier review and spot-checked only; **hypothesis** means a product idea with no defect behind it.

## What the source showed

| Concept | Where it lives | State at the baseline |
|---|---|---|
| Institution | `ProviderConnectionConfig.InstitutionId` | **verified:** a free-text field that nothing read. Routing, the capability report and both clients ignored it. The browser's connection form could not set it. |
| `SameInstitutionOnly` | `ProviderSafetyMode`; default policy for `ReconciliationFeed` | **verified:** `ProviderRoutingService.ResolveFallbacks` returned no backups for any mode but `HealthAwareFailover`, and a code comment said the mode "does not yet filter fallbacks by institution". It was `NoAutomaticFailover` under another name. A test asserted the two were interchangeable. |
| Several connections, one account | Interactive Brokers gateway and Flex statements; Alpaca trading and statements; a paper and a live login | **verified:** each is an unrelated connection record. Nothing says two of them reach one account, so nothing stops an operator counting it twice, and nothing lets one stand in for the other. |
| Consumer of the route | `ProviderLedgerReconciliationService.AddProviderCapabilityCheckAsync` | **verified:** it routes `ReconciliationFeed` for the fund account with production readiness required and raises a coverage break when the route fails. With no usable backup, an unreachable gateway is a break even when the same account's statement connection is healthy. |
| Capability report | `ProviderConnectionCapabilityService` (7 December) | **verified:** per connection only. It cannot answer "what can I do at this institution, and through which connection". |
| Account capabilities by adapter | `ProviderFamilyCatalogService` | **carried, spot-checked:** adapters still register market-data capabilities only; account capabilities are still assumed from the connection type. |
| Plaid investments | `PlaidWorkstationService` | **carried, spot-checked:** holdings are fetched and counted, not retained. |

The gap is not that Meridian lacks an institution model. It has the field, the safety mode and the default policy. None of them did anything.

## Scenarios used

| Scenario | Expected | Evidence |
|---|---|---|
| Gateway unreachable; statement connection reaches the same account at the same institution | Reconciliation feed routes to the statement connection | `ProviderInstitutionRelationshipTests.Route_UnhealthyPrimary_FailsOverToTheSameAccountAtTheSameInstitution` |
| Backup is the same institution, a different account | Refused; the route names the reason | `Route_UnhealthyPrimary_RefusesEveryBackupThatIsNotTheSameRelationship` |
| Backup is the paper login for the same account number | Refused: paper never stands in for live | same, and `SameInstitution_PaperNeverStandsInForLive_EvenWithMatchingLabels` |
| Two connections share a family, an account number and an environment but state no institution | No backup; nothing is inferred | `Route_PrimaryWithNoStatedInstitution_HasNoBackupHoweverAlikeTheConnectionsLook` |
| Primary is reachable but not production ready | The backup does not take over | `Route_HealthyPrimaryRefusedForReadiness_DoesNotFallThroughToItsBackup` |
| Balances under a no-failover policy, binding overrides to `SameInstitutionOnly` | Override ignored; no backup | `Route_NoFailoverPolicyWithASameInstitutionOverride_StillActivatesNoBackup` |
| Gateway and statements both reach U-100; a third connection reaches U-200 | Two accounts shown, not three | `Relationships_GroupConnectionsByStatedInstitutionAndCountAnAccountOnce` |
| The same account number in paper and in live | Two account rows | `Relationships_PaperAndLiveAtOneInstitution_AreSeparateAccountsAndNamedAsSuch` |
| A binding lists a backup that belongs to another tenant | Not used, and not named in the view | `Relationships_BackupDecisions_AreTheRoutersOwn`, `RoutingDiscovery_ExcludesForeignAndUnassignedConnections` |
| Operator states the institution on an unlabelled connection | Only the label changes; the backup then qualifies | `SetInstitution_ChangesOnlyTheLabel_AndTheBackupBecomesEligible` |
| Operator without configuration administration tries to change the label | Forbidden; nothing changes | `SetInstitution_WithoutConfigurationAdministration_IsForbiddenAndChangesNothing` |
| Market data fails over to another vendor | Unchanged | `Route_HealthAwareFailover_IsUnchangedAndCrossesInstitutions` |

## Extension cost for four integrations

| Integration | Unavoidable | Reusable today | What this change alters |
|---|---|---|---|
| Market-data-only API | Request and response mapping, rate limits, symbols | Attribute discovery, registry, family catalog, backfill routing | Nothing. Health-aware failover is untouched. |
| Multi-capability brokerage | Gateway, account sync, activity and entitlement mapping | Execution SDK, statement connectors, capability report | A second transport to the same account (gateway plus statement file) is now a configuration matter: state the institution on both and list the backup. No adapter code. |
| Read-only bank | Statement or feed mapping | Statement intake, bank lines, cash reconciliation, Plaid path | A bank with an API connection and a file connection to one account can back each other up for the reconciliation feed. The accounts table shows them as one account. |
| File-delivered custody or financing source | Field mapping, identifiers | Manifest runtime, statement profiles | It appears beside the institution's other connections once labelled. Financing observations themselves are still untyped (see Later). |

## Opportunities considered

| # | Opportunity | Beneficiary · owner | Evidence | Smallest useful step · main cost |
|---|---|---|---|---|
| 1 | One rule for "the same institution", never inferred | Security, operator · provider routing | verified | Compare the stated label, ignoring case and spacing only. **Implemented.** |
| 2 | `SameInstitutionOnly` uses a backup only for the same account, environment and owner | Accountant, operations · provider routing | verified | Filter listed backups by the rule; name each refusal. **Implemented.** |
| 3 | A backup stands in for an outage, not for a failed control | Security · provider routing | verified in design | Hold the backup in reserve while its primary is healthy, in direct and scored selection. **Implemented.** |
| 4 | Order the safety modes so the new behaviour cannot relax an account policy | Security · ProviderSdk | verified: a test held the two modes equal | Rank `SameInstitutionOnly` below `NoAutomaticFailover`. **Implemented.** |
| 5 | Institution view: connections, accounts counted once, capability by connection, backup decisions | Operator, treasury, new user · provider routing | verified | Read service, endpoint, browser panel. **Implemented.** |
| 6 | State the institution on an existing connection without re-entering it | Operator · provider routing | verified: only a full upsert could, and that resets type and mode when fields are omitted | A command that changes the label only. **Implemented.** |
| 7 | Desktop view of the institution relationships | Desktop operator · WPF | verified: endpoint is shared | Read-only view; needs a Windows run. |
| 8 | Cash and margin by institution (counterparty concentration) | Treasury, risk · shared read model | hypothesis | Join the accounts table to fund-account balance evidence per currency. Needs the link between fund accounts and connections to be authoritative first. |
| 9 | Suggest an institution when a new connection matches an existing label approximately | New user · setup | hypothesis | Show near matches for the operator to accept. Never apply one. |
| 10 | Institution from a registry (LEI) instead of free text | Risk, reporting · reference data | hypothesis | Optional LEI beside the label. Adds a reference-data dependency. |
| 11 | Several external accounts under one connection | Operator · provider routing | carried | Model change; Plaid already has item and account. |
| 12 | Adapters declare account capabilities; retire the type assumption | Developer, security · ProviderSdk | carried, spot-checked | Declaration seam; compatibility-sensitive. |
| 13 | Persist one Plaid holdings snapshot per consented account | Portfolio manager · PortfolioRecords | carried, spot-checked | Retention and consent scope first. |
| 14 | Typed liability and secured-financing observations | Treasury, risk · financial domains | carried | One principal and one limit with explicit unknowns. |
| 15 | Compare borrowing cost across two defined facilities | Treasurer · financing | carried | Needs item 14. |
| 16 | Expected-statement calendar: silence from an account is visible | Close operator · reporting | carried | One required statement per account and period. |
| 17 | Bank-to-broker transfer pairing across institutions | Treasury · reconciliation | carried | The institution label now gives both legs a counterparty to match on. |
| 18 | Follow page-number, offset and next-URL paging on custom REST sources | Data engineer · provider integrations | carried | Manifest identity change; design first. |
| 19 | Scheduled manifest sync | Data engineer · provider integrations | carried | Hosted runner. |
| 20 | Capability change event when consent narrows | Security · connection lifecycle | carried | Retention and tenant scoping. |
| 21 | Same-institution rule for health-aware data failover as an option | Researcher · provider routing | hypothesis | A policy flag. Rejected for now: market data from a second vendor is the point of that mode. |
| 22 | Same-institution failover for order execution | Trader · execution | hypothesis | **Rejected.** Order submission does not consult the router, and an order whose outcome is unknown must never be re-sent through another path automatically. |
| 23 | Remove or implement the unimplemented optional `ProviderSdk` contracts | Maintainer · ProviderSdk | carried | Removal needs the open-branch check. |
| 24 | Reconcile broker financing charges to ledger expense | Accountant · reconciliation | carried | Fee taxonomy and chart mapping. |

## Ranking

| Rank | Horizon | Items | Why here |
|---|---|---|---|
| 1 | Now | 1, 2, 3, 4 | A safety mode that is the default for reconciliation feeds did nothing its name says. The fix is one rule and it only widens behaviour where the operator listed a backup and stated the institution on both ends. |
| 2 | Now | 5, 6 | Without the view and the label command the rule is unusable: the browser could not set the field, and nothing showed which backups qualify. |
| 3 | Next | 8, 17 | The institution label is the missing key for counterparty cash and for pairing transfers. Both need the fund-account link to be authoritative. |
| 4 | Next | 12, 11 | Declared account capabilities and several accounts per connection are the remaining model gaps from 7 December. |
| 5 | Next | 14, 15 | Financing observations, then cost comparison. |
| 6 | Later | 13, 16, 18, 19, 20, 24 | Each needs a policy or a retained field. |
| 7 | Experiment | 7, 9, 10 | Parity and product hypotheses. |
| – | Leave unchanged | 21, 22; health-aware failover; order admission; the capability report | Sound as they are, or unsafe to widen. |

## What was implemented

### The rule

`ProviderInstitutionIdentity` compares two connections. They are the same relationship when they are retained for the same tenant, state the same institution (case and spacing ignored, nothing else), name the same external account or both name none, are not one paper and one live, and carry the same credential environment (when neither states one, a paper connection matches only another paper connection). Account identifiers are compared exactly. A connection that states no institution is never the same institution as anything.

`ProviderFailoverEligibility` decides, for every backup a binding lists, whether the policy allows it. Health-aware failover is as before. `SameInstitutionOnly` applies the rule above. Every other mode allows none. The router and the institution view both call it.

### The router

`SameInstitutionOnly` now selects a qualifying backup when the primary is unreachable. Each refused backup appears in the route's skipped candidates with its reason. A backup under this mode is held in reserve: it is not selected while its primary is reachable, whether the route is chosen directly or by score. If no backup qualifies the unreachable primary is not routed, as before.

The modes are now ordered `HealthAwareFailover`, `SameInstitutionOnly`, `NoAutomaticFailover`, `ManualApprovalRequired`, `ResearchOnly`. A binding can therefore no longer override a no-failover policy on an account capability with `SameInstitutionOnly`.

### The institution view

`ProviderInstitutionRelationshipService` groups a tenant's connections by stated institution and serves them at `GET /api/provider-routing/institutions`, under the same permission and tenant scope as the capability report. For each institution it lists the connections; each account once, per environment, with the connections that reach it; each capability with the state of every connection that offers it; and each listed backup with the router's decision and reason. Connections that state no institution are returned as one group marked as not stated, with no account table and no claim that they belong together.

The browser shows it in Settings under the selected owned connection, as **Institution and related connections**.

### Stating the institution

`PUT /api/provider-routing/connections/{connectionId}/institution` changes the label on one owned connection and nothing else. It requires credential, provider and configuration administration, refuses a retired connection, and reports another tenant's connection as not found. The panel has a field for it. A new connection's label is retained without surrounding or repeated whitespace.

### Review

An agent review of the draft found ten points. Fixed with tests: a read-only connection and a paper connection with no stated credential environment were treated as one environment; the view showed a backup as usable when its primary was disabled or did not offer the capability, or when the policy required a production-ready connection the backup was not; an identifier duplicated among other tenants answered differently from an unknown one; a label could carry an invisible formatting character; the create path did not apply the label limits. Fixed in the panel: saving a label no longer reloads the credential editor beside it, a save that finishes after the operator selected another connection reports nothing there, the field shows the connection's own spelling, and the view stays on screen while it reloads. Recorded as limits below: the rest. That review is not human review.

## Limits

- **Tenant routes do not fail over on the default host.** `DefaultProviderConnectionHealthSource` reports a tenant's connection as healthy-unknown, because runtime metrics carry no ownership. A tenant route therefore never sees an unreachable primary, and no backup is selected. The rule applies to routes without a tenant and to a host that registers an ownership-aware health source. The view's "used when the primary is unreachable" describes the policy, not an observed failover.
- The view checks what configuration decides for every request. A particular request's scope, a template's allowed workspace and a request that itself demands production readiness are applied by the router per request.
- Two policies configured for one capability make the router fail every route for it; the view uses the first.
- A backup selected for a health-aware primary can be reported with another binding's safety mode when the same connection is also that binding's standby. The selection is one the operator listed.
- The route preview does not mark a standby as held in reserve; its reasons say it is a fallback candidate.
- The label command records no actor. A full connection update that omits the institution clears it, as it clears any omitted field.
- An institution is what the operator typed. Meridian does not verify that two connections labelled alike are one legal counterparty.
- The rule compares configuration. It does not confirm with the institution that two connections reach one account.
- Only capabilities whose policy is `SameInstitutionOnly` are affected: `ReconciliationFeed` by default. Balances, positions, cash transactions, statements and order execution keep `NoAutomaticFailover` unless an operator configures otherwise.
- A binding under `SameInstitutionOnly` that already listed backups starts using the qualifying ones. Before this change none was used.
- A connection that states a credential environment and one that does not are treated as different environments.
- The view reports no balance, exposure, entitlement or health. Counterparty cash by institution is opportunity 8.
- Order submission does not consult the router. Nothing here changes how an order is sent.
- There is no desktop view (item 7). The WPF route preview shows the fallback list it already showed.
- The label command changes one connection at a time.

## Expansion shortlist

Unchanged from the [10 December review](financial-connectivity-review-2026-12-10-plaid-balance-evidence.md). The institution label makes the second connection to an institution Meridian already reaches cheaper than a new institution: Interactive Brokers Flex beside the gateway, and an Alpaca statement connection beside trading, are the nearest examples. Each still needs an eligible account, the vendor's reporting access and its service terms.
