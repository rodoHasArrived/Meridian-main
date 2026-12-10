# Meridian Design System

<p align="center">
  <img src="assets/brand/meridian-lockup.svg" alt="Meridian Datum and Field mark with the Meridian wordmark" width="520">
</p>

<p align="center">
  <strong>Programmed Institutionalism.</strong><br>
  Visual language, browser components, and reference workflows for Meridian's
  operational-finance and trading workstations.
</p>

<p align="center">
  <a href="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/design-system-package.yml"><img src="https://github.com/rodoHasArrived/Meridian-main/actions/workflows/design-system-package.yml/badge.svg?branch=main" alt="Design-system package checks on main"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-2E7655" alt="MIT license"></a>
</p>

<p align="center">
  <a href="#try-it-in-one-command">Try the preview</a> ·
  <a href="#what-works-today">What works today</a> ·
  <a href="#architecture">Architecture</a> ·
  <a href="#getting-started">Getting started</a> ·
  <a href="#documentation">Documentation</a> ·
  <a href="#project-status-and-roadmap">Status and roadmap</a>
</p>

## What is the Meridian Design System?

The design system supplies tokens, reusable browser components, and synthetic
reference workflows for financial work. It gives a screen a consistent way to
present its account and period, amounts and units, source evidence, unresolved
conditions, and available actions.

