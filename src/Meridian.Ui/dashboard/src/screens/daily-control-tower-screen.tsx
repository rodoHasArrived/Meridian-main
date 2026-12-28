import { ReviewFilters } from "@/components/meridian/review-filters";
import { QUEUE_KEY_BINDINGS } from "@/lib/keymap";
import { DueChip } from "@/components/meridian/due-chip";
import { StatStrip } from "@/components/meridian/stat-strip";
import { WORKSPACE_KPI_IDS } from "@/lib/kpi-registry";
import { useState } from "react";
import { ArrowRight } from "lucide-react";
import { Link, useLocation, useNavigate } from "react-router-dom";
import type {
  AppShellAttentionState,
  AppShellTrustStripState,
  AppShellWorkflowContinuityViewModel
} from "@/app-shell.view-model";
import { updateWorkstationSearch } from "@/lib/workstation-close-routing";
import { Button } from "@/components/ui/button";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { DetailRail } from "@/components/meridian/detail-rail";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { buildAttentionSignalFact } from "@/components/meridian/attention-signal-fact";
import { StatusRow } from "@/components/meridian/status-row";
import {
  inboxScopeLabel, OperatorTriageActionDialog, OperatorTriageDetailRail, OperatorTriageInboxActions, OperatorTriageInboxError,
  OperatorTriageInboxFilters, OperatorTriageNotices, restoreTriageFilters, TriageAge, TriageAssignCheckbox,
  triageSelection, TriageSeverityStatus, triageStateExportValue, triageStateLabel
} from "@/components/meridian/operator-triage-queue";
import { useScreenPaletteActions } from "@/components/meridian/command-palette.actions";
import { triageSearchText, useOperatorTriageInbox, type OperatorTriageInboxState } from "@/components/meridian/use-operator-triage-inbox";
import { ATTENTION_COUNT_RULE, countAttention, needsAttention } from "@/lib/attention-items";
import { useQueueKeyboard } from "@/lib/use-queue-keyboard";
import { SeverityBadge } from "@/components/operations";
import { TodayBooksBrief } from "@/components/meridian/today-books-brief";
import { TodayBreakFacts, TodayGroupHeading, TodayPaymentAmount, TodaySetupList } from "@/components/meridian/today-queue-parts";
import { ATTENTION_GROUP_LABELS } from "@/lib/attention-groups";
import { AMOUNT_NOT_KNOWN } from "@/lib/reconciliation-break-headline";
import {
  buildDailyControlTowerModel, buildTodayQueueRows, describeTodayQueueRank, todayQueueRowKey, todayRowVisitTimes, type TodayQueueRow
} from "@/lib/daily-control-tower";
import { eyebrowClassName } from "@/design-system/label-case";
import { pluralizeCount, VALUE_STATE_LABELS } from "@/lib/format";
import { toSeverity } from "@/design-system/status-styles";
import { SegmentedControl } from "@/components/ui/segmented-control";
import { SinceLastVisitBadge } from "@/components/meridian/since-last-visit-badge";
import {
  classifySinceLastVisit, describeSinceLastVisit, summarizeSinceLastVisit, TODAY_QUEUE_VISIT_SURFACE, useSinceLastVisit,
  type SurfaceVisitServices
} from "@/lib/since-last-visit";

/** Which source the one Today queue shows (UX consolidation P1). */
export type TodayQueueSource = "all" | "workspace" | "inbox";

export interface DailyControlTowerScreenProps {
  viewModel: AppShellWorkflowContinuityViewModel;
  trustStrip: AppShellTrustStripState;
  /** The shell attention state the masthead pill shows; Today lists every signal behind it. */
  attention: AppShellAttentionState;
  /**
   * The shell's shared-inbox state, so Today triages the same inbox the sidebar badges count.
   * Omit it to let Today read the inbox itself (a standalone render).
   */
  triage?: OperatorTriageInboxState;
  refreshing?: boolean;
  /** Test seam for the per-viewer visit record behind "new since you last looked". */
  visitServices?: Partial<SurfaceVisitServices>;
}

type QueueSelection = { source: "workspace"; id: string } | { source: "inbox" } | null;

const EVIDENCE_PANEL_ID = "daily-control-tower-evidence-detail";
const TRIAGE_PANEL_ID = "daily-control-tower-triage-detail";

