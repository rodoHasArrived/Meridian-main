/**
 * The most recently staged files, so an operator can return to a stage without having kept its id.
 * Listings carry headers only; opening a stage reads and verifies the retained record.
 */
import { useCallback, useEffect, useState } from "react";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import {
  listAccountActivityStages,
  listHoldingsMigrationStages,
  type AccountActivityStageSummary,
  type HoldingsStageSummary,
  type RetainedStageList
} from "@/lib/api/account-activity.api";
import { listLotStages, type LotStageSummary } from "@/lib/api/lot-exchange.api";
import type { ApiRequestOptions } from "@/lib/api/http-client";
import { formatTimestamp, pluralizeCount } from "@/lib/format";
import { ErrorState } from "@/screens/portfolio-exchange-shared";
import { describeActivityError } from "@/screens/portfolio-account-activity.view-model";
import { formatAsOfDate, UNKNOWN_LABEL, type HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";

type StageHeader = AccountActivityStageSummary | HoldingsStageSummary;

type Listing<T> =
  | { state: "loading" }
  | { state: "ready"; data: RetainedStageList<T> }
  | { state: "error"; error: HoldingsMigrationErrorView };

const STATUS = {
  Ready: { status: "ready", label: "Ready" },
  ReadyWithExclusions: { status: "action", label: "Ready with exclusions" },
  Blocked: { status: "blocked", label: "Blocked" }
} as const;

function StageListCard<T extends StageHeader>({ title, description, load, reloadKey, openStageId, onOpen, busyReason = null, dateColumn }: {
  title: string;
  description: string;
  load: (options: ApiRequestOptions) => Promise<RetainedStageList<T>>;
  /** Changes when a file is staged, so the listing includes it. */
  reloadKey: string | null;
  openStageId: string | null;
  onOpen: (stageId: string) => void;
  busyReason?: string | null;
  dateColumn: { label: string; render: (row: T) => string };
}) {
  const [listing, setListing] = useState<Listing<T>>({ state: "loading" });
  const [attempt, setAttempt] = useState(0);

  const read = useCallback(async (signal: AbortSignal) => {
    try {
      const data = await load({ signal });
      if (!signal.aborted) setListing({ state: "ready", data });
    } catch (error) {
      if (!signal.aborted) setListing({ state: "error", error: describeActivityError(error, "stages") });
    }
  }, [load]);

  useEffect(() => {
    const controller = new AbortController();
    void read(controller.signal);
    return () => controller.abort();
  }, [read, reloadKey, attempt]);

  const columns: DenseDataTableColumn<T>[] = [
    { id: "file", label: "File", rowHeader: true, render: (row) => <span className="font-mono">{row.sourceFileName}</span> },
    { id: "account", label: "External account", render: (row) => <span className="font-mono">{row.accountId ?? UNKNOWN_LABEL}</span> },
    { id: "dates", label: dateColumn.label, render: (row) => dateColumn.render(row) },
    { id: "source", label: "Source system", render: (row) => row.sourceSystem },
    { id: "status", label: "Status", render: (row) => <StatusBadge status={STATUS[row.status].status} label={STATUS[row.status].label} /> },
    { id: "staged", label: "Staged", render: (row) => `${formatTimestamp(row.stagedAtUtc)} by ${row.stagedBy}` },
    {
      id: "open",
      label: "",
      srLabel: "Open stage",
      render: (row) => (
        <Button size="sm" variant="outline" disabled={row.stageId === openStageId || Boolean(busyReason)} disabledReason={busyReason ?? "This stage is open below."}
          aria-label={`Open stage ${row.sourceFileName}, ${row.stageId.slice(0, 8)}`} onClick={() => onOpen(row.stageId)}>
          {row.stageId === openStageId ? "Open below" : "Open"}
        </Button>
      )
    }
  ];

  return (
    <Card>
      <CardHeader>
        <CardTitle>{title}</CardTitle>
        <CardDescription>{description}</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {listing.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading staged files" /> : null}
        {listing.state === "error" ? (
          <>
            <ErrorState error={listing.error} />
            <div>
              <Button size="sm" variant="outline" onClick={() => { setListing({ state: "loading" }); setAttempt((n) => n + 1); }}>Try again</Button>
            </div>
          </>
        ) : null}
        {listing.state === "ready" ? (
          <>
            <DenseDataTable ariaLabel={title} rows={listing.data.stages} getRowId={(row) => row.stageId} columns={columns}
              emptyText="No files have been staged for this company yet." />
            {listing.data.truncated ? <p className="text-xs text-muted-foreground">Showing the {listing.data.stages.length} most recent stages. Older stages open from a saved link.</p> : null}
            {listing.data.unreadable > 0 ? (
              <StatusBanner tone="warning" title={`${pluralizeCount(listing.data.unreadable, "retained stage")} could not be read`}
                detail="The records exist but their headers are damaged or belong to another scope, so they are not listed." />
            ) : null}
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}

interface StageListProps {
  reloadKey: string | null;
  openStageId: string | null;
  onOpen: (stageId: string) => void;
  /** Set while work on the open stage must finish before another is opened. */
  busyReason?: string | null;
}

const loadActivityStages = (options: ApiRequestOptions) => listAccountActivityStages(options);
const loadHoldingsStages = (options: ApiRequestOptions) => listHoldingsMigrationStages(undefined, options);
const loadLotStages = (options: ApiRequestOptions) => listLotStages(undefined, options);

export function ActivityStageListCard(props: StageListProps) {
  return (
    <StageListCard<AccountActivityStageSummary>
      {...props}
      title="Staged activity files"
      description="Files already staged for this company, newest first. Opening one reads its retained preview; it changes nothing."
      load={loadActivityStages}
      dateColumn={{
        label: "Trade dates",
        render: (row) => row.firstTradeDate ? `${formatAsOfDate(row.firstTradeDate)} to ${formatAsOfDate(row.lastTradeDate)}` : UNKNOWN_LABEL
      }}
    />
  );
}

export function HoldingsStageListCard(props: StageListProps) {
  return (
    <StageListCard<HoldingsStageSummary>
      {...props}
      title="Staged holdings files"
      description="Files already staged for this company, newest first. Opening one reads its retained preview; it changes nothing."
      load={loadHoldingsStages}
      dateColumn={{ label: "As of", render: (row) => formatAsOfDate(row.asOfDate) }}
    />
  );
}

export function LotStageListCard(props: StageListProps) {
  return (
    <StageListCard<LotStageSummary>
      {...props}
      title="Staged lot files"
      description="Files already staged for this company, newest first. Opening one reads its retained preview; it changes nothing."
      load={loadLotStages}
      dateColumn={{ label: "As of", render: (row) => formatAsOfDate(row.asOfDate) }}
    />
  );
}
