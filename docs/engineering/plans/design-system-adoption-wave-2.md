# Design-system adoption wave 2

**Status:** inventory and first five-module adoption pass complete; remaining screen debt is ratcheted.

## Inventory snapshot

The [per-file ratchet baseline](../../../src/Meridian.Ui/dashboard/scripts/design-system-ratchets.baseline.json)
is the full machine-readable inventory for production screen modules and `src/styles/*.css`.
Each category maps every file with a finding to its occurrence count; tests are excluded. The
scanner counts regex candidates, not semantic defects. A missing file has no match for that
category in this snapshot. Re-measure with
`npm --prefix src/Meridian.Ui/dashboard run ratchets`; tests fail when a file exceeds its
baseline or introduces a new match.

| Bypass category | Current occurrences / files | Largest screen-file counts |
| --- | ---: | --- |
| Native `<select>` | 0 screen bypasses | The `rawSelects` category's 2 matches are the shared adapter implementation in `src/components/ui/select.tsx`, outside the screen inventory |
| Native `<input>` | 45 / 34 | `accounting-screen.account-cash-forecasts.prepare.tsx` (4), `accounting-screen.canonical-amortization-panel.tsx` (3), `strategy-screen.tsx` (3) |
| Native `<textarea>` | 10 / 7 | `strategy-screen.thesis.tsx` (3), `corporate-action-deadline-panel.tsx` (2) |
| Native `<button>` | 45 / 29 | `accounting-screen.close-cockpit-panels.tsx` (7), `accounting-screen.configure-panel.tsx` (5), `family-ownership-graph.tsx` (4) |
| Native `<table>` | 13 / 10 | `accounting-screen.consolidation-results.tsx` (2), `accounting-screen.manual-journal-panel.tsx` (2), `data-screen.corporate-action-inbox.tsx` (2) |
| Explicit color literals | 744 / 23 | Screens: `strategy-builder-charts.view-model.ts` (16), `cash-ladder-screen.tsx` (12); stylesheet detail is in the baseline |
| Hard-coded radii | 152 / 54 | `data-screen.corporate-action-inbox.tsx` (12), `margin-control-center-screen.stress.tsx` and `margin-control-center-screen.tsx` (9 each) |
| Direct font families | 6 / 2 | `src/styles/app-shell.css` (1), `src/styles/index.css` (5); no screen-module matches |
| Focus styles not using the interaction role | 101 / 58 | Screens: `accounting-screen.close-cockpit-panels.tsx` (9), `reporting-screen.tsx` (7); stylesheet detail is in the baseline |
| Selection styles not using the interaction role | 10 / 6 | Screens: `data-screen.provider-recovery.tsx` (2); stylesheet detail is in the baseline |
| Local ARIA tab roles | 2 / 1 | `strategy-screen.tsx` (2) |
| Local ARIA table/grid roles | 1 / 1 | `corporate-action-event-calendar.tsx` (1) |

The inventory intentionally includes auxiliary CSS so visual counts cover both screen modules and
their shared screen stylesheets. The visual scans check explicit colors, literal radii, direct font
families, non-role focus/selection values, local tab roles, and local table/grid roles. They do not
judge whether a specialized native table is justified; review its keyboard and accessibility
contract before changing it. The initial candidate count is a ratchet, not a declaration that all
existing matches are incorrect.

## Five-module adoption and state-contract review

Priorities are operator-impact based, with Accounting and Trading first. Shared adapters own field
and focus styling; no package bundle, backend, or contract changes were introduced.

