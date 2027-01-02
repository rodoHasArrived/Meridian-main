---
title: Operator Documentation
status: active
owner: core-team
reviewed: 2026-12-23
audience: operators
---

# Operator Documentation

This is the canonical operator procedure lane for Meridian setup, provider workflows, launch/deployment, runbooks, troubleshooting, and support evidence.

## What Is Canonical Here

- **Canonical**: this page + active operator procedure files below.
- **Historical/source material**: pinned archived provider/operation documents and dated snapshots;
  follow their replacement links and verify historical claims against current source.
- **Generated**: route to `docs/generated/` and generated registry outputs.
- **Retired**: there is no in-tree `archive/` folder. Superseded paths keep a redirect stub or are
  removed with approval; earlier material is reachable through commit-pinned links and git history.

Use this page when the question is: *how do I run, operate, repair, deploy, or support Meridian?*

Lookup tables and contract shape belong in [Reference](../reference/README.md). Implementation behavior belongs in [Engineering](../engineering/README.md).

## Procedure Versus Evidence

A procedure tells an operator how to perform or investigate a bounded workflow. It is not, by itself,
proof that the workflow passed independent review or is certified for production:

- **Seeded/demo mode** proves the local navigation and synthetic casework only.
- **Synthetic provider or database tests** prove adapter, contract and failure behavior on fixtures.
- **Live connectivity** proves only the vendor/account environment observed by that run.
- **Posting or publication** is governed by the route, role, approval, period-lock and evidence
  requirements in [High-Consequence API Contracts](../reference/high-consequence-api-contracts.md).
- **Recovery exercises** are meaningful only with their recorded scope and run evidence; the
  [Failover and Recovery](failover-and-recovery.md) page distinguishes rehearsed steps from open gaps.

Before a production action, complete [Operator Preflight](preflight-checklist.md), verify the
installation matches [ADR-019](../adr/019-production-support-matrix-and-deployment-posture.md),
and check the same release commit against [Implementation and Readiness](../product/implementation-todo-list.md).

## Canonical Operator Scope

- local launch and workstation operation
- provider credential and incident handling
- deployment and packaging
- reconciliation, failover, and recovery
- preflight and support evidence readiness
- provider operations and capability evidence routing

## Operator Start Paths

