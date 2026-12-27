# Meridian public API families

The public families describe the contracts consumers write against; folders under
`components/` are implementation details. `legacy` is a compatibility view, not an
additional owner of exports. Counts and membership below are generated from the
same record as `families.json`; the release gate checks both for drift.

Load the consuming application's React peer before the bundle, then the families a page needs:

```html
<script src="../_ds_bundle.js"></script>
<script src="../api/coordination.js"></script>
<script src="../api/decision.js"></script>
<script>
  const { WorkspaceContextProvider, TimeContextProvider } = MeridianAPI.coordination;
  const { DecisionFlowProvider, ActionGuardList } = MeridianAPI.decision;
</script>
```

Every current public name belongs to one family, and `legacy` views the same flat
namespace. It does not restore symbols removed in earlier major releases; consult
`../docs/UPGRADING.md` before migrating an older consumer.

Barrels are **lazy**: each defines getters that read the namespace at access time, so a barrel is
safe to evaluate before the bundle has populated, never injects a script, and never logs at load.
Because the compiler folds project `.js` into the bundle, `MeridianAPI` is in fact already present
on any page that loads `_ds_bundle.js` — the explicit `<script>` above is for pages that load a
barrel on its own. `MeridianAPI.<family>.$missing()` lists names the current bundle does not carry.

## Find a canonical component

Search by purpose in the native implementations table, then look up the component ID in [families.json](families.json). Its source path identifies the portable implementation and the key in `sourceContracts` for dependencies, declaration and guidance. Reviewed native mappings supply platform paths and specific capabilities. Family purpose and layer requirements cover entries that still need native review. See [architecture and lifecycle](../docs/COMPONENT_GOVERNANCE.md).

## Rules

- A name belongs to exactly one family. `owner` conflicts are a release gate failure.
- Families do not import each other at runtime; they are views of one bundle.
- `evidence` substantiates the current state. `decision` predicts and governs a proposed change.
  A component that does both belongs in the one whose question it answers first.
- `coordination` holds shared analytical identity — context, time, object, selection, continuity.
  A component that only *reads* context is not coordination.
- `primitives` carries no financial semantics. If it knows what a basis or a period is, it is not
  a primitive.

<!-- families:generated:begin -->
**351 exports in 9 public families**, plus the `legacy` compatibility view of the same namespace. **28 exports** are release-candidate maturity; per-export stability is recorded in `families.json`.

| Family | Exports | Owns |
| --- | ---: | --- |
| `primitives` | 84 | Low-level interaction and layout surfaces: buttons, inputs, form composition, and overlays |
| `coordination` | 41 | The operating-language spine — workspace context, time context, object identity, linked selection, continuity, and composition |
| `data` | 40 | Tabular and set-oriented surfaces: DataGrid, filters, selection toolbars, bulk action, data-state switching, saved views, optimistic editing, and selection comparison |
| `analytics` | 49 | Analytical figures and geometry: the figure contract, plate grid, comparison and domain visualizations, annotations, and cursor coordination |
| `evidence` | 49 | Why the selected value or object is in this state: sources, coverage, provenance, calculation derivation, value authority, materiality, condition, severity, and operator annotations |
| `decision` | 33 | What changes if a proposed action occurs, and whether it may proceed: decision flow, guards, change review, version conflict, resolution, attestation, and instruction state |
| `accounting` | 31 | Ledger, basis, period, posting, assurance, tie-out, and rollforward surfaces — the accounting domain |
| `trading` | 6 | Order, blotter, depth, and tape surfaces — the trading domain |
| `shell` | 18 | Workstation chrome: navigation, topbar, status bar, session and role surfaces, global search, and workspace layout |
| `legacy` | 351 (view) | Compatibility view; no additional owned exports |

## Reviewed native implementations