export function DailyControlTowerScreen(props: DailyControlTowerScreenProps) {
  // A matching work-item ID in another account must not restore a prior selection.
  const account = props.viewModel.operatingScope.fundAccountId ?? "all";
  return props.triage
    ? <DailyControlTowerQueue key={account} {...props} triage={props.triage} />
    : <DailyControlTowerWithOwnInbox key={account} {...props} />;
}

function DailyControlTowerWithOwnInbox(props: DailyControlTowerScreenProps) {
  const triage = useOperatorTriageInbox({
    fundAccountId: props.viewModel.operatingScope.fundAccountId,
    refreshKey: props.refreshing ?? false
  });
  return <DailyControlTowerQueue {...props} triage={triage} />;
}

function DailyControlTowerQueue({
  viewModel,
  trustStrip,
  attention,
  triage,
  visitServices
}: DailyControlTowerScreenProps & { triage: OperatorTriageInboxState }) {
  const model = buildDailyControlTowerModel(viewModel, trustStrip);
  const fundAccountId = viewModel.operatingScope.fundAccountId;
  // The shared inbox's read, filters and in-flight / unconfirmed command live above the Source
  // filter (in the shell), so filtering inbox rows out of the grid never drops a pending command.
  const location = useLocation();
  const navigate = useNavigate();
  const sourceQuery = new URLSearchParams(location.search).get("source");
  const queueSource: TodayQueueSource = sourceQuery === "workspace" || sourceQuery === "inbox" ? sourceQuery : "all";
  const priorityQuery = new URLSearchParams(location.search).get("todayPriority");
  const priority = priorityQuery === "blocked" || priorityQuery === "action" ? priorityQuery : "all";
  function setQueueSource(value: TodayQueueSource, severity: string = priority) {
    const search = updateWorkstationSearch(location.search, "source", value === "all" ? null : value);
    navigate({ search: updateWorkstationSearch(search, "todayPriority",
      severity === "blocked" || severity === "action" ? severity : null), hash: location.hash });
  }
  // Triage-in-place: the operator inspects any row without leaving Today. A workspace signal
  // shows its evidence; an inbox item shows its triage actions. Falls back to the first row, the
  // next thing to decide, until one is chosen or when it leaves the grid.
  const [selection, setSelection] = useState<QueueSelection>(null);
  const paletteUnavailable = !triage.actionsAvailable ? "Durable triage is unavailable." : null;
  const paletteAcknowledgeable = triage.bulkEligibility("BulkAcknowledge").filter((entry) => entry.eligible).length;
  const paletteSnoozable = triage.bulkEligibility("BulkSnooze").filter((entry) => entry.eligible).length;
  useScreenPaletteActions("today", [
    {
      id: "today.bulk-acknowledge",
      verbLabel: "Acknowledge selected inbox items",
      description: "Opens the acknowledge confirmation for the checked Today items.",
      keywords: ["today", "triage", "acknowledge"],
      disabled: paletteUnavailable !== null || paletteAcknowledgeable === 0,
      disabledReason: paletteUnavailable ?? (paletteAcknowledgeable === 0 ? "No selected item can be acknowledged." : null),
      run: () => triage.openAction("BulkAcknowledge")
    },
    {
      id: "today.bulk-snooze",
      verbLabel: "Snooze selected inbox items",
      description: "Opens the snooze confirmation for the checked Today items.",
      keywords: ["today", "triage", "snooze"],
      disabled: paletteUnavailable !== null || paletteSnoozable === 0,
      disabledReason: paletteUnavailable ?? (paletteSnoozable === 0 ? "No selected item can be snoozed." : null),
      run: () => triage.openAction("BulkSnooze")
    }
  ]);

  const search = triage.search.trim().toLowerCase();
  // Merge before searching so a case can be found by either source's wording. Use the
  // inbox identity for owner, visibility and triage actions even if the case title matched.
  const everyRow = buildTodayQueueRows(model.queueRows, triage.inbox?.items ?? []);
  // Integrations nobody has set up sit in their own closed list below the queue, under any filter.
  const allRows = everyRow.filter((row) => row.group !== "setup");
  const setupRows = everyRow.filter((row) => row.group === "setup");
  const matchingRows = allRows
    .filter((row) => row.source === "workspace" ? !triage.mineOnly
      : triage.owner === "mine" ? row.owner === triage.inbox?.actorId : triage.owner !== "unassigned" || !row.owner)
    .filter((row) => !search || `${row.label} ${row.detail} ${row.workspaceLabel} ${row.source === "inbox" ? triageSearchText(row.item) : ""}`.toLowerCase().includes(search))
    .filter((row) => triage.visibility === "all" || (triage.visibility === "snoozed" ? row.snoozed : needsAttention(row)))
    .filter((row) => queueSource === "all" || row.source === queueSource);
  const queueRows = matchingRows.filter(row => priority === "all" || priority === row.severity);
  const visibleInbox = new Set(queueRows.filter(row => row.source === "inbox").map(row => row.id));
  const hiddenSelections = triage.checkedIds.filter(id => !visibleInbox.has(id)).length;
  const selectedKey = selection?.source === "workspace"
    ? todayQueueRowKey("workspace", selection.id)
    : selection?.source === "inbox" && triage.selectedId ? todayQueueRowKey("inbox", triage.selectedId) : null;
  const selectedRow = queueRows.find((row) => row.key === selectedKey || (selection?.source === "workspace" && row.workspaceSignalId === selection.id))
    ?? queueRows[0]
    ?? null;
  const selectedInboxItem = selectedRow?.source === "inbox" ? selectedRow.item : null;
  const position = selectedRow ? queueRows.indexOf(selectedRow) : -1;
  const rankReason = selectedRow ? describeTodayQueueRank(queueRows, selectedRow.key) : null;
  // New since you last looked (UX Phase E): rows that appeared or changed after this viewer's
  // previous visit to Today, kept per operator by the server.
  const sinceLastVisit = useSinceLastVisit(TODAY_QUEUE_VISIT_SURFACE, visitServices);
  const visitBaseline = sinceLastVisit.baseline;
  const sinceLastVisitLine = describeSinceLastVisit(sinceLastVisit, summarizeSinceLastVisit(queueRows.map(todayRowVisitTimes), visitBaseline), "Items");

  const selectRow = (row: TodayQueueRow) => {
    if (row.source === "inbox") {
      triage.setSelectedId(row.id);
      triage.closeAction();
      setSelection({ source: "inbox" });
    } else {
      setSelection({ source: "workspace", id: row.id });
    }
  };

  function stepQueue(offset: -1 | 1) {
    const row = queueRows[position + offset];
    if (!row) return;
    selectRow(row);
    requestAnimationFrame(() => {
      document.querySelector('#daily-control-tower-queue [aria-selected="true"]')?.scrollIntoView?.({ block: "nearest" });
    });
  }

  // The attention list before any filter, counted by the one rule: the same list and the same
  // rule as the sidebar badges and the masthead pill.
  const attentionCounts = countAttention(allRows);
  const otherItemCount = allRows.length - attentionCounts.total;
  const inboxState = triage.inbox ? "ready" : triage.error ? "unavailable" : "loading";
  const showsInbox = queueSource !== "workspace";

  const queueColumns: TableWorkbenchColumn<TodayQueueRow>[] = [
    {
      id: "select",
      label: "",
      srLabel: "Select inbox item for bulk actions",
      render: (row) => row.source === "inbox" ? <TriageAssignCheckbox triage={triage} item={row.item} /> : null
    },
    {
      id: "item",
      label: "Item",
      exportValue: (row) => row.label,
      // Keep merged provenance visible even when the grid hides its Source column.
      render: (row) => (
        <div className="flex min-w-0 max-w-[32rem] items-center gap-2">
          <span className="shrink-0">
            {row.source === "workspace"
              ? <SeverityBadge status={toSeverity(row.focus.badgeVariant)} label={row.focus.statusLabel} />
              : row.item.kind === "ReconciliationBreak" && (row.severity === "action" || row.severity === "blocked")
                ? <SeverityBadge status={row.severity === "blocked" ? "blocked" : "review"} />
                : <TriageSeverityStatus item={row.item} />}
          </span>
          <span className="min-w-0">
            <span className="block truncate font-medium text-foreground" title={`${row.label}. ${row.detail}`}>{row.label}</span>
            <TodayBreakFacts row={row} />
            {row.focus?.item.reconciliationBreak ? <span className="block text-xs text-muted-foreground">{row.sourceLabel}</span> : null}
          </span>
          {(() => { const mark = classifySinceLastVisit(todayRowVisitTimes(row), visitBaseline); return mark ? <SinceLastVisitBadge mark={mark} /> : null; })()}
        </div>
      )
    },
    { id: "source", label: "Source", priority: "medium", exportValue: (row) => row.sourceLabel, render: (row) => row.focus?.item.reconciliationBreak ? row.source === "inbox" ? "Shared inbox" : "Workspace signal" : row.sourceLabel },
    { id: "workspace", label: "Workspace", priority: "low", exportValue: (row) => row.workspaceLabel, render: (row) => row.workspaceLabel },
    {
      id: "owner",
      label: "Owner",
      priority: "low",
      exportValue: (row) => row.owner,
      hideWhenEmpty: (row) => !row.owner,
      emptyNote: "Owner: no item is assigned",
      render: (row) => row.owner ?? (row.source === "inbox" ? "Unassigned" : "Not tracked")
    },
    {
      id: "age",
      label: "Age",
      priority: "medium",
      className: "whitespace-nowrap tabular-nums",
      exportValue: (row) => row.observedAt,
      hideWhenEmpty: (row) => !row.observedAt,
      emptyNote: "Age: no item has an observed time",
      // A single missing age is a dash with its reason on hover, not "Age unavailable" per row.
      render: (row) => row.observedAt ? <TriageAge value={row.observedAt} /> : <span title="No observed time is linked to this item" aria-label="No observed time">{VALUE_STATE_LABELS.unavailable}</span>
    },
    {
      id: "due",
      label: "Due",
      className: "whitespace-nowrap tabular-nums",
      exportValue: (row) => row.dueAt,
      hideWhenEmpty: (row) => !row.dueAt,
      emptyNote: "Due: no item has a due time",
      render: (row) => <DueChip dueAt={row.dueAt} />
    },
    {
      id: "state",
      label: "Triage",
      priority: "low",
      exportValue: (row) => row.source === "inbox" ? triageStateExportValue(row.item) : "Signal only",
      render: (row) => row.source === "inbox" ? triageStateLabel(row.item) : "Signal only"
    },
    {
      id: "action",
      label: "Next action",
      render: (row) => <QueueRowAction row={row} />
    },
    { id: "group", label: "Group", hideable: true, defaultHidden: true, exportValue: (row) => ATTENTION_GROUP_LABELS[row.group], render: (row) => ATTENTION_GROUP_LABELS[row.group] },
    {
      id: "amount",
      label: "Amount",
      hideable: true,
      defaultHidden: true,
      hideWhenEmpty: (row) => !row.breakFacts && row.paymentAmount === undefined,
      emptyNote: "Amount: no item carries one",
      exportValue: (row) => {
        if (!row.breakFacts && row.paymentAmount === undefined) return null;
        const amount = row.breakFacts ? row.breakFacts.amount : row.paymentAmount;
        return amount ? `${amount.value} ${amount.currency}` : AMOUNT_NOT_KNOWN;
      },
      render: (row) => row.breakFacts ? <TodayBreakFacts row={row} />
        : row.paymentAmount === undefined ? null : <TodayPaymentAmount amount={row.paymentAmount} />
    },
    {
      id: "output",
      label: "Affected output",
      hideable: true,
      defaultHidden: true,
      exportValue: (row) => row.focus?.outputLabel ?? null,
      render: (row) => row.focus?.outputLabel ?? "See source workspace"
    },
    {
      id: "evidence",
      label: "Evidence",
      hideable: true,
      defaultHidden: true,
      exportValue: (row) => row.focus?.proof?.label ?? null,
      render: (row) => row.focus?.proof?.label ?? (row.source === "workspace" ? "Evidence not linked" : "Triage activity in detail")
    }
  ];

  const queueKeyboard = useQueueKeyboard({
    rows: queueRows,
    selectedId: selectedRow?.key ?? null,
    getId: (row: TodayQueueRow) => row.key,
    onSelect: selectRow,
    // Inbox actions act on the selected shared-inbox item; each opens its reviewed dialog.
    actions: [
      { key: QUEUE_KEY_BINDINGS.assign.keys, label: "Assign", enabled: triage.capability(selectedInboxItem, "canAssign"), run: () => triage.openAction("Assign", selectedInboxItem) },
      { key: QUEUE_KEY_BINDINGS.acknowledge.keys, label: "Acknowledge", enabled: triage.capability(selectedInboxItem, "canAcknowledge"), run: () => triage.openAction("Acknowledge", selectedInboxItem) },
      { key: QUEUE_KEY_BINDINGS.snooze.keys, label: "Snooze", enabled: triage.capability(selectedInboxItem, "canSnooze"), run: () => triage.openAction("Snooze", selectedInboxItem) }
    ]
  });

  const otherItemsText = otherItemCount > 0
    ? ` ${pluralizeCount(otherItemCount, "other item")} (informational or snoozed) ${otherItemCount === 1 ? "is" : "are"} listed under All items.`
    : "";
  const emptyText = showsInbox && !triage.inbox
    ? triage.error ? "The shared inbox is unavailable." : "The shared inbox is loading."
    : priority !== "all" || search || triage.owner !== "all" || triage.visibility !== "active"
      ? queueSource === "workspace" ? "No workspace signals match these filters."
        : queueSource === "inbox"
          ? triage.owner === "mine" ? "No shared inbox items are assigned to you in these filters."
            : triage.owner === "unassigned" ? "No unassigned shared inbox items match these filters." : "No shared inbox items match these filters."
          : "No queue items match these filters."
      : queueSource === "workspace" ? `${model.emptyQueueText}${otherItemsText}`
        : queueSource === "inbox" ? `No shared inbox items need attention.${otherItemsText}`
          : `No loaded items need attention.${otherItemsText}`;

  return (
    <div className="space-y-2">
      <h2 className="sr-only">What needs an operator decision now</h2>
      <StatStrip ids={WORKSPACE_KPI_IDS.today} label="Today headline metrics" compact />
      <section aria-label="Priority decision">
        {/* The masthead and Today share one attention object; retain every signal and its
            recovery path while showing only open issues in the collapsed row. */}
        <StatusRow
          label="Workstation status"
          clearText="No open issues in loaded signals"
          facts={attention.signals.map((signal) => buildAttentionSignalFact(signal, viewModel.operatingScope))}
          action={
            <>
              <Button asChild variant="outline" size="sm">
                <Link to={model.nextActionHref} aria-label={model.nextActionAriaLabel}>
                  {model.nextActionLabel}<ArrowRight className="h-3.5 w-3.5" aria-hidden="true" />
                </Link>
              </Button>
            </>
          }
        />
      </section>

      {/* One queue grid over the one attention list (UX consolidation P1). The count beside the
          heading, the Source filter counts, the rows in the default view, the sidebar badges and
          the masthead pill are all this list counted by the one rule, which is stated here once. */}
      <section aria-labelledby="today-queue-heading" className="space-y-2" data-today-inbox-state={inboxState}>
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex min-w-0 flex-wrap items-center gap-x-2 gap-y-1">
            <h3 id="today-queue-heading" className="text-sm font-semibold">Queue</h3>
            <p className="text-xs text-muted-foreground" data-testid="today-attention-count">
              {!triage.inbox && attentionCounts.total === 0
                ? "Queue count incomplete"
                : `${attentionCounts.total} need${attentionCounts.total === 1 ? "s" : ""} attention`} · {ATTENTION_COUNT_RULE}
              {triage.inbox ? "" : triage.error ? " · shared inbox unavailable" : " · shared inbox loading"}
            </p>
          </div>
          <section aria-label="Daily control tower confidence" className="space-y-2">
            <div className="flex flex-wrap items-center justify-between gap-x-3 gap-y-1 text-xs">
              {showsInbox && triage.inbox ? (
                <div className="flex flex-wrap items-center gap-2" role="group" aria-label="Inbox filters" aria-busy={triage.loading || triage.busy}>
                  <span className={fundAccountId ? "text-muted-foreground" : "sr-only"}>{inboxScopeLabel(fundAccountId)}</span>
                  {/* A seeded preview inbox is read-only by design, not a fault: its triage buttons are
                      simply disabled. Only a real loss of durable triage interrupts the operator. */}
                  {!triage.inbox.persistenceAvailable && !SEEDED_INBOX_REASON.test(triage.inbox.unavailableReason ?? "") ? (
                    <span role="alert" className="text-xs text-warning">
                      {triage.inbox.unavailableReason ?? "Durable triage is unavailable. Actions are disabled."}
                    </span>
                  ) : null}
                  <OperatorTriageInboxActions />
                </div>
              ) : null}
            </div>
            {showsInbox && triage.loading ? <p role="status" className="text-xs text-muted-foreground">Refreshing authorized inbox…</p> : null}
            {showsInbox && triage.error ? <OperatorTriageInboxError triage={triage} unaffectedText="Workspace signals in this queue are unaffected" /> : null}
          </section>
        </div>
        <div className="flex flex-wrap items-center justify-between gap-2">
          <SegmentedControl
            aria-label="Queue source"
            size="sm"
            value={queueSource}
            onChange={(value) => setQueueSource(value as TodayQueueSource)}
            options={[
              { value: "all", label: "All", count: triage.inbox ? attentionCounts.total : undefined },
              { value: "workspace", label: "Workspace signals", count: attentionCounts.bySource.workspace },
              { value: "inbox", label: "Shared inbox", count: triage.inbox ? attentionCounts.bySource.inbox : undefined }
            ]}
          />
          <ReviewFilters label="Filter matching items by severity" value={priority}
            incomplete={showsInbox && (!triage.inbox || triage.loading || Boolean(triage.error))}
            onChange={value => setQueueSource(queueSource, value)}
            options={[
              { id: "all", label: "All severities", count: matchingRows.length },
              { id: "blocked", label: "Blocked", count: matchingRows.filter(row => row.severity === "blocked").length, urgent: true },
              { id: "action", label: "Action needed", count: matchingRows.filter(row => row.severity === "action").length }
            ]} />
        </div>
        {sinceLastVisitLine ? <p className="text-xs text-muted-foreground" data-testid="today-since-last-visit">{sinceLastVisitLine}</p> : null}
        {sinceLastVisit.status === "ready" && visitBaseline ? <TodayBooksBrief key={visitBaseline} since={visitBaseline} fundAccountId={fundAccountId} /> : null}
        {/* Command outcome and unconfirmed-command recovery stay visible under every Source filter. */}
        <OperatorTriageNotices triage={triage} showPersistence={false} />

        {hiddenSelections > 0 && <p role="status" className="text-xs text-warning">
          {hiddenSelections} selected outside these filters. Bulk actions include all checked inbox items.
          <Button type="button" size="sm" variant="ghost" onClick={triage.clearChecked}>Clear checked items</Button>
        </p>}
        {triage.mineOnly && queueSource !== "inbox" && model.queueRows.length > 0 ? (
          <p role="status" className="text-xs text-muted-foreground">Workspace signals have no owner, so Assigned to me hides them.</p>
        ) : null}
        <div onKeyDownCapture={queueKeyboard} className="today-queue grid gap-4 xl:grid-cols-[minmax(0,1fr)_24rem]">
          <TableWorkbench
            compactToolbar
            workbenchId="operator-inbox"
            sourceKey={`${triage.inbox?.actorId ?? "pending"}:${fundAccountId ?? "all"}`}
            completePopulation={Boolean(triage.inbox && !triage.loading && !triage.error)}
            sourceDescription={`Today queue: workspace signals from the workstation data and ${triage.inbox ? `the shared inbox as of ${triage.inbox.asOf}` : "no loaded shared inbox"}. Counts are ${ATTENTION_COUNT_RULE}.`}
            searchText={triage.search}
            onSearchTextChange={triage.setSearch}
            filterState={{ source: queueSource, priority, visibility: triage.visibility, owner: triage.owner }}
            onRestoreFilters={(filters) => {
              restoreTriageFilters(triage, filters);
              setQueueSource(filters.source === "workspace" || filters.source === "inbox" ? filters.source : "all", filters.priority ?? "all");
            }}
            filters={<OperatorTriageInboxFilters triage={triage} visibilityLabel="Show" activeLabel="Needs attention"
              mineLabel="Assigned to me" showMine={Boolean(triage.inbox)} />}
            selection={showsInbox && triage.inbox ? triageSelection(triage) : undefined}
            tableId="daily-control-tower-queue"
            columns={queueColumns}
            rows={queueRows}
            getRowId={(row) => row.key}
            getRowGroup={(row) => ({ id: row.group, label: <TodayGroupHeading group={row.group}
              count={queueRows.filter((candidate) => candidate.group === row.group).length}
              hasAmounts={queueRows.some((candidate) => candidate.breakFacts?.amount)} /> })}
            getRowAriaLabel={(row) => `${row.label}. ${row.sourceLabel}. ${row.source === "workspace" ? row.focus.statusLabel : row.item.tone}. ${row.detail}`}
            getRowSelectAriaLabel={(row) => row.label}
            getRowAriaControls={(row) => row.source === "workspace" ? EVIDENCE_PANEL_ID : TRIAGE_PANEL_ID}
            getRowAriaExpanded={(row) => row.key === selectedRow?.key}
            onRowSelect={selectRow}
            selectedRowId={selectedRow?.key ?? null}
            emptyText={emptyText}
            ariaLabel="Today queue"
            maxVisibleRows={null}
          />
          {selectedRow ? (
            <div className="today-selection">
              <div className="today-navigation" role="group" aria-label="Queue navigation">
                <Button size="sm" variant="outline" disabled={position <= 0}
                  onClick={() => stepQueue(-1)}>Previous item</Button>
                <span aria-live="polite">{position + 1} of {queueRows.length}</span>
                <Button size="sm" variant="outline" disabled={position >= queueRows.length - 1}
                  onClick={() => stepQueue(1)}>Next item</Button>
              </div>
              {rankReason ? <p className="text-xs leading-5 text-muted-foreground" data-testid="today-rank-reason"><span className="font-medium text-foreground">Why ranked here: </span>{rankReason}</p> : null}
              {selectedRow.source === "inbox"
                ? <OperatorTriageDetailRail id={TRIAGE_PANEL_ID} triage={triage} item={selectedRow.item}
                    route={selectedRow.route} title={selectedRow.label} caseEvidence={selectedRow.focus?.proof?.timestampLabel} />
                : <WorkspaceEvidenceRail row={selectedRow} />}
            </div>
          ) : null}
        </div>
        <TodaySetupList items={setupRows} />
        <OperatorTriageActionDialog triage={triage} />
      </section>
    </div>
  );
}

