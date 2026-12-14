# Meridian Cookbook

Five **assembly recipes**: which components to reach for and in what order. This file owns the
component-by-component sequence, nothing else — [guidelines/PATTERNS.md](../guidelines/PATTERNS.md)
owns which component to pick, and [WORKSTATION_BLUEPRINT.md](WORKSTATION_BLUEPRINT.md) owns the
composition law (archetype, surfaces, data states, quality gate). Every recipe assumes the frame
is already a `WorkstationShell`; the code below shows what goes *inside* it.

```js
const { WorkstationShell, DataGrid, /* … */ } = window.MeridianDesignSystem_205d17;
```

All examples assume the global stylesheet is loaded (`styles.css`) so tokens and fonts resolve.

---

## 1 · Triage screen in 8 components

**Goal:** a list-driven monitoring surface where an operator scans a severity-ranked table,
selects a row, and inspects it — the shape behind Alerting, Trading, and Data Ops.

**Assemble:** `WorkstationShell` (topbar + nav + status bar) → `Toolbar` (search + data-state) →
`SplitPane` wrapping `DataGrid` (with `SeverityBadge` cells) and a `KeyValueGrid`
inspector.

```jsx
<WorkstationShell
  archetype="monitor"
  labelledBy="workspace-title"
  topbar={<WorkstationTopbar moduleLabel="Alerting" environment="PAPER" clock="14:32:08 UTC" />}
  nav={<NavRail activeId="alerting" sections={SECTIONS} onSelect={go} />}
  statusBar={<StatusBar items={STATUS} />}
>
  <div style={{ height: "100%", minHeight: 0, boxSizing: "border-box",
    display: "flex", flexDirection: "column", gap: 10, padding: 14 }}>
    <h1 id="workspace-title">Alerts</h1>
    <Toolbar>{/* Input + SegmentedControl data-state */}</Toolbar>
    <SplitPane direction="horizontal" primary="end" initial={340} persistKey="triage">
      <DataGrid columns={COLS} rows={rows} selectedIndex={i} onRowClick={(_, i) => setI(i)} />
      <KeyValueGrid columns={2} items={detailItems(rows[i])} />
    </SplitPane>
  </div>
</WorkstationShell>
```

**Rule:** always render the full data-state ladder — `SkeletonTable` (loading), `EmptyState`
(empty / no-match), `StatusBanner` tone="danger" (error). Never show stale rows on error. The
shell renders the `<main>` landmark — don't add a second one.

---

### Record identity across workspaces

Use the browser `RecordIdentitySpine` at the top of an instrument, account, fund, or position
detail. Give the operator a compact definition list with identifiers, asset class, entity or book,
status, as-of date, and trust. Use source evidence for each fact and show when the source has no
value. Use the keyboard-operable `Related work` disclosure for links to existing tasks.

On a related route, use the shared `Originating record` header to keep the source record visible.
Show its status and trust as captured at the origin, keep the retained filters in `Origin scope`,
and offer an exact return link. Apply a scope as a destination filter only when the target owns
that selector. For example, a quote desk accepts the instrument's ticker while a report library
retains the source book and period for reference. Keep permissions and action availability tied
to the destination's live read model.

Use the shared dense-row/detail contract for selectable work: each row controls the selected
inspector; Enter or Space selects it and moves focus into its panel, and Escape
returns to its originating row. Keep the selected item's primary action before its supporting
facts. Bind shareable selection to immutable item identity and current financial scope; show
unavailable selection explicitly after removal rather than substituting another item's proof.

### Asset records and source comparisons

In the browser workstation, compose `ScreenLayout`, `AssetSwitcher`, `AssetPassportSummary`,
and `AssetFinancialSummary` for record orientation, readiness, and exact-scope amounts. Keep
instrument status separate from data trust. Use URL-controlled `Tabs` for shareable investigation;
retain visited editors while hidden so tab changes do not discard inputs. Clear prior-asset data
immediately on navigation and disclose input-reset behavior.

Each data section owns loading, empty, error, and retry states. Unavailable evidence must not
become a zero count or “not configured.” Amount rows show currency, basis, account/book, and
as-of evidence; ambiguous positions require selection rather than cross-book totals. Quote
snapshots and local estimates must remain distinguishable from retained financial amounts.