This package supports designers exploring a workflow, developers implementing
components, and reviewers checking what a screen communicates. Meridian's browser
and Windows workstations apply the same visual language through their own runtime
implementations. The [project README](../README.md) describes the complete product;
the [integration map](#architecture) below explains this package's place in it.

### Why this design system?

| Principle | What it means in practice |
| --- | --- |
| **Keep financial meaning visible** | Values carry currency or unit, accounting basis, time, data condition, and evidence. See [numeric authority](guidelines/NUMERIC_AUTHORITY.md) and the [value envelope](guidelines/VALUE_ENVELOPE.md). |
| **Make dense work readable** | Paper, plate, and well surfaces; restrained color; tabular figures; explicit density; and consistent table and chart contracts support operational screens. |
| **Preserve context through a workflow** | Composition patterns keep entity, account, book, period, selection, and evidence visible through drilldown and return. |
| **Show what an action can establish** | Eligibility, instruction state, and unresolved outcomes have explicit presentation rules. The consuming application owns authorization, calculation, and persistence. |
| **Make the package inspectable** | Source, declarations, maturity records, specimens, generated inventories, and scoped validation describe the contract behind each export. |

## How the workflow connects

Package composition joins visual rules with component contracts, then uses the
runtime appropriate to the chosen preview. The two paths below describe synthetic
package workflows; native application integration is covered in [Architecture](#architecture).

```mermaid
flowchart TB
    accTitle: Compose and check a design-system workflow
    accDescr: Guidelines and tokens combine with public component contracts to inform a composition. The composition uses the built bundle in an ordinary preview or in a reference template with its Design Component host. Both paths require relevant checks and recorded evidence.
    RULES["Guidelines and tokens"] --> COMPOSE["Components and shell"]
    CONTRACTS["Contracts and maturity"] --> COMPOSE
    COMPOSE --> BUNDLE["Bundle and styles"]
    COMPOSE --> TEMPLATE["Reference template"]
    BUNDLE --> PREVIEW["Smoke page and specimens"]
    BUNDLE --> HOST["Design Component host"]
    TEMPLATE --> HOST
    PREVIEW --> CHECK["Relevant checks and evidence"]
    HOST --> CHECK
```

Use the [guidelines](guidelines/README.md) and component declarations to compose a
screen. Ordinary previews use the bundle with the documented runtime; reference
templates additionally need their host, scaffold, and helpers. Each path needs the
checks appropriate to its behavior. See [Getting started](docs/GETTING_STARTED.md)
and the [template guide](templates/README.md) for the dependencies and commands.

## Application experience

Choose a reference composition by the operator's task, then inspect the visual
and content contracts that give it meaning.

### Products / surfaces

These are **reference templates with synthetic data**, not proof that the matching
product workflow is implemented or connected. The [manifest](_ds_manifest.json)
lists supported entries; [template eligibility](api/template-eligibility.json)
also tracks retained entries for review.

| User task | Reference composition |
| --- | --- |
| Monitor a portfolio | [Dashboard workstation](templates/dashboard-workstation/) |
| Search and inspect securities | [Security Master registry](templates/security-master-registry/) |
| Investigate charts and supporting data | [Analytical workbench](templates/analytical-workbench/) and [charting workstation](templates/charting-workstation/) |
| Review books, journals, and account balances | [Accounting workstation](templates/accounting-workstation/) |
| Follow a reconciliation into a proposed journal | [Reconciliation](templates/reconciliation/) and [books loop](templates/books-loop/) |
| Form and compare strategies | [Strategy formation](templates/strategy-formation/), [run views](templates/strategy-runs/), and [governance](templates/strategy-governance/) |
| Inspect orders and market observations | [Trading desk](templates/trading-desk/) |
| Assemble and deliver reports | [Report library](templates/report-library/), [report pack](templates/report-pack/), and [scheduler](templates/report-scheduler/) |
| Start a new composition | [Blank workstation](templates/blank-workstation/) |

### Visual foundations

**Programmed Institutionalism** uses a paper → plate → well hierarchy, fine rules,
restrained motion, and dense operational layouts. The package's light roles are
paper canvas `#F2F0EB`, plate `#F8F7F3`, well `#FCFBF8`, and graphite chrome
`#29323A`. Terracotta `#C56343` carries brand/scenario meaning; blue interaction
roles carry focus and selection. Loss, error, readiness, and data condition retain
their own labeled semantics. Use tokens in implementation, rather than copying
these reference values.

[Visual foundations](guidelines/VISUAL_FOUNDATIONS.md), [token reference](guidelines/TOKEN_REFERENCE.md),
and [visualization grammar](guidelines/VISUALIZATION_GRAMMAR.md) define the details.
Use IBM Plex Sans for prose and IBM Plex Mono/tabular figures for financial data
and identifiers. Density, typography, and contrast modes are explicit contracts;
see [Getting started](docs/GETTING_STARTED.md#styling-tokens-and-density) for the
actual HTML attributes and component props. Native application typography and
accessibility checks remain part of the consuming application's validation.

Surfaces remain flat, with fine borders and restrained corner radii. Reserve
floating elevation for menus and overlays. Charts retain units, comparison basis,
source time, and accessible data alternatives. Keep uncertainty distinct from
missing, stale, partial, or failed observations.

### Content fundamentals

Use concise, sentence-case labels that identify the object, action, scope, and
outcome. Give actionable reasons for unavailable commands and incomplete data.
[Content fundamentals](guidelines/CONTENT_FUNDAMENTALS.md) and
[numeric authority](guidelines/NUMERIC_AUTHORITY.md) define package copy and formatting.

`Format`/`FormatProvider` supply locale, currency, and precision; `LocalDate`
handles calendar dates. Name the time role rather than labeling every timestamp
“date.” Preserve currency, unit, accounting basis, and missing-versus-zero meaning.
Avoid promoting a displayed receipt, calculated tie, or successful HTTP response
into a claim of approval, final settlement, or independent verification.

### Iconography

Use the line icons in [assets/icons](assets/icons/README.md) for stable module and
action meanings. Pair unfamiliar or consequential icons with text. The
[iconography guide](guidelines/ICONOGRAPHY.md) owns sizing and usage; the native
workstation's [asset map](../src/Meridian.Ui/dashboard/src/design-system/assets.ts)
owns its workspace-to-icon mapping.

### Fonts

The package self-hosts **IBM Plex Sans** and **IBM Plex Mono** through
[tokens/fonts.css](tokens/fonts.css); font binaries and OFL licenses live under
`assets/fonts/`. The native dashboard projects the package TTF sources to WOFF2
and checks their recorded provenance through its asset-sync script. Preserve the
font declarations, files, and licenses when distributing either surface.

## What works today

This table describes the available package and integration surfaces. The current
manifest census is generated under [Status and roadmap](#project-status-and-roadmap);
export maturity and dated validation evidence retain their own scopes.

| Area | Available surface | Scope and source |
| --- | --- | --- |
| Visual foundations | Tokens, themes, density, typography, print, brand, and icons | [Token reference](guidelines/TOKEN_REFERENCE.md) and [assets](assets/brand/README.md) define their usage. |
| Browser components | Shared primitives, tables, analytical figures, domain components, and shell | [Component inventory](#component-inventory), declarations, and [family maturity](api/families.json) identify the public contract. |
| Reference workflows | Specimens and composed financial workstations | [Templates](templates/README.md) use synthetic data and host dependencies; they demonstrate package interactions. |
| Native browser workstation | TypeScript/React adapters, native styles, and projected assets | The [dashboard](../src/Meridian.Ui/dashboard/README.md) owns routes, runtime behavior, and service integration. |
| Windows workstation | XAML styles and native controls | [WPF](../src/Meridian.Wpf/README.md) owns desktop behavior and parity evidence. |
| Package tooling | Reproducible build, inventories, validation, and export | The [script reference](scripts/README.md) explains each command and the limits of its result. |

## Architecture

The package supplies a portable browser distribution and assets that the native
application can project. The browser and Windows workstations own their UI
implementations and consume shared application contracts.

```mermaid
flowchart TB
    accTitle: Package and workstation integration boundaries
    accDescr: Browser components and tokens produce the portable bundle and styles for preview and template hosts. An asset synchronization step projects brand and font assets to the native React workstation. Visual rules guide both native clients, which consume shared APIs and read models through their own implementations.
    subgraph PACKAGE["Design-system package"]
        TOKENS["Tokens and visual rules"]
        MODULES["Browser components"]
        ASSETS["Brand and font assets"]
    end
    TOKENS --> BUNDLE["Bundle and styles"]
    MODULES --> BUNDLE
    BUNDLE --> HOSTS["Preview and template hosts"]
    ASSETS -->|"Asset sync"| WEB["Native React workstation"]
    TOKENS -.->|"Visual guidance"| WEB
    TOKENS -.->|"Visual guidance"| WPF["WPF workstation"]
    WEB -->|"Uses"| API["Shared API and read models"]
    WPF -->|"Uses"| API
```

Solid arrows show build outputs, asset projection, or API consumption. Dotted
arrows show visual guidance. The native clients each require their own interaction,
accessibility, and integration verification. The [architecture guide](docs/ARCHITECTURE.md)
expands the build and runtime dependencies. [Component architecture and governance](docs/COMPONENT_GOVERNANCE.md) defines ownership, the native implementation lookup, and lifecycle transitions.

### Sources

The [Meridian monorepo](https://github.com/rodoHasArrived/Meridian-main) contains
three related implementation surfaces:

| Surface | Source and integration boundary |
| --- | --- |
| This browser package | `tokens/`, `components/`, and the manifest define the portable export. The bundle exposes `window.MeridianDesignSystem_205d17` and expects the consumer's React global. |
| Native browser workstation | [src/design-system](../src/Meridian.Ui/dashboard/src/design-system) contains TypeScript/React adapters. [assets.ts](../src/Meridian.Ui/dashboard/src/design-system/assets.ts) identifies the package/version bridge; [sync-design-system-assets.mjs](../src/Meridian.Ui/dashboard/scripts/sync-design-system-assets.mjs) projects assets and font provenance. The app owns its native styles, components, routes, and backend integration. It does not load this package's prototype bundle or a second React runtime. |
| WPF workstation | [Meridian.Wpf](../src/Meridian.Wpf/README.md) and its [Styles](../src/Meridian.Wpf/Styles) own XAML resources and desktop behavior. Browser package checks do not establish Windows, keyboard, or workflow parity. |

Both product workstations use shared service/read-model layers. Product scope is
owned by the [Meridian Design Document](../docs/product/meridian-design-document.md);
current implementation and verification come from source and tests. The visible
product workspaces are **Trading, Portfolio, Accounting, Reporting, Strategy, Data,
and Settings**. Older template-suite labels are not an alternative product navigation contract.

## Getting started

### Try it in one command

For a quick preview, run from this package directory:

```bash
python3 -m http.server 4174 --bind 127.0.0.1
```

Open [the smoke page](http://127.0.0.1:4174/tests/smoke.html) or
[the gallery](http://127.0.0.1:4174/tests/gallery.html). The smoke page uses the
included preview runtime. Opening a `.dc.html` file without its Design Component
host does not establish that the template works. Follow [Getting started](docs/GETTING_STARTED.md)
for dependency installation, component examples, and the native workstation path.

### Start here

| Task | Starting point | What you get |
| --- | --- | --- |
| Preview the package | [Getting started](docs/GETTING_STARTED.md), then [smoke page](tests/smoke.html) or [specimen gallery](tests/gallery.html) over local HTTP | An ordinary HTML bundle preview and a searchable catalogue. Individual cards may have additional runtime dependencies. |
| Build a reference workflow | [Template guide](templates/README.md) and [screen examples](templates/PRODUCTION_SCREENS.md) | Synthetic `.dc.html` compositions with the Design Component host, scaffold, and shared fixture helpers. |
| Work on Meridian's browser UI | [Dashboard README](../src/Meridian.Ui/dashboard/README.md) and [browser development guide](../docs/engineering/web-development.md) | The native React/TypeScript application, its shared API contracts, and its fixture development mode. |
| Add or fix a package component | [Contributing](CONTRIBUTING.md), [architecture](docs/ARCHITECTURE.md), and [script reference](scripts/README.md) | Source ownership, public contracts, generated-file boundaries, and validation commands. |
| Upgrade or hand off an export | [Upgrading](docs/UPGRADING.md), [export guide](docs/EXPORT_4_3_0.md), and [local patches](docs/LOCAL_PATCHES.md) | Consumer changes, reproducible packaging, and regressions that must survive a re-export. |

### Compilation & consumption

Run `npm ci`, `npm run build`, and `npm run build:check` from this package directory
to reproduce the browser distribution using [package.json](package.json) and its
lockfile. [Architecture](docs/ARCHITECTURE.md) describes the peer/runtime boundary;
[Contributing](CONTRIBUTING.md) describes metadata and release checks.

The component bundle uses the consumer's React instance and injects component
CSS. `styles.css` loads the token, base, mode, and print styles. The included
`_preview_runtime.js` is for standalone previews; an existing React application
must not acquire another runtime by loading it.

Templates use the Design Component host, generated scaffold, shared helpers, and
synthetic stores. Copying only a `.dc.html` file is insufficient. Use the
[template guide](templates/README.md) for the dependency closure, then connect real
application behavior through the application's owning contracts and services.
The native Meridian dashboard uses its own adapters; follow its README rather
than replacing the app with a template or injecting the portable bundle.

## Project status and roadmap

<!-- release:generated:begin -->
**Declared stable package · 4.3.0 · last stable 4.3.0 · 2026-09-10**

> `release.json` declares this package **4.3.0 · stable**. Identity is rendered by `scripts/release_identity.py`. Upstream release evidence: `docs/QA_REPORT_4.3.0.md`; 2 deferred item(s): NVDA + VoiceOver announcement/verbosity journeys (tests/BROWSER_TEST_PLAN.md — every row marked announced/read); Firefox / WebKit half of the browser matrix (Chromium keyboard + ARIA + responsive run: tests/A11Y_RUN_4.3.0.md). These deferrals remain explicit in the declared channel.
> The declared channel and upstream QA describe that release; they do not certify later working-tree additions or a consuming application. Validate the current export separately.

> **Census** (generated from `_ds_manifest.json`): **351 exports across 210 modules** in 8 domains · 135 specimen cards · 30 templates · 743 tokens · 11 themes · 28 export(s) at release-candidate maturity (`api/families.json`).
<!-- release:generated:end -->

### Release and evidence

The generated block above identifies the declared package release and current
manifest census. It is not a certification of every later change in this checkout.

| Question | Authoritative source |
| --- | --- |
| What version/channel is declared? | [release.json](release.json); rendered by [release_identity.py](scripts/release_identity.py) |
| What is publicly exported or published in the catalogue? | [_ds_manifest.json](_ds_manifest.json); generated inventories in this README and [Metrics](docs/METRICS.md) |
| What props and behavior does an export implement? | Its `.d.ts`, source module, companion `.prompt.md`, and regression coverage under [components](components/README.md) and [tests](tests/README.md) |
| Which exports are stable, candidate, or compatibility APIs? | [Family and maturity registry](api/families.json), explained in [api/README.md](api/README.md) |
| What changed after the declared release? | [Unreleased changelog](CHANGELOG.md#unreleased--work-after-430) and [local patch ledger](docs/LOCAL_PATCHES.md) |
| What was previously exercised? | Dated [release QA](docs/QA_REPORT_4.3.0.md), [integration/export audit](docs/AUDIT_4_3_0.md), and their named revisions and scopes |
| What must be checked for a new handoff? | [Export guide](docs/EXPORT_4_3_0.md), [test guide](tests/README.md), and the commands actually run against that source revision |

The `4_4` documents describe package increments and remaining proposals; they do
not declare a 4.4 release. [Semantic safety](docs/SEMANTIC_SAFETY_4_4.md) records
implemented package increments A/B and proposed increment C.
[Suite cohesion](docs/SUITE_COHESION_4_4.md) records the synthetic template suite's
navigation, identity, and preference work. Neither document certifies server
persistence, posting authority, live trading, or WPF parity. Earlier release
narratives remain in the [documentation index](docs/README.md) and [changelog](CHANGELOG.md).

For product priorities, use the [project roadmap](../docs/roadmap/README.md) and
[product design charter](../docs/product/meridian-design-document.md). Package
increment notes and proposals explain their local design scope; the repository
registries own product delivery status.

## Engineering quality and governance

Use the [test guide](tests/README.md) to select source, type, regression, and
browser checks for the change. [Package CI](../.github/workflows/design-system-package.yml)
reports package integrity and release-governance results; the repository's
[validation and evidence map](../docs/testing/validation-evidence-map.md) explains
the wider application gates. A passing package check has the scope of that check.

Record the source revision, commands, outcomes, and meaningful deferrals for a
handoff. The [export guide](docs/EXPORT_4_3_0.md) shows the build, check, and archive
workflow. Historical QA remains dated evidence, and [Conformance](guidelines/CONFORMANCE.md)
defines the design rules and their validation limits.

### Core patterns & rules

- **Choose a coherent composition.** `ScreenComposition`, `WorkspaceContextBar`,
  and `WorkstationShell` establish the work plane, context, and navigation.
  `DataGrid`, `Figure`, and `ValueEnvelope` support reusable presentation patterns;
  family maturity remains explicit in [api/families.json](api/families.json).
- **Carry financial meaning.** Display amount, currency/unit, basis, relevant
  dates, condition, and supporting evidence together. Missing inputs cannot prove
  a tie-out; balanced arithmetic alone does not permit posting. The server owns
  financial calculation, permissions, approval, and persistence in an integrated app.
- **Make commands accountable.** `ActionEnvelope` distinguishes in flight,
  landed, unlanded, and rejected. An uncertain result retains its instruction
  identity for reconciliation/retry; `ActionGuard` and declaration panels do not
  replace server authorization. Inspect [action semantics](guidelines/ACTION_SEMANTICS.md)
  before wiring an external mutation.
- **Preserve operator context.** Keep entity/account/book, period, selected record,
  and evidence context through drilldown and return. Treat stale, partial, failed,
  empty, and read-only outcomes explicitly; do not silently replace retained data
  with a fabricated zero or success.
- **Test the interaction.** Editing, selection, sorting, and keyboard behavior
  depend on the selected component's contract and configured capabilities.
  A static catalogue check or screenshot is not an interaction test.
- **Keep environment visible.** Live, Paper, and Fixture labels communicate the
  declared environment. A fixture badge or template control does not authorize a
  product environment switch.
- **Export the context.** Print/report output should retain scope, units, source
  time, and unresolved conditions. [Print patterns](guidelines/PATTERNS.md) and
  [report-pack](templates/report-pack/) supply package examples.

## Documentation

### Documentation & guides

The [developer documentation index](docs/README.md) groups active guides,
implemented package increments, proposals, and historical evidence. The
[guideline index](guidelines/README.md) routes design decisions to their owners.
Start with these recurring contracts:

| Need | Guide |
| --- | --- |
| Choose components and compose a screen | [Patterns](guidelines/PATTERNS.md), [workstation blueprint](docs/WORKSTATION_BLUEPRINT.md), [operating language](guidelines/OPERATING_LANGUAGE.md) |
| Carry scope, evidence, and financial meaning | [Object model](guidelines/OBJECT_MODEL.md), [value envelope](guidelines/VALUE_ENVELOPE.md), [time semantics](guidelines/TIME_SEMANTICS.md) |
| Build tables and analytical figures | [Tabular contract](guidelines/TABULAR_CONTRACT.md), [visualization grammar](guidelines/VISUALIZATION_GRAMMAR.md) |
| Present eligibility and command outcomes | [Decision semantics](guidelines/DECISION_SEMANTICS.md), [action semantics](guidelines/ACTION_SEMANTICS.md), [adapter semantics](guidelines/ADAPTER_SEMANTICS.md) |
| Preserve usability across states | [State patterns](guidelines/STATES_AND_ANTIPATTERNS.md), [accessibility](guidelines/ACCESSIBILITY.md), [session continuity](guidelines/SESSION_CONTINUITY.md) |
| Validate a change | [Conformance rules](guidelines/CONFORMANCE.md), [test guide](tests/README.md), [contribution workflow](CONTRIBUTING.md) |

## Contributing

Start with [Contributing](CONTRIBUTING.md) to choose the owning surface and follow
the component, token, or template workflow. Its diagram shows the edit, regeneration,
check, and review loop. Use the [script reference](scripts/README.md) for exact tool
responsibilities and [Architecture](docs/ARCHITECTURE.md) for source boundaries.

Repository contributions follow the [solo-developer workflow](../docs/ai/solo-developer-workflow.md)
and [PR template](../.github/pull_request_template.md). Select proportionate checks,
refresh the generated views, and report the evidence with the change.

<details>
<summary><strong>Repository map and package files</strong></summary>

### Repository map

| Location | Responsibility |
| --- | --- |
| [styles.css](styles.css), [tokens/](tokens/README.md) | Ordered CSS entry, visual tokens, theme/density modes, print, and font declarations |
| [components/](components/README.md) | `core`, `data`, `charts`, `accounting`, `trading`, `operations`, `decision`, and `shell` source modules and contracts |
| [templates/](templates/README.md) | Reference compositions, supported entry points, shared scaffold and fixture state |
| [guidelines/](guidelines/README.md) | Visual, content, interaction, numeric, temporal, tabular, and accessibility contracts |
| [docs/](docs/README.md) | Setup, architecture, migration, export, design rationale, and historical evidence |
| [api/](api/README.md) | Family/maturity metadata, eligibility, and source-bound compatibility evidence |
| [scripts/](scripts/README.md), [tests/](tests/README.md) | Maintained generators, source/governance checks, browser harnesses, and regressions |
| [assets/brand/](assets/brand/README.md), [assets/icons/](assets/icons/README.md), `assets/fonts/` | Brand marks, line icons, self-hosted fonts, and their licenses |

### Index — root manifest

The root [SKILL.md](SKILL.md) is an agent entry point. [index.html](index.html)
and [thumbnail.html](thumbnail.html) are package presentation assets.
[github.md](github.md) records the source association. [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)
and [LICENSE](LICENSE) identify the distribution's notices.

`_ds_bundle.js`, `_preview_runtime.js`, `_preview_jsx.js`, and `release-build.json`
are build outputs. `_ds_manifest.json` carries the public contract and generated
metadata; `_adherence.oxlintrc.json` and `support.js` are retained compiler/host
artifacts. Use the owning tools described in [Contributing](CONTRIBUTING.md);
do not repair a generated artifact by editing its output directly.

</details>

<details>
<summary><strong>Generated component inventory</strong></summary>

## Component inventory

<!-- inventory:generated:begin -->
**210 modules across 8 domains → 351 exported symbols** on `window.MeridianDesignSystem_205d17` — this census is generated from `_ds_manifest.json` by `scripts/generate_inventory.py` (run with `--write` after adding a component; CI fails on drift). Per-component one-liners live in each `<Name>.prompt.md`, when-to-reach-for guidance in `guidelines/PATTERNS.md`, the domain map in `components/README.md`.

### `core/` — 69 modules · 127 exports

`Accordion` · `AsyncCombobox` · `Badge` · `Breadcrumb` · `Button` · `Callout` · `Capsule` → `Capsule` + `CapsuleBody` + `CapsuleFooter` + `CapsuleHeader` · `Checkbox` → `Checkbox` + `Toggle` · `Combobox` · `CommandPalette` · `ContextMenu` · `ContinuityFrame` → `ContinuityFrame` + `ContinuityStatus` · `DatePicker` · `DateRangePicker` · `Datum` → `Datum` + `DatumGroup` · `Delta` · `DensityToggle` · `Dialog` → `Dialog` + `DialogBody` + `DialogFooter` + `DialogForm` + `DialogHeader` · `Disclosure` → `DETAIL_LEVELS` + `DetailDial` + `DetailOnly` + `Disclosure` + `DisclosureHooks` + `DisclosureProvider` + `DisclosureRegion` + `DisclosureResidue` · `Drawer` → `Drawer` + `DrawerBody` + `DrawerHeader` · `ErrorBoundary` · `Eyebrow` · `FileUpload` · `Flex` · `Form` → `Form` + `FormDivider` + `FormGrid` + `FormRow` + `FormSectionLabel` · `FormField` · `FormValidation` → `FieldInput` + `FormErrorSummary` + `FormValidation` · `FormatProvider` → `Format` + `FormatHooks` + `FormatProvider` + `NEGATIVE_STYLES` · `FreshnessIndicator` → `ConnectionDot` + `FreshnessIndicator` · `Grid` · `HotkeysProvider` · `Input` · `InstrumentChip` · `Kbd` · `LocalDate` → `LocalDate` + `LocalDateText` · `MaterialityAssessment` → `MaterialityAssessment` + `MaterialityBadge` · `MultiSelect` · `NotificationCenter` · `NumberInput` · `ObjectModel` → `OBJECT_TYPES` + `ObjectHeader` + `ObjectHooks` + `ObjectModel` · `ObjectScope` → `ANALYTICAL_SCOPES` + `ObjectScope` + `ObjectScopeProvider` + `ScopeHooks` + `ScopeMark` + `ScopeMismatch` + `ScopedValue` · `ObjectTrail` → `ObjectTrail` + `ObjectTrailList` + `ObjectTrailProvider` + `TrailHooks` · `PanelSurface` · `Popover` · `ProgressBar` · `RadioGroup` · `Registry` → `DENSITY` + `Registry` + `RegistryTable` + `SEVERITY` · `SegmentedControl` · `Select` · `Slider` · `Spinner` · `SplitPane` · `Stack` · `StatusBanner` · `Stepper` · `StrategyModel` → `STRATEGY_FORMATION_STEPS` + `STRATEGY_LIFECYCLE` + `StrategyModel` · `Tabs` → `TabPanel` + `Tabs` · `TagInput` · `TextArea` · `TimeContext` → `TIME_ROLES` + `TimeContext` + `TimeContextPanel` + `TimeContextProvider` + `TimeHooks` + `TimeRole` · `Timestamp` · `Toast` → `Toast` + `ToastProvider` · `Tooltip` · `TreeView` · `Validators` · `ValueAuthority` → `AuthorityChip` + `AuthorityPanel` + `AuthorityStack` + `ValueAuthority` · `format` → `GLYPHS` · `localDate` → `DOW` · `useFormState` → `FormHooks`

### `data/` — 22 modules · 39 exports

`BulkActionBar` → `BulkActionBar` + `BulkSelectCheckbox` · `ColumnChooser` · `ColumnManager` · `DataGrid` → `CELL_FORMATS` + `DataGrid` + `GRID_SCHEMAS` · `DataStateSwitch` · `EditableCell` · `EmptyState` · `EntitySummary` · `FilterBuilder` · `KeyValueGrid` · `LinkedSelectionProvider` → `LinkedSelectionProvider` + `LinkedSelectionTarget` + `SelectionHooks` · `MetricCard` · `OptimisticCell` → `OptimisticCell` + `OptimisticHooks` + `OptimisticProvider` + `OptimisticRowBar` · `Pagination` · `SavedViews` · `SelectionCompare` → `CompareSheet` + `CompareToggle` + `CompareTray` + `SelectionCompare` + `SelectionCompareHooks` + `SelectionCompareProvider` · `SelectionToolbar` · `Skeleton` → `Skeleton` + `SkeletonTable` · `TableHooks` · `Toolbar` → `Toolbar` + `ToolbarDivider` + `ToolbarGroup` + `ToolbarSpacer` · `VirtualizedList` · `WorksheetGrid`

### `charts/` — 40 modules · 51 exports

`AnalyticalField` · `AnalyticalFigure` → `AnalyticalFigure` + `AnalyticalFigureGrid` · `BarChart` · `CandleChart` · `CashFlowLadder` · `ChartAnnotations` · `ChartCard` · `ChartFrame` → `AXIS_FONT` + `AxisChip` + `ChartFrame` · `ChartTooltip` · `ComparisonPlate` → `ComparisonPlate` + `PlateGrid` · `ControlDependencyGraph` · `CorrelationHeatmap` · `CoverageMatrix` · `DepthChart` · `DistributionRange` · `DonutChart` · `DotMatrix` · `DrawdownChart` · `DurationContribution` · `EquityCurve` · `Figure` → `FIGURE_ROLES` + `Figure` + `FigureSet` + `GEOMETRIES` · `Histogram` · `IntervalBar` · `LineageGraph` · `MaturityLadder` → `MATURITY_BUCKETS` + `MaturityLadder` · `OwnershipGraph` · `PeerComparisonStrip` · `PnLCalendar` · `ScatterChart` · `ScenarioSelector` · `SmallMultiples` · `Sparkline` · `TimeframeSwitcher` → `AsOfControl` + `TimeframeSwitcher` · `TraceChart` · `Treemap` · `WatchlistStrip` · `WaterfallChart` · `YieldCurve` · `useChartCrosshair` → `ChartCursor` + `ChartCursorSync` · `viz` → `Fmt` + `ROLES`

### `accounting/` — 27 modules · 32 exports

`AccountTree` · `AccountingPeriodSelector` · `AgingTable` · `AllocationEditor` · `AmountCell` · `Assurance` → `ASSURANCE_STAGES` + `Assurance` + `AssuranceChip` + `CertificationMatrix` · `BasisBridge` · `BasisComparisonMatrix` · `CalculationTrace` · `CloseCalendar` · `CommitmentBar` · `FxRevaluationTable` · `IncomeSchedule` · `JournalEntryForm` · `LedgerTable` · `LifecycleRibbon` → `LifecycleLanes` + `LifecycleRibbon` · `Money` · `PostingImpactPreview` · `ReconciliationPanel` · `RollforwardMatrix` · `RollforwardTrace` · `ScheduleLadder` → `ScheduleLadder` + `ScheduleLadderSet` · `StatementTable` · `TaxLotTable` · `TieOutPanel` · `TrialBalance` · `VarianceCell`

### `trading/` — 6 modules · 6 exports

`Blotter` · `DepthLadder` · `FillsFeed` · `OptionChainTable` · `OrderTicket` · `TimeAndSalesTape`

### `operations/` — 33 modules · 68 exports

`ActionEnvelope` → `ACTION_STATES` + `ActionEnvelope` + `ActionEnvelopeProvider` + `ActionHooks` + `ActionStateChip` + `InstructionLedger` · `ActionGuard` → `ActionAvailability` + `ActionGuard` + `ActionGuardList` · `ActionQueue` → `ActionQueue` + `ActionQueueChip` + `QUEUE_RUNGS` · `AdapterDiagnostics` → `ADAPTER_POSTURES` + `AdapterDiagnostics` + `AdapterHooks` + `AdapterPostureChip` · `AnnotationLayer` → `AnnotationAnchor` + `AnnotationHooks` + `AnnotationLayer` + `AnnotationPanel` + `AnnotationProvider` · `AttestationPanel` · `CaseQueue` · `ChangeSetReview` → `ChangeReviewBar` + `ChangeSetDiff` + `ChangeSetHooks` + `ChangeSetProvider` + `ChangeSetReview` · `ClaimHeader` · `ConnectionState` · `DataCondition` → `DataCondition` + `DataConditionLegend` + `DataConditionValue` · `DecisionFlow` → `DecisionConsequenceBar` + `DecisionFlow` + `DecisionFlowProvider` + `DecisionFlowRail` + `DecisionFlowStage` · `DiffView` · `EventTimeline` · `EvidenceInspector` → `EvidenceInspector` + `EvidenceSection` + `ProvenanceTrace` · `EvidenceLink` · `EvidencePreview` · `GateRail` · `HandoverBrief` → `HandoverBrief` + `HandoverBriefChip` · `LogTail` · `ProvenanceChip` · `ReadinessPanel` · `ResolutionDrawer` · `SeverityBadge` · `SlaChip` · `SourceCoverageSummary` · `Status` · `StrategyRunModel` → `STRATEGY_RUN_AXES` + `StrategyRunModel` · `TrustStrip` · `ValidationIssueList` · `ValueEnvelope` → `AUTHORITIES` + `ENVELOPE_MARKS` + `EnvelopeCoherence` + `EnvelopeMark` + `EnvelopePanel` + `ValueEnvelope` · `VersionConflictNotice` · `WorkspaceSection`

### `shell/` — 10 modules · 21 exports

`GlobalSearch` · `NavRail` · `ReturnPath` · `ScreenComposition` → `ARCHETYPES` + `ScreenComposition` · `SessionControls` → `ReadOnlyBanner` + `RoleBadge` + `SessionControls` + `UserMenu` · `StatusBar` · `WorkspaceContextBar` → `WorkspaceContextBar` + `WorkspaceContextProvider` + `WorkspaceHooks` · `WorkspaceLayout` → `LayoutHooks` + `LayoutRegion` + `WorkspaceLayout` + `WorkspaceLayoutBar` + `WorkspaceLayoutGrid` + `WorkspaceLayoutProvider` · `WorkstationShell` · `WorkstationTopbar`

### `decision/` — 3 modules · 7 exports

`ConsequenceRail` → `CONSEQUENCE_KINDS` + `ConsequenceRail` · `DecisionSnapshot` → `DecisionSnapshot` + `DecisionSnapshotPanel` + `SnapshotHooks` · `EvidenceRail` → `EVIDENCE_SECTIONS` + `EvidenceRail`
<!-- inventory:generated:end -->

</details>

## License

The package is released under the [MIT License](LICENSE). IBM Plex fonts retain
their SIL Open Font License. Preserve [third-party notices](THIRD_PARTY_NOTICES.md),
font licenses, and distribution provenance when exporting or integrating assets.
