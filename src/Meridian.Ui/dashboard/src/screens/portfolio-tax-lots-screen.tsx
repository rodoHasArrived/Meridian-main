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
import { useCallback, useEffect, useId, useLayoutEffect, useRef, useState } from "react";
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
  downloadLotStage, getLotStage, listLotProfiles, stageLotFile, type LotExchangeProfileRecord, type LotExchangeStage, type LotProfileList, type LotStageExport
} from "@/lib/api/lot-exchange.api";
import { formatCount, formatTimestamp } from "@/lib/format";
import { isExchangeStageId } from "@/lib/workstation-endpoints.lot-exchange";
import { ErrorState, Field, saveBlob } from "@/screens/portfolio-exchange-shared";
import { validateHoldingsFile, type HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";
import { LotStageListCard } from "@/screens/portfolio-retained-stages";
import { LotComparisonSection, LotTieOutSection } from "@/screens/portfolio-tax-lots-checks";
import { LotProfileSection } from "@/screens/portfolio-tax-lots-profile";
import { buildLotStageView, completeLotStage, describeLotError, readLotUrlState, writeLotUrlState, type LotUrlState } from "@/screens/portfolio-tax-lots.view-model";

type StageView = ReturnType<typeof buildLotStageView>;

export function PortfolioTaxLotsScreen() {
  const [search, setSearch] = useSearchParams();
  const reviewId = useId();
  const url = readLotUrlState(search);
  const [profiles, setProfiles] = useState<LotProfileList | null>(null);
  const [profilesError, setProfilesError] = useState<HoldingsMigrationErrorView | null>(null);
  const [file, setFile] = useState<File | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [loaded, setLoaded] = useState<LotExchangeStage | null>(null);
  const invalidLink = ["stageId", "holdingsStageId", "compareStageId"].some(key =>
    search.has(key) && (search.getAll(key).length !== 1 || !isExchangeStageId(search.get(key))));
  // A pin can navigate within this route. Never pair the new URL with the previous file, even for a render.
  const stageId = invalidLink ? null : url.stageId;
  const stage = loaded?.stageId === stageId ? loaded : null;
  const [stageError, setStageError] = useState<(HoldingsMigrationErrorView & { during: "staging" | "opening" }) | null>(null);
  const [busy, setBusy] = useState<"staging" | "opening" | null>(null);
  const request = useRef<AbortController | null>(null);

  const newlyStaged = useRef<string | null>(null);
  const currentSearch = useRef<URLSearchParams | null>(null);
  useLayoutEffect(() => {
    currentSearch.current = search;
    return () => { currentSearch.current = null; };
  }, [search]);

  const updateUrl = useCallback((state: Partial<LotUrlState>) => {
    // A slow profile save must not bring back the stage that was open when the save started.
    if (currentSearch.current) setSearch(writeLotUrlState(currentSearch.current, state), { replace: true });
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
  const show = useCallback(async (expected: string | LotExchangeProfileRecord, read: (signal: AbortSignal) => Promise<LotExchangeStage>) => {
    const kind = typeof expected === "string" ? "opening" : "staging";
    request.current?.abort();
    const controller = new AbortController();
    request.current = controller;
    setBusy(kind);
    // Neither a failed upload nor a failed read may leave exports from the last file on screen.
    setLoaded(null);
    setStageError(null);
    try {
      const next = await read(controller.signal);
      if (controller.signal.aborted) return null;
      if (!completeLotStage(next) || (typeof expected === "string" && next.stageId !== expected)) {
        throw new Error("The service did not return the complete selected file. Choose the retained file again.");
      }
      if (typeof expected !== "string" && (next.profileId !== expected.profile.profileId || next.profileRevision !== expected.revision)) {
        throw new Error("The service staged the file with a different mapping profile or revision. Reload the profiles and check the retained file before using it.");
      }
      setLoaded(next);
      return next;
    } catch (error) {
      const action = kind === "opening" ? "open the staged file" : "stage the lot file";
      if (!controller.signal.aborted) setStageError({ ...describeLotError(error, action), during: kind });
      return null;
    } finally {
      if (!controller.signal.aborted) setBusy(null);
    }
  }, []);
  const openStage = useCallback((id: string) =>
    show(id, signal => getLotStage(id, { signal })), [show]);

  useEffect(() => {
    const controller = new AbortController();
    void readProfiles(controller.signal);
    return () => controller.abort();
  }, [readProfiles]);

  // Cancel before the next file can be used. The request may still have completed on the server.
  useLayoutEffect(() => () => request.current?.abort(), [stageId, invalidLink]);

  useEffect(() => {
    const created = newlyStaged.current;
    newlyStaged.current = null;
    setBusy(null);
    setStageError(null);
    if (!stageId) setLoaded(null);
    // An explicit upload already returned the retained file. Any other navigation is read-only.
    else if (stageId !== created) void openStage(stageId);
  }, [stageId, invalidLink, openStage]);

  const selected = profiles?.profiles.find((record) => record.profile.profileId === url.profileId) ?? null;
  /** A stage chosen for one file does not carry over to the next. */
  const forNewStage = (stageId: string) => updateUrl({ stageId, holdingsStageId: null, compareStageId: null });

  const onStage = async () => {
    const problem = validateHoldingsFile(file);
    setFileError(problem);
    if (problem || !file || !selected) return;
    const staged = await show(selected, signal => stageLotFile(selected.profile.profileId, file, { signal }));
    if (staged) {
      newlyStaged.current = staged.stageId === stageId ? null : staged.stageId;
      forNewStage(staged.stageId);
    }
  };

  const view = stage ? buildLotStageView(stage) : null;
  const goToReview = () => {
    const heading = document.getElementById(reviewId);
    heading?.focus({ preventScroll: true });
    heading?.scrollIntoView?.({ block: "start" });
  };
  return (
    <section className="flex flex-col gap-4" aria-labelledby="tax-lots-heading">
      <PageHeading id="tax-lots-heading" title="Tax lots"
        actions={stage ? <Button size="sm" variant="outline" aria-controls={reviewId} onClick={goToReview}>Go to file review</Button> : null}
        purpose="Bring in another system's open lots with their acquisition dates and costs, and check that they add up to the holdings." />

      {invalidLink ? <StatusBanner role="alert" tone="warning" title="Check the retained file link"
        detail="Use one complete ID per file. Open the intended file from Staged lot files to start a new comparison." /> : null}
      {busy === "opening" ? <StatusBanner role="status" tone="info" title="Opening the staged file" /> : null}
      {stageError?.during === "opening" ? <ErrorState error={stageError} /> : null}
      {stageId && stageError?.during === "opening" && stageError.kind === "unavailable" && !stage ? (
        <div><Button size="sm" variant="outline" onClick={() => void openStage(stageId)}>Retry opening file</Button></div>
      ) : null}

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
            onFilesSelected={(files) => {
              setFile(files[0] ?? null);
              setFileError(null);
              if (stageError?.during === "staging") setStageError(null);
            }} />
          {fileError ? <p role="alert" className="text-sm text-danger">{fileError}</p> : null}
          {stageError?.during === "staging" ? <ErrorState error={stageError} /> : null}
          <div className="flex flex-wrap items-center gap-2">
            <Button size="sm" onClick={() => void onStage()} busy={busy === "staging"} busyLabel="Staging…" disabled={!selected || !file || busy === "staging"}
              disabledReason={!selected ? "Choose a mapping profile first." : "Choose a lot file first."}>
              Stage file
            </Button>
            {stageError?.during === "staging" && stageError.kind === "unavailable" ? (
              <Button size="sm" variant="outline" onClick={() => void readProfiles()}>Reload profiles</Button>
            ) : null}
          </div>
        </CardContent>
      </Card>

      {stage && view ? <p role="status" className="break-words text-sm">
        Selected for review · {stage.sourceFileName} · {view.accountLabel} · {view.asOfLabel}
      </p> : null}
      <LotStageListCard reloadKey={stage?.stageId ?? null} openStageId={stage?.stageId ?? null} busyReason={busy === "staging" ? "A file is being staged." : null}
        onOpen={id => id === stageId ? void openStage(id) : forNewStage(id)} />

      {stage && view ? (
        <>
          <StageReview key={stage.stageId} stage={stage} view={view} reviewId={reviewId} />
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

function StageReview({ stage, view, reviewId }: { stage: LotExchangeStage; view: StageView; reviewId: string }) {
  const [downloadError, setDownloadError] = useState<HoldingsMigrationErrorView | null>(null);
  const [exporting, setExporting] = useState<LotStageExport | null>(null);
  const request = useRef<AbortController | null>(null);
  useLayoutEffect(() => () => request.current?.abort(), []);

  async function download(kind: LotStageExport) {
    if (request.current) return;
    const controller = new AbortController();
    request.current = controller;
    setExporting(kind);
    setDownloadError(null);
    try {
      const file = await downloadLotStage(stage.stageId, kind, { signal: controller.signal });
      if (controller.signal.aborted) return;
      saveBlob(file, kind === "rejections" ? `lot-rejections-${stage.stageId}.csv` : `open-lots-${stage.stageId}.${kind}`);
    } catch (error) {
      if (!controller.signal.aborted) setDownloadError(describeLotError(error, "download the export"));
    } finally {
      request.current = null;
      if (!controller.signal.aborted) setExporting(null);
    }
  }

  function exportButton(kind: LotStageExport, label: string, reason: string | null) {
    const disabled = exporting ? "Wait for the current download." : reason;
    return <Button size="sm" variant="outline" onClick={() => void download(kind)} busy={exporting === kind}
      busyLabel="Downloading…" disabled={!!disabled} disabledReason={disabled}>{label}</Button>;
  }

  const partial = view.ready ? null : "Only a file whose every lot was read can be exported.";
  return (
    <Card>
      <CardHeader>
        <CardTitle id={reviewId} tabIndex={-1} className="flex scroll-mt-16 flex-wrap items-center gap-2">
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
        {view.mayRound ? <StatusBanner tone="warning" title="This browser may round quantities and costs"
          detail={view.ready ? "Check the lots CSV for the exact amounts." : "Check the source file for the exact amounts."} /> : null}
        <DenseDataTable ariaLabel="Stage diagnostics" caption="Diagnostics" rows={view.diagnostics} getRowId={(row) => row.id}
          emptyText="No diagnostics. Every lot was read without a warning." columns={diagnosticColumns} />
        <DenseDataTable ariaLabel="Lots by instrument" caption="By instrument (never converted)" rows={view.instruments} getRowId={(row) => row.id}
          emptyText="No lot was read." columns={instrumentColumns} />
        <DenseDataTable ariaLabel="Lots" caption="Lots as Meridian read them" rows={view.rows} getRowId={(row) => row.id} emptyText="The file has no rows." columns={rowColumns} />
        <div className="flex flex-wrap gap-2">
          {exportButton("rejections", `Download rows not read (${view.excluded})`, view.excluded === 0 ? "Every row was read." : null)}
          {exportButton("csv", "Download lots CSV", partial)}
          {exportButton("xlsx", "Download lots XLSX", partial)}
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
