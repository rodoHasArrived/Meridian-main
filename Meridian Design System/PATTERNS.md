# Meridian — Patterns & Architecture Guide

How to choose and compose Meridian components. Grounded in the "Programmed Institutionalism" language:
light workstation, hairline structure, one accent, mono data, no decoration.

---

## The 3.1 coordination layer

Use these components when several surfaces need to behave as one instrument. Do not recreate their state models inside a workstation.

| Product need | Contract | Compose with |
| --- | --- | --- |
| Every view must share portfolio/entity, basis, period, as-of, currency, scenario, freshness, and lock state | `WorkspaceContextProvider` + `WorkspaceContextBar` | `WorkstationShell`, filters, exports, evidence rails |
| A committed row, mark, or graph node must synchronize across views | `LinkedSelectionProvider` + `LinkedSelectionTarget` | tables, `DurationContribution`, `ControlDependencyGraph`, `EvidencePreview` |
| A live surface becomes stale, partial, or offline after it has valid data | `ContinuityFrame` | `AnalyticalFigure`, tables, relationship views; keep last-known-good evidence mounted |
| A workspace needs replaceable modules without becoming a freeform card wall | `Capsule` | standard 144/240/336/432px modules, persisted collapse state, defined data contract |
| A consequential edit must be reviewed before save | `ChangeSetProvider` + `ChangeSetReview` | `VersionConflictNotice`, `PostingImpactPreview`, attestation or approval |

### Analytical context before controls

`WorkspaceContextBar` sits immediately below global chrome. It is not a filter toolbar: it states the frame in which every number is true. Context changes may invalidate a committed selection; reset or migrate the selection explicitly rather than leaving a row selected under a different entity or period.

### Hover previews; selection commits

A hover or focus may preview evidence. A click, Enter, or Space commits the selection through `LinkedSelectionProvider`. The committed value persists across refresh and may be serialized in the URL. Pointer position and uncommitted tooltips never persist.

### Degraded data retains evidence

After valid evidence has rendered, wrap it in `ContinuityFrame`. Stale, partial, delayed, offline, and recovering states add an explicit condition layer; they do not replace the evidence with a blank skeleton. Disable unsafe mutation, preserve read-only inspection, show snapshot time and coverage, and reconcile recovered data against the retained view.

### Proof before consequence

For accounting and close work, compose from smallest proof to largest consequence:

1. `VarianceCell` for tolerance-aware scan rows.
2. `CalculationTrace` for formula and source reconstruction.
3. `TieOutPanel` for independently derived values and residual.
4. `ChangeSetReview` for staged correction.
5. `PostingImpactPreview` for balanced journal, period gate, and downstream effects.
6. `AttestationPanel` for role-aware sign-off of an exact version.

`ResolutionDrawer` is the canonical exception rail; `EvidencePreview` and `SourceCoverageSummary` are its source layer. Full examples: `../docs/COORDINATED_COMPONENTS.md`.

## The operating language — adoption rules (3.2)

The six coordination primitives are a **language**, not a component list. `guidelines/OPERATING_LANGUAGE.md`
is the normative version — rule, test, and anti-pattern per primitive, plus the seven-point screen
checklist. The short form:

| The operator's question | Reach for | Never |
| --- | --- | --- |
| Where am I working? | `WorkspaceContextBar` once, under the chrome | A period or currency picker in a panel header |
| What is the one thing I mean? | `LinkedSelectionProvider`, named with `scope` | A row index in screen state that another panel reads |
| What is this measured against? | `Datum` inside the plot (`svg`), `to` for spans, `DatumGroup` when labels crowd | Terracotta as a default datum; a datum for model uncertainty |
| Is this evidence current? | `ContinuityFrame` with `since` | A skeleton or spinner where a number was |
| Is this figure complete? | `AnalyticalFigure`; `AnalyticalFigureGrid` for small multiples | A plot whose only label is its title |
| What is a workspace module? | `Capsule` on the xs/sm/md/lg ladder | A bare `PanelSurface` with a hand-built header |

**Restraint over coverage.** A screen adopts the primitives its job needs and no more. Investigate
surfaces usually want all six; Start and Admin surfaces usually want one or none. A primitive used
once, gaining nothing from the shared model, is a dependency rather than a language — take it out.

