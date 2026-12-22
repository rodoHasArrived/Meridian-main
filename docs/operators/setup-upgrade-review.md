---
title: Setup Assistant upgrade coverage review
status: active
reviewed: 2026-12-21
audience: operators and maintainers
---

# Setup Assistant upgrade coverage review

Reviewed main at `bed0b60b5b44f138fcff7bc18553ab149c4925ef`. These findings describe
source behavior. For operator steps see [Setup Assistant](setup-assistant.md).

## Installation and workflow evidence

| Passes | Owners and limits observed |
| --- | --- |
| A, C, H | [ADR 019](../adr/019-production-support-matrix-and-deployment-posture.md) narrows the initial production envelope to Windows 11 x64. The [installer](browser-workstation-installer.md) and Lifecycle Supervisor manage the local host. Linux development, remote connections and a successful health response do not certify that envelope. `SetupAssistantService.DescribeEnvironment` uses configuration, data and persistence signals. An absent personal record cannot establish a fresh machine. |
| B, K, L | Browser `/setup` uses `FirstRunExperienceService` and `DemoTenantProvisioner`. A sample choice may populate desk stores. Only use it in a suitable environment. A completed setup can be reopened. Pre-submit browser choices are transient. WPF `SetupWizardStateService` has its own configuration lease and backend workflow. |
| D, J, P | `SetupDataRootService` previews and rechecks a relative path before a separately authorized save. `ConfigStore.GetDataRoot` resolves the saved destination. `StorageOptions.RootPath` describes the live storage binding. The former upgrade check only read the saved value. Progress stays under the effective root while the restart is pending. |
| E, N, O | `PersistenceConfigurationStatus.Evaluate` lists ten domains. The previous upgrade service inspected five and derived backup scope only from those rows. `UiServer` can require complete PostgreSQL persistence. `DatabaseMigrationReadinessReceipt` covers selected startup results. Neither startup nor a script comparison proves backfills, retained records or recovery. |
| F, G, M | Provider Connections owns credentials and explicit tests. `ProviderReadinessService` and `SetupAssistantPlanner` project provider evidence. A successful connection gives no feed entitlement, account authority or strategy promotion. `ConfigStore.GetChangeStatus` has separate activation evidence. |
| I, Q, R | `SetupAssistantPlanner` orders required prerequisites, suppresses dependent steps and preserves personal deferrals. `--setup-readiness` and `get_setup_readiness` have narrower evidence than the host. Settings supports disclosure and recheck. Only the explicit upgrade action runs this assessment. |
| S, T | Extend the existing planner and Settings entry point. Keep migration policy in domain runners, operational readiness in the host, and recovery verification in the [existing runbook](failover-and-recovery.md). Avoid a second configuration or evidence store. |

The planner's eight profiles are recommendations. Minimal and Custom start from local
configuration, data root and browser assets. Synthetic research adds a data source. This
does not waive `StorageFeatureRegistration.EnsureGovernancePersistenceProfile` or certify a
database-free production deployment. Market data adds collection and Security Master.
Research adds backtesting and paper preparation. Portfolio needs fund accounts for durable
records. Accounting and fund operations add ledger, fund structure and reporting. Execution
always retains separate live authority. Combining goals uses additional capabilities.
Inspecting history, opening Portfolio, reviewing a book or starting a simulation still needs
workflow-specific records, admission and permissions.

## Decisions and acceptance

A linear wizard would miss post-installation drift. A second checklist or capability center
would duplicate Settings. Contextual links alone cannot enumerate stores outside the selected
goal. The existing hybrid of persistent checklist, capability details and destination links
lets an operator assess the whole host without replaying onboarding.

Level 2 scope covers every profile. Use the existing authenticated or scoped local read
on `GET /api/workstation/setup-assistant/upgrade-readiness`. No new permissions, preference
writes, automatic probes, policy changes, migrations, or financial operations. Pass only
supported, observed checks. Treat unknown technical evidence as needing attention. Keep
unverified recovery separate. Show the active and saved paths, an actionable reason and a way
to retry. Discard stale assessments on storage changes and failed reads. Never persist a
verdict as progress. Retain the existing response shape and status vocabulary.

## Opportunity portfolio

Ranks reflect consequence and demonstrability. Implementation order was domain inspection,
host evaluation, then Settings presentation. Effort includes maintenance. Each last column
gives a positive test and a condition that rules out shipping the increment.

| Rank | User problem and smallest improvement | Owner and evidence to reuse | Effort | Accept / reject |
| --- | --- | --- | --- | --- |
| 1 | Operators can overlook five stores. Inspect all configured ledgers. | Storage runners and persistence inventory | M | Each appears in recovery scope / inspection executes DDL |
| 2 | Operators get a positive verdict on a timeout. Separate technical unknowns. | Upgrade assessor and lifecycle status | S | Denied role and stalled reads require action / credentials disclosed |
| 3 | Administrators can protect the wrong directory. Compare both paths. | StorageOptions, ConfigStore, DataRootReadiness | S | Pending switch survives reassessment / files moved |
| 4 | Returning users can see old results. Invalidate and recheck, offer issue filtering. | Settings and shared HTTP client | S | Keyboard retry with full response / fixture or partial evidence accepted |
| 5 | Researchers can mistake saved source for active. Surface reconnect evidence. | ConfigurationChangeTracker | M | Saved synthetic switch remains pending / no collector acknowledgement |
| 6 | Traders can mistake broker health for simulation mode. Verify actual routing posture. | BrokerageServiceRegistration and gateway gate | M | Real routing removes paper claim / setup changes routing |
| 7 | Data users lack per-feed rights evidence. Describe one scoped denial. | Provider readiness and vendor entitlement service | M | Authenticated denial stays restricted / rights inferred from login |
| – | Custom users cannot retract extras. Remove one personal selection. | UpdateProgressAsync | S | Profile overlap retained / host configuration changes |
| – | New users lose an unfinished goal. Save allowlisted draft IDs. | First-run state | M | Resume after restart / triggers sample provisioning |
| – | Research users lack coverage evidence. Preview a stored instrument range. | Strategy dataset admission | M | Insufficient window identified / synthetic results enter production |
| – | Remote desktop users cannot identify plan origin. Display issuing host. | WPF backend settings | M | Test switched host on Windows / cached authority survives switch |
| – | Administrators need recovery age. Validate one signed drill receipt. | Production recovery scripts | L | Reject stale or wrong scope / mere file presence counts |
| – | Operators need backfill progress. Show terminal receipts per store. | Domain startup and backfill stores | L | Interrupted run visible / migrations count as completion |
| – | Support needs comparable snapshots. Export status codes only. | Offline CLI | S | Redaction fixture passes / paths or account data included |
| – | Desktop operators need upgrade parity. Consume the existing endpoint. | WPF Settings and shared DTO | M | Explicit probe and keyboard retry / local settings substituted for host |
| – | Portfolio users lack account scope evidence. Show approved scope beside sync status. | Provider connection lifecycle | M | Revoked account loses access / broader scope requested automatically |

The first four ship together. Remaining work needs separate owner evidence or interaction
validation. No throughput, completion-rate or production recovery claims follow from these tests.
