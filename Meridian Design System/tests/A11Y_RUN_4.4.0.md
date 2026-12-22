# Accessibility — browser run 4.4.0 (Chromium, keyboard + ARIA + responsive)

**Date:** 2026-12-22 · **Harness:** `tests/a11y-run.html` (result on `window.__a11y`), driven by `npm run test:library` · **Engine:** headless Chromium 158, no assistive technology attached · **Tree:** 4.4.0 (`_ds_bundle.js` 351 exports, SHA-256 beginning `b396f0e85e51092f`).

## What this run is, and is not

The same contract as [the 4.3.0 run](A11Y_RUN_4.3.0.md): components from the compiled bundle, real `KeyboardEvent`s, real focus, and assertions on what the DOM and accessibility attributes contain. Eight archetype templates are loaded at 1280 × 900, 1440 × 900 and 1920 × 1080 and checked for script errors, horizontal overflow and the 24 px target floor.

It is not a screen-reader run. What NVDA or VoiceOver announce is not observed here, and Firefox and WebKit were not run. Both remain declared deferrals in `release.json`.

## Result

**40 PASS · 1 OPEN · 0 FAIL**, in one unattended run with no rows re-taken. The harness's own first row confirmed the document held system focus.

| Group | Rows | Result |
|---|---:|---|
| Harness focus precondition | 1 | PASS |
| Component keyboard and ARIA contracts (Stepper, SegmentedControl, Slider, Tabs, Select, WorksheetGrid, EvidenceRail, WorkspaceLayout, ObjectTrail, CommandPalette, ActionQueue, OptimisticCell, AnnotationAnchor, CompareTray / CompareSheet) | 16 | 15 PASS · 1 OPEN |
| Archetype templates × 3 widths (dashboard-workstation, analytical-workbench, basket-builder, settings-admin, report-pack, session-start, blank-workstation, interaction-depth) | 24 | PASS: 0 script errors, 0 horizontal overflow, 0 controls under 24 px |

## The open row

| Surface | Check | Observed |
|---|---|---|
| WorkspaceLayout bar | *Modified* `role="status"` mutation count | OPEN — the status element is inserted once and its text does not mutate over nine arrow-key steps. How a screen reader reads that is the deferred assistive-technology half. |

This is the same row, with the same observation, that was open in the 4.3.0 run. No row that passed at 4.3.0 is open or failing at 4.4.0.

## Not covered

- Screen-reader announcement and verbosity (`tests/BROWSER_TEST_PLAN.md`, every row marked announced/read).
- Firefox and WebKit.
- The Meridian browser workstation and WPF desktop applications, which have their own checks.