**Do not use** `Capsule`'s `movable` or `resizable` yet: they render affordances that do not move or
resize anything.

## Documenting a component

Every component ships a `.d.ts` (the compiler requires it to register the component at all — see
`readme.md`'s "Compilation & consumption"). A sibling **`.prompt.md`** is the second layer —
**required for every component** with a `.jsx`+`.d.ts` (the `prompt-coverage` governance rule
enforces it; coverage is currently 100%): 4–8 lines of prose read by an agent composing a screen
— what the component is *for*, one or two realistic JSX examples (real prop values, not
`foo`/`bar`), and any non-obvious behavior a `.d.ts` signature can't express (state ownership,
keyboard behavior, what silently clamps or drops). The bar is highest for compound components
(`Dialog` + 4 partners), anything with a non-standard state model (`NumberInput` keeps local state
past mount), and anything with an easy-to-misuse contract (`ToastProvider` takes no children); a
thin, self-explanatory wrapper over a native element (`Input`) can keep its to one or two lines.

---

## Component decision trees

### Overlays — which container?

| Need | Use | Why |
| --- | --- | --- |
| Block the operator for a confirm/destructive action | **Dialog** `size="sm"` | Focus trap + ESC + backdrop; 420px, centered |
| A form that takes over the screen | **DialogForm** `size="lg"` | Same overlay, 720px, submitting form + system Button footer |
| Side panel for inspection without leaving context | **Drawer** | Slides from edge, non-blocking feel |
| Lightweight floating panel anchored to a control | **Popover** | No backdrop weight, positioned to anchor |
| A one-line hover hint | **Tooltip** | Delay + placement, text only |
| Right-click / row actions menu | **ContextMenu** | Keyboard nav, dividers, danger items |

**Rule of thumb:** Dialog blocks, Drawer informs, Popover assists. Never stack two blocking layers. There is exactly **one** overlay implementation — width is `size` ("sm" 420 · "md" 520 · "lg" 720), not a second component. The old `Modal*` aliases were removed in 2.0.0.

### Navigation & command

| Need | Use |
| --- | --- |
| Keyboard-first jump to any route / run / symbol / action | **CommandPalette** (Ctrl/Cmd-K) |
| The workstation frame itself (topbar · nav rail · scrolling main · evidence rail · status bar) | **WorkstationShell** — owns the `<main>` landmark and crash-isolates panels; never hand-roll the flex scaffolding |
| Persistent module switching | **NavRail** |
| Breadcrumb trail within a workstation | **Breadcrumb** |

`CommandPalette` is self-contained: pass `commands` and it registers its own `hotkey` (default
`mod+k`) and manages open state. Group commands so no more than ~6 rows show without a section
header; the selected row carries a 4px left-inset accent, never a full-row background swap.

### Browser workstation header composition