| Priority / module | Adoption and preserved behavior | State-contract check | WPF equivalent and shared read model |
| --- | --- | --- | --- |
| 1. Accounting manual journal — `accounting-screen.manual-journal-panel.tsx` | Replaced editable native inputs/buttons with `Input`, `Select`, and `Button`. The bespoke two-table journal editor remains because it supports per-cell keyboard navigation, Ctrl+Enter insertion, blank opposing-side amounts, focus return after duplication, and source-draft locking. Existing screen tests cover these interactions and blank handling. | Source-backed journal and attachment evidence stays in the workbench; asset-source drafts lock fields. The panel's generic workbench snapshot does not expose a distinct refresh age, so freshness labeling remains a parity follow-up. Lifecycle/validation status is not authorization to post. | WPF Accounting Configure has manual-journal setup/drafts and Fund Ledger has journal views. The exact browser editor and same read-model parity are not established by the current matrix; track the editor/freshness gap in [#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625). |
| 2. Trading order confirmation — `trading-screen.confirm-dialog.tsx` | Replaced the review acknowledgement with shared `Checkbox`; confirmation still requires an explicit review and uses the existing view-model recheck before dispatch. | Server preview names the scope and limitations; changed evidence/permission blocks dispatch, and a refresh failure retains the action receipt while blocking another confirmation. The acknowledgement is an action gate, not a readiness color. | WPF has working-order and lifecycle surfaces, but this exact browser confirmation dialog is not ported. Its read-model/preview parity is not established; track under [#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625). |
| 3. Options broker assessments — `options-screen.assessments.tsx` | Replaced form textareas with `TextArea`; shared `Input`, `Select`, and `Button` handle the rest. Blank optional values remain absent; import still requires a source document, explicit preview, and explicit acceptance. | Each record retains broker as-of, source digest, and recorded-at/by evidence. A failed history refresh now retains and labels the last-good rows with their read age; a new import is blocked until refresh succeeds. A historical assessment is explicitly not current broker acceptance. | No WPF assessment-history/import equivalent or shared read-model consumer is recorded; gap tracked under [#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625). |
| 4. Data symbol mapping — `data-screen.symbol-mapping-editor.tsx` | Replaced native checkbox/file inputs with `Checkbox` and `Input`; blank aliases still mean no override, CSV selection remains explicit, and save/import/promote remain separate commands. | Retained mismatches include provider and observed-at evidence. Failed refresh now keeps a labelled last-good snapshot with read age and disables writes; provider comparison mode and readiness do not themselves authorize promotion, which still requires evidence review, confirmations, and a reason. | WPF `SymbolMappingPage` exists and calls the shared mapping service, but its view model is distinct from the browser rollout/read model. Track browser/WPF evidence and action parity under [#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625). |
| 5. Accounting capital liquidity — `accounting-screen.capital-liquidity.tsx` | Replaced native textareas with `TextArea`. CSV blanks remain unavailable, and results still require an explicit preview action. | The operator-supplied as-of/horizon and returned diagnostics remain visible; blocked values render unavailable rather than zero. This is a preview-only surface: a complete result is not posting or payment authorization. It has no live refresh/last-good feed. | No WPF capital-liquidity editor over the same read model is recorded; the WPF run cash-flow ladder is a different surface. Track the gap under [#2625](https://github.com/rodoHasArrived/Meridian-main/issues/2625). |

For the state audit, the applicable design-system guidance is
[`STATES_AND_ANTIPATTERNS.md`](../../../Meridian%20Design%20System/guidelines/STATES_AND_ANTIPATTERNS.md),
[`TEMPLATE_CONTRACT.md`](../../../Meridian%20Design%20System/guidelines/TEMPLATE_CONTRACT.md),
[`ACTION_SEMANTICS.md`](../../../Meridian%20Design%20System/guidelines/ACTION_SEMANTICS.md),
[`VALUE_ENVELOPE.md`](../../../Meridian%20Design%20System/guidelines/VALUE_ENVELOPE.md), and
[`TIME_SEMANTICS.md`](../../../Meridian%20Design%20System/guidelines/TIME_SEMANTICS.md).
The main remaining state gap in this pass is the manual-journal snapshot freshness label; other
tracked gaps are presentation/read-model parity, not a claim that the relevant WPF surfaces are
already equivalent.
