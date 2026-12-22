# Component architecture and governance

DS-01 gives developers one canonical identity for each portable export and a way to locate its native projections. The [family registry](../api/README.md) links each identity to the published source and documents the reviewed browser and desktop implementations. The [architecture guide](ARCHITECTURE.md) covers the package build and distribution.

## Ownership and dependency direction

| Layer | Owns | Existing source |
| --- | --- | --- |
| Foundations | Color, type, spacing, density, elevation, and reusable formatting contracts | [Portable tokens](../tokens/README.md), [browser token bridge](../../src/Meridian.Ui/dashboard/src/design-system/tokens.ts), [WPF theme tokens](../../src/Meridian.Wpf/Styles/ThemeTokens.xaml) |
| Primitives | Focus, naming, sizing and basic input behavior for one interaction | [Portable core](../components/README.md), [browser Button and Badge](../../src/Meridian.Ui/dashboard/src/design-system/primitives), [WPF control styles](../../src/Meridian.Wpf/Styles/ThemeControls.xaml) |
| Composites | Compound interaction and rendering, such as tables, dialogs and status panels | [Portable DataGrid](../components/data/DataGrid.d.ts), [browser UI kit](../../src/Meridian.Ui/dashboard/src/components/meridian/ui-kit-primitives.tsx), [WPF dense grid](../../src/Meridian.Wpf/Workstation/Controls/DenseDataGridControl.xaml) |
| Financial | Display contracts for amounts, units, ledger basis, identity, provenance and comparison | [Portable accounting](../components/accounting), [browser accounting](../../src/Meridian.Ui/dashboard/src/components/accounting), [WPF ledger evidence control](../../src/Meridian.Wpf/Controls/LedgerAmountProofDrawer.xaml) |
| Analytics | Figures, visual encodings, interaction and data alternatives for evidence | [Portable charts](../components/charts), [browser charts](../../src/Meridian.Ui/dashboard/src/components/charts), [WPF trend panel](../../src/Meridian.Wpf/Controls/NavTrendPanel.xaml) |
| Workstation | Pane layout, navigation, session context and operator continuity | [Portable shell](../components/shell), [browser topbar adapter](../../src/Meridian.Ui/dashboard/src/components/meridian/workstation-topbar.tsx), [WPF workstation](../../src/Meridian.Wpf/Workstation) |
| Workflow patterns | Reusable sequences for discovery, inspection, decisions and recovery | [Pattern guidance](../guidelines/PATTERNS.md), [decision contract](../guidelines/DECISION_SEMANTICS.md), [reference compositions](../templates/README.md) |
| Platform adapters | Project a shared contract onto native React or XAML controls and resources | [Browser stable UI entry points](../../src/Meridian.Ui/dashboard/src/components/ui), [WPF styles and controls](../../src/Meridian.Wpf/README.md#key-folders-and-files) |
| Application features | Routes, queries, local state, permissions, view models, integration tests and scenarios for one operator workflow | [Browser Data Quality Watch](../../src/Meridian.Ui/dashboard/src/features/data-quality-watch), [WPF feature modules](../../src/Meridian.Wpf/Features) |

The public families describe the problem a component solves. The architecture layer describes its responsibility and dependency direction. Several portable source folders predate that distinction, so the registry classifies exports without moving their source paths or changing public names.

A browser foundation may use platform resources and reviewed presentation support. Primitives may consume foundations. Composites may consume primitives. Financial and analytical components may consume lower-level presentation. Workstation composition and workflow patterns may build on those layers. Platform adapters may project their contracts across the runtime boundary. Same-layer imports are allowed. New reusable browser code under `src/design-system` uses the owning layer directory. Existing native component folders retain their public entry points and are migrated when a feature supplies concrete evidence for the move.

Features receive data and commands from their application contracts and may compose the reusable layers. Features own their view models and queries. Route composition imports features. The dependency gate rejects imports from features into screens or other features. Put shared DTOs and services in their existing common owners. The server and shared service layers own authorization, financial calculations, persisted state, and eligibility. WPF and React each project these contracts through their own controls.

## Choose and extend a component

1. Search the [registry's native implementation table](../api/README.md#reviewed-native-implementations) by purpose, then find its `meridian.<Name>` entry in [families.json](../api/families.json). The entry names the layer, lifecycle, applicable portable states and platform availability. Its `sourceContracts` entry gives the portable declaration, guide and direct dependencies.
2. Read the selected platform's source and capability limits. An **available** mapping identifies an implementation or platform projection. Verify API and interaction differences in that source. **Unmapped** records an outstanding mapping review. Native availability requires a reviewed implementation source.
3. For a record browser, start with `meridian.DataGrid`. In React, use the existing `DenseDataTable` with stable row IDs, caller-owned columns, and an accessible name. In WPF, use `DenseDataGridControl` with its native table model and automation identifiers. Supply the same financial context and preserve missing, partial, and unavailable values. Selection, editing, virtualization and proof remain platform capabilities with their own contracts.
4. Put route requests, evidence projections and permission checks in the owning feature or shared service. Extend a reusable component when multiple real callers share the same contract. Keep a feature-specific branch beside its feature. Add or update accessibility and state evidence at the affected platform entry point.
5. Update the authored [component contracts](../api/component-contracts.json) for reviewed native mappings and explicit limitations. For portable changes, update the declaration, companion, public family, and regression coverage. Run the generators and gates below.

## Lifecycle

| State | Use | Transition evidence |
| --- | --- | --- |
| Experimental | Evaluate the contract in reference compositions or explicitly scoped adoption. Existing portable release candidates remain public under their published compatibility policy. | Assign a canonical identity and owner, document limits, and prove the relevant state, accessibility, and platform contracts before promoting. |
| Supported | Use the declared contract within its documented capabilities. Check each platform's availability before adopting it. | Update affected consumers and coverage when the contract changes. Apply Level 2 review to financially consequential changes. |
| Deprecated | Keep existing callers working during migration. Start new work with the named successor or direct adapter import. | Record the replacement, migration instructions, and removal criterion. Verify the migration on the affected platforms. |
| Retired | Use the recorded replacement and upgrade steps. | Verify public entry points and maintained consumers before removal. Keep the retired identity and release in the registry. Set `source` to `null` when the retained migration source is removed. The package gate prevents retired names from returning to the public namespace. |

The native `primitives.tsx` compatibility barrel illustrates a completed retirement. It was deprecated while the stable browser Button and Badge entry points moved to their owning modules and the shell, navigation rail and topbar moved to `masthead.tsx`, `nav-rail.tsx` and `trust-strip.tsx`. Once no production importer remained and open pull-request branches were checked for new imports (rule 13), the file was removed and its registry entry became `retired`, keeping its identity, path, replacement and `retiredIn`. The browser `modal.tsx` and `gauge.tsx` adapters were retired the same way: they projected the portable `Modal` and `Gauge` exports retired in 2.0 and 1.24, and point to `meridian.Dialog` and `meridian.ProgressBar`. The registry generator rejects a retired browser module whose file still exists. The portable `DenseDataTable` retirement maps to `DataGrid`. The similarly named native React `DenseDataTable` is the browser projection and remains supported at its existing entry point.

An export's lifecycle is set in its authored contract (`lifecycle`), defaults to experimental for release-candidate portable exports and supported otherwise, and is validated by the family generator: a deprecated export must carry a successor, instructions and a removal condition, and its successor must be supported; a retired name must stay off the namespace.

## Gates

Run these commands from the repository root.

```sh
npm --prefix src/Meridian.Ui/dashboard run check:workstation
npm --prefix src/Meridian.Ui/dashboard run ratchets
python3 'Meridian Design System/scripts/generate_families.py' --write
python3 'Meridian Design System/scripts/validate_release.py'
npm --prefix 'Meridian Design System' run build:check
```

The browser build checks the TypeScript dependency graph and display policy. The dependency check follows aliases, paths, re-exports, dynamic references and type imports. The display rules cover production rendering and feature code, so moving a table from a screen into a nested feature or component keeps it under governance. Existing debt is recorded by file and, where available, by rule and occurrence. Remove resolved exceptions without granting broader ones.

The dependency gate classifies every browser source file into a layer before it checks an edge, so a relocation cannot change which rule applies:

| Browser path | Layer |
| --- | --- |
| `design-system/tokens.ts`, `fonts.css`, `label-case.ts`, `components/operations/inject-style.ts` | foundations |
| `design-system/primitives/*`, other `design-system/*` modules | primitives |
| `components/ui/*`, the Concrete data furniture in `components/data/*`, the shared dense table and inspector in `components/meridian/*` | composites |
| `components/accounting/*`, `components/operations/*` | financial |
| `components/charts/*` | analytics |
| `design-system/masthead.tsx`, `nav-rail.tsx`, `trust-strip.tsx` | workstation |
| `design-system/assets.ts`, `design-system/primitives.tsx` | adapters |
| `features/<name>/*` | that feature |
| `screens/*` | screen |
| everything else (`lib/*`, `components/meridian/*`, `types/*`, `hooks/*`) | application |

A reusable layer may import only the layers beneath it, presentation support (`lib/utils`, `lib/format`, `lib/local-date`, `lib/exact-decimal` and their siblings) and resources. A feature may import reusable layers and application code but never a screen or another feature. The `components/accounting` and Concrete `components/data` files that still reach into application APIs, the Accounting screen view-model or KPI context are recorded in `scripts/workstation-dependencies.baseline.json` with the move each entry needs; the gate fails when any of them gains a new upward edge and when a recorded edge is resolved but still listed.

The same gate reads the `compatibility` section of [component-contracts.json](../api/component-contracts.json). A browser module recorded there as **deprecated** may keep its existing importers, each listed in the baseline, but any new importer fails with the recorded replacement. That is how a deprecation becomes enforceable rather than advisory: the registry entry names the successor, the baseline names the remaining callers, and the removal condition is met when the baseline holds none. The typography floor already searches the application source. The portable build audits resolved component module inputs and the offline governance scanner walks nested components. The existing desktop architecture scan checks upward references from shared workstation controls and tables to application features, views and shell namespaces. See [the repository validation tools](../../tools/README.md).

## DS-01 pilot

At `23a5c7cde3`, the seven browser roots and WPF feature modules already had product ownership. The nine portable families were primarily export views. The browser had stable native adapters alongside a mixture of reusable components and app-owned controls under shared-looking directories. The WPF inventory and architecture tooling provided leads without a portable-to-native identity crosswalk. The repo already had asset synchronization, token parity and generated compatibility evidence. DS-01 builds on those paths and retains the release-specific compatibility snapshot as historical evidence. Its review hashes apply to the captured source revisions.

The pilot uses **Data → Storage assurance → Quality watch** at `/workstation/data/assurance`. The route still composes the feature. Its responses come from the `/api/quality/*` rollups in `DataQualityEndpoints`. Gap detail remains scoped to the selected symbol and UTC date. Cross-provider tolerance previews and saves continue through `CrossProviderToleranceEndpoints`; the endpoint owns permission, validation and audited application of the policy. The shell-wide dropped-events request has its own shared API client. Configuration-change DTOs live in shared browser contracts so the quality feature can report retained-vs-applied status without importing the Settings screen.

The feature has one query for the nine parallel reads. It publishes one snapshot with ordered failure labels, retains previous values while refreshing, and discards an aborted result. It continues to use the canonical dense table, status banner, button and evidence inspector. Tests cover populated and empty records, unavailable versus partial reads, global refresh, scope and focus, and tolerance preview and save. Native Windows behavior and live-provider operation require their own verification.

The active PR review covered 15 open PRs. Treasury and backtest composition, NAV headline, options observation, strategy discovery and bond analytics changes supplied overlap constraints. The pilot avoided those feature source paths.

## DS-01 increment 2 — private-capital lifecycle

The second migration moves the family-office **Private-capital lifecycle** panel to `src/features/private-capital-lifecycle/`. The route in `family-office-screen.tsx` still composes the panel with the same props, and the `/api/private-capital/*` read, preview, register and accept requests keep their authoritative-only options; the records API client, the view-model and both test files moved with the panel. The move removed one duplicate: `PrivateCapitalLifecycle`, a second rendering of the same five balances over `CapitalCommitment` rows that no screen imported, together with its own metric vocabulary, grouping and row-key helpers. The feature now has one view-model with one measure list (`capitalMeasures`), used by the panel and asserted by its tests. `types/private-capital.types.ts` stays in the shared DTO owner because the issuer-side `private-capital.api.ts` workflow also reads it.

The registry grew from 11 to 77 reviewed native mappings in the same increment: the browser form, overlay, navigation, table-furniture, chart, evidence and accounting modules now have canonical identities with capabilities, accessibility, financial semantics and limitations, and the WPF empty-state, freshness, evidence-link, section-header, metric, inspector, diagnostics and health-badge controls are mapped where their summaries match. Unmapped WPF entries are outstanding reviews, not missing functionality.