The dashboard adapter composes a one-row `WorkspaceHeader`, followed by the working surface.
Left: the breadcrumb ending in the page name as the page heading (`Trading > Orders`). Centre: the
operating-scope chip, which shows the scope values and opens the scope picker. Right: Refresh, the
`Views` disclosure for saved layouts and save-current-view controls, and an overflow disclosure
holding Copy link and the About text. The route body's heading is the task title (`Orders
blotter`); never repeat the workspace name as a second heading. Keep view controls mounted so
nested dialog state and focus restoration survive opening and closing. Tab moves through disclosed
controls; Escape closes the innermost layer first and restores its trigger. Do not assign ARIA
menu semantics to a disclosure containing independent dialog launchers.

`Workflow context` lives in the scope picker, collapsed initially; expanding it reveals steps,
status and evidence links. The scope chip mutes dimensions the current screen does not apply, and
the picker states Applied/Retained per dimension. Never collapse live-environment, simulation,
unknown-provenance or degraded-operation warnings into a disclosure. Descriptions belong in the
overflow's About section, rather than repeating a generic paragraph above every working surface.
At desktop/laptop widths the outer shell allocates available height to the work area, not warning
banners; at browser zoom controls wrap without hiding scope or warnings. Reuse existing semantic
colors, typography, focus indicators and spacing tokens rather than introducing a new theme.

### Loaded-position table controls

Compose `PortfolioPositionsToolbar` immediately above the existing dense table. Keep symbol
search, Side and Mark readiness labels visible; derive Side options from all loaded positions,
not the filtered subset. AND-combine controls and label counts as “Showing X of Y loaded
positions” rather than suggesting a server-wide total. Keep toolbar/reset available with zero
matches, and distinguish that state from no source holdings.

Sorting uses semantic header controls and `aria-sort`; only Symbol, Side and Mark readiness
are enabled in this pilot. Preserve row IDs, source-order ties, original financial values and
portfolio totals. Filtering a selected row out must not switch the evidence panel to another
holding: disclose the hidden selection and offer Clear filters. Reset controls also clears sort.
Use native labelled input/select controls, existing focus indicators, and wrapping toolbar groups
at laptop widths/browser zoom. Search URL updates must not move focus or scroll the workbench.
Copy link and Save view capture table controls through the existing view envelope.

### Financial scanning aids and retained bridges

Keep exact values primary when adding graphics inside dense tables. `PositionValueGraphic` in the
browser workstation uses an exposure-magnitude bar and a signed P&L bar with a visible zero marker.
The scale belongs to all loaded positions before filters, separately for each column and source
currency. Rows without a currency remain a separate display-only group; the dollar-format limitation
is disclosed. Unsupported formats are unavailable,
never zero. Pair large displayed exposure with the shared mark-review state using explicit text;
bar color alone must not carry review meaning. Do not use rounded display ratios for concentration,
approval, financial totals, FX conversion, or accounting decisions.

`ReportWriterChartPreview` is a **Signed value summary**, labeled separately from the configured
chart type. Direct series labels, exact reported values, a common zero baseline and explicit
unavailable observations preserve sign and missingness. Keep the retained grid alongside it.

`IncomeMovementWaterfall` follows the start/delta/total bridge pattern with dashed level connectors.
Keep currency, basis, period and population beside the chart, and exact amounts below each stage.
Contribution buttons open retained support and restore focus on close. Missing, incompatible or
internally inconsistent bridges withhold the drawing while preserving the exact evidence. Use
exact decimal arithmetic before deriving drawing coordinates; never fold unexplained records into
the residual twice or treat offsetting unsupported records as verified evidence.

### Selection inputs — which control?

| Situation | Use |
| --- | --- |
| 2–4 short, always-visible options | **SegmentedControl** |
| 3–8 options, one choice | **RadioGroup** or **Select** |
| Long list, one choice, type-to-find | **Combobox** |
| Many options, several choices | **MultiSelect** |
| Single on/off | **Toggle** (setting) / **Checkbox** (form value) |

### Data display — which surface?

| Data shape | Use |
| --- | --- |
| Search + filters + actions band above any surface | **Toolbar** (+ `ToolbarGroup` / `ToolbarSpacer` / `ToolbarDivider`) — don't hand-roll the band |
| Named, persisted filter/sort/search snapshots ("My breaks", "Live only") | **SavedViews** — pairs with `useTableState.getViewState`/`applyViewState`; presets + save-as + dirty indicator |
| List \| inspector, chart \| blotter split | **SplitPane** — resizable, keyboard, `persistKey` |
| Tabular, any size | **DataGrid** — capabilities (`select`, `groupBy`, `expand`, `edit`, `proof`) are props, not separate components; auto-windows past 500 rows |
| Non-tabular long list (feed, log, tree rows) | **VirtualizedList** — it renders `<div>` rows, so it can't carry table semantics |
| Hierarchy (accounts, taxonomies) | **TreeView** |
| Master/detail expansion per row | **DataGrid** `expand` |
| Key→value facts | **KeyValueGrid** / **EntitySummary** |
| Single headline number | **MetricCard** |
| Bounded ratio against a reference (utilisation, coverage, funded share) | **ProgressBar** with `target` — one bar, no radial dial |
| Break/exception cases to resolve (SLA, priority, assignee) | **CaseQueue** — rows are work items, not records; selection is controlled |
| Capital-commitment funding state (called / unfunded / DPI / TVPI) | **CommitmentBar** |

### Messaging — which block?

| Intent | Use |
| --- | --- |
| Before → after field changes (audit/review) | **DiffView** |
| UTC time / signed change value | **Timestamp** / **Delta** — never hand-format |
| Run result / data-health / session notice | **StatusBanner** |
| Inline prose guidance inside content | **Callout** |
| Transient confirmation of an action | **Toast** |
| Persistent "what fired while I was away" rail | **NotificationCenter** — durable complement to Toast |
| Panel crash isolation | **ErrorBoundary** — wrap each independent panel |
| Read-only permission state | **ReadOnlyBanner** — never a Toast; permission state is not transient |
| Empty result set | **EmptyState** |
| Liveness / staleness of a streaming value or provider | **FreshnessIndicator** / **ConnectionDot** |
| SLA posture on a case (due-in / over-by clock) | **SlaChip** — deterministic, pass `now`; never self-ticks |
| Where a figure came from (source · as-of · evidence posture) | **ProvenanceChip** — cell-sized; `EvidenceLink` when the artifact is the subject |

`FreshnessIndicator` encodes the voice rule “name the system, the time, the evidence”
(`Polygon offline · 14:02:11Z`). Use **ConnectionDot** as the bare dot beside a live number;
use the full indicator for provider links and run telemetry. Flat by default — only
`connecting` pulses.

### Charts — which plot?

| Question | Use |
| --- | --- |
| Price action (OHLC) | **CandleChart** |
| Cumulative performance vs benchmark | **EquityCurve** |
| Peak-to-trough decline over time | **DrawdownChart** |
| Distribution of returns / a sample | **Histogram** |
| Order-book depth / volume profile | **DepthChart** |
| Pairwise correlation across series | **CorrelationHeatmap** |
| Daily P&L by calendar day | **PnLCalendar** |
| X/Y relationship across a sample (spread vs vol, factor exposure) | **ScatterChart** |
| Contribution bridge — how gross became net (P&L attribution, NAV walk) | **WaterfallChart** — start/delta/total bars, dashed level connectors |
| Composition of a whole — exposure/allocation share, optional day-Δ heat | **Treemap** — squarified; alpha washes by delta or group |
| Categorical comparison (P&L by sector, fees by venue) | **BarChart** — vertical; `horizontal` for ranked exposure rows |
| Term structure — yield vs tenor (rates, bond baskets) | **YieldCurve** — sqrt-of-years x-scale, prior-date overlay, tenor-pair spread readout |
| Option chain — strikes × calls/puts with greeks | **OptionChainTable** (`trading/`) — straddle layout, ITM wash, spot marker; not a chart but lives in this decision |
| Inline trend, no axes | **Sparkline** |
| Entity / ownership structure (nodes + %-edges) | **OwnershipGraph** — layered top-down; `TreeView` for flat hierarchies without percentages |
| Any of the above in a titled, toolbar'd frame | wrap in **ChartCard** |

---

### Decision chart evidence

Pair decision charts with the browser workstation's `ChartEvidenceView`. Build the plotted mark and
inspector entry from the same observation. Keep the series, signed plotted value, unit, calculation
basis, timestamp or as-of, and a link to the source record or inputs together. Use the source's units
and timestamps. Show missing provenance explicitly and label illustrative data at the chart.

Pointer inspection, tap, and keyboard focus select the same entry. The plot has one tab stop, with
Left and Right Arrow to move and Home and End to jump. The adjacent point slider supports inspection
independently of the plot. Keep the entry visible while users reach its proof link. Identify live
points by source identity so refreshed data cannot move an inspected value to another record.

---

## Layout

Use the layout primitives instead of hand-rolling flex/grid so spacing tracks tokens:

- **Grid** — equal columns: `<Grid cols={3} gap="lg">`
- **Flex** — a row (or `vertical` column) with `align` / `justify` / `gap`
- **Stack** — semantic directional flex when direction is the point: `<Stack direction="vertical" spacing="md">`

All three accept the spacing scale (`xs sm md lg xl 2xl`) for `gap` / `spacing`, mapping to
`--space-*`. Prefer these over per-element margins.

---

## Forms

Compose forms from the field furniture rather than wiring labels by hand:

```jsx
<FormField label="Account" error={errors.account} required>
  <Combobox options={accounts} value={account} onChange={setAccount} />