| Canonical component | Layer | Purpose | Browser | WPF |
| --- | --- | --- | --- | --- |
| `meridian.Accordion` | composites | Disclose grouped sections one at a time. | `src/Meridian.Ui/dashboard/src/components/ui/accordion.tsx` | Unmapped |
| `meridian.AccountTree` | financial | Browse the chart of accounts as a hierarchy. | `src/Meridian.Ui/dashboard/src/components/accounting/AccountTree.tsx` | Unmapped |
| `meridian.AgingTable` | financial | Show balances spread across age buckets. | `src/Meridian.Ui/dashboard/src/components/accounting/AgingTable.tsx` | Unmapped |
| `meridian.AmountCell` | financial | Present one monetary amount with its sign, currency and evidence. | `src/Meridian.Ui/dashboard/src/components/accounting/AmountCell.tsx`<br>`src/Meridian.Ui/dashboard/src/components/accounting/EvidenceAmount.tsx` | `src/Meridian.Wpf/Controls/LedgerAmountProofDrawer.xaml` |
| `meridian.Badge` | primitives | Show a compact label or count beside its subject. | `src/Meridian.Ui/dashboard/src/components/ui/badge.tsx`<br>`src/Meridian.Ui/dashboard/src/design-system/primitives/badge.tsx` | `src/Meridian.Wpf/Controls/ToneBadge.xaml` |
| `meridian.Breadcrumb` | composites | Show the location path and allow return to an ancestor. | `src/Meridian.Ui/dashboard/src/components/ui/breadcrumb.tsx` | Unmapped |
| `meridian.Button` | primitives | Invoke one operator action. | `src/Meridian.Ui/dashboard/src/components/ui/button.tsx`<br>`src/Meridian.Ui/dashboard/src/design-system/primitives/button.tsx` | `src/Meridian.Wpf/Styles/ThemeControls.xaml` |
| `meridian.CandleChart` | analytics | Show open, high, low and close observations. | `src/Meridian.Ui/dashboard/src/components/charts/CandleChart.tsx` | Unmapped |
| `meridian.ChartCard` | analytics | Frame a chart with its title, evidence and supporting controls. | `src/Meridian.Ui/dashboard/src/components/charts/ChartCard.tsx` | Unmapped |
| `meridian.Checkbox` | primitives | Toggle one boolean operator choice. | `src/Meridian.Ui/dashboard/src/components/ui/checkbox.tsx` | Unmapped |
| `meridian.Combobox` | composites | Choose one value from a searchable list. | `src/Meridian.Ui/dashboard/src/components/ui/combobox.tsx` | Unmapped |
| `meridian.ComparisonPlate` | analytics | Compare several series on a shared geometry and scale. | `src/Meridian.Ui/dashboard/src/components/charts/ComparisonPlate.tsx` | Unmapped |
| `meridian.ContextMenu` | composites | Offer actions for the item under the pointer or keyboard focus. | `src/Meridian.Ui/dashboard/src/components/ui/context-menu.tsx` | Unmapped |
| `meridian.CorrelationHeatmap` | analytics | Show pairwise correlation across instruments. | `src/Meridian.Ui/dashboard/src/components/charts/CorrelationHeatmap.tsx` | Unmapped |
| `meridian.DataGrid` | composites | Browse records with stable identity, headers, and optional selection or evidence drilldown. | `src/Meridian.Ui/dashboard/src/components/meridian/ui-kit-primitives.tsx` | `src/Meridian.Wpf/Workstation/Controls/DenseDataGridControl.xaml`<br>`src/Meridian.Wpf/Workstation/Controls/DenseDataGridControl.xaml.cs` |
| `meridian.DataStateSwitch` | composites | Select the appropriate content or recovery affordance for a read. | Unmapped | `src/Meridian.Wpf/Workstation/Controls/WorkstationStatePanelControl.xaml` |
| `meridian.DatePicker` | composites | Choose one calendar date. | `src/Meridian.Ui/dashboard/src/components/ui/date-picker.tsx` | Unmapped |
| `meridian.DateRangePicker` | composites | Choose a start and end date. | `src/Meridian.Ui/dashboard/src/components/ui/date-range-picker.tsx` | Unmapped |
| `meridian.DensityToggle` | workstation | Let the operator choose row density for dense surfaces. | `src/Meridian.Ui/dashboard/src/components/ui/density-toggle.tsx` | Unmapped |
| `meridian.DepthChart` | analytics | Show order-book depth by price level. | `src/Meridian.Ui/dashboard/src/components/charts/DepthChart.tsx` | Unmapped |
| `meridian.Dialog` | composites | Move focus into a bounded inspection or confirmation task. | `src/Meridian.Ui/dashboard/src/components/ui/dialog.tsx` | Unmapped |
| `meridian.DrawdownChart` | analytics | Show declines from prior peaks over time. | `src/Meridian.Ui/dashboard/src/components/charts/DrawdownChart.tsx` | Unmapped |
| `meridian.Drawer` | composites | Present a side panel for inspection or a bounded edit beside the current context. | `src/Meridian.Ui/dashboard/src/components/ui/drawer.tsx` | Unmapped |
| `meridian.EditableCell` | composites | Edit one table cell in place. | `src/Meridian.Ui/dashboard/src/components/data/editable-cell.tsx` | Unmapped |
| `meridian.EmptyState` | composites | Explain why a region has no records and what the operator can do. | `src/Meridian.Ui/dashboard/src/components/data/empty-state.tsx` | `src/Meridian.Wpf/Controls/EmptyStatePanel.xaml` |
| `meridian.EntitySummary` | composites | Identify the selected entity with its key facts. | `src/Meridian.Ui/dashboard/src/components/data/entity-summary.tsx` | Unmapped |
| `meridian.EquityCurve` | analytics | Show cumulative value or return over time. | `src/Meridian.Ui/dashboard/src/components/charts/EquityCurve.tsx` | Unmapped |
| `meridian.ErrorBoundary` | composites | Contain a rendering failure to one region and offer recovery. | `src/Meridian.Ui/dashboard/src/components/ui/error-boundary.tsx` | Unmapped |
| `meridian.EvidenceLink` | financial | Reference retained evidence with its source and time. | `src/Meridian.Ui/dashboard/src/components/operations/evidence-link.tsx` | `src/Meridian.Wpf/Controls/EvidenceLinkChip.xaml` |
| `meridian.FileUpload` | composites | Accept a file for an import or evidence workflow. | `src/Meridian.Ui/dashboard/src/components/ui/file-upload.tsx` | Unmapped |
| `meridian.Form` | composites | Compose fields, rows, dividers and section labels into one submission. | `src/Meridian.Ui/dashboard/src/components/ui/form.tsx` | Unmapped |
| `meridian.FreshnessIndicator` | composites | Show how current a displayed value is. | `src/Meridian.Ui/dashboard/src/components/ui/freshness-chip.tsx` | `src/Meridian.Wpf/Controls/FreshnessIndicator.xaml` |
| `meridian.GateRail` | financial | Show the gates an action must pass. | `src/Meridian.Ui/dashboard/src/components/operations/gate-rail.tsx` | Unmapped |
| `meridian.Histogram` | analytics | Show a distribution of observations. | `src/Meridian.Ui/dashboard/src/components/charts/Histogram.tsx` | Unmapped |
| `meridian.Input` | primitives | Capture one line of operator text. | `src/Meridian.Ui/dashboard/src/components/ui/input.tsx` | Unmapped |
| `meridian.IntervalBar` | analytics | Show a value's position within a range or interval. | `src/Meridian.Ui/dashboard/src/components/charts/IntervalBar.tsx` | Unmapped |
| `meridian.JournalEntryForm` | financial | Draft a balanced journal entry. | `src/Meridian.Ui/dashboard/src/components/accounting/JournalEntryForm.tsx` | Unmapped |
| `meridian.KeyValueGrid` | composites | Present a record's facts as labelled values. | `src/Meridian.Ui/dashboard/src/components/data/key-value-grid.tsx` | `src/Meridian.Wpf/Workstation/Controls/InspectorPanelControl.xaml` |
| `meridian.LedgerTable` | financial | Browse posted journal lines within a ledger scope. | `src/Meridian.Ui/dashboard/src/components/accounting/LedgerTable.tsx` | Unmapped |
| `meridian.LocalDateText` | composites | Render a calendar date in the operator's locale without shifting the day. | `src/Meridian.Ui/dashboard/src/components/ui/local-date-text.tsx` | Unmapped |
| `meridian.MetricCard` | composites | Present one headline metric with its supporting context. | `src/Meridian.Ui/dashboard/src/components/data/metric-tile.tsx` | `src/Meridian.Wpf/Controls/MetricCard.xaml`<br>`src/Meridian.Wpf/Workstation/Controls/MetricTileControl.xaml` |
| `meridian.Money` | financial | Display or format amounts with their financial context. | `src/Meridian.Ui/dashboard/src/components/accounting/money.ts` | Unmapped |
| `meridian.MultiSelect` | composites | Choose several values from a bounded list. | `src/Meridian.Ui/dashboard/src/components/ui/multi-select.tsx` | Unmapped |
| `meridian.NavRail` | workstation | Provide top-level operator navigation. | `src/Meridian.Ui/dashboard/src/design-system/nav-rail.tsx` | Unmapped |
| `meridian.NumberInput` | primitives | Capture a numeric operator value. | `src/Meridian.Ui/dashboard/src/components/ui/number-input.tsx` | Unmapped |
| `meridian.OptimisticCell` | patterns | Show a pending edit beside its confirmed value until the server answers. | `src/Meridian.Ui/dashboard/src/components/data/optimistic-cell.tsx` | Unmapped |
| `meridian.Pagination` | composites | Move through a long record set in pages. | `src/Meridian.Ui/dashboard/src/components/data/pagination.tsx` | Unmapped |
| `meridian.PanelSurface` | primitives | Provide the plate surface that groups related content. | `src/Meridian.Ui/dashboard/src/components/ui/panel-surface.tsx` | Unmapped |
| `meridian.Popover` | composites | Show a small anchored surface with supporting detail or controls. | `src/Meridian.Ui/dashboard/src/components/ui/popover.tsx` | Unmapped |
| `meridian.ProgressBar` | primitives | Show completion of a bounded operation. | `src/Meridian.Ui/dashboard/src/components/ui/progress.tsx` | Unmapped |
| `meridian.ReadinessPanel` | financial | Summarize readiness checks for an operation or environment. | `src/Meridian.Ui/dashboard/src/components/operations/readiness-panel.tsx` | `src/Meridian.Wpf/Workstation/Controls/DiagnosticsChecklistControl.xaml` |
| `meridian.ReconciliationPanel` | financial | Compare source and book records while retaining evidence for breaks. | `src/Meridian.Ui/dashboard/src/components/accounting/ReconciliationComparisonPanel.tsx` | `src/Meridian.Wpf/Views/FundLedgerPage.xaml` |
| `meridian.RollforwardTrace` | financial | Trace a balance from opening through activity to closing. | `src/Meridian.Ui/dashboard/src/components/accounting/RollforwardTrace.tsx` | Unmapped |
| `meridian.SegmentedControl` | composites | Choose one of a few mutually exclusive views or modes. | `src/Meridian.Ui/dashboard/src/components/ui/segmented-control.tsx` | Unmapped |
| `meridian.Select` | primitives | Choose one value from a bounded list. | `src/Meridian.Ui/dashboard/src/components/ui/select.tsx` | Unmapped |
| `meridian.SelectionCompare` | patterns | Compare the currently selected records side by side. | `src/Meridian.Ui/dashboard/src/components/charts/SelectionCompare.tsx` | Unmapped |
| `meridian.SeverityBadge` | financial | Mark an item with operator severity. | `src/Meridian.Ui/dashboard/src/components/operations/severity-badge.tsx` | Unmapped |
| `meridian.Skeleton` | composites | Hold layout while a read is pending. | `src/Meridian.Ui/dashboard/src/components/ui/skeleton.tsx`<br>`src/Meridian.Ui/dashboard/src/components/data/skeleton.tsx` | Unmapped |
| `meridian.Sparkline` | analytics | Show a small trend beside a value. | `src/Meridian.Ui/dashboard/src/components/charts/Sparkline.tsx` | Unmapped |
| `meridian.StatementTable` | financial | Present a financial statement section with subtotals. | `src/Meridian.Ui/dashboard/src/components/accounting/StatementTable.tsx` | Unmapped |
| `meridian.Status` | financial | Name a workflow or health state with its severity. | `src/Meridian.Ui/dashboard/src/design-system/status.tsx` | `src/Meridian.Wpf/Workstation/Controls/HealthBadgeControl.xaml` |
| `meridian.StatusBanner` | composites | Communicate the current outcome of a section or operation. | `src/Meridian.Ui/dashboard/src/components/ui/status-banner.tsx` | `src/Meridian.Wpf/Controls/InlineAlertPanel.xaml` |
| `meridian.Stepper` | composites | Guide an ordered multi-step task. | `src/Meridian.Ui/dashboard/src/components/ui/stepper.tsx` | Unmapped |
| `meridian.Tabs` | composites | Switch between views inside one surface. | `src/Meridian.Ui/dashboard/src/components/ui/tabs.tsx` | Unmapped |
| `meridian.TaxLotTable` | financial | Browse tax lots for a position. | `src/Meridian.Ui/dashboard/src/components/accounting/TaxLotTable.tsx` | Unmapped |
| `meridian.TextArea` | primitives | Capture multi-line operator text such as rationale or notes. | `src/Meridian.Ui/dashboard/src/components/ui/text-area.tsx` | Unmapped |
| `meridian.TieOutPanel` | financial | Show whether two balances tie within tolerance. | `src/Meridian.Ui/dashboard/src/components/accounting/TieOutPanel.tsx` | Unmapped |
| `meridian.Toast` | composites | Confirm a completed operator action briefly. | `src/Meridian.Ui/dashboard/src/components/ui/toast.tsx` | Unmapped |
| `meridian.Toggle` | primitives | Switch one setting on or off immediately. | `src/Meridian.Ui/dashboard/src/components/ui/checkbox.tsx` | Unmapped |
| `meridian.Tooltip` | primitives | Explain a control or abbreviation on hover and focus. | `src/Meridian.Ui/dashboard/src/components/ui/tooltip.tsx` | Unmapped |
| `meridian.TrialBalance` | financial | Inspect debit and credit balances within the selected ledger scope. | `src/Meridian.Ui/dashboard/src/components/accounting/TrialBalanceTable.tsx` | `src/Meridian.Wpf/Views/FundLedgerPage.xaml` |
| `meridian.TrustStrip` | financial | Show data provenance and trust posture for the current surface. | `src/Meridian.Ui/dashboard/src/components/operations/trust-strip.tsx`<br>`src/Meridian.Ui/dashboard/src/design-system/trust-strip.tsx` | Unmapped |
| `meridian.ValidationIssueList` | financial | List validation issues with severity and location. | `src/Meridian.Ui/dashboard/src/components/operations/validation-issue-list.tsx` | Unmapped |
| `meridian.WorkspaceSection` | patterns | Head a section of a workspace with its title, status and actions. | `src/Meridian.Ui/dashboard/src/components/operations/workspace-section.tsx` | `src/Meridian.Wpf/Controls/SectionHeaderBar.xaml` |
| `meridian.WorkstationTopbar` | workstation | Expose global workstation context and navigation controls. | `src/Meridian.Ui/dashboard/src/components/meridian/workstation-topbar.tsx` | `src/Meridian.Wpf/MainWindow.xaml` |

