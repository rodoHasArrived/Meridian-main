---
title: Setup continuity and sample activation review
status: active
reviewed: 2026-12-13
audience: operators and maintainers
---

# Setup continuity and sample activation review

A user can choose a desk and sample data before every backing service is available. To decide where to go next, the user needs to know which sample workflows the host actually populated. The persistent [Setup Assistant](setup-assistant.md) already addresses installation prerequisites. This increment addresses the handoff from a personal onboarding choice to a usable financial example.

## Investigation and decision

Source baseline: `23a5c7cde3b3d4f1c4a7e3b79fd70e0a5e04f6c0`. The following are findings from source inspection. They do not certify a deployment.

| Passes | Evidence and implication |
| --- | --- |
| Environment, existing installs, storage (A/C/D) | `SetupAssistantService.DescribeEnvironment` inspects the host configuration path, configured data root, capacity and persistence domains. Their presence indicates an installation. It cannot establish that every retained artifact is intact. Moving DataRoot needs a separate migration plan. |
| First run, first result, expansion (B/L/M) | `FirstRunExperienceService` offers five starter kits and recommended routes. `DemoTenantProvisioner` seeds reconciliation and research examples through desk-read repositories. Its optional stores can be absent. `SetupAssistantPlanner.ProfileCatalog` supports later expansion without replaying onboarding. |
| Database, upgrade, recovery (E/N/O) | `PersistenceConfigurationStatus` reports configured domains. A separate `DatabaseMigrationReadinessReceipt` supplies schema outcomes. `SetupUpgradeReadinessService` evaluates upgrade prerequisites. Opening Settings does not authorize a migration, restore or backfill. |
| Connectivity, secrets, authority (F/G/H) | The host selects market-data and brokerage evidence from provider readiness using normalized provider identities. Provider Connections owns credential entry and explicit connection tests. Check configuration on the host serving the workstation. A successful transport check cannot establish feed entitlement or account authority. |
| Planning, change preview (I/J) | `SetupAssistantPlanner` orders shared prerequisites once and labels their owner. A selected profile recommends a plan. Applying configuration or governed policy remains the responsibility of the destination workflow. |
| Interruptions, drift (K/P) | Personal setup records hold profile, additions, deferrals and last verification times. Reopening the plan reads fresh evidence. First-run sample activation is separately retained. A previous choice or completed tour can outlive a missing or partial provisioning result. |
| Interaction, automation (Q/R) | Browser Settings exposes text statuses, a recheck action and first-use routes. `SetupAssistantEndpoints` shares the host read model. WPF setup has separate backend startup, storage and credential navigation. Native UI and assistive technology require their own interaction checks. |
| Sustainability, original discovery (S/T) | Extending the sample activation handoff reuses the provisioning report and existing per-user state. A single new wizard, profile language or configuration registry would duplicate the planner and fragment ownership. |

## Setup profiles and actual prerequisites

| User goal | What must be established |
| --- | --- |
| Minimal/offline or custom | Host configuration, local data root and workstation assets for the browser. Synthetic historical research does not need external accounts. Custom starts with local workspace. |
| Market data | A usable data source and local root. Durable Security Master has its own database requirement. |
| Research | Historical source and local root for research. Paper gateway is a separate requirement for paper validation. A specific run still needs strategy and dataset admission. |
| Portfolio | Durable fund accounts and their schema for records. Brokerage authentication and authorization depend on the connection selected. |
| Accounting or fund operations | Ledger and fund structure persistence and compatible schemas. Governed reporting additionally needs durable reporting components. Posting and sign-off remain accounting operations. |
| Trading | Gateway and source for paper trading. Live operations always require separate authority. |
| Combined goals | Select additional capabilities under the same Setup Assistant. The profile catalog has no separate integrated deployment binary. |

The [Setup Assistant guide](setup-assistant.md) maps statuses to remediation. `SetupAssistantPlanner.CapabilityCatalog` identifies exact required and optional dependency IDs and first-use routes.

## Ranked opportunities

Priority ranks reflect consequence and ability to demonstrate a difference. The first implementation focuses on items 1–3 for activation continuity and item 4 for the persistent assistant that operators reopen. Items 5 and 6 require separate owners or evidence.

| Rank | User problem and smallest useful increment | Owner, acceptance and tradeoff |
| --- | --- | --- |
| 1 | A sample desk appears populated when its store never returned evidence. Derive the activation result from the provisioning report. | First-run service. Verify absent, partial and successful reports. A personal data choice cannot substitute for a store receipt. |
| 2 | An interrupted setup loses its handoff. Preserve completed work and provide a way back. | First-run service and browser. Exercise restart after interrupted writes. Avoid resetting a configured installation. |
| 3 | An operator cannot find the next usable example. Link the relevant existing workflow from setup. | Browser. Exercise keyboard-accessible reentry. Opening a route alone is insufficient evidence of imported data. |
| 4 | Slow dependencies can hold setup open. Bound the host read and test a reader that ignores cancellation. | Setup service. Return unverified on timeout. Account for outstanding tasks before adding retries. |
| 5 | Provider connectivity leaves entitlement uncertain. Show per-feed evidence when a provider can attest it. | Provider read model. Require a controlled denial case. A new unscoped credential prompt adds risk. |
| 6 | A current schema can coexist with stale backup evidence. Identify the particular missing recovery proof. | Upgrade readiness. Verify against isolated backup manifests. Restore requires separate authority. |