</FormField>
```

- **FormField** — bundles label + control + hint/error (the default wrapper)
- **FormRow / FormGrid** — multi-field layout
- **FormSectionLabel / FormDivider** — group and separate
- **FieldInput / FormValidation / FormErrorSummary / Validators** — validation stack
- Reach for **FieldInput** when you want validation built in; **FormField** + a raw control
  when you manage validation yourself.

---

## Prop conventions

Keep new components consistent with the existing surface:

| Concept | Canonical prop | Avoid |
| --- | --- | --- |
| Open/closed state | `open` | `isOpen`, `visible`, `show` |
| Close handler | `onClose` | `onDismiss`, `close`, `onHide` |
| Value change | `onChange(value)` | `onSelect`, `onUpdate` |
| Selected value | `value` | `selected`, `current` |
| Option list | `options` (string \| `{value,label}`) | `items` for selectors |
| Row/collection data | `items` | `data`, `rows` |
| Disabled | `disabled` | `isDisabled`, `enabled` |
| Semantic color | `tone` (`info\|success\|warning\|danger`) | `type`, `variant` for status |

`tone` is for semantic status; `variant` is for visual style options (e.g. Button
`primary\|ghost\|danger\|link`). Don't conflate them.

---

## Analytical surfaces

The visualization grammar (`VISUALIZATION_GRAMMAR.md`) decides these — this is the short form.

### Which evidence surface?

- **One entity over time / across tenors** → `TraceChart`. Roles, not colors; direct labels, not a legend.
- **Many entities compared** → `PlateGrid`. One shared domain for the whole set; never per-plate scaling.
- **Exact multi-column values** → `DataGrid` (+ `Sparkline` in-cell for trend context).
- **One metric with a plausible range** → `IntervalBar`. Over time instead → `TraceChart band`.
- **Where a number came from** → `LineageGraph` (layered, orthogonal) + `ProvenanceTrace` in the rail.
- **Ownership percentages** → `OwnershipGraph`. **Process state** → `GateRail` / `EventTimeline`.

### Which state component?

| Question | Component |
| --- | --- |
| What condition is this *value* in? | `DataCondition` / `DataConditionValue` |
| Which inputs are observed vs. modelled vs. absent? | `DataConditionLegend` inside `EvidenceSection` |
| Is the *feed* live, delayed, partial, offline, failed? | `ConnectionState` |
| What is selected and what backs it? | `EvidenceInspector` |
| What is this view claiming? | `ClaimHeader` |

### Composing an analytical workspace

```jsx
<ClaimHeader context={path} claim="…" note="…" states={conditions}>{controls}</ClaimHeader>
<div style={{ display:"grid", gridTemplateColumns:"minmax(0,1fr) var(--inspector-width)", gap:16 }}>
  <TraceChart … selected={sel} onSelect={setSel} />
  <EvidenceInspector value={…} caption={…}>
    <EvidenceSection title="Evidence" fields={…} />
    <EvidenceSection title="Data-state contract"><DataConditionLegend items={…} /></EvidenceSection>
  </EvidenceInspector>