Use the `SecurityDetailsPanel` field inspector to compare source, override, and effective panel
value. The inspector is a labelled button with `aria-expanded`/`aria-controls`, opens inline with
room for all three layers, and resets on asset changes. Attribute shared override-set metadata as
such; never imply per-field history or governed economic approval from operator annotations.
Browser-local lot tracking must declare storage/scope and manual-price calculation limits.

Canonical economic terms use `SecurityInstrumentTerms`, separate from operator annotations.
Its summary links to the full grouped read; nested schedules and raw JSON use native disclosures,
with exact numeric text and distinct missing/null/invalid/ambiguous states. Version mismatches
withhold the read and offer asset reload. `AssetMarketValuation` presents server-calculated metrics
with currency and comparison basis, independent partial/error states, and inspectable model/input
provenance. It must never reconstruct a missing amount from a symbol quote in the browser.

### Shared unavailable-condition context

Use browser `FinancialValue` for exact amounts with their supplied currency/unit, data condition,
and proof. When several values share an unavailable condition, render one visible explanation
with a `useId` identity and pass it as `conditionContextId` to each value. Individual reasons,
basis, freshness, amount identity, and proof controls remain available; focused controls reference
the shared explanation through `aria-describedby`. Other conditions keep their inline labels.
The shared notice describes condition evidence, not whether an amount is present or reconciled.

Keep immutable record IDs separate from display labels in read models. Use the exact ID for
selection, commands, proof requests, and return links; retain it in a native technical disclosure.
Render supplied business names, dates, and versions in primary summaries. Use the shared browser
`Select` primitive so choices keep consistent labels, keyboard behavior, and focus treatment.

### Reconciliation queue–inspector pilot

The browser adapter combines `WorkspaceWorkbenchShell`, `DenseDataTable` and
`DenseRowDetailPanel`. Use `inspectorRole="region"` when the shell is nested inside another
named region, avoiding a nested complementary landmark. Default shell consumers retain their
existing complementary semantics.

Keep selected-record commands before supporting facts, with disabled reasons and explicit
rationale for resolution. Show discrepancy, owner, status, source observation and required
sign-off; retain technical metadata in a disclosure. Search and status filters must never silently
replace the selected evidence. Show filtered versus loaded counts, keep controls available in
empty/no-match states, and distinguish unavailable selection from an empty queue.

Persist view choices in scoped URLs and scroll in navigation state; restore after data loads.
Enter/Space enters the selected inspector and Escape returns to its row. At constrained widths,
use explicit Inspect/Back controls without discarding queue state. Wide tables scroll locally.
Loading and failed reads must prevent stale commands; old-scope responses cannot repopulate the
current inspector. Success comes from the authoritative operation result, never optimistic approval.

Use the shell's `WorkspaceStatus` disclosure for affected-area recovery detail. Retain distinct
warnings for distinct problems, disable repeated retry while refreshing, and keep operating scope
applicability explicit. These patterns add no new tokens or business-state vocabulary.

### Financial investigation plots

Add plots beside the existing record view and inspector. React owns selection and controls;
lightweight SVG or HTML owns the geometry. Reuse surface, border, type and semantic-color tokens.
These additions require no chart runtime and do not change the owning workflow's command authority.

- Label the comparison, currency/unit, source date and any independent scales directly. Distinguish
  provider observations, estimates, contractual dates, projections and provisional results.
- Keep exact supplied amounts in the table or selected inspector. Convert to finite numbers only
  for geometry; missing values are not zero and invalid dates are not assigned substitute dates.
  Label display aggregations separately from authoritative balances or forecasts.
- Use signs, a zero baseline, shapes and text as well as color. Disclose data omitted from a plot.
  A chronological connector or legal relationship must not imply causality or economic ownership.
- Provide Enter/Space selection, visible focus and an equivalent HTML selector or relation table
  for overlapping marks. Essential values and warnings remain available without hover.
- Keep dense plots and relation tables in local scroll regions. Inspect selection after a refresh
  against the current source; clear it or show it unavailable when its record disappears.
- Plot exploration never submits an order, changes a financial result, or promotes evidence state.
  Existing evidence and command controls remain the route for investigation and governed action.

Examples in the browser workstation include the options screening map, execution action trace,
loan maturity concentration, bond exercise horizon, ownership relationships and tax-parcel map.

## 2 · Validated form