## Retired portable exports

| Former name | Removed | Replacement |
| --- | --- | --- |
| `DenseDataTable` | 4.0 | `meridian.DataGrid` |
| `ExpandableDataTable` | 4.0 | `meridian.DataGrid` |
| `FilteredDataTable` | 4.0 | `meridian.DataGrid` |
| `Gauge` | 1.24 | `meridian.ProgressBar` |
| `LinearGauge` | 1.24 | `meridian.ProgressBar` |
| `Modal` | 2.0 | `meridian.Dialog` |
| `ModalBody` | 2.0 | `meridian.DialogBody` |
| `ModalFooter` | 2.0 | `meridian.DialogFooter` |
| `ModalForm` | 2.0 | `meridian.DialogForm` |
| `ModalHeader` | 2.0 | `meridian.DialogHeader` |

## Family membership

### primitives

`Accordion` · `AsyncCombobox` · `Badge` · `Breadcrumb` · `Button` · `Callout` · `Checkbox` · `Combobox` · `CommandPalette` · `ConnectionDot` · `ContextMenu` · `DETAIL_LEVELS` · `DOW` · `DatePicker` · `DateRangePicker` · `Delta` · `DetailDial` · `DetailOnly` · `Dialog` · `DialogBody` · `DialogFooter` · `DialogForm` · `DialogHeader` · `Disclosure` · `DisclosureHooks` · `DisclosureProvider` · `DisclosureRegion` · `DisclosureResidue` · `Drawer` · `DrawerBody` · `DrawerHeader` · `ErrorBoundary` · `Eyebrow` · `FieldInput` · `FileUpload` · `Flex` · `Form` · `FormDivider` · `FormErrorSummary` · `FormField` · `FormGrid` · `FormHooks` · `FormRow` · `FormSectionLabel` · `FormValidation` · `Format` · `FormatHooks` · `FormatProvider` · `FreshnessIndicator` · `GLYPHS` · `Grid` · `HotkeysProvider` · `Input` · `InstrumentChip` · `Kbd` · `LocalDate` · `LocalDateText` · `MultiSelect` · `NEGATIVE_STYLES` · `NotificationCenter` · `NumberInput` · `PanelSurface` · `Popover` · `ProgressBar` · `RadioGroup` · `SegmentedControl` · `Select` · `Slider` · `Spinner` · `SplitPane` · `Stack` · `StatusBanner` · `Stepper` · `TabPanel` · `Tabs` · `TagInput` · `TextArea` · `Timestamp` · `Toast` · `ToastProvider` · `Toggle` · `Tooltip` · `TreeView` · `Validators`