</div>
```

Reference screens: `templates/analytical-workbench/` and `templates/investment-event-ledger/`.

### Investment event workspaces

`LifecycleRibbon` (+ `LifecycleLanes`) drives the workspace: selecting a stage re-synchronizes
`IncomeSchedule`, `RollforwardTrace`, the journal preview, and the rail. `BasisBridge` states which
accounting bases move **before** an override is applied; `RollforwardTrace` proves the balance ties.

---

## Keyboard navigation

All overlays and selection controls follow the "institutional ops" keyboard convention:

Screen-level chords and sequences (Ctrl+K, "G D" navigation, single-key actions) bind through
**HotkeysProvider** — mount it once per screen; "?" opens its shortcut cheat sheet automatically.
Don't attach raw `keydown` listeners for shortcuts.

| Control | Key | Behavior |
| --- | --- | --- |
| **Dialog / Drawer** | `Escape` | Close (if `closeOnEsc=true`) |
| **Dialog / Drawer** | `Tab` | Cycle focus within dialog; trap at boundaries |
| **Select / Combobox / MultiSelect** | `ArrowDown` / `ArrowUp` | Cycle options |
| **Select / Combobox / MultiSelect** | `Enter` | Confirm selection |
| **Select / Combobox / MultiSelect** | `Escape` | Close menu, keep current selection |
| **TreeView** | `ArrowDown` / `ArrowUp` | Move focus to next/prev node (any nesting level) |
| **TreeView** | `ArrowRight` | Expand node (if collapsed); move to first child |
| **TreeView** | `ArrowLeft` | Collapse node (if expanded); move to parent |
| **TreeView** | `Enter` / `Space` | Toggle expand/collapse |
| **Accordion** | `ArrowDown` / `ArrowUp` | Move focus to next/prev section header |
| **Accordion** | `Enter` / `Space` | Toggle section open/closed |
| **RadioGroup / CheckboxGroup** | `ArrowDown` / `ArrowUp` / `ArrowLeft` / `ArrowRight` | Move focus within group |
| **RadioGroup / CheckboxGroup** | `Space` | Toggle selection |
| **ContextMenu** | `ArrowDown` / `ArrowUp` | Cycle menu items |
| **ContextMenu** | `Enter` | Activate item |
| **ContextMenu** | `Escape` | Close menu |
| **WorksheetGrid** | Arrows / `Home` / `End` / `Ctrl+Home` / `Ctrl+End` / `PageUp` / `PageDown` | Move active cell; row extremes; sheet corners; ±10 rows |
| **WorksheetGrid** (editable) | `Enter` / `F2` / type | Edit cell · `Enter`/`Tab` commit down/right · `Escape` cancels |
| **CoverageMatrix** (interactive) | Arrows / `Home` / `End` (`Ctrl+` corners) | Move focused cell — one tab stop, readout follows focus |
| **CoverageMatrix** (interactive) | `Enter` / `Space` | Activate cell (`onCellClick`) |
| **DepthLadder** (with `onPriceClick`) | `ArrowUp` / `ArrowDown` / `Home` / `End` | Move focused price level — one tab stop, starts at best bid |
| **DepthLadder** (with `onPriceClick`) | `Enter` / `Space` | Fire price click (ticket prefill) |
| **OptionChainTable** (with `onSelect`) | `ArrowUp` / `ArrowDown` / `Home` / `End` | Move focused strike — starts at the money |
| **OptionChainTable** (with `onSelect`) | `Enter` / `Space` | Select strike row |
| **All focusable** | `Tab` / `Shift+Tab` | Move focus forward/backward in DOM order |

**Focus visible:** All interactive elements show a `--focus-ring` outline (2px solid, 2px offset) on keyboard focus. Set `outline-offset: -2px` on elements where internal padding would occlude the outline (e.g., close button inside Dialog header).

**Implementation:** `Dialog` and `Drawer` share one hook — `core/useOverlayFocus.js` — for the overlay focus contract (initial focus into the panel, Tab cycling at the boundaries, restore-on-close). Don't hand-roll per-overlay focus code; reuse the hook.

---

## Theming & tokens

- Tokens live in `tokens/` and resolve through three layers: **base** (`colors.css`, light) →
  **white-label** (`theme.css`, `[data-brand]`) → **dark** (`colors-dark.css`).
- Components read **final** tokens (`--accent`, `--border`, `--text-primary`), never raw
  `--theme-*` source tokens — that's what makes white-label + dark automatic.
- Dark mode is three scopes: auto (`@media prefers-color-scheme: dark`), manual
  (`[data-theme="dark"]`), and a forced-light opt-out (`[data-theme="light"]`).
- Derived tints/dims (`--green-a10`, `--red-dim`) are `color-mix()` off base tokens — override
  one base token and every derivative follows. Never hardcode a hex in a component; use the
  token with a hex **fallback** only (`var(--border, #B2BAC3)`).
- **Density** ships as token scopes (`body[data-theme-density="compact" | "spacious"]`). Give
  operators the **DensityToggle** to switch them — it writes the attribute (to `document.body`
  by default) and can `persist` the choice. Default clears the attribute.

---

## Print & report packs

`tokens/print.css` carries two layers:

- **Defensive (automatic):** any workstation prints as a document — chrome hidden, scroll
  regions unrolled, table headers repeat, rows don't split across pages.
- **Sheet model (opt-in):** compose printable deliverables from `.mds-sheet` sections — each
  renders as a Letter page card on screen and becomes a real page in print (`@page` Letter,
  0.6in margins). Helpers: `.mds-no-print` (screen-only toolbars), `.mds-avoid-break`, and
  `.mds-sheet__footer` (pins the running footer to the sheet bottom).

Keep print surfaces on `data-theme="light"` — paper is light. `templates/report-pack/` is the
reference deliverable: cover, performance summary (with a live `EquityCurve`), income
statement, positions — the figures tie out across sheets.

---

## Performance

- **Density is live:** table row heights read `--theme-row-height` (26 terminal · 28 dense/`compact` ·
  36 standard/default · 44 review/`spacious`) via `data/useThemeRowHeight.js`, so `DensityToggle` compacts real tables — the
  virtualization math tracks the token too. Pass an explicit `rowHeight` only to opt out.

- **Large lists:** `DataGrid` auto-windows past 500 rows (spacer
  `<tr>`s + a visible slice, same math `VirtualizedList` uses) — no extra prop needed, just don't
  fight it with a `virtualize={false}` override unless you have a reason. Reach for
  **VirtualizedList** directly for a non-tabular list (not inside a `<table>`).
- **Expensive renders:** memoize filter/derive steps (`useTableState` already does); pass stable
  handler identities.
- **CSS injection:** each component injects its stylesheet once (guarded by an `injected` flag) —
  safe to mount many instances.
- **No animation on data:** live numbers update without transition; motion is reserved for
  overlays and disclosure (100–150ms ease).

---

## Composition examples

**Inspector drawer with a tree + facts:**
```jsx
<Drawer open={open} onClose={close}>
  <DrawerHeader title="Account 4000 · Revenue" onClose={close} />
  <DrawerBody>
    <TreeView items={subAccounts} defaultExpanded={["4000"]} />
    <KeyValueGrid rows={facts} />
  </DrawerBody>
</Drawer>
```

**Metric tile with a bounded ratio:**
```jsx
<PanelSurface raised>
  <Eyebrow>Fill rate · 30d</Eyebrow>
  <ProgressBar value={94} target={98} showValue variant="success" />
</PanelSurface>
```

**Guidance + confirm:**
```jsx
<Callout tone="warning" title="Live environment">
  Orders placed here execute against real capital.
</Callout>
<Dialog open={confirm} onClose={cancel}>…</Dialog>
```

---

## Strategy Executor patterns

The Strategy Executor templates (`templates/strategy-formation`, `field-formula`, `strategy-runs`,
`strategy-governance`) are composed from existing components only — reach for
these recipes when building cell-based / formula-driven research surfaces.

**Worksheet grid (formula bar + computed cells).** Don't use `DataGrid` for a spreadsheet —
it's row-record-oriented. Build the grid from hairline `<div>` cells inside a `PanelSurface flat`,
keep an `active` cell ref in state, and render a formula bar above it (cell ref · `fx` · formula).
Cells are mono (`var(--font-data)`); right-align numerics; mark formula cells with a small accent
corner; tint error cells `var(--red-a10)` with `var(--red-dim)` text. The active cell gets
`outline: 2px solid var(--accent); outline-offset: -2px`. Sticky column/row headers use
`var(--bg-medium)` with a `var(--border-strong)` rule. Mirror the selected cell into a
`KeyValueGrid` inspector (reference · type · formula · value · dependencies).

**Formula composer (field picker + autocomplete).** `Combobox` for the searchable field picker;
a mono editor line for the formula; a floating suggestion list (`PanelSurface` + `--shadow-menu`)
where the selected row carries a **4px accent left inset** (never a full-row background swap, per
the CommandPalette rule). Show keyboard affordances with `Kbd` (`↑ ↓` browse · `↵` insert) and
render the selected suggestion's signature in a `KeyValueGrid` + `Callout` below.

**Review gating.** Pair a `GateRail` (ingest → mapping → proof → review → approval) with a
`SeverityBadge` review status and a proof-state `Callout`; gate the primary **Approve** `Button`
(`disabled`) behind a current backtest proof, with a `Tooltip` explaining why. This is the
operator readiness layer applied to strategy sign-off.

**Charts need a definite height.** `EquityCurve` / `CandleChart` flex-fill their container — give
the wrapping `ChartCard` `style={{ flexShrink: 0 }}` when it's a direct child of a flex-column
`main`, or wrap the chart in a fixed-pixel-height box. `DrawdownChart` / `Histogram` emit an
explicit-height svg and are safe either way.