Other candidates, in implementation-independent order:

| Candidate | Owner and smallest demonstrable result | Reason to defer |
| --- | --- | --- |
| Capacity on mounted data roots | Environment inspector, verify free space on a nested mount | OS-specific fixtures |
| Data-root change impact | Settings, preview affected retained locations | Requires authoritative configuration mutation contract |
| Unreadable existing installation | Environment inspector, distinguish access denied from empty | Directory permission behavior varies by host |
| Historical dataset first-use | Strategy desk, preflight one stored instrument and coverage window | Belongs to the selected dataset |
| Independent account scope | Provider connections, distinguish authenticated account from authorized account | Needs scoped provider evidence |
| Backup drill evidence | Recovery owner, expose date and store coverage of last verified drill | No duplicate backup engine |
| Desktop host identity | WPF connection settings, display the host that issued the plan | Needs Windows interaction validation |
| Portable plan | Setup service, export known profile and capability IDs only | No demonstrated need for another import format |
| Compare two readiness evaluations | Setup service, show a changed prerequisite and its previous observation | Needs retention and privacy decisions |
| Access needs during recovery | Browser, verify focus and announcement on failed recheck | Needs browser and assistive-technology testing |

## Interaction alternatives and contract

A linear wizard suits an initial choice but makes experienced operators replay steps. A checklist explains prerequisites but cannot tell whether a financial example loaded. A capability center already exists in Settings. Contextual first-use links provide the missing handoff. The selected hybrid retains the existing host plan and exposes the onboarding result where the user resumes work.

The operator explicitly chooses whether to provision sample data. The source of sample activation evidence is the host provisioning result. First-run state records an operator choice and last observed result. Treat missing evidence conservatively, preserve existing outcome history when resuming and keep recovery reachable. Verify a positive result independently through a desk-read repository. Verify negative and interrupted paths using isolated roots and synthetic stores. No real provider credentials or database are required to exercise this contract.

A readiness reader that ignores cancellation must not indefinitely delay the operator. The setup service limits its wait for lifecycle and provider evidence. Missing or timed-out evidence cannot establish readiness. Caller cancellation must still propagate. This bounds the request wait, and does not guarantee termination of an uncooperative underlying operation.

Sample provisioning uses deployment-scoped repositories shared by operators. Records carry seeded provenance, journal entries remain drafts and the strategy run is paper. A sample workspace label does not establish process or database isolation. Account scope, posting, migrations, recovery and execution continue under their existing owners.

Open PR #4120 covers documentation handoffs, #4125 provider reliability and #4108 provider simulation. This review concerns the runtime sample-activation handoff. No measured reduction in elapsed onboarding time or completion rate is available.

## Increment: data directory preview and saved-versus-effective storage (2026-12-13)

Source baseline: `f593a2ecb4`. These findings come from reading the source. They do not certify any deployment.

| Finding | Evidence |
| --- | --- |
| A `DataRoot` writer existed, but no browser screen used it. | `POST /api/config/storage` (`ConfigEndpoints`) replaces `DataRoot`, `Compress` and `Storage` in one request. It previewed nothing, and the dashboard never called it. The Setup Assistant remediation told users to edit `DataRoot` by hand. |
| The saved directory and the effective directory drifted apart without any signal. | `StorageOptions.RootPath` is composed once, at host start (`StorageFeatureRegistration`). The host's `data-root` readiness check captures the startup directory (`UiServer`). `SetupAssistantService` read the saved directory. After a save the assistant therefore showed the new directory as **Ready**, based on a check of the old one. It also moved its own progress file before the host had moved. |
| An unreadable data directory looked like a fresh install. | `HasAnyEntry` returned `false` on `UnauthorizedAccessException`, so an existing installation was reported as empty. |

Rank order of the remaining opportunities, after this increment: (1) a headless `--setup-check` CLI that emits the plan and the upgrade assessment as redacted JSON for automation. (2) Per-feed entitlement evidence from providers that can attest it. (3) Backup drill evidence once a recovery owner exists. (4) WPF parity for the Setup Assistant over the same endpoints. (5) A guided copy plan for retained data when the directory changes. A copy plan needs the ownership boundaries for each store first. Setup never moves data on its own.

The selected increment is the **Change the data directory** section. Its preview is read-only. Its save re-checks the preview under the configuration lock, needs an acknowledgement, is refused against a stale preview, and requires `ModifyConfig`. Alongside it, the environment now reports the effective directory and whether a restart is pending. While a saved change waits on a restart, the `data-root` prerequisite stays **Configured, not verified**, and personal progress stays under the directory the host uses. A test composes the storage feature again from the saved file, the way a restart does, and checks that storage really uses the new directory.

Exclusions: no data is copied or moved, the host is not restarted for you, absolute paths cannot be set from setup, and nothing changes for databases. Windows ACL behavior and WPF have not been checked interactively.