### coordination

`ANALYTICAL_SCOPES` · `Capsule` · `CapsuleBody` · `CapsuleFooter` · `CapsuleHeader` · `ContinuityFrame` · `ContinuityStatus` · `Datum` · `DatumGroup` · `DensityToggle` · `HandoverBrief` · `HandoverBriefChip` · `LinkedSelectionProvider` · `LinkedSelectionTarget` · `OBJECT_TYPES` · `ObjectHeader` · `ObjectHooks` · `ObjectModel` · `ObjectScope` · `ObjectScopeProvider` · `ObjectTrail` · `ObjectTrailList` · `ObjectTrailProvider` · `STRATEGY_FORMATION_STEPS` · `STRATEGY_LIFECYCLE` · `ScopeHooks` · `ScopeMark` · `ScopeMismatch` · `ScopedValue` · `SelectionHooks` · `StrategyModel` · `TIME_ROLES` · `TimeContext` · `TimeContextPanel` · `TimeContextProvider` · `TimeHooks` · `TimeRole` · `TrailHooks` · `WorkspaceContextBar` · `WorkspaceContextProvider` · `WorkspaceHooks`

### data

`BulkActionBar` · `BulkSelectCheckbox` · `CELL_FORMATS` · `ColumnChooser` · `ColumnManager` · `CompareSheet` · `CompareToggle` · `CompareTray` · `DENSITY` · `DataGrid` · `DataStateSwitch` · `EditableCell` · `EmptyState` · `EntitySummary` · `FilterBuilder` · `GRID_SCHEMAS` · `KeyValueGrid` · `MetricCard` · `OptimisticCell` · `OptimisticHooks` · `OptimisticProvider` · `OptimisticRowBar` · `Pagination` · `Registry` · `RegistryTable` · `SEVERITY` · `SavedViews` · `SelectionCompare` · `SelectionCompareHooks` · `SelectionCompareProvider` · `SelectionToolbar` · `Skeleton` · `SkeletonTable` · `TableHooks` · `Toolbar` · `ToolbarDivider` · `ToolbarGroup` · `ToolbarSpacer` · `VirtualizedList` · `WorksheetGrid`

