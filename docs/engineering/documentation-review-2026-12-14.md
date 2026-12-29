# Documentation review on 2026-12-14: posting, close and acquisition authorization

**Status:** archived
**Owner:** core-team
**Reviewed:** 2026-12-14

This dated review describes main at `47605037`. It continues from the
[December 13 API authorization review](documentation-review-2026-12-13-api-authorization.md) and
the [December 13 recovery and validation review](documentation-review-2026-12-13-recovery-validation.md),
whose priorities it started from. Use the [Documentation Inventory](../documentation-inventory.md)
for current folder ownership.

## Summary of the baseline

The entry points, the validation map and the recovery guide matched source. The repository's own
documentation checks passed on the baseline: path references, guide references, CLI flags, API route
retention, migration names, DocFX navigation and command snippets. A relative-link scan of every
Markdown file outside generated output found two broken links, both inside retained evidence
packets, which this review leaves as recorded.

The top open item from the previous review was still open. For posting, period close and provider
acquisition, [High-Consequence API Contracts](../reference/high-consequence-api-contracts.md)
listed permissions by hand and said automation did not check them. Comparing those rows with
source found omissions, not wrong permissions:

- The soft close, hard close (`period-lock`) and reopen rows did not say that the routes carry
  `RequireFundScopedWriteTenant` and the `mutation` rate limit.
- The backfill and credential rows did not say that every route inherits the workstation tenant
  filter from its route group (`group.RequireWorkstationTenantScope()`).
- `GET /api/ledger/journal-entry-workbench` declares the three ledger write permissions, so the
  built-in `ReportingAnalyst` role can read periods and trial balances but cannot open the manual
  journal workbench. No document said so.
- `POST /api/ledger/journal-entry-workbench/validate` declares no rate limit, unlike the other
  workbench mutations.

Merged work since the previous review also changed two of its open priorities:

- #4236 made Restore require explicit targets and added `-RestoreInPlace`, which resolves the
  recovery review's priority 2. It updated [Failover and Recovery](../operators/failover-and-recovery.md)
  in the same change, and this review found the guide accurate.
- #4242 removed `PositionLotSelector`, `IOrderGateway.StreamOrderUpdatesAsync` and
  `OrderStatusUpdate`. The [dead-code inventory](dead-code-inventory.md) still lists
  `PositionLotSelector` as tested but unwired. Open PR #4276 edits that file, so this review leaves
  the correction to it or to the next review. Historical ADR-015 still names the removed stream,
  which is correct for a historical record that already carries a superseded-snapshot banner.

## Changes

| Area | Change |
| --- | --- |
| Automation | `build/scripts/docs/render-route-authorization-reference.py` now follows registration roots that map on `WebApplication` or `IEndpointRouteBuilder`, extension calls such as `app.MapX(...)`, and local `var group = app.MapGroup(...)` builders with group-level tenant filters. It resolves composed `UiApiRoutes` constants such as `LedgerAutomationGrants + "/{grantId:guid}"`. A `Surface` can take several entry methods and keep only routes under declared path prefixes. A prefix that matches no route fails the run. A documented route on a group with a group-level permission or rate-limit declaration, standalone or chained onto `MapGroup`, fails it as well rather than producing an incomplete table. A literal route on a group with a path prefix resolves relative to that group. The table gains **Scope filters** and **Rate limit** columns. |
| Reference | New generated [Ledger Posting and Period Close API Authorization](../reference/ledger-posting-close-api-authorization.md) (62 routes across the journal workbench, periods, period adjustments, close management, journal automation and journal file import) and [Provider Acquisition API Authorization](../reference/provider-acquisition-api-authorization.md) (38 routes across backfill, backfill schedules and provider credentials). Each page states which handler rules the table cannot show. |
| Reference | [High-Consequence API Contracts](../reference/high-consequence-api-contracts.md) links the three generated tables. The close and provider rows now name their tenant filters and rate limit, and the page says which parts automation checks. |
| Reference | [Reconciliation API Authorization and Refusals](../reference/reconciliation-api-authorization.md) is regenerated with the two new columns. Its route set and permissions are unchanged. |
| Tests | Six new unit tests cover the `WebApplication` registration style, extension-call and group traversal, composed constants, prefix filtering, the missing-prefix failure, the group-permission refusal (standalone and chained), literal routes on a prefixed group, and the repository's posting and acquisition surfaces. |
| Navigation | [Documentation](../README.md), the [Reference index](../reference/README.md) and the [docs scripts README](../../build/scripts/docs/README.md) route to the new pages. `build/scripts/maintained-generation-outputs.json` registers both marker pairs as hybrid regions so maintained generation can refresh them. |

