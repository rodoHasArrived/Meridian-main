# Design-system adoption wave 2

**Status:** partial inventory; adoption and state-contract review remain open.

The [per-file ratchet baseline](../../../src/Meridian.Ui/dashboard/scripts/design-system-ratchets.baseline.json)
lists production screen files with native inputs, textareas, buttons and tables under
`rawScreenInputs`, `rawScreenTextareas`, `rawScreenButtons` and `rawScreenTables`. Counts are
opening-tag occurrences, not lines; tests are excluded. A file absent from a category has no
matches in that category at this snapshot. Native checkboxes and specialized tables need an
interaction and accessibility review before replacement. The existing `rawSelects` category
includes non-screen components; no screen selects matched this snapshot.

After the Trading change in this slice there are 60 inputs, 19 textareas, 47 buttons and 13
tables across screen files. Run `npm --prefix src/Meridian.Ui/dashboard run ratchets` to
re-measure; the baseline is per file and the dashboard test rejects increases.

## Initial operator-impact order

| Priority | Surface | Evidence and remaining work | WPF evidence |
| --- | --- | --- | --- |
| 1 | Accounting manual journal | Nine native inputs, two native buttons and two native tables. Preserve keyboard navigation, validation, blank amounts and locked-source behavior before migrating. | The [parity matrix](wpf-web-ui-alignment-plan.md#parity-matrix) lists a Fund Ledger journal surface; equivalent editing behavior and shared read model need verification. |
| 2 | Trading execution audit | The related-event action uses the shared button. The enclosing audit panel clears its result on refresh, so last-good continuity is **not** satisfied; it disables export on error. Search submission and read-only evidence must be verified before calling the screen migrated. | Trading shell and order views exist in the parity matrix; an equivalent audit trace and its data seam are not verified. Track gaps under [#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625). |
| 3 | Accounting onboarding | Native controls and a table remain; verify read-only and approval behavior before migration. | The parity matrix records a partial onboarding shadow-mode equivalent over shared routes; workspace creation, editing and several workflows remain browser-only ([#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625)). |
| 4 | Data symbol mapping | Five native inputs; verify blank/default and apply behavior. | Data and Security Master views exist in the parity matrix; equivalent mapping editor and read model are unverified ([#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625)). |
| 5 | Options assessments | Five native inputs; verify financial input and submission behavior. | Equivalent surface and shared read model are unverified ([#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625)). |

This is not yet a complete visual inventory: hard-coded color, radius, font, focus/selection,
and local tab implementations still need a file-by-file audit, including auxiliary stylesheets.
The baseline detects native tables but does not judge whether a local table is appropriate.
WPF equivalence and shared-read-model evidence must be recorded for each remaining surface.

For each migration, check `STATES_AND_ANTIPATTERNS.md`, `TEMPLATE_CONTRACT.md`,
`ACTION_SEMANTICS.md`, `VALUE_ENVELOPE.md`, and `TIME_SEMANTICS.md` in
`Meridian Design System/guidelines/`. Preserve source/as-of/age for stale evidence, label
last-good evidence after refresh failures and block unsafe writes, explain available actions in
locked/read-only states, and never treat a readiness color as authorization.