### analytics

`AXIS_FONT` · `AnalyticalField` · `AnalyticalFigure` · `AnalyticalFigureGrid` · `AsOfControl` · `AxisChip` · `BarChart` · `CandleChart` · `CashFlowLadder` · `ChartAnnotations` · `ChartCard` · `ChartCursor` · `ChartCursorSync` · `ChartFrame` · `ChartTooltip` · `ComparisonPlate` · `ControlDependencyGraph` · `CorrelationHeatmap` · `DepthChart` · `DistributionRange` · `DonutChart` · `DotMatrix` · `DrawdownChart` · `DurationContribution` · `EquityCurve` · `FIGURE_ROLES` · `Figure` · `FigureSet` · `Fmt` · `GEOMETRIES` · `Histogram` · `IntervalBar` · `MATURITY_BUCKETS` · `MaturityLadder` · `OwnershipGraph` · `PeerComparisonStrip` · `PlateGrid` · `PnLCalendar` · `ROLES` · `ScatterChart` · `ScenarioSelector` · `SmallMultiples` · `Sparkline` · `TimeframeSwitcher` · `TraceChart` · `Treemap` · `WatchlistStrip` · `WaterfallChart` · `YieldCurve`

### evidence

`ADAPTER_POSTURES` · `AUTHORITIES` · `AdapterDiagnostics` · `AdapterHooks` · `AdapterPostureChip` · `AnnotationAnchor` · `AnnotationHooks` · `AnnotationLayer` · `AnnotationPanel` · `AnnotationProvider` · `AuthorityChip` · `AuthorityPanel` · `AuthorityStack` · `CalculationTrace` · `ConnectionState` · `CoverageMatrix` · `DataCondition` · `DataConditionLegend` · `DataConditionValue` · `DiffView` · `ENVELOPE_MARKS` · `EVIDENCE_SECTIONS` · `EnvelopeCoherence` · `EnvelopeMark` · `EnvelopePanel` · `EventTimeline` · `EvidenceInspector` · `EvidenceLink` · `EvidencePreview` · `EvidenceRail` · `EvidenceSection` · `GateRail` · `LineageGraph` · `LogTail` · `MaterialityAssessment` · `MaterialityBadge` · `ProvenanceChip` · `ProvenanceTrace` · `ReadinessPanel` · `STRATEGY_RUN_AXES` · `SeverityBadge` · `SlaChip` · `SourceCoverageSummary` · `Status` · `StrategyRunModel` · `TrustStrip` · `ValidationIssueList` · `ValueAuthority` · `ValueEnvelope`

