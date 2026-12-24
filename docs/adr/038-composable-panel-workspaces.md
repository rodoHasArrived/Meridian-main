# ADR-038: Composable Panel Workspaces and Typed Context Linking

**Status:** Proposed; first increment implemented (shared panel registry, versioned workspace document, linked and independent panel groups, five templates, browser and desktop workstations)
**Date:** 2026-12-23
**Owner:** core-team
**Reviewed:** 2026-12-23
**Deciders:** Product owner (merge decision pending)
**Supersedes:** none
**Superseded by:** none

## Context

Operators read several records together: a price history beside contractual terms, the issuer, events
and the evidence behind them. Before this decision:

- the browser had fixed screens and saved layouts that stored only which screen and filters were open;
- the desktop had AvalonDock in its shell pages, with layouts kept as AvalonDock XML that the browser
  cannot read;
- neither client could say what a panel needs, or where the instrument, account or date it shows came
  from. A layout that quietly picks up a different account or date is a financial error, not a
  display error.

## Decision

1. **One registry says what panels exist.**
   [`panel-workspace-catalog.json`](../../src/Meridian.Contracts/Workstation/PanelWorkspaces/panel-workspace-catalog.json)
   lists each panel's required and optional context, accepted and published selections, actions, read
   permissions and limits. Both clients read this file. A type that is not listed cannot be added.
2. **Layouts carry no authority.** Every panel is `read-only`. The only action kinds are `refresh` and
   `navigate`. There is no kind that places orders, approves or posts, and a saved workspace holds no
   permissions, figures or actions. The host authorizes each read as it does for any other screen.
3. **Context is typed and layered.** The seven dimensions are instrument, portfolio, account,
   strategy, date range, as-of date and dataset. A panel resolves each from its own setting, then its
   group, then the workspace. A selection reaches only the panel's own group. It never changes the
   workspace or the workstation's selected account.
4. **Every value states its standing.** *Inherited*, *overridden*, *unsupported* and *unresolved* differ
   in words as well as colour. A panel with unresolved context does not load. A panel that cannot
   apply a financial scope says its figures are not limited by it.
5. **Making a panel independent keeps its scope.** The group values it was showing are pinned to it.
   An independent panel still inherits the workspace's context.
6. **The document is versioned and recovered openly.** Decoding migrates, validates and repairs.
   Each repair is listed before any panel loads. Context that cannot be restored becomes unresolved,
   never a default. A document from a newer version is refused and kept byte for byte.
7. **A different account is confirmed first.** Opening a workspace saved with an account other than the
   one selected asks before anything is read.
8. **Storage follows [ADR-037](037-local-first-personal-workspace-authority.md).** Workspaces are the
   `panel-workspace` item kind: local first, revision-checked, bound to one host and operator. A
   workspace changed in two places is kept as two.
9. **The clients are held together by shared test vectors.** The TypeScript and C# implementations both
   run `tests/fixtures/panel-workspaces/conformance.json`.

### Layout library

Facts below were read from the package registries on 2026-12-23. Sizes are approximate, compressed.

| Option | Licence | Assessment |
| --- | --- | --- |
| AvalonDock (Dirkster) 4.72.0 | Ms-PL | Already referenced by the desktop. Docking, tabs, splits and floating windows. **Used on the desktop.** |
| dockview 8.11.1 | MIT | Complete docking; about 110 KB. Owns its own layout format and focus handling. |
| flexlayout-react 0.11.2 | MIT | About 82 KB, with documented keyboard and ARIA support. The best fit if a browser library is ever needed. |
| react-resizable-panels 4.28.0 | MIT | Separators only; tabs, docking and persistence would still be ours. |
| golden-layout 2.6.0 | MIT | Little recent maintenance. |
| react-mosaic 7.3.0, rc-dock 5.2.0 | Apache-2.0 | Extra dependencies or their own styling system. |
| @lumino/widgets 2.11.0 | BSD-3-Clause | A widget system outside React's tree. |
| react-grid-layout 3.1.0 | MIT | Free-form grid, not docking or tabs. |

**Decision:** no new dependency. The desktop keeps AvalonDock and converts it to and from the shared
layout tree. The browser draws the same tree with a small renderer built on existing components. A
library would still need the shared document, context rules, recovery and design-system styling, and
would bring a second layout format to migrate.

**Revisit when** browser users need floating windows, or drag behaviour the renderer cannot
reasonably support.

## Consequences

- A workspace saved in one client opens in the other with the same panels, arrangement and context.
- Adding a panel means a registry entry and a loader in each client. Tests fail if either is missing.
- Two implementations of the document and context rules must change together. The shared vectors make
  a one-sided change fail.
- Desktop windows are saved in an optional `windows` list, each with its place, size, inner
  layout and whether it is maximized. Their panels also keep a place in the main `layout`, so the
  browser can show them without having windows of its own; it keeps the list when it saves. The list
  is an addition to version 1: a build from before it says the setting was left out and opens those
  panels docked.
- Collapsed tab groups are preserved but drawn open on the desktop.
- As-of support is only as deep as each source. Terms use the bitemporal read from
  [ADR-034](034-bitemporal-security-master-terms.md). Panels whose source cannot answer for a date say so.

## Evidence

- `tests/Meridian.Ui.Tests/Services/PanelWorkspaces/`: document, context, editing, storage, sync and loaders.
- `src/Meridian.Ui/dashboard/src/features/panel-workspaces/*.test.*`: the same rules, plus the research
  flow and keyboard use.
- `tests/Meridian.Wpf.Tests/`: `PanelDockLayoutTests` and `PanelWorkspaceViewModelTests` (Windows only).

All evidence uses synthetic data.
