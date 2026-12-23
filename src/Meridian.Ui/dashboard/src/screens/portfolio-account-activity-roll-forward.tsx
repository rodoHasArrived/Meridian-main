/**
 * Roll-forward: opening holdings + activity = expected closing holdings, compared with an independent
 * closing snapshot by the server at zero tolerance. Read-only, so a saved link re-runs it.
 */
import { useCallback, useEffect, useState } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import {
  RETAINED_STAGE_LIST_LIMIT,
  listHoldingsMigrationStages,
  rollForwardAccountActivity,
  type AccountActivityRollForwardReport,
  type AccountActivityStage,
  type HoldingsStageSummary,
  type RetainedStageList
} from "@/lib/api/account-activity.api";
import { pluralizeCount } from "@/lib/format";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { ErrorState, Field, IdentityBasisSelect, IdentityTable } from "@/screens/portfolio-exchange-shared";
import {
  buildRollForwardView,
  describeActivityError,
  eligibleSnapshots,
  snapshotLabel,
  type ActivityUrlState
} from "@/screens/portfolio-account-activity.view-model";
import type { HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";

type RollForwardQuery = Pick<ActivityUrlState, "openingStageId" | "closingStageId" | "cashDateBasis" | "activitySource" | "identityBasis">;
type View = ReturnType<typeof buildRollForwardView>;
type Line = View["cash"][number];

const lineColumns = (label: string): DenseDataTableColumn<Line>[] => [
  { id: "key", label, rowHeader: true, render: (row) => <span className="font-mono">{row.label}</span> },
  { id: "opening", label: "Opening", numeric: true, render: (row) => row.openingLabel },
  { id: "activity", label: "Activity", numeric: true, render: (row) => row.activityLabel },
  { id: "expected", label: "Expected closing", numeric: true, render: (row) => row.expectedLabel },
  { id: "actual", label: "Observed closing", numeric: true, render: (row) => row.actualLabel },
  { id: "difference", label: "Difference", numeric: true, render: (row) => row.differenceLabel },
  { id: "status", label: "Result", render: (row) => <StatusBadge status={row.status.severity} label={row.status.label} /> }
];
const withNote = (label: string): DenseDataTableColumn<Line>[] => [...lineColumns(label), { id: "note", label: "Note", render: (row) => row.note }];
const instrumentColumns = withNote("Instrument");
const cashColumns = withNote("Currency");
const corporateActionColumns: DenseDataTableColumn<View["corporateActions"][number]>[] = [
  { id: "transaction", label: "Transaction", rowHeader: true, render: (row) => <span className="font-mono">{row.transactionLabel}</span> },
  { id: "date", label: "Trade date", render: (row) => row.dateLabel },
  { id: "ratio", label: "Ratio", render: (row) => row.ratioLabel },
  { id: "before", label: "Units before", numeric: true, render: (row) => row.beforeLabel },
  { id: "expected", label: "Change by ratio", numeric: true, render: (row) => row.ratioChangeLabel },
  { id: "stated", label: "Change stated", numeric: true, render: (row) => row.statedChangeLabel },
  { id: "status", label: "Result", render: (row) => <StatusBadge status={row.status.severity} label={row.status.label} /> },
  { id: "note", label: "Note", render: (row) => row.note }
];

export function RollForwardSection({ stage, registerEntries, query, onQueryChange }: {
  stage: AccountActivityStage;
  /** Observations now in the account's register; a report over the register is re-read when it grows. */
  registerEntries: number | null;
  query: RollForwardQuery;
  onQueryChange: (patch: Partial<RollForwardQuery>) => void;
}) {
  const [snapshots, setSnapshots] = useState<RetainedStageList<HoldingsStageSummary> | null>(null);
  const [snapshotError, setSnapshotError] = useState<HoldingsMigrationErrorView | null>(null);
  const [report, setReport] = useState<AccountActivityRollForwardReport | null>(null);
  const [reportError, setReportError] = useState<HoldingsMigrationErrorView | null>(null);
  const [busy, setBusy] = useState(false);
  const [attempt, setAttempt] = useState(0);
  const { openingStageId, closingStageId, cashDateBasis } = query;
  const activitySource = query.activitySource ?? "stage";
  const identityBasis = query.identityBasis ?? "SourceIdentifiers";
  const { stageId, sourceSystem } = stage;

  useEffect(() => {
    const controller = new AbortController();
    listHoldingsMigrationStages(RETAINED_STAGE_LIST_LIMIT, { signal: controller.signal })
      .then((data) => { if (!controller.signal.aborted) setSnapshots(data); })
      .catch((error: unknown) => { if (!controller.signal.aborted) setSnapshotError(describeActivityError(error, "snapshots")); });
    return () => controller.abort();
  }, []);

  const run = useCallback(async (signal: AbortSignal) => {
    if (!openingStageId || !closingStageId || !cashDateBasis) return;
    setBusy(true);
    setReportError(null);
    try {
      const data = await rollForwardAccountActivity({
        openingStageId, closingStageId, cashDateBasis, identityBasis,
        ...(activitySource === "register" ? { activitySourceSystem: sourceSystem } : { activityStageId: stageId })
      }, { signal });
      if (!signal.aborted) setReport(data);
    } catch (error) {
      if (!signal.aborted) setReportError(describeActivityError(error, "rollForward"));
    } finally {
      if (!signal.aborted) setBusy(false);
    }
  }, [activitySource, cashDateBasis, closingStageId, identityBasis, openingStageId, sourceSystem, stageId]);

  const registerRevision = activitySource === "register" ? registerEntries : null;
  // Every input is explicit, so the report always belongs to the inputs shown: a change drops the
  // old report and, once all inputs are stated, reads the new one.
  useEffect(() => {
    const controller = new AbortController();
    setReport(null);
    setReportError(null);
    void run(controller.signal);
    return () => controller.abort();
  }, [run, registerRevision, attempt]);

  const eligible = snapshots ? eligibleSnapshots(snapshots.stages, stage.accountId) : [];
  const incomplete = snapshots !== null && (snapshots.truncated || snapshots.unreadable > 0);
  const view = report ? buildRollForwardView(report) : null;
  const picker = (id: "openingStageId" | "closingStageId", label: string) => {
    const value = query[id] ?? "";
    return (
      <div className="flex min-w-[18rem] flex-1 flex-col gap-1.5">
        <Label htmlFor={`roll-forward-${id}`}>{label}</Label>
        <Select id={`roll-forward-${id}`} value={value} placeholder="Choose a holdings snapshot" onChange={(event) => onQueryChange({ [id]: event.target.value })}>
          {value && !eligible.some((snapshot) => snapshot.stageId === value) ? <option value={value}>{`Stage ${value.slice(0, 8)} (from the link)`}</option> : null}
          {eligible.map((snapshot) => <option key={snapshot.stageId} value={snapshot.stageId}>{snapshotLabel(snapshot)}</option>)}
        </Select>
      </div>
    );
  };

  return (
    <Card>
      <CardHeader>
        <CardTitle>5. Check against holdings snapshots</CardTitle>
        <CardDescription>
          Adds the activity to an opening holdings snapshot and compares the result with a closing snapshot, per instrument and per
          currency, with no tolerance. Differences are reported and never adjusted.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {snapshotError ? <ErrorState error={snapshotError} /> : null}
        {snapshots && eligible.length < 2 ? (
          <StatusBanner tone="info" title={`${eligible.length === 0 ? "No" : "One"} ready holdings snapshot of account ${stage.accountId ?? "unknown"}${incomplete ? ` among the ${snapshots.stages.length} stages listed` : ""}`}
            detail={incomplete
              ? "The listing is incomplete, so other snapshots may exist. Open an older one from its saved Holdings migration link to use it as the opening snapshot."
              : "A roll-forward needs an opening and a closing snapshot of the same account. Stage each as a holdings file, then return here."} />
        ) : null}
        {snapshots ? (
          <p className="text-xs text-muted-foreground">
            Snapshots come from <Link className="underline" to={WORKSTATION_ROUTE_CATALOG.portfolioHoldingsMigration}>Holdings migration</Link>.
            {snapshots.unreadable > 0 ? ` ${pluralizeCount(snapshots.unreadable, "retained stage")} could not be read.` : ""}
            {snapshots.truncated ? ` Only the ${snapshots.stages.length} most recent stages are offered.` : ""}
          </p>
        ) : null}
        <div className="flex flex-wrap items-end gap-3">
          {picker("openingStageId", "Opening snapshot")}
          {picker("closingStageId", "Closing snapshot")}
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="roll-forward-basis">Cash falls on</Label>
            <Select id="roll-forward-basis" value={cashDateBasis ?? ""} placeholder="State the cash date"
              onChange={(event) => onQueryChange({ cashDateBasis: event.target.value === "SettlementDate" ? "SettlementDate" : "TradeDate" })}>
              <option value="TradeDate">Trade date</option>
              <option value="SettlementDate">Settlement date</option>
            </Select>
          </div>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="roll-forward-source">Activity</Label>
            <Select id="roll-forward-source" value={activitySource} onChange={(event) => onQueryChange({ activitySource: event.target.value === "register" ? "register" : "stage" })}>
              <option value="stage">This staged file</option>
              <option value="register">All retained activity</option>
            </Select>
          </div>
          <IdentityBasisSelect id="roll-forward-identity" value={identityBasis}
            onChange={(basis) => onQueryChange({ identityBasis: basis === "SourceIdentifiers" ? null : basis })} />
        </div>
        {busy ? <StatusBanner role="status" tone="info" title="Rolling the holdings forward" /> : null}
        {reportError ? (
          <>
            <ErrorState error={reportError} />
            {reportError.kind === "unavailable" ? <div><Button size="sm" variant="outline" onClick={() => setAttempt((n) => n + 1)}>Try again</Button></div> : null}
          </>
        ) : null}
        {report && view ? (
          <section aria-label="Roll-forward result" className="flex flex-col gap-3">
            <div className="flex flex-wrap items-center gap-2">
              <StatusBadge status={view.status.severity} label={view.status.label} />
              <span className="text-sm text-foreground">{view.summary}</span>
            </div>
            <dl className="grid gap-3 sm:grid-cols-3">
              <Field label="External account">{report.accountId}</Field>
              <Field label="Window">{view.windowLabel}</Field>
              <Field label="Cash falls on">{view.basisLabel}</Field>
              <Field label="Activity rows">{view.rowsLabel}</Field>
              <Field label="Activity source">{report.activityLabel}</Field>
            </dl>
            <DenseDataTable ariaLabel="Cash roll-forward" caption="Cash by currency (never converted)" rows={view.cash} getRowId={(row) => row.id}
              emptyText="Neither the snapshots nor the activity state any cash." columns={cashColumns} />
            <DenseDataTable ariaLabel="Position roll-forward" caption="Units by instrument" rows={view.instruments} getRowId={(row) => row.id}
              emptyText="Neither the snapshots nor the activity hold any instrument." columns={instrumentColumns} />
            {view.corporateActions.length > 0 ? (
              <DenseDataTable ariaLabel="Corporate action ratios" caption="Splits checked against the units held before them" rows={view.corporateActions}
                getRowId={(row) => row.id} emptyText="No corporate action states a ratio." columns={corporateActionColumns} />
            ) : null}
            <IdentityTable rows={view.identities} />
            <ul className="list-disc pl-5 text-xs text-muted-foreground">{report.notes.map((note) => <li key={note}>{note}</li>)}</ul>
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