## Investigation passes

| Pass | Finding | Decision |
| --- | --- | --- |
| A · Introduction | The root README's capability table and first-run section still match the registry and source. | No change. |
| D · Setup and recovery | The recovery guide matches the #4236 script change. | No change; recorded that the recovery review's priority 2 is resolved. |
| F · Financial integrity | Hard close, reopen and journal posting rules live in handlers, so a declared-permission table alone could overstate who can post or close. | Each new page puts the handler rules above the table and links the hand-checked contracts page. |
| G · API | Close and provider rows omitted scope filters and rate limits. | Corrected, and generated so the next change fails `--check`. |
| K · Navigation | The authorization tables were reachable only for reconciliation. | Linked all three from the front door and the reference index. |
| N · Historical | ADR-015 names a stream #4242 removed. | No change; the historical banner already defers to current docs. |
| O · Automation | Permission tables for ledger and provider routes had no drift check. | Extended the generator and its tests. |
| P · Publication | Examples and tables contain route templates and permission names only. | No credentials, hosts or account data added. |

Passes B, C, E, H, I, J, L and M found nothing beyond the open priorities below.

## Source evidence

- Registration: `UiEndpoints` calls `MapLedgerEndpoints`, `MapBackfillEndpoints`,
  `MapProviderCredentialEndpoints` and the provider connection mappings. `MapLedgerEndpoints` mixes
  direct `MapX(app, ...)` calls and extension calls such as `app.MapLedgerBondWorkflowEndpoints()`.
- Close and posting: `LedgerEndpoints.cs` (`LedgerPeriodClose` soft-close guard,
  `ExecuteClosePeriodLockAsync`, `TryResolveControllerRole` on reopen,
  `LedgerManualJournalEntryLifecycleAction`, `LedgerManualJournalEntryValidate`).
- Acquisition: `BackfillEndpoints.cs` and `BackfillScheduleEndpoints.cs` (group tenant scope),
  `ProviderCredentialEndpoints.cs` (`test-connection` calls `SaveCredentialsAsync` before
  verifying) and `ProviderConnectionEndpoints.cs` (`verify-draft`).
- Roles: `RolePermissions.cs`, evaluated by the generator.

## Open pull requests checked

Open PRs were listed before editing. #4285, #4276, #4258, #4250, #4249, #4239 and #4237 change
`docs/reference/api-reference.md`, and #4270 changes `docs/start/common-workflows.md`; this review
edits neither. #4276 changes `docs/engineering/dead-code-inventory.md`, so its stale
`PositionLotSelector` row is recorded here instead of edited. No open PR changes the route
authorization generator, the contracts page, the reference index or the front door.

## Review requirements

The new pages describe who may post journals, close and reopen periods, run journal automation,
start backfills and store provider credentials. They change no code or control. A reader who
trusted the declared-permission column without the handler rules could overstate who can approve,
post or hard close, so each page states those rules first. Request Level 2 review of the two new
pages and the contracts page before merge.

## Priorities for subsequent reviews

| Order | Open work | Impact, scope and verification |
| --- | --- | --- |
| 1 | Generate the workstation ingestion action route and the remaining workstation data routes. They sit in the workstation group, which needs a separate surface with the inherited tenant scope. | Small. Add a `Surface` and its marker pair. |
| 2 | Record handler-level permission checks (`HasLedgerMutationPermission`, `TryResolveControllerRole`, `AdminMaintenance` on lifecycle actions) in the generated tables, so the stricter rules are checked too. | Medium. Needs a mapping from helper names to permission sets, with tests. |
| 3 | Remove `PositionLotSelector` from the dead-code inventory after #4276 settles. | Trivial. |
| 4 | Carried over: remove or reconnect `MapReconciliationEndpoints`, and align casework `.Produces` metadata with handler behavior. | Source change with endpoint tests. |
| 5 | Carried over: reconcile the runtime CLI help with dispatch. | Source change and tests. |
| 6 | Carried over: run and record a retained-backup drill and a standalone Restore on a Windows host, and add script tests for retention and `BackupRoot` inside `DataRoot`. | Operator-owned. Large. |
| 7 | Carried over: account setup for Plaid investment holdings, portfolio cash and collateral, browser backtests, browser screenshot provenance, and a generated README capability-status table from the roadmap registry. | As described in the earlier reviews. |