### decision

`ACTION_STATES` · `ActionAvailability` · `ActionEnvelope` · `ActionEnvelopeProvider` · `ActionGuard` · `ActionGuardList` · `ActionHooks` · `ActionQueue` · `ActionQueueChip` · `ActionStateChip` · `AttestationPanel` · `CONSEQUENCE_KINDS` · `CaseQueue` · `ChangeReviewBar` · `ChangeSetDiff` · `ChangeSetHooks` · `ChangeSetProvider` · `ChangeSetReview` · `ClaimHeader` · `ConsequenceRail` · `DecisionConsequenceBar` · `DecisionFlow` · `DecisionFlowProvider` · `DecisionFlowRail` · `DecisionFlowStage` · `DecisionSnapshot` · `DecisionSnapshotPanel` · `InstructionLedger` · `QUEUE_RUNGS` · `ResolutionDrawer` · `SnapshotHooks` · `VersionConflictNotice` · `WorkspaceSection`

### accounting

`ASSURANCE_STAGES` · `AccountTree` · `AccountingPeriodSelector` · `AgingTable` · `AllocationEditor` · `AmountCell` · `Assurance` · `AssuranceChip` · `BasisBridge` · `BasisComparisonMatrix` · `CertificationMatrix` · `CloseCalendar` · `CommitmentBar` · `FxRevaluationTable` · `IncomeSchedule` · `JournalEntryForm` · `LedgerTable` · `LifecycleLanes` · `LifecycleRibbon` · `Money` · `PostingImpactPreview` · `ReconciliationPanel` · `RollforwardMatrix` · `RollforwardTrace` · `ScheduleLadder` · `ScheduleLadderSet` · `StatementTable` · `TaxLotTable` · `TieOutPanel` · `TrialBalance` · `VarianceCell`

### trading

`Blotter` · `DepthLadder` · `FillsFeed` · `OptionChainTable` · `OrderTicket` · `TimeAndSalesTape`

### shell

`ARCHETYPES` · `GlobalSearch` · `LayoutHooks` · `LayoutRegion` · `NavRail` · `ReadOnlyBanner` · `ReturnPath` · `RoleBadge` · `ScreenComposition` · `SessionControls` · `StatusBar` · `UserMenu` · `WorkspaceLayout` · `WorkspaceLayoutBar` · `WorkspaceLayoutGrid` · `WorkspaceLayoutProvider` · `WorkstationShell` · `WorkstationTopbar`
<!-- families:generated:end -->
