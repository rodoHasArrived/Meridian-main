# Release notes — 4.4.0

**Date:** 2026-12-22 · **Status:** stable ([QA report](QA_REPORT_4.4.0.md)) · **Theme:** one checked source for the browser workstation and the desktop

4.3 shipped the agency layer. 4.4 changes no public export's shape and removes no token. It makes the package verifiable against the two applications that consume it, and it closes the correctness findings recorded since 4.3.

## Native consumers are held to the tokens

- **Browser workstation.** `scripts/check_token_parity.py` compares the workstation stylesheet with the package tokens across every name both declare.
- **WPF desktop.** `tokens/wpf-token-map.json` accounts for all 141 colours in the desktop palette: 70 mapped to a token, 13 recorded as divergences with the token they should follow, 58 declared desktop-only. A mapped colour must equal its token, a recorded divergence must still differ, and a colour added to or removed from the palette must be added to or removed from the map.
- **CI.** The package workflow runs when either consumer's palette changes, and reports parity findings in its own step.

No colour changed in either application as part of this work.

## A surface may assert only what something established

The semantic-safety rule (`docs/SEMANTIC_SAFETY_4_4.md`) is applied to the accounting surfaces:

- `TieOutPanel` treats a missing or unusable source as indeterminate; it no longer reads as tied out.
- `AttestationPanel` no longer derives readiness from an empty declaration.
- `JournalEntryForm` takes `blockers`, so a balanced draft is a precondition for posting and not permission to post.

`tests/semantic-safety.html` holds these with 46 negative-path assertions.

## Public API review findings closed

- `ActionQueue` / `ActionEnvelopeProvider`: a retry binds to the selected instruction.
- `DatePicker` / `DateRangePicker`: keyboard navigation and focus return.
- `DataGrid`: valid decimal strings take part in proofs and totals; missing or invalid evidence still withholds them.
- `EditableCell`: a pending edit is cancelled when the cell becomes disabled.
- `ScenarioSelector` and `OptimisticProvider`: keyboard selection and observer-error isolation.

## Guides and registry

- Each guide that exists at the root and under `guidelines/` now has one text, enforced by a governance rule.
- `api/families.json` and `api/component-contracts.json` record lifecycle and native implementation paths. The browser `primitives.tsx` barrel and the `modal.tsx` and `gauge.tsx` adapters are retired from the workstation.
- `--brand-signal-a10` follows the brand and dark mode.

## Upgrading from 4.3.0

No code change is required for a consumer of the public namespace. A consumer that passes `blockers` to `JournalEntryForm` opts in to the new posting gate. See [Upgrading](UPGRADING.md) and the [changelog](../CHANGELOG.md) for the full list.

## Deferred

Screen-reader journeys and the Firefox / WebKit half of the browser matrix, as at 4.3.0.
