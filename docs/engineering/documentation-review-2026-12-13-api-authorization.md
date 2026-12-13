# Documentation review on 2026-12-13: API authorization

**Status:** archived
**Owner:** core-team
**Reviewed:** 2026-12-13

This dated review describes main at `f593a2ec`. It is the second review on this date and
continues from the [earlier 2026-12-13 review](documentation-review-2026-12-13.md), whose
priorities it started from. Use the [Documentation Inventory](../documentation-inventory.md) for
current folder ownership.

## Summary of the baseline

The entry points were accurate and routed readers to registry-owned sources, and the previous
review had added operator guides for account sync, execution evidence, backtests and marks. Its
top open item was still open: high-consequence API examples named a route and method but not who
may call it or how a refusal looks. Reconciliation was the first family named for that work.

Checking reconciliation against source found facts that no document stated:

- Reconciliation has no permission of its own. Mutations accept `AdminMaintenance`,
  `ManageDirectLending` or `ModifySecurityMaster`, which five built-in roles hold, including
  `Developer`.
- The three strategy-run reconciliation reads require those mutation permissions, so
  `Compliance` and `Executive` can read the statement break queue but not a run's
  reconciliation.
- Single-break casework routes return HTTP `200` with `transitionStatus` and `errorCode` when the
  casework service refuses a transition. The route metadata declares `404` and `409` for some of
  them, but a missing case returns `200` with `transitionStatus: NotFound`. `409` is used only for
  an unposted adjusting journal.
- `GET .../break-queue/bulk/{bulkActionId}` returns `status: "unknown"` both for an unknown ID
  and when the repository is not registered. It has no response metadata.
- `WorkstationEndpoints.Reconciliation.cs` defines `MapReconciliationEndpoints`, a second set of
  reconciliation mappings that nothing calls. The live registration is
  `MapReconciliationRecordEndpoints`. A lexical scan of the folder would list both.

## Changes

| Area | Change |
| --- | --- |
| Reference | New [Reconciliation API Authorization and Refusals](../reference/reconciliation-api-authorization.md): the check order (with a diagram), a permissions-to-roles table, casework result semantics, bulk status behavior, a synthetic refused and accepted request, and a generated table of all 39 routes. |
| Automation | New `build/scripts/docs/render-route-authorization-reference.py`. It follows the live registration method only, resolves `UiApiRoutes` constants, reads `RequirePermission`, `RequireAnyPermission` and `RequireAllPermissions`, computes the built-in roles that pass from `RolePermissions.cs`, and lists declared responses and refusal codes in the handler or a helper it calls directly. `--check` runs in the `quick`, `core` and `full` docs automation profiles, and maintained generation renders it. Seven unit tests cover role-set evaluation, unreachable mappings, path composition, helper refusals, drift detection and fail-closed constants. |
| Operators | [Reconciliation Operations](../operators/reconciliation-operations.md) links the new reference and adds a recovery row for `200` without a change. [Common Workflows](../start/common-workflows.md) step 5 names the permissions and the `transitionStatus` check. |
| WPF | [Brokerage Account Sync](../operators/brokerage-account-sync.md) and [Execution Evidence Review](../operators/execution-evidence-review.md) now describe the desktop entry points: sync health on **Fund accounts** (read only), and the **Paper daily reconciliation** panel, **Positions** blotter and safety controls in the **Trading Desk** workspace. Neither client links or runs a sync; the desktop has no execution audit search. |
| Blueprint | [W10-MARK-001](blueprints/w10-mark-001-fail-closed-marks.md) gets a dated delivery note mapping design names to shipped code: `ValuationFreshnessPolicy`, the compatibility `StalePricePolicy` default of three days with `Block`, the preview route, and no override store. It corrects the header's `planned` status to the registry's `in_progress`. The design text is unchanged. |
| Navigation | [Documentation](../README.md) and the [Reference index](../reference/README.md) link the new page. |

## Investigation passes

