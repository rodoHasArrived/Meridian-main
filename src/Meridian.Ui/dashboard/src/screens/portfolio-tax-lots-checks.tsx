/** Steps 4 and 5 of Tax lots: tie the lots to a holdings snapshot, and compare them with another system's lots. Read-only. */
import { useEffect, useState, type ReactNode } from "react";
import { Link } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Label } from "@/components/ui/label";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import { listHoldingsMigrationStages, RETAINED_STAGE_LIST_LIMIT, type HoldingsStageSummary, type RetainedStageList } from "@/lib/api/account-activity.api";
import { compareLots, listLotStages, tieOutLots, type LotExchangeStage } from "@/lib/api/lot-exchange.api";
import type { ApiRequestOptions } from "@/lib/api/http-client";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import { snapshotLabel } from "@/screens/portfolio-account-activity.view-model";
import { ErrorState, IdentityBasisSelect, IdentityTable } from "@/screens/portfolio-exchange-shared";
import type { ExchangeIdentityRow, HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";
import {
  buildComparisonView, buildTieOutView, checkedLotComparison, checkedTieOut, describeLotError, lotFilesToCompare, snapshotsForLots, type LotUrlState
} from "@/screens/portfolio-tax-lots.view-model";

type Query = Pick<LotUrlState, "holdingsStageId" | "compareStageId" | "matchBasis" | "identityBasis">;

/** Reads a report whenever its inputs are all stated, and drops the previous one as soon as an input changes. */
function useReport<T>(key: string | null, read: (options: ApiRequestOptions) => Promise<T>, action: string) {
  const [state, setState] = useState<{ key: string; report?: T; error?: HoldingsMigrationErrorView } | null>(null);
  const [attempt, setAttempt] = useState(0);
  useEffect(() => {
    if (key === null) return;
    const controller = new AbortController();
    setState(null);
    read({ signal: controller.signal }).then(
      (report) => { if (!controller.signal.aborted) setState({ key, report }); },
      (error: unknown) => { if (!controller.signal.aborted) setState({ key, error: describeLotError(error, action) }); });
    return () => controller.abort();
    // `read` closes over exactly the inputs `key` spells out.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [key, attempt]);
  const current = state?.key === key ? state : null;
  return { report: current?.report ?? null, error: current?.error ?? null, busy: key !== null && !current, retry: () => setAttempt((n) => n + 1) };
}

function useStages(load: (options: ApiRequestOptions) => Promise<RetainedStageList<HoldingsStageSummary>>, action: string) {
  return useReport("stages", load, action);
}

const loadSnapshots = (options: ApiRequestOptions) => listHoldingsMigrationStages(RETAINED_STAGE_LIST_LIMIT, options);
const loadLotStages = (options: ApiRequestOptions) => listLotStages(RETAINED_STAGE_LIST_LIMIT, options);

function StagePicker({ id, label, value, stages, onChange }: {
  id: string; label: string; value: string | null; stages: HoldingsStageSummary[]; onChange: (stageId: string) => void;
}) {
  return (
    <div className="flex min-w-[18rem] flex-1 flex-col gap-1.5">
      <Label htmlFor={id}>{label}</Label>
      <Select id={id} value={value ?? ""} placeholder="Choose a file" onChange={(event) => onChange(event.target.value)}>
        {value && !stages.some((stage) => stage.stageId === value) ? <option value={value}>{`Stage ${value.slice(0, 8)} (from the link)`}</option> : null}
        {stages.map((stage) => <option key={stage.stageId} value={stage.stageId}>{snapshotLabel(stage)}</option>)}
      </Select>
    </div>
  );
}

function Outcome({ label, busy, error, onRetry, view, notes, children }: {
  label: string;
  busy: boolean;
  error: HoldingsMigrationErrorView | null;
  onRetry: () => void;
  view: { status: { label: string; severity: "ready" | "action" | "info" }; summary: string; identities: ExchangeIdentityRow[] } | null;
  notes: string[];
  children: ReactNode;
}) {
  return (
    <>
      {busy ? <StatusBanner role="status" tone="info" title="Comparing" /> : null}
      {error ? <ErrorState error={error} /> : null}
      {error?.kind === "unavailable" ? <div><Button size="sm" variant="outline" onClick={onRetry}>Try again</Button></div> : null}
      {view ? (
        <section aria-label={label} className="flex flex-col gap-3">
          <div className="flex flex-wrap items-center gap-2">
            <StatusBadge status={view.status.severity} label={view.status.label} />
            <span className="text-sm text-foreground">{view.summary}</span>
          </div>
          {children}
          <IdentityTable rows={view.identities} />
          <ul className="list-disc pl-5 text-xs text-muted-foreground">{notes.map((note) => <li key={note}>{note}</li>)}</ul>
        </section>
      ) : null}
    </>
  );
}

function incompleteNote(list: RetainedStageList<HoldingsStageSummary> | null): string {
  return list && (list.truncated || list.unreadable > 0) ? " The listing is incomplete, so an older file may exist; open it from its saved link." : "";
}

const tieOutColumns: DenseDataTableColumn<ReturnType<typeof buildTieOutView>["lines"][number]>[] = [
  { id: "instrument", label: "Instrument", rowHeader: true, render: (row) => <span className="font-mono">{row.label}</span> },
  { id: "lots", label: "Lots", numeric: true, render: (row) => row.lotsLabel },
  { id: "lotUnits", label: "Units in lots", numeric: true, render: (row) => row.lotQuantityLabel },
  { id: "heldUnits", label: "Units held", numeric: true, render: (row) => row.holdingQuantityLabel },
  { id: "unitDifference", label: "Difference", numeric: true, render: (row) => row.quantityDifferenceLabel },
  { id: "units", label: "Units", render: (row) => <StatusBadge status={row.quantityStatus.severity} label={row.quantityStatus.label} /> },
  { id: "lotCost", label: "Cost in lots", numeric: true, render: (row) => row.lotCostLabel },
  { id: "heldCost", label: "Cost held", numeric: true, render: (row) => row.holdingCostLabel },
  { id: "costDifference", label: "Difference", numeric: true, render: (row) => row.costDifferenceLabel },
  { id: "cost", label: "Cost", render: (row) => <StatusBadge status={row.costStatus.severity} label={row.costStatus.label} /> },
  { id: "note", label: "Note", render: (row) => row.note }
];

export function LotTieOutSection({ stage, query, onQueryChange }: { stage: LotExchangeStage; query: Query; onQueryChange: (patch: Partial<Query>) => void }) {
  const snapshots = useStages(loadSnapshots, "list the holdings snapshots");
  const identityBasis = query.identityBasis ?? "SourceIdentifiers";
  const { holdingsStageId } = query;
  const { report, error, busy, retry } = useReport(
    holdingsStageId ? [stage.stageId, holdingsStageId, identityBasis].join("|") : null,
    async options => checkedTieOut(await tieOutLots({ lotStageId: stage.stageId, holdingsStageId: holdingsStageId!, identityBasis }, options),
      stage, holdingsStageId!, identityBasis), "tie the lots to the holdings");
  const eligible = snapshots.report ? snapshotsForLots(snapshots.report.stages, stage) : [];
  const view = report ? buildTieOutView(report) : null;
  return (
    <Card>
      <CardHeader>
        <CardTitle>4. Tie to holdings</CardTitle>
        <CardDescription>
          Adds the open lots of each instrument and compares them with the position and cost in a holdings snapshot of the same account and
          date. Differences are reported and never adjusted.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {snapshots.error ? <ErrorState error={snapshots.error} /> : null}
        {snapshots.report && eligible.length === 0 ? (
          <StatusBanner tone="info" title="No ready holdings snapshot of this account and date" detail={`Stage one in Holdings migration, then return here.${incompleteNote(snapshots.report)}`} />
        ) : null}
        <p className="text-xs text-muted-foreground">
          Snapshots come from <Link className="underline" to={WORKSTATION_ROUTE_CATALOG.portfolioHoldingsMigration}>Holdings migration</Link>.
        </p>
        <div className="flex flex-wrap items-end gap-3">
          <StagePicker id="lot-holdings" label="Holdings snapshot" value={holdingsStageId} stages={eligible} onChange={(id) => onQueryChange({ holdingsStageId: id })} />
          <IdentityBasisSelect id="lot-tie-identity" value={identityBasis} onChange={(basis) => onQueryChange({ identityBasis: basis })} />
        </div>
        <Outcome label="Tie-out result" busy={busy} error={error} onRetry={retry} view={view} notes={report?.notes ?? []}>
          <DenseDataTable ariaLabel="Lots against holdings" caption="Lots against holdings" rows={view?.lines ?? []} getRowId={(row) => row.id}
            emptyText="Neither file holds an instrument." columns={tieOutColumns} />
        </Outcome>
      </CardContent>
    </Card>
  );
}

const comparisonColumns: DenseDataTableColumn<ReturnType<typeof buildComparisonView>["lines"][number]>[] = [
  { id: "instrument", label: "Instrument", rowHeader: true, render: (row) => <span className="font-mono">{row.label}</span> },
  { id: "lot", label: "Lot", render: (row) => <span className="font-mono">{row.lotLabel}</span> },
  { id: "count", label: "Lots here / there", render: (row) => row.countLabel },
  { id: "sourceUnits", label: "Units here", numeric: true, render: (row) => row.sourceQuantityLabel },
  { id: "destinationUnits", label: "Units there", numeric: true, render: (row) => row.destinationQuantityLabel },
  { id: "sourceCost", label: "Cost here", numeric: true, render: (row) => row.sourceCostLabel },
  { id: "destinationCost", label: "Cost there", numeric: true, render: (row) => row.destinationCostLabel },
  { id: "status", label: "Result", render: (row) => <StatusBadge status={row.status.severity} label={row.status.label} /> },
  { id: "note", label: "Note", render: (row) => row.note }
];

export function LotComparisonSection({ stage, query, onQueryChange }: { stage: LotExchangeStage; query: Query; onQueryChange: (patch: Partial<Query>) => void }) {
  const stages = useStages(loadLotStages, "list the lot files");
  const identityBasis = query.identityBasis ?? "SourceIdentifiers";
  const { compareStageId, matchBasis } = query;
  const { report, error, busy, retry } = useReport(
    compareStageId && matchBasis ? [stage.stageId, compareStageId, matchBasis, identityBasis].join("|") : null,
    async options => checkedLotComparison(await compareLots({ sourceStageId: stage.stageId, destinationStageId: compareStageId!,
      matchBasis: matchBasis!, identityBasis }, options), stage, compareStageId!, identityBasis, matchBasis!), "compare the lot files");
  const eligible = stages.report ? lotFilesToCompare(stages.report.stages, stage) : [];
  const view = report ? buildComparisonView(report) : null;
  return (
    <Card>
      <CardHeader>
        <CardTitle>5. Compare with another system (optional)</CardTitle>
        <CardDescription>
          Checks that another system holds the same lots on the same date: units, acquisition dates, holding-period starts and costs. Use it
          after a move, because matching totals can hide lots that changed.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {stages.error ? <ErrorState error={stages.error} /> : null}
        {stages.report && eligible.length === 0 ? (
          <StatusBanner tone="info" title="No other ready lot file for this date" detail={`Stage the other system's file above, then reopen this one.${incompleteNote(stages.report)}`} />
        ) : null}
        <div className="flex flex-wrap items-end gap-3">
          <StagePicker id="lot-compare" label="Other lot file" value={compareStageId} stages={eligible} onChange={(id) => onQueryChange({ compareStageId: id })} />
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="lot-match">Pair lots by</Label>
            <Select id="lot-match" value={matchBasis ?? ""} placeholder="State how lots are paired"
              onChange={(event) => onQueryChange({ matchBasis: event.target.value === "LotId" ? "LotId" : "AcquisitionDate" })}>
              <option value="LotId">The same lot id</option>
              <option value="AcquisitionDate">Acquisition date</option>
            </Select>
          </div>
          <IdentityBasisSelect id="lot-compare-identity" value={identityBasis} onChange={(basis) => onQueryChange({ identityBasis: basis })} />
        </div>
        <Outcome label="Comparison result" busy={busy} error={error} onRetry={retry} view={view} notes={report?.notes ?? []}>
          <DenseDataTable ariaLabel="Lot by lot" caption="Lot by lot" rows={view?.lines ?? []} getRowId={(row) => row.id}
            emptyText="Neither file holds a lot." columns={comparisonColumns} />
        </Outcome>
      </CardContent>
    </Card>
  );
}