| Need | Start here | Notes |
| --- | --- | --- |
| First local setup | [Start](../start/README.md) | fastest contributor/operator orientation |
| What works on this installation, and what to configure next | [Setup Assistant](setup-assistant.md) | goal-based capability readiness, ordered setup steps, deferrals, and drift after upgrades |
| Product operating scope | [Meridian Design Document](../product/meridian-design-document.md) | stakeholder design context for operator posture |
| Database maintenance windows | [Plan the lock window](data-layer-windows.md) | identify conflicting locks, budget downtime and rehearse recovery |
| Daily operator controls | [Operator Preflight](preflight-checklist.md) | startup, authenticated checks, expected results, and failure recovery |
| Adapter implementation readiness | [Generated Adapter Readiness Matrix](../source/generated/adapter-readiness-matrix.md) | credentials, SDK dependencies, capability claims, risks, degradation behavior, evidence, and next actions; source readiness does not confer operator certification |
| Xero and NetSuite GL evidence | [External GL Providers](./external-gl-providers.md) | credential setup, import boundaries, and controlled export certification |
| Fund fees and expenses | [Fund Fees and Expenses](./fund-fees.md) | scheduling management fees, performance fees and expenses, changing terms and following each run to its journal |
| Posted prices whose source later changed | [Prices Changed After Posting](./price-changes.md) | finding changed prices, correcting or accepting them, and the research that used them |
| Fixed assets | [Fixed Assets and Depreciation](./fixed-assets.md) | registering assets, scheduling month-end depreciation and following each run to its journal |
| Journal file import | [Journal File Import](./journal-file-import.md) | importing GL journal files and Meridian `general-ledger.v1` exports as governed workbench drafts |
| Close and GL integrity engines | [Close and GL Integrity Engines](./close-and-gl-integrity-engines.md) | journal-level GL variance explanation, flux review, incremental GL change detection, statement classification rules, and accrual reversal and true-up |
| Whether an investor subscription or redemption has posted | [Capital posting workpaper](capital-posting-workpaper.md) | pending activity, posted investor equity and unresolved evidence by currency |
| Who owns a share class, at what price, and what each investor earned | [Investor unit register](investor-unit-register.md) | approved dealings, distributions, corrections, retained statements and the ledger comparison |
| How late journals changed a past NAV | [NAV as Known on an Earlier Date](nav-as-known-on.md) | figures recorded then and now, the later journals, and why this is not the reported NAV |
| Why a posted balance changed | [Posted Balance Explanations](posted-balance-explanations.md) | exact current/prior drivers, unresolved amounts, journal proof and scoped export |
| Compare hypothetical cash and funding decisions offline | [Economic scenarios](economic-scenarios.md) | synthetic study, JSON inputs, model limits and decision evidence |
| Connect a broker or bank account and sync positions and cash | [Brokerage and Bank Account Sync](brokerage-account-sync.md) | connection, fund-account link, sync health and the 30-minute staleness rule, ledger comparison, and what a snapshot does not authorize |
| Follow an order to its fill, audit trail and ledger entry | [Execution Evidence Review](execution-evidence-review.md) | risk outcomes, paper-fill limits, audit search, fill-posting status, kill switch and cancel-all incidents |
| Find a cash, margin or collateral figure and what it rests on | [Cash and Collateral](cash-and-collateral.md) | reported balances, broker snapshots, projections and ledger checks; margin control and collateral exposure; desktop locations |
| See what current holdings would lose on bad days, or how a trade changes that | [Losses on past market days](holdings-loss-study.md) | loss figures, contributions, worst days, provider comparison, holdings left out |
| See what a past market period would do to current holdings, options included, or which stretch would have cost them most | [Replay a past period](holdings-period-replay.md) | path, lowest point, costliest stretches, keep a replay and see what changed since, stand-ins for missing history, holdings left out; browser only |
| See how close the book is to each risk limit | [Room left before each risk limit](risk-limit-board.md) | used, limit and room left per rule and symbol, nearest first; what is not measured; browser only |
| See what current holdings, options included, would lose if the market moved, or how a hedge changes that | [What if the market moves](holdings-scenario.md) | change by cause and holding, price and volatility grid, the move that reaches a chosen loss, holdings left out; keep a result and see what changed since |
| Compare several trades or hedges under the same conditions, with the cash each takes | [Trades side by side](holdings-choices.md) | outcome per condition, against doing nothing, cash after, trades that cannot be priced; browser only |
| Turn target weights into whole quantities that cash can pay for | [Whole quantities for target weights](whole-unit-allocation.md) | proposed trades, cash left, costs, limits, simpler methods compared |
| Approve or reject a bank payment | [Bank Payment Approvals](payment-approvals.md) | pending payments on Today, who may see and decide them, and payments with no recorded company |
| See which breaks and corrections changed since you last opened Today | [What Changed in Your Books](books-brief.md) | what each part lists, what it leaves out, and the trial after which it is kept or removed; browser only |
| Keep a recurring review of inbox items without rebuilding the filter | [Saved Operator Worklists](operator-worklists.md) | personal, revisioned filters over the permission-filtered operator inbox; preview, conflicts and compatibility notices |
| Arrange linked panels for research or review, and reopen them later | [Panel Workspaces](panel-workspaces.md) | **Strategy → Panel workspaces** in browser and desktop; read-only panels, five templates, as-of dates, and a check before opening another account |
| Keep a question, the pages used to answer it, and notes, and return to it later | [Investigations](investigations.md) | **Ctrl+K → Open investigations** in the browser, **Settings → Investigations** on the desktop; personal, never a record; flags pages whose record changed since added |
| Run a backtest that can be reproduced on the same data | [Backtests on a Frozen Dataset](research-working-sets.md) | seal, verify and retire in **Data › Storage**; choose the **Data basis** in the Strategy Builder backtest (browser); API steps included |
| Keep unsaved strategy work through a reload, a host outage or a change of device | [Strategy Drafts and Host Outages](strategy-drafts-offline.md) | drafts, offline editing, what is hidden during an outage, changed revisions, conflict copies |
| Export and verify trades and quotes | [Exact Parquet exports](research-working-sets.md#exact-parquet-market-data-exports) | Event selection, decimal limits, Python loading and diagnostics |
| A setting seems to have no effect | [Where a setting is read from](../reference/environment-variables.md#where-a-setting-is-read-from) | environment, config file and host section paths; [settings the shipped host ignores](../reference/appsettings-schema.md#settings-the-shipped-host-ignores) |
| Two data providers report different values | [Find out why two data providers disagree](../start/common-workflows.md#11-find-out-why-two-data-providers-disagree) | outcomes, exact inputs and event times, what agreement does not prove, in-memory retention |
| Keep, preview or audit market-data deletion | [Market-Data Retention](market-data-retention.md) | what can delete data (including the 365-day fallback), preservation holds, disposition preview, dry run, receipts and interrupted runs |
| Startup, restart, and shutdown control | [Lifecycle Control Plane](../reference/lifecycle-control-plane.md) | states, supervisor commands, database ownership, and receipts |
| Failed, blocked, or warning operation | [Verified Outcome Recovery](./verified-outcome-recovery.md) | terminal receipt triage, evidence verification, safe retry, and escalation |
| A run disagrees with Accounting | [Investigate a strategy run](strategy-run-evidence.md) | check run identity, first loss, retained fills, projected cash, journal source and date |
| Historical journal legs missing their currency | [Ledger Currency Backfill](./ledger-currency-backfill.md) | why legs are currency-blind, what the repair may assert, and the survey/affirm workflow |
| Retained data blocks tenant enforcement | [Fund Structure Tenant Backfill](fund-structure-tenant-backfill.md) | inventory, attribution, quarantine, and strict-startup checks |
| Open a tenant reader pool | [Verify the reader login](tenant-reader-cutover.md) | authenticated journal and reporting identities, least privilege, visibility and rotation |
| Classify statement activity and prepare journals | [Statement accounting](./statement-accounting.md) | source coverage, reviewed treatments, rule promotion, interrupted preparation and period close |
| Start an account's books | [Opening balances](./account-opening.md) | closing statement, lot file, differences, posting |
| Let one person prepare and approve a book | [Approval by one person](./one-person-approval.md) | setting for each book, self-attested labels, reopening a month |
| Post purchases and sales from statements | [Purchases and sales](./statement-trades.md) | lots sold, sale method, matched orders, trades that need attention |
| See what a month still needs before it can be locked | [What a month still needs](./monthly-close.md) | expected statements, open items, books against the statement, closing to posting |
| Review gains, income and lots for a tax year | [Tax record](./tax-record.md) | open items, ledger check, limits |
| Scheduled bank and custody files, REST deliveries | [Review the statement inbox](./reconciliation-operations.md#review-a-scheduled-file-or-a-rest-delivery) | configure pickup, verify a complete delivery and recover an interrupted review |
| Statement intake through reconciliation report | [Statement Reconciliation Report Operations](./statement-reconciliation-report-operations.md) | exact accounting scope, Operations Continuity and canonical-queue handoff, JSON/CSV verification, and recovery; the [bank statement lifecycle](./statement-reconciliation-report-operations.md#bank-statement-lifecycle-at-a-glance) covers preview, publication, retry, ledger comparison and preview-only fee and interest journals |
| Coupon, interest and principal collections | [Book Receipt Queue](book-receipt-queue.md) | accepted holding-sized expectations, provider cash, posted allocations, daily observations and reversal casework |
| Shadow-mode parallel run and cutover | [Shadow-Mode Onboarding](./shadow-mode-onboarding.md) | shadow-book designation, incumbent opening balances (camt.053/BAI2, administrator pack, GL trial balance), per-period explanations, parallel-run certificate, and the audited promotion decision |
| Intercompany and entity controls | [Intercompany and Entity Controls](intercompany-entity-controls.md) | agreement evidence, new/legacy book controls, counterpart review, lifecycle and versioned consolidation |
| Durable account oversight | [Bounded Account Oversight](account-oversight.md) | cash-balance continuity, immutable reviewed price sets and source-backed cash forecasts |
| Financial charts and source entry | [Financial Visualization Workflows](financial-visualizations.md) | ten investigation views, private-capital observations, election deadlines and dated broker option assessments |
| Bond holdings, income, collections and risk | [Bond Workflows](bond-workflows.md) | scoped imports, signed/floating/indexed models, reviewed cash, performance and explicit book-policy adoption |
| Governed reporting, schedules, and delivery | [Governed Reporting Operations](./governed-reporting-operations.md) | reporting preflight, hard-close evidence, recovery, and secure relay operation |
| Deployment and packaging | [Deployment and Packaging](./deployment-packaging.md) | canonical packaging/checksum/sign-off posture |
| Security Master cross-instance edit rollout | [Governed Edit Rollout](security-master-governed-edit-rollout.md) | independent schema/Storage review, old-writer drain, migration and operator-acceptance receipts |
| Security Master schedule-terms contract rollout | [Terms Contract Rollout](security-master-terms-contract-rollout.md) | node inventory from the startup capability line, stored-data gates, calendar parity, edit routing and rollback floors |
| Security Master partial imports and deferred conflict checks | [Import recovery](security-master-import-recovery.md) | verify unconfirmed writes, preserve source rows and retry conflict checks |
| Security Master rate-unit repair and impact evidence | [Repairs and Evidence](security-master-repairs-and-evidence.md) | bounded live discovery, frozen evidence cohorts, independent per-item review, explicit publication and retained impact receipts |
| Move CustomAsset records onto a first-class class | [CustomAsset Promotion](security-master-custom-asset-promotion.md) | read-only promotion report per reclassifying profile, one envelope amendment per record that repairs and promotes, and the no-patch guard |
| Business-day calendars for declared schedules | [Business-Day Calendar Files](business-day-calendar-files.md) | file format, version bumps, hash verification from the startup lines, refusal warnings and calendar governance |
| A firing alert | [Operator Runbook](./operator-runbook.md) | per-alert response, diagnostics bundle, incident procedure and ownership |
| Inspect a connected pipeline or backfill trace | [Distributed Tracing](./distributed-tracing.md) | opt-in exporters, collector configuration, sampling, and shutdown delivery |
| Objectives, thresholds, RTO/RPO | [Service Level Objectives](./service-level-objectives.md) | SLIs, targets, error budgets, and recovery objectives |
| Troubleshooting and support evidence | [Operator Preflight Checklist](./preflight-checklist.md) | readiness gate and rollback posture |

## Active Operator Procedure Files

| Task family | Procedures and references |
| --- | --- |
| Install, start, and package | [Browser installer](browser-workstation-installer.md), [preflight](preflight-checklist.md), [deployment/packaging](deployment-packaging.md), [lifecycle reference](../reference/lifecycle-control-plane.md) |
| Study portfolio risk | [Worst days](holdings-loss-study.md), [past periods](holdings-period-replay.md), [chosen moves](holdings-scenario.md), [trades side by side](holdings-choices.md), [risk limit room](risk-limit-board.md), [whole quantities](whole-unit-allocation.md) |
| Trade and sync accounts | [Verify one bank or broker read](verify-financial-connections.md), [Brokerage and bank account sync](brokerage-account-sync.md), [execution evidence review](execution-evidence-review.md), [cash and collateral](cash-and-collateral.md) |
| Configure providers | [Credentials](provider-credentials.md), [Alpaca](provider-onboarding-alpaca.md), [Interactive Brokers](provider-onboarding-interactive-brokers.md), [Plaid](plaid-provider-operations.md), [Reference rates (New York Fed, ECB)](reference-rate-sources.md), [Xero/NetSuite GL](external-gl-providers.md) |
| Reconcile and report | [Reconciliation triage](reconciliation-operations.md), [statement-to-report](statement-reconciliation-report-operations.md), [governed reporting](governed-reporting-operations.md), [shadow-mode onboarding](shadow-mode-onboarding.md) |
| Diagnose, repair, and recover | [Alert runbook](operator-runbook.md), [verified outcomes](verified-outcome-recovery.md), [backfill](provider-backfill-operations.md), [backup/recovery](failover-and-recovery.md), [distributed tracing](distributed-tracing.md), [SLO reference](service-level-objectives.md) |
| Controlled data maintenance | [Persistence cutover](fund-ops-persistence-cutover.md), [tenant attribution](fund-structure-tenant-backfill.md), [ledger currency backfill](ledger-currency-backfill.md), [Security Master identifier migration](security-master-normalized-identifier-migration.md), [Security Master governed edit rollout](security-master-governed-edit-rollout.md), [Security Master terms contract rollout](security-master-terms-contract-rollout.md), [Security Master CustomAsset promotion](security-master-custom-asset-promotion.md), [business-day calendar files](business-day-calendar-files.md) |

An active procedure is maintained guidance, not evidence that its workflow or release is certified.
Use the document's stated prerequisites and retained acceptance artifacts; an index/navigation
update does not revalidate every historical provider or deployment claim.

## High-Traffic Legacy Path Migration Status

The table below records legacy/high-traffic routes and their replacement owner. A route to this
index identifies an owning lane, not a claim that every historical detail was migrated or remains
supported. Historical links pinned to a Git commit remain evidence for that commit only.

| Legacy path | Canonical replacement | Status | Notes |
| --- | --- | --- | --- |
| `docs/operations/README.md` | [README.md](./README.md) | Canonical | legacy routing hub; folder retired 2026-12-14 |
| `docs/operations/broker-order-routing-phased-runbook.md` | [README.md](./README.md) | Canonical | legacy route mapped here; no in-repository archive is retained |
| `docs/operations/canonical-buyer-workflow.md` | [README.md](./README.md) | Canonical | legacy route mapped here; no in-repository archive is retained |
| `docs/operations/operator-runbook.md` | [operator-runbook.md](./operator-runbook.md) | Canonical | active per-alert runbook; every `runbook_url` resolves here; redirect stub removed 2026-12-14 |
| `docs/operations/provider-credential-management.md` | [provider-credentials.md](./provider-credentials.md) | Canonical | legacy route mapped to current procedure; historical content is in git history |
| `docs/operations/preflight-checklist.md` | [preflight-checklist.md](./preflight-checklist.md) | Canonical | legacy route mapped to the current procedure |
| `docs/operations/reconciliation-operations.md` | [reconciliation-operations.md](./reconciliation-operations.md) | Canonical | legacy route mapped to current procedure; historical content is in git history |
| `docs/operations/reconciliation-runbook.md` | [reconciliation-operations.md](./reconciliation-operations.md) | Canonical | legacy reconciliation runbook merged into canonical lane |
| `docs/operations/reconciliation-policy-operations.md` | [reconciliation-operations.md](./reconciliation-operations.md) | Canonical | legacy policy content merged |
| `docs/operations/reconciliation-resilience-runbook.md` | [reconciliation-operations.md](./reconciliation-operations.md) | Canonical | resilience posture indexed from canonical lane |
| `docs/operations/msix-packaging.md` | [deployment-packaging.md](./deployment-packaging.md) | Canonical | migration mapping retained |
| `docs/operations/deployment.md` | [deployment-packaging.md](./deployment-packaging.md) | Canonical | maintenance/deployment legacy migration |
| `docs/operations/environment-and-deployment-standard.md` | [deployment-packaging.md](./deployment-packaging.md) | Canonical | deployment standards moved to canonical lane |
| `docs/operations/web-workstation-installer.md` | [browser-workstation-installer.md](./browser-workstation-installer.md) | Canonical | migration mapping retained |
| `docs/operations/failover-and-recovery-runbook.md` | [failover-and-recovery.md](./failover-and-recovery.md) | Canonical | active recovery policy |
| `docs/operations/high-availability.md` | [failover-and-recovery.md](./failover-and-recovery.md) | Canonical | high-availability posture remains in failover lane |
| `docs/operations/service-level-objectives.md` | [service-level-objectives.md](./service-level-objectives.md) | Canonical | active SLIs/SLOs, error budgets, and RTO/RPO |
| `docs/operations/slo-review-template.md` | [README.md](./README.md) | Canonical | template retained as source-material pattern |
| `docs/operations/cleanup-and-maintenance.md` | [../development/cleanup-and-maintenance.md](../development/cleanup-and-maintenance.md) | Canonical | developer workspace hygiene; moved 2026-12-14 |
| `docs/operations/disk-space-hygiene.md` | [README.md](./README.md) | Canonical | cleanup/ops hygiene migration |
| `docs/operations/error-budget-policy-runbook.md` | [README.md](./README.md) | Canonical | ops reliability posture migration |
| `docs/operations/ibkr-promotion-checklist.md` | [provider-onboarding-interactive-brokers.md](./provider-onboarding-interactive-brokers.md) | Canonical | provider promotion migration |
| `docs/operations/provider-degradation-calibration.md` | [provider-onboarding-interactive-brokers.md](./provider-onboarding-interactive-brokers.md) | Canonical | provider reliability calibration indexed to onboarding policy |
| `docs/operations/provider-degradation-policy.md` | [provider-onboarding-interactive-brokers.md](./provider-onboarding-interactive-brokers.md) | Canonical | provider reliability policy indexed to onboarding posture |
| `docs/operations/fund-ops-persistence-cutover-runbook.md` | [fund-ops-persistence-cutover.md](./fund-ops-persistence-cutover.md) | Canonical | high-risk persistence control migration completed |
| `docs/operations/live-execution-controls.md` | [../engineering/live-trading-engine.md](../engineering/live-trading-engine.md#safety-posture-paper-first) | Canonical | live-execution enablement; manual-override routes are in [provider-capability-matrix.md](../reference/provider-capability-matrix.md#live-execution-manual-override-routes); stub removed 2026-12-14 |
| `docs/operations/governance-operator-workflow.md` | [README.md](./README.md) | Canonical | governance/operator workflow mapped to canonical index |
| `docs/operations/portable-data-packager.md` | [README.md](./README.md) | Canonical | portability and packaging evidence remains source-only |
| `docs/operations/performance-tuning.md` | [README.md](./README.md) | Canonical | operations performance tuning preserved as historical context |
| `docs/operations/tradier-provider-endpoint-catalog.md` | [provider-onboarding-interactive-brokers.md](./provider-onboarding-interactive-brokers.md) | Canonical | catalog content mapped as source for provider onboarding references |
| `docs/operations/workstation-governance-approval-runbook.md` | [fund-ops-persistence-cutover.md](./fund-ops-persistence-cutover.md) | Canonical | accounting-control approval gates mapped to operator cutover lane |
| `docs/operations/orphaned-doc-triage-index.md` | [README.md](./README.md) | Canonical | migration inventory remains here |
| [`archive/docs/providers/alpaca-setup.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/alpaca-setup.md) | [provider-onboarding-alpaca.md](./provider-onboarding-alpaca.md) | Canonical | provider onboarding canonicalized |
| [`archive/docs/providers/interactive-brokers-setup.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/interactive-brokers-setup.md) | [provider-onboarding-interactive-brokers.md](./provider-onboarding-interactive-brokers.md) | Canonical | provider onboarding canonicalized |
| [`archive/docs/providers/backfill-guide.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/backfill-guide.md) | [provider-backfill-operations.md](./provider-backfill-operations.md) | Canonical | backfill operations canonicalized |
| [`archive/docs/providers/README.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/README.md) | [provider-credentials.md](./provider-credentials.md) | Canonical | provider onboarding/program overview canonicalized |
| [`archive/docs/providers/provider-comparison.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/provider-comparison.md) | [provider-capability-matrix.md](../reference/provider-capability-matrix.md) | Canonical | provider comparison merged into capability matrix |
| [`archive/docs/providers/provider-confidence-baseline.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/provider-confidence-baseline.md) | [provider-validation-matrix.md](../reference/provider-validation-matrix.md) | Canonical | provider confidence thresholds moved to validation matrix |
| [`archive/docs/providers/security-master-guide.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/security-master-guide.md) | [provider-capability-matrix.md](../reference/provider-capability-matrix.md) | Canonical | security/provider controls routing moved to capability matrix |
| [`archive/docs/providers/stocksharp-connectors.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/stocksharp-connectors.md) | [provider-integration-status.md](../reference/provider-integration-status.md) | Canonical | connector inventory moved to provider integration status |
| [`archive/docs/providers/data-sources.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/data-sources.md) | [provider-capability-matrix.md](../reference/provider-capability-matrix.md) | Canonical | data source mapping merged into capability matrix |
| [`archive/docs/providers/tradestation-endpoint-inventory.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/tradestation-endpoint-inventory.md) | [provider-capability-matrix.md](../reference/provider-capability-matrix.md) | Canonical | tradestation endpoint data migrated to capability matrix |
| [`archive/docs/providers/broker-adapter-template-guide.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/broker-adapter-template-guide.md) | [provider-integration-status.md](../reference/provider-integration-status.md) | Canonical | broker adapter template guidance moved to provider integration status |
| [`archive/docs/providers/interactive-brokers-free-equity-reference.md`](https://github.com/rodoHasArrived/Meridian-main/blob/8a420730765d99de02c2ac4e9ba6cea062987f9b/archive/docs/providers/interactive-brokers-free-equity-reference.md) | [provider-onboarding-interactive-brokers.md](./provider-onboarding-interactive-brokers.md) | Canonical | IBKR free-equity notes merged into IBKR onboarding page |

For quick operator evidence lookups, map claims to:

- [Generated Adapter Readiness Matrix](../source/generated/adapter-readiness-matrix.md) (source readiness from the [canonical adapter registry](../source/data/adapter-readiness.yml); operator sign-off still requires the validation gates below)
- [provider-integration-status.md](../reference/provider-integration-status.md) (operational posture and phase)
- [provider-validation-matrix.md](../reference/provider-validation-matrix.md) (gates and evidence criteria)
- [provider-validation-evidence-schema.md](../reference/provider-validation-evidence-schema.md) (artifact shape)

## Operator Claim Status Model

Use this simple status model for operator-facing claims:

- **Complete**: proof artifact linked + route validated + runbook path exists.
- **In Progress**: proof path exists, evidence capture underway.
- **Blocked**: policy or operational dependency is unmet and linked to mitigation path.

## Canonical Operator Procedures

Use the [task-family directory](#active-operator-procedure-files) to choose the procedure. Reference
pages define contracts; runbooks describe actions, expected results, recovery, and evidence.

### Command entry points

- [Operator Preflight Checklist](preflight-checklist.md) for persistence prerequisites, host launch,
  authenticated checks, expected results, and failure handling.
- [Start](../start/README.md) for first-run browser and desktop setup.
- [UI Fixture Mode Guide](../development/ui-fixture-mode-guide.md) for isolated desktop development.

### Writing a procedure

Use the [Operator Runbook Template](runbook-template.md). State the supported platform and shell,
working directory, prerequisites, complete commands, expected results, failure recovery, and evidence
handoff. Keep option definitions in Reference and link them instead of duplicating their defaults.

## Operator Rules

- Use provider lookup/capability claims only via [Reference](../reference/README.md#canonical-lookup-areas).
- Keep setup/procedure docs in this folder and `docs/start/`; remove superseded one-off paths after
  replacement links exist, or retain them with a status note and replacement link.
- Do not claim operational readiness until evidence artifacts from support packets, status proofs, and runbook-linked checks are attached.
- Preserve evidence-first rollback and handoff language for all incident and deployment updates.
- Do not hand-edit generated operator-facing docs. If generation is required, update source inputs and regenerate outputs.

## Evidence Attachments and Proof Surfaces

- [provider-integration-status.md](../reference/provider-integration-status.md)
- [provider-validation-evidence-schema.md](../reference/provider-validation-evidence-schema.md)
- [provider-validation-matrix.md](../reference/provider-validation-matrix.md)
- [ROADMAP data and generated views](../roadmap/README.md)
- [Generated documentation policy](../generated/README.md)
- [Documentation ownership contract](../documentation-ownership.md)

## Ownership Alignment

- Operator behavior and runbook claims stay here.
- Provider lookup tables and validation contracts stay in `docs/reference/`.
- Source-of-truth for implementation remains in the owning `src/**` module READMEs and `docs/source/data/source-modules.yml`.
- Runbook posture that changes delivery state must align to roadmap rows in `docs/roadmap/data/*.yml` and generated roadmap outputs.

## Legacy Route and History Rules

- Keep useful superseded content in place with a status note and replacement link, or remove it
  when the migration is complete; git history retains removed material. Use a commit-pinned permalink
  when historical context is needed. Do not recreate an `archive/` folder
  ([retired material policy](../README.md#retired-material-policy)).
- Keep compatibility stubs while active consumers or inbound links require them; remove a stub
  only after those consumers and links move to the canonical replacement.
