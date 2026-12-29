# Saved Operator Worklists

**Status:** active
**Owner:** core-team
**Reviewed:** 2026-12-14

A **worklist** is a named, saved filter over the operator inbox. Use one to keep a recurring
review, such as "reconciliation breaks raised in the last two days, oldest first", without
rebuilding the filter every morning. Worklists are personal preferences. They change only which
inbox items you see and in what order.

## What a worklist can and cannot do

| A worklist can | A worklist cannot |
| --- | --- |
| Narrow the inbox by kind, minimum tone, workspace, age and text | Show an item the inbox would withhold from you |
| Sort by priority (inbox order), newest or oldest | Widen account scope: the fund account always comes from the request and is authorized as for the inbox |
| Be saved, named, revised, copied, deleted, and restored after a restart | Change, assign, snooze, approve or resolve a work item |
| Explain how each criterion narrowed the list | Be read or changed by another operator |

The host applies every worklist. It builds the same permission- and account-filtered inbox as
`GET /api/workstation/operator/inbox` and then narrows it. Each contribution is still gated by its own
permission, so naming a kind does not reveal items of that kind. For example, a ledger-book
period-close item still needs `ManageDirectLending`, and [pending bank payments](payment-approvals.md)
need both `ViewDirectLending` and `ManageDirectLending`.

## Browser workstation

Open the home screen (`/today`) and choose the **Operational readiness** tab
(`/today?view=readiness`). The **Saved worklists** card sits under **Review work items**. The same
console also appears in **Settings › Diagnostics** under **Cross-workspace readiness evidence**.

1. Choose a worklist. Three read-only built-ins are always present: **Needs attention**
   (warning and above), **Reconciliation and close**, and **Review and approval**.
2. The card shows **Showing N of M visible inbox items** and one chip per criterion with how many
   items it removed, for example `Kind is ReconciliationBreak (−3)`.
3. **New worklist** or **Save a copy** opens the editor. **Preview** runs the draft against your
   current inbox and saves nothing. **Save worklist** saves revision 1.
4. **Edit** a worklist you own and save the next revision. If it changed in another tab or session,
   saving is refused with the current revision. Choose **Reload latest**, reapply your change and save.
5. **Delete** removes the worklist and returns you to **Needs attention**.

The browser remembers the last worklist you chose. If that worklist was deleted elsewhere, the card says
so and shows **Needs attention**.

## Settings and limits

| Setting | Values | Notes |
| --- | --- | --- |
| Kinds | Work-item kinds from the host catalog | None selected means every kind. Unknown names are refused when saving. |
| Minimum tone | Info, Success, Warning, Critical | Includes the named tone and higher. |
| Workspaces | Up to 10 names, 64 characters each | Matched without regard to case. |
| Raised within | 1–2160 whole hours | Measured from the inbox evaluation time. |
| Mentions | Up to 100 characters | Matched against label, detail, run id and work-item id. |
| Sort | Priority, Newest, Oldest | Priority keeps the inbox's own scoring. |

Each operator can keep up to 25 worklists. Names must be unique per operator, ignoring case.

## Revisions and compatibility

- Every saved change increments the worklist's **revision**. `PUT` and `DELETE` must name the
  revision they read. A stale revision returns `409` with `code: "stale_revision"` and
  `currentRevision`.
- Definitions are stored per tenant, company and user in `workstation/operators/worklists.json`
  under the data root, written atomically.
- A retained definition can name a work-item kind that a later host retires, or carry a setting
  this host does not recognize. It still loads, and the response lists each such part under
  `compatibility`:
  - `KindRetired`: the kind matches nothing. A worklist that names only retired kinds shows an empty
    list. It does not fall back to every kind.
  - `FieldNotRecognized`: the setting is kept in the file but not applied.
  Loading never rewrites the file. Saving a new revision replaces the definition and clears the notices.
- A worklist file written by a newer host (snapshot `version` above 1) is refused, not overwritten.

## API

All routes are under `/api/workstation/operator/worklists`.

| Method | Route | Purpose |
| --- | --- | --- |
| GET | `/operator/worklists` | Built-ins, your worklists and the editor options (`OperatorWorklistCatalogDto`). |
| POST | `/operator/worklists` | Create (`201`). Refused with `400 invalid_criteria`, `409 duplicate_name` or `409 limit_reached`. |
| PUT | `/operator/worklists/{worklistId}` | Revise; `expectedRevision` required. |
| DELETE | `/operator/worklists/{worklistId}?expectedRevision=N` | Delete (`204`). |
| GET | `/operator/worklists/{worklistId}/items?fundAccountId=` | Apply a saved or built-in worklist (`OperatorWorklistResultDto`). |
| POST | `/operator/worklists/preview?fundAccountId=` | Apply unsaved criteria; nothing is stored. |

Definitions need an authenticated session only. Applying a worklist (`items`, `preview`) needs the
same permissions, tenant/company scope and account check as the operator inbox.

## Not yet available

- The WPF desktop does not offer worklists yet. It reads the same inbox route, so the shared
  `/items` route can be added there without changing the contract.
- Worklists cannot filter on your personal triage state (acknowledged or snoozed items).
- Worklists are personal. There are no shared team worklists and no import or export.