**Goal:** an operator form that blocks submit until valid and states errors inline — new
report pack, rule editor, connection setup.

**Assemble:** `Form` → `FormField` (label + error slot) wrapping `Input` / `Select` /
`NumberInput` → `FormValidation` for the rules → `Button` (disabled until valid) →
`StatusBanner` for submit-level failures.

```jsx
const form = useFormValidation(values, {
  name:      (v) => !v && "Name is required",
  threshold: (v) => (v <= 0 ? "Must be positive" : null),
});
<Form onSubmit={form.handleSubmit(save)}>
  <FormField label="Pack name" error={form.errors.name}>
    <Input value={values.name} onChange={form.set("name")} />
  </FormField>
  <FormField label="Threshold" error={form.errors.threshold}>
    <NumberInput value={values.threshold} onChange={form.set("threshold")} />
  </FormField>
  <Button variant="primary" type="submit" disabled={!form.isValid}>Create pack</Button>
</Form>
```

**Rule:** validate on blur and on submit, never on first keystroke. The submit button is the
source of truth for validity — disable it, don't just warn.

---

## 3 · Monitoring wall

**Goal:** an at-a-glance operations wall — headline metrics, feed health, and coverage — for a
shared monitor. The terminal density scope (`data-theme-density="terminal"`) fits the most per screen.

**Assemble:** a `MetricCard` grid (KPIs with `Delta`) → a `FreshnessIndicator` row (provider
health) → `Sparkline` trends → `CoverageMatrix` (data-availability heat) → `LogTail` (live run
output).

```jsx
<div style={{ display: "grid", gridTemplateColumns: "repeat(4, 1fr)", gap: "var(--gap-panel)" }}>
  <MetricCard label="Open P&L" value="$38,402" delta="+0.4%" trend="up" />
  {/* … */}
</div>
<div style={{ display: "flex", gap: 22 }}>
  {providers.map((p) => <FreshnessIndicator key={p.source} {...p} timeFormat="relative" />)}
</div>
<CoverageMatrix rows={SYMS} cols={DAYS} data={COV} onCellClick={openScan} />
<LogTail title="backfill-7743" height={230} entries={LOG} />
```

**Rule:** the wall is glanceable — no interactions required to read state. Color carries
status (green live / amber partial / red gap); never rely on text alone.

---

## 4 · Books surface

**Goal:** an accounting view — a ledger, its reconciliation state, and the resulting statement.

**Assemble:** `LedgerTable` (double-entry rows with `AmountCell`) → `ReconciliationPanel`
(matched / unmatched) → `StatementTable` (rolled-up totals). Reach for `DataGrid` with `groupBy` when
the rows roll up by account or strategy — group headers carry subtotals for every column declaring `total`,
so group figures tie out.

```jsx
<LedgerTable entries={journal} />
<ReconciliationPanel bankRows={bank} bookRows={book} onMatch={match} />
<StatementTable sections={[{ label: "Assets", rows: assets }, { label: "Liabilities", rows: liabilities }]} />
```

**Rule:** money is always mono, right-aligned, tabular-nums, with a fixed decimal count per
column. Negative values use the red wash, never a bare minus buried in text.

---

## 5 · Order flow

**Goal:** the live trading path — pick an instrument, read the book, stage an order behind the
real-capital gate, watch it fill.

**Assemble:** `InstrumentChip` watchlist → `DepthLadder` (price-click prefill) →
`OrderTicket` `environment="live"` (the confirm gate) → `Blotter` + `FillsFeed`.

```jsx
<InstrumentChip symbol="AAPL" venue="XNAS" assetClass="eq" selected onClick={select} />
<DepthLadder bids={bids} asks={asks} lastPrice={201.11} onPriceClick={(p) => ticket.setLimit(p)} />
<OrderTicket symbol="AAPL" lastPrice={201.11} environment="live" onSubmit={placeOrder} />
<Blotter orders={orders} onRowClick={inspect} />
<FillsFeed fills={fills} />
```

**Rule:** in `environment="live"` the submit stays disabled until the operator checks the
real-capital acknowledgement. Side is always a washed green/red — never a solid fill.

---

See the assembled versions under `templates/`: `alerting-workstation` (recipe 1),
`report-scheduler` (2), `ingestion-operations` (3), `accounting-workstation` (4 —
journal posting as its GL compose mode), `trading-desk` (5).
