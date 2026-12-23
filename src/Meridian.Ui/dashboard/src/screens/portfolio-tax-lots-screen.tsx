/**
 * Portfolio → Tax lots: a file-based open-lot workflow over /api/portfolio/lot-exchange.
 *
 *   1. Choose or describe a mapping profile.
 *   2. Stage a file. Staging is retained evidence with no financial effect.
 *   3. Review how each lot was read.
 *   4. Check that the lots add up to a holdings snapshot of the same date.
 *   5. Compare them with another system's lots.
 *
 * The URL keeps identifiers and read parameters; restoring it re-reads and changes nothing.
 */
import { useCallback, useEffect, useRef, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { FileUpload } from "@/components/ui/file-upload";
import { PageHeading } from "@/components/ui/page-heading";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import {
  downloadLotStage, getLotStage, listLotProfiles, stageLotFile, type LotExchangeStage, type LotProfileList, type LotStageExport
} from "@/lib/api/lot-exchange.api";
import { formatCount, formatTimestamp } from "@/lib/format";
import { ErrorState, Field, saveBlob } from "@/screens/portfolio-exchange-shared";
import { validateHoldingsFile, type HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";
import { LotStageListCard } from "@/screens/portfolio-retained-stages";
import { LotComparisonSection, LotTieOutSection } from "@/screens/portfolio-tax-lots-checks";
import { LotProfileSection } from "@/screens/portfolio-tax-lots-profile";
import { buildLotStageView, describeLotError, readLotUrlState, writeLotUrlState, type LotUrlState } from "@/screens/portfolio-tax-lots.view-model";

type StageView = ReturnType<typeof buildLotStageView>;

export function PortfolioTaxLotsScreen() {
  const [search, setSearch] = useSearchParams();
  const url = readLotUrlState(search);
  const [profiles, setProfiles] = useState<LotProfileList | null>(null);
  const [profilesError, setProfilesError] = useState<HoldingsMigrationErrorView | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [stage, setStage] = useState<LotExchangeStage | null>(null);
  const [stageError, setStageError] = useState<HoldingsMigrationErrorView | null>(null);
  const [busy, setBusy] = useState<"staging" | "opening" | null>(null);
  const [downloadError, setDownloadError] = useState<HoldingsMigrationErrorView | null>(null);
  const request = useRef<AbortController | null>(null);

  const updateUrl = useCallback((state: Partial<LotUrlState>) => {
    setSearch((current) => writeLotUrlState(current, state), { replace: true });
  }, [setSearch]);

  const readProfiles = useCallback(async (signal?: AbortSignal) => {
    setProfilesError(null);
    try {
      const data = await listLotProfiles({ signal });
      if (!signal?.aborted) setProfiles(data);
    } catch (error) {
      if (!signal?.aborted) setProfilesError(describeLotError(error, "load the mapping profiles"));
    }
  }, []);

  /** Shows one stage; a later request supersedes an earlier one. */
  const show = useCallback(async (kind: "staging" | "opening", read: (signal: AbortSignal) => Promise<LotExchangeStage>, action: string) => {
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setBusy(kind);
    // The link already names the file being opened, so the previous one must not stay on screen if that fails.
    if (kind === "opening") setStage(null);
    setStageError(null);
    setDownloadError(null);
    try {
      const next = await read(controller.signal);
      if (controller.signal.aborted) return null;
      setStage(next);
      return next;
    } catch (error) {
      if (!controller.signal.aborted) setStageError(describeLotError(error, action));
      return null;
    } finally {
      if (!controller.signal.aborted) setBusy(null);
    }
  }, []);
  const openStage = useCallback((stageId: string) => show("opening", (signal) => getLotStage(stageId, { signal }), "open the staged file"), [show]);

  const [initialStageId] = useState(url.stageId);
  useEffect(() => {
    const controller = new AbortController();
    void readProfiles(controller.signal);
    if (initialStageId) void openStage(initialStageId);
    return () => { controller.abort(); request.current?.abort(); };
  }, [initialStageId, openStage, readProfiles]);

  const selected = profiles?.profiles.find((record) => record.profile.profileId === url.profileId) ?? null;
  /** A stage chosen for one file does not carry over to the next. */
  const forNewStage = (stageId: string) => updateUrl({ stageId, holdingsStageId: null, compareStageId: null });

  const onStage = async () => {
    const problem = validateHoldingsFile(file);
    setFileError(problem);
    if (problem || !file || !selected) return;
    const staged = await show("staging", (signal) => stageLotFile(selected.profile.profileId, file, { signal }), "stage the lot file");
    if (staged) forNewStage(staged.stageId);
  };

  const download = async (kind: LotStageExport) => {
    if (!stage) return;
    setDownloadError(null);
    try {
      saveBlob(await downloadLotStage(stage.stageId, kind), kind === "rejections" ? `lot-rejections-${stage.stageId}.csv` : `open-lots-${stage.stageId}.${kind}`);
    } catch (error) {
      setDownloadError(describeLotError(error, "download the export"));
    }
  };

  const view = stage ? buildLotStageView(stage) : null;
  return (
    <section className="flex flex-col gap-4" aria-labelledby="tax-lots-heading">
      <PageHeading id="tax-lots-heading" title="Tax lots"
        purpose="Bring in another system's open lots with their acquisition dates and costs, and check that they add up to the holdings." />

      {!profiles && !profilesError ? <StatusBanner role="status" tone="info" title="Loading mapping profiles" /> : null}
      {profilesError ? <ErrorState error={profilesError} /> : null}
      {profilesError?.kind === "unavailable" ? <div><Button size="sm" variant="outline" onClick={() => void readProfiles()}>Try again</Button></div> : null}
      {profiles && url.profileId && !selected ? (
        <StatusBanner tone="warning" title={`Profile ${url.profileId} is not available`} detail="It is not saved for this company. Choose another profile." />
      ) : null}
      {profiles ? (
        <LotProfileSection profiles={profiles} selected={selected} onSelect={(profileId) => updateUrl({ profileId })}
          onSaved={(record) => {
            setProfiles({ ...profiles, profiles: [...profiles.profiles.filter((p) => p.profile.profileId !== record.profile.profileId), record] });
            updateUrl({ profileId: record.profile.profileId });
          }} />
      ) : null}

      <Card>
        <CardHeader>
          <CardTitle>2. Stage a lot file</CardTitle>
          <CardDescription>Reads the file through the chosen profile and keeps the preview as evidence. It changes no lot, holding or ledger.</CardDescription>
        </CardHeader>
        <CardContent className="flex flex-col gap-3">
          <FileUpload label="Lot file" multiple={false} accept=".csv,.txt,.xlsx" disabled={busy === "staging"}
            onFilesSelected={(files) => { setFile(files[0] ?? null); setFileError(null); }} />
          {fileError ? <p role="alert" className="text-sm text-danger">{fileError}</p> : null}
          <div>
            <Button size="sm" onClick={() => void onStage()} busy={busy === "staging"} busyLabel="Staging…" disabled={!selected || !file || busy === "staging"}
              disabledReason={!selected ? "Choose a mapping profile first." : "Choose a lot file first."}>
              Stage file
            </Button>
          </div>
        </CardContent>
      </Card>

      <LotStageListCard reloadKey={stage?.stageId ?? null} openStageId={stage?.stageId ?? null} busyReason={busy === "staging" ? "A file is being staged." : null}
        onOpen={(stageId) => { forNewStage(stageId); void openStage(stageId); }} />
      {busy === "opening" ? <StatusBanner role="status" tone="info" title="Opening the staged file" /> : null}
      {stageError ? <ErrorState error={stageError} /> : null}

      {stage && view ? (
        <>
          <StageReview stage={stage} view={view} downloadError={downloadError} onDownload={(kind) => void download(kind)} />
          {view.ready ? (
            <>
              <LotTieOutSection key={`tie-${stage.stageId}`} stage={stage} query={url} onQueryChange={updateUrl} />
              <LotComparisonSection key={`compare-${stage.stageId}`} stage={stage} query={url} onQueryChange={updateUrl} />
            </>
          ) : (
            <StatusBanner tone="warning" title="This file cannot be compared yet" detail="Correct the blocking rows and stage it again. Part of an account's lots cannot be tied to its holdings." />
          )}
        </>
      ) : null}
    </section>
  );
}

const diagnosticColumns: DenseDataTableColumn<StageView["diagnostics"][number]>[] = [
  { id: "row", label: "Row", rowHeader: true, render: (row) => row.rowLabel },
  { id: "severity", label: "Severity", render: (row) => <StatusBadge status={row.severityStatus} label={row.severity} /> },
  { id: "message", label: "Message", render: (row) => row.message },
  { id: "code", label: "Code", hideable: true, render: (row) => <span className="font-mono">{row.code}</span> }
];

const instrumentColumns: DenseDataTableColumn<StageView["instruments"][number]>[] = [
  { id: "instrument", label: "Instrument", rowHeader: true, render: (row) => <span className="font-mono">{row.id}</span> },
  { id: "lots", label: "Lots", numeric: true, render: (row) => row.lotsLabel },
  { id: "quantity", label: "Open units", numeric: true, render: (row) => row.quantityLabel },
  { id: "cost", label: "Cost", numeric: true, render: (row) => row.costLabel },
  { id: "acquired", label: "Acquired", render: (row) => row.acquiredLabel }
];

const rowColumns: DenseDataTableColumn<StageView["rows"][number]>[] = [
  { id: "row", label: "Row", rowHeader: true, numeric: true, sortValue: (row) => row.rowNumber, render: (row) => row.rowNumber },
  { id: "result", label: "Result", sortValue: (row) => row.resultLabel, render: (row) => row.resultLabel },
  { id: "instrument", label: "Instrument", sortValue: (row) => row.instrumentLabel, render: (row) => <span className="font-mono">{row.instrumentLabel}</span> },
  { id: "lot", label: "Lot id", render: (row) => <span className="font-mono">{row.lotLabel}</span> },
  { id: "acquired", label: "Acquired", render: (row) => row.acquiredLabel },
  { id: "holding", label: "Holding period starts", hideable: true, render: (row) => row.holdingLabel },
  { id: "quantity", label: "Open units", numeric: true, render: (row) => row.quantityLabel },
  { id: "unitCost", label: "Cost per unit", numeric: true, render: (row) => row.unitCostLabel },
  { id: "totalCost", label: "Cost of the lot", numeric: true, render: (row) => row.totalCostLabel }
];

function StageReview({ stage, view, downloadError, onDownload }: {
  stage: LotExchangeStage;
  view: StageView;
  downloadError: HoldingsMigrationErrorView | null;
  onDownload: (kind: LotStageExport) => void;
}) {
  const partial = "Only a file whose every lot was read can be exported.";
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex flex-wrap items-center gap-2">
          3. Review {stage.sourceFileName} <StatusBadge status={view.ready ? "ready" : "blocked"} label={view.ready ? "Ready" : "Blocked"} />
        </CardTitle>
        <CardDescription>The file lists lots that are still open. It says nothing about lots already closed.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <dl className="grid gap-3 sm:grid-cols-3" aria-label="Stage summary">
          <Field label="External account">{view.accountLabel}</Field>
          <Field label="Open as of">{view.asOfLabel}</Field>
          <Field label="Source system">{stage.sourceSystem}</Field>
          <Field label="Lots read">{formatCount(stage.controlTotals.lots)}</Field>
          <Field label="Rows not read">{formatCount(view.excluded)}</Field>
        </dl>
        <DenseDataTable ariaLabel="Stage diagnostics" caption="Diagnostics" rows={view.diagnostics} getRowId={(row) => row.id}
          emptyText="No diagnostics. Every lot was read without a warning." columns={diagnosticColumns} />
        <DenseDataTable ariaLabel="Lots by instrument" caption="By instrument (never converted)" rows={view.instruments} getRowId={(row) => row.id}
          emptyText="No lot was read." columns={instrumentColumns} />
        <DenseDataTable ariaLabel="Lots" caption="Lots as Meridian read them" rows={view.rows} getRowId={(row) => row.id} emptyText="The file has no rows." columns={rowColumns} />
        <div className="flex flex-wrap gap-2">
          <Button size="sm" variant="outline" onClick={() => onDownload("rejections")} disabled={view.excluded === 0} disabledReason="Every row was read.">
            Download rows not read ({view.excluded})
          </Button>
          <Button size="sm" variant="outline" onClick={() => onDownload("csv")} disabled={!view.ready} disabledReason={partial}>Download lots CSV</Button>
          <Button size="sm" variant="outline" onClick={() => onDownload("xlsx")} disabled={!view.ready} disabledReason={partial}>Download lots XLSX</Button>
        </div>
        {downloadError ? <ErrorState error={downloadError} /> : null}
        <TechnicalDetails label="Audit details">
          <dl className="grid gap-3 sm:grid-cols-3">
            <Field label="Stage id">{stage.stageId}</Field>
            <Field label="Stage hash">{stage.stageHash}</Field>
            <Field label="Staged">{`${formatTimestamp(stage.stagedAtUtc)} by ${stage.stagedBy}`}</Field>
            <Field label="Profile">{`${stage.profileId}, revision ${stage.profileRevision}`}</Field>
            <Field label="Columns the profile does not map">{stage.unmappedColumns.length > 0 ? stage.unmappedColumns.join(", ") : "None"}</Field>
          </dl>
        </TechnicalDetails>
      </CardContent>
    </Card>
  );
}