function QueueRowAction({ row }: { row: TodayQueueRow }) {
  const linkClassName = "inline-flex items-center gap-1 font-medium text-primary hover:underline focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40";
  if (row.source === "workspace") {
    return (
      <Link to={row.focus.item.route} className={linkClassName} aria-label={row.focus.item.ariaLabel}>
        <span>{row.focus.item.actionLabel}</span>
        <ArrowRight className="h-3 w-3" aria-hidden="true" />
      </Link>
    );
  }
  const route = row.route;
  return route ? (
    <Link to={route} className={linkClassName} aria-label={`Open ${row.label} in its workspace`}>
      <span>Open in workspace</span>
      <ArrowRight className="h-3 w-3" aria-hidden="true" />
    </Link>
  ) : <span className="text-xs text-muted-foreground">Route unavailable</span>;
}

function WorkspaceEvidenceRail({ row }: { row: Extract<TodayQueueRow, { source: "workspace" }> }) {
  const { focus } = row;
  return (
    <DetailRail
      id={EVIDENCE_PANEL_ID}
      ariaLabel={`${focus.item.label} evidence summary`}
      title={focus.item.label}
      fields={focus.proofPassportItems.slice(0, 4).map((passportItem) => ({ label: passportItem.label,
        value: <><span>{passportItem.value}</span><p className="mt-1 text-xs leading-5 text-muted-foreground">{passportItem.detail}</p></> }))}
    >
      <p className="mt-3 text-sm leading-6 text-foreground">{row.detail}</p>
      <p role="status" aria-atomic="true" className="my-3 text-sm leading-6 text-muted-foreground">{focus.proofPassportSummary}</p>
      {focus.proofPassportItems.length > 4 ? (
        <TechnicalDetails
          label="More evidence"
          description="Downstream usage, blockers, evidence packets, and audit trail for the selected queue item."
        >
          <dl className="grid gap-2">
            {focus.proofPassportItems.slice(4).map((passportItem) => (
              <div key={passportItem.id} className="rounded border border-border bg-card p-2">
                <dt className={eyebrowClassName(passportItem.label)}>{passportItem.label}</dt>
                <dd className="mt-1 text-xs font-medium leading-5 text-foreground">{passportItem.value}</dd>
                <dd className="mt-1 text-xs leading-5 text-muted-foreground">{passportItem.detail}</dd>
              </div>
            ))}
          </dl>
        </TechnicalDetails>
      ) : null}
    </DetailRail>
  );
}

const SEEDED_INBOX_REASON = /^Seeded read-only inbox\./i;