| Pass | Finding | Decision |
| --- | --- | --- |
| A · Introduction | The root README still matches source. | No change. |
| C · Architecture | The duplicate, unreachable reconciliation mapping method is a maintenance risk. | Documented it here; removing it is a code change. |
| F · Financial integrity | Casework refusals arrive in a `200` body; treating `200` as applied could misstate break status. | Documented field by field, with the error codes from `ReconciliationBreakQueueTransitionErrorCode`. |
| G · API | Declared response metadata disagrees with handler behavior on several casework routes. | Show both columns in the generated table and explain the difference. |
| J · Workflows | WPF entry points for sync and execution evidence were undocumented. | Added after checking the view models and navigation catalog. |
| M · Readiness | The W10-MARK-001 blueprint header said `planned`; the registry says `in_progress`. | Added a dated note that defers to the registry. |
| O · Automation | Permission tables for constant-based routes had no drift check. | Added the generator and check. |
| P · Publication | Examples use synthetic identifiers only. | No credentials or account data added. |

Passes B, D, E, H, I, K, L and N found nothing beyond the open priorities below.

## Source evidence

- Registration: `WorkstationEndpoints.MapWorkstationEndpoints` (group `/api/workstation`,
  `RequireWorkstationTenantScope`), `MapReconciliationRecordEndpoints`,
  `MapReconciliationBreakAdjustmentEndpoints`, and the unreferenced `MapReconciliationEndpoints`.
- Authorization: `EndpointAuthorization.RequireAny` (`401` without permissions, `403` without a
  match), `WorkstationTenantCompanyScopeEndpointFilters`, `HasReconciliationMutationPermission`,
  `TryResolveReconciliationBreakQueueScope` and `RolePermissions.For`.
- Casework: `ApplyReconciliationCaseworkEndpointAsync`, `ToReconciliationCaseworkOperationResult`,
  `ClaimsCorrection` (resolve, sign-off, waive), `ReconciliationBreakQueueTransitionStatus` and
  `ReconciliationBreakQueueTransitionErrorCode`. Tests:
  `tests/Meridian.Tests/Ui/WorkstationEndpointsTests.BreakAdjustmentCaseworkHold.cs` and
  `PreparerAttestationApprovalBoundaryTests.cs`.
- Marks: `ValuationFreshnessPolicy`, `DailyPortfolioPricingPolicy`, `StalePricePolicy`,
  `AutomatedJournalIntakeRunner.PreviewDailyMarkToMarketAsync` and the
  `LedgerJournalAutomationDailyMarkToMarketPreview` route.
- WPF: `FundAccountsViewModel` (sync status only), `ShellNavigationCatalog.Workspaces.cs`,
  `TradingWorkspaceShellPage.xaml` (**Paper daily reconciliation**),
  `PaperSessionReconciliationViewModel`, `PositionBlotterViewModel` and
  `ExecutionSafetyControlClient`.

## Open pull requests checked

Open PRs were listed before editing. None changes the files edited here. #4183 and #4180 change
engineering, operations and status indexes, so this review leaves `docs/engineering/README.md`,
`docs/operations/` and `docs/status/` alone. #4191 changes the WPF alignment plan, which this
review does not touch.

## Review requirements

The new reference describes who may change reconciliation casework and how refusals look. It
changes no code or control, but a wrong reading could lead a script to treat a refused
correction as applied. Request Level 2 review of the reference text before merge.

## Priorities for subsequent reviews

| Order | Open work | Impact, scope and verification |
| --- | --- | --- |
| 1 | Extend the route authorization generator to posting, period close and provider acquisition. | Add a `Surface` per family. Families that register through several mapping roots may need multiple entry methods. Medium each. |
| 2 | Remove or reconnect `MapReconciliationEndpoints`, and align casework `.Produces` metadata with handler behavior. | Source change with endpoint tests. The generated table will show the result. Small to medium. |
| 3 | Carried over: reconcile the runtime CLI help with dispatch. | Source change and tests. Medium. |
| 4 | Carried over: account setup for Plaid investment holdings, portfolio cash and collateral, and browser backtests once a working set can be chosen. | Needs seeded walkthroughs. Medium. |
| 5 | Carried over: recovery drills, browser screenshot provenance, and the accounting and storage precision reviews. | As described in the [2026-12-10 review](documentation-review-2026-12-10.md). |
