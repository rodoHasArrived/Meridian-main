/**
 * Portfolio → Account activity: a file-based transaction-history workflow over
 * /api/portfolio/activity-exchange.
 *
 *   1. Choose or describe a mapping profile.
 *   2. Stage a file. Staging is retained evidence with no financial effect.
 *   3. Review how each row was read and how it relates to the activity already retained.
 *   4. Retain the new transactions and corrections in the account's activity register, after a
 *      confirmation step. A retained transaction the file leaves out can be recorded as cancelled,
 *      by name and with a reason. The register is evidence: no position, balance or journal changes.
 *   5. Draft journals from the register for one ledger book. Drafts wait for approval elsewhere.
 *   6. Check that opening holdings plus the activity explain a closing holdings snapshot.
 *
 * The URL keeps identifiers and read parameters. Restoring the page re-reads those records and the
 * server's retention state; it never retains anything.
 */
import { useCallback, useEffect, useRef, useState } from "react";
import { useSearchParams } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { FileUpload } from "@/components/ui/file-upload";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PageHeading } from "@/components/ui/page-heading";
import { StatusBanner } from "@/components/ui/status-banner";
import { TechnicalDetails } from "@/components/ui/technical-details";
import { StatusBadge } from "@/design-system/status";
import {
  downloadAccountActivityRegister,
  downloadAccountActivityStage,
  getAccountActivityRetention,
  getAccountActivityStage,
  listAccountActivityProfiles,
  retainAccountActivityStage,
  stageAccountActivityFile,
  type AccountActivityProfileList,
  type AccountActivityProfileRecord,
  type AccountActivityStage,
  type AccountActivityStageRetention
} from "@/lib/api/account-activity.api";
import { formatCount, formatTimestamp } from "@/lib/format";
import { JournalDraftSection } from "@/screens/portfolio-account-activity-drafts";
import { MeasuredJournalSection } from "@/screens/portfolio-account-activity-journal";
import { ActivityProfileSection } from "@/screens/portfolio-account-activity-profile";
import { RollForwardSection } from "@/screens/portfolio-account-activity-roll-forward";
import {
  buildActivityStageView,
  describeActivityError,
  measuredRows,
  readActivityUrlState,
  writeActivityUrlState,
  type ActivityRowView,
  type ActivityUrlState
} from "@/screens/portfolio-account-activity.view-model";
import { ErrorState, Field, saveBlob } from "@/screens/portfolio-exchange-shared";
import { validateHoldingsFile, type HoldingsMigrationErrorView } from "@/screens/portfolio-holdings-migration.view-model";
import { ActivityStageListCard } from "@/screens/portfolio-retained-stages";

type Load<T> =
  | { state: "idle" }
  | { state: "loading" }
  | { state: "ready"; data: T }
  | { state: "error"; error: HoldingsMigrationErrorView };

type StageView = ReturnType<typeof buildActivityStageView>;

export function PortfolioAccountActivityScreen() {
  const [search, setSearch] = useSearchParams();
  const url = readActivityUrlState(search);
  const [profiles, setProfiles] = useState<Load<AccountActivityProfileList>>({ state: "loading" });
  const [file, setFile] = useState<File | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [stage, setStage] = useState<Load<AccountActivityStage>>({ state: "idle" });
  const [stageBusy, setStageBusy] = useState(false);
  const [stageError, setStageError] = useState<HoldingsMigrationErrorView | null>(null);
  const [retention, setRetention] = useState<Load<AccountActivityStageRetention>>({ state: "idle" });
  const [downloadError, setDownloadError] = useState<HoldingsMigrationErrorView | null>(null);
  const openRequest = useRef<AbortController | null>(null);
  /** The stage on screen. A retention result for any other stage arrived late and is dropped. */
  const openStageId = useRef<string | null>(null);

  const updateUrl = useCallback((state: Partial<ActivityUrlState>) => {
    setSearch((current) => writeActivityUrlState(current, state), { replace: true });
  }, [setSearch]);

  const readProfiles = useCallback(async (signal?: AbortSignal) => {
    setProfiles({ state: "loading" });
    try {
      const data = await listAccountActivityProfiles({ signal });
      if (!signal?.aborted) setProfiles({ state: "ready", data });
    } catch (error) {
      if (!signal?.aborted) setProfiles({ state: "error", error: describeActivityError(error, "profiles") });
    }
  }, []);

  const readRetention = useCallback(async (stageId: string, signal?: AbortSignal) => {
    const current = () => !signal?.aborted && openStageId.current === stageId;
    if (!current()) return;
    setRetention({ state: "loading" });
    try {
      const data = await getAccountActivityRetention(stageId, { signal });
      if (current()) setRetention({ state: "ready", data });
    } catch (error) {
      if (current()) setRetention({ state: "error", error: describeActivityError(error, "retention") });
    }
  }, []);

  /** Reads one retained stage and its retention state; a later request supersedes an earlier one. */
  const openStage = useCallback(async (stageId: string) => {
    openRequest.current?.abort();
    const controller = new AbortController();
    openRequest.current = controller;
    openStageId.current = stageId;
    setStage({ state: "loading" });
    setRetention({ state: "idle" });
    setStageError(null);
    setDownloadError(null);
    try {
      const data = await getAccountActivityStage(stageId, { signal: controller.signal });
      if (controller.signal.aborted) return;
      setStage({ state: "ready", data });
      await readRetention(stageId, controller.signal);
    } catch (error) {
      if (!controller.signal.aborted) setStage({ state: "error", error: describeActivityError(error, "loadStage") });
    }
  }, [readRetention]);

  const [initialStageId] = useState(url.stageId);
  useEffect(() => {
    const controller = new AbortController();
    void readProfiles(controller.signal);
    if (initialStageId) void openStage(initialStageId);
    return () => { controller.abort(); openRequest.current?.abort(); };
  }, [initialStageId, openStage, readProfiles]);

  const selectedProfile = profiles.state === "ready"
    ? profiles.data.profiles.find((record) => record.profile.profileId === url.profileId) ?? null : null;
  const currentStage = stage.state === "ready" ? stage.data : null;

  const onProfileSaved = (record: AccountActivityProfileRecord) => {
    setProfiles((current) => current.state !== "ready" ? current : {
      state: "ready",
      data: {
        ...current.data,
        profiles: [...current.data.profiles.filter((existing) => existing.profile.profileId !== record.profile.profileId), record]
      }
    });
    updateUrl({ profileId: record.profile.profileId });
    // Revising the profile a preview was read through makes that preview outdated.
    if (currentStage?.profileId === record.profile.profileId) void readRetention(currentStage.stageId);
  };

  const onStage = async () => {
    const problem = validateHoldingsFile(file);
    setFileError(problem);
    if (problem || !file || !selectedProfile) return;
    setStageBusy(true);
    setStageError(null);
    try {
      const staged = await stageAccountActivityFile(selectedProfile.profile.profileId, file);
      openRequest.current?.abort();
      const controller = new AbortController();
      openRequest.current = controller;
      openStageId.current = staged.stageId;
      setStage({ state: "ready", data: staged });
      setDownloadError(null);
      updateUrl({ stageId: staged.stageId });
      await readRetention(staged.stageId, controller.signal);
    } catch (error) {
      setStageError(describeActivityError(error, "stage"));
    } finally {
      setStageBusy(false);
    }
  };

  const download = async (read: () => Promise<Blob>, fileName: string) => {
    setDownloadError(null);
    try {
      saveBlob(await read(), fileName);
    } catch (error) {
      setDownloadError(describeActivityError(error, "download"));
    }
  };

  const view = currentStage ? buildActivityStageView(currentStage) : null;
  const retentionState = retention.state === "ready" ? retention.data.state : null;

  return (
    <section className="flex flex-col gap-4" aria-labelledby="account-activity-heading">
      <PageHeading
        id="account-activity-heading"
        title="Account activity"
        purpose="Bring in a broker or custodian transaction file, keep what is new or corrected, and check that it explains the change in holdings."
      />

      {profiles.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading mapping profiles" /> : null}
      {profiles.state === "error" ? (
        <>
          <ErrorState error={profiles.error} />
          {profiles.error.kind === "unavailable" ? <div><Button size="sm" variant="outline" onClick={() => void readProfiles()}>Try again</Button></div> : null}
        </>
      ) : null}
      {profiles.state === "ready" ? (
        <>
          {url.profileId && !selectedProfile ? (
            <StatusBanner tone="warning" title={`Profile ${url.profileId} is not available`} detail="It is not saved for this company. Choose another profile." />
          ) : null}
          <ActivityProfileSection
            profiles={profiles.data}
            selected={selectedProfile}
            file={file}
            onSelect={(profileId) => updateUrl({ profileId })}
            onSaved={onProfileSaved}
          />
        </>
      ) : null}

      <Card>
        <CardHeader>
          <CardTitle>2. Stage an activity file</CardTitle>
          <CardDescription>
            Reads the file through the chosen profile and keeps the preview as evidence. It changes no register, account or ledger.
          </CardDescription>
        </CardHeader>
        <CardContent className="flex flex-col gap-3">
          <FileUpload label="Activity file" multiple={false} accept=".csv,.txt,.xlsx,.ofx,.qfx" disabled={stageBusy}
            onFilesSelected={(files) => { setFile(files[0] ?? null); setFileError(null); }} />
          {fileError ? <p role="alert" className="text-sm text-danger">{fileError}</p> : null}
          <div>
            <Button size="sm" onClick={() => void onStage()} busy={stageBusy} busyLabel="Staging…" disabled={!selectedProfile || !file || stageBusy}
              disabledReason={!selectedProfile ? "Choose a mapping profile first." : "Choose an activity file first."}>
              Stage file
            </Button>
          </div>
          {stageError ? <ErrorState error={stageError} /> : null}
        </CardContent>
      </Card>

      <ActivityStageListCard reloadKey={currentStage?.stageId ?? null} openStageId={currentStage?.stageId ?? null}
        onOpen={(stageId) => { updateUrl({ stageId }); void openStage(stageId); }} />

      {stage.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading the retained stage" /> : null}
      {stage.state === "error" ? <ErrorState error={stage.error} /> : null}

      {currentStage && view ? (
        <>
          <StageReview
            stage={currentStage}
            view={view}
            downloadError={downloadError}
            onDownload={(kind) => void download(() => downloadAccountActivityStage(currentStage.stageId, kind),
              kind === "rejections" ? `activity-rejections-${currentStage.stageId}.csv` : `activity-stage-${currentStage.stageId}.${kind}`)}
          />
          {measuredRows(currentStage).length > 0 ? (
            <MeasuredJournalSection key={currentStage.stageId} stage={currentStage} retentionState={retentionState} />
          ) : null}
          <RetentionSection
            key={`retain-${currentStage.stageId}`}
            stage={currentStage}
            view={view}
            retention={retention}
            onReload={() => void readRetention(currentStage.stageId)}
            onRetained={(next) => { if (openStageId.current === next.stageId) setRetention({ state: "ready", data: next }); }}
            onDownloadRegister={(format) => void download(() => downloadAccountActivityRegister(currentStage.sourceSystem, currentStage.accountId ?? "", format),
              `activity-register-${currentStage.accountId}.${format}`)}
          />
          {currentStage.accountId && retention.state === "ready" && retention.data.registerEntries > 0 ? (
            <JournalDraftSection key={`drafts-${currentStage.sourceSystem}-${currentStage.accountId}`} sourceSystem={currentStage.sourceSystem} accountId={currentStage.accountId} />
          ) : null}
          {currentStage.status === "Blocked" ? null : (
            <RollForwardSection
              key={`roll-${currentStage.stageId}`}
              stage={currentStage}
              registerEntries={retention.state === "ready" ? retention.data.registerEntries : null}
              query={url}
              onQueryChange={updateUrl}
            />
          )}
        </>
      ) : null}
    </section>
  );
}

const rowColumns: DenseDataTableColumn<ActivityRowView>[] = [
  { id: "row", label: "Row", rowHeader: true, numeric: true, sortValue: (row) => row.rowNumber, render: (row) => row.rowNumber },
  { id: "result", label: "Result", sortValue: (row) => row.resultLabel, render: (row) => row.resultLabel },
  { id: "type", label: "Type", sortValue: (row) => row.typeLabel, render: (row) => row.typeLabel },
  { id: "trade", label: "Trade date", render: (row) => row.tradeDateLabel },
  { id: "settle", label: "Settlement date", hideable: true, render: (row) => row.settlementDateLabel },
  { id: "instrument", label: "Instrument", sortValue: (row) => row.instrumentLabel, render: (row) => <span className="font-mono">{row.instrumentLabel}</span> },
  { id: "quantity", label: "Quantity", numeric: true, render: (row) => row.quantityLabel },
  { id: "gross", label: "Gross", numeric: true, hideable: true, render: (row) => row.grossLabel },
  { id: "fees", label: "Fees", numeric: true, hideable: true, render: (row) => row.feesLabel },
  { id: "net", label: "Net cash", numeric: true, sortValue: (row) => row.netCashSort, render: (row) => row.netCashLabel },
  { id: "transaction", label: "Transaction", render: (row) => <span className="font-mono">{row.transactionLabel}</span> }
];

const diagnosticColumns: DenseDataTableColumn<StageView["diagnostics"][number]>[] = [
  { id: "row", label: "Row", rowHeader: true, render: (row) => row.rowLabel },
  { id: "severity", label: "Severity", render: (row) => <StatusBadge status={row.severityStatus} label={row.severity} /> },
  { id: "field", label: "Field", render: (row) => <span className="font-mono">{row.fieldLabel}</span> },
  { id: "message", label: "Message", render: (row) => row.message },
  { id: "code", label: "Code", hideable: true, render: (row) => <span className="font-mono">{row.code}</span> }
];

const currencyColumns: DenseDataTableColumn<StageView["currencies"][number]>[] = [
  { id: "currency", label: "Currency", rowHeader: true, render: (row) => <span className="font-mono">{row.currency}</span> },
  { id: "rows", label: "Cash rows", numeric: true, render: (row) => row.rowsLabel },
  { id: "in", label: "Cash in", numeric: true, render: (row) => row.inflowsLabel },
  { id: "out", label: "Cash out", numeric: true, render: (row) => row.outflowsLabel },
  { id: "net", label: "Net cash", numeric: true, render: (row) => row.netCashLabel },
  { id: "fees", label: "Fees", numeric: true, render: (row) => row.feesLabel }
];

function StageReview({ stage, view, downloadError, onDownload }: {
  stage: AccountActivityStage;
  view: StageView;
  downloadError: HoldingsMigrationErrorView | null;
  onDownload: (kind: "rejections" | "csv" | "xlsx") => void;
}) {
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex flex-wrap items-center gap-2">
          3. Review {stage.sourceFileName} <StatusBadge status={view.severity} label={view.statusLabel} />
        </CardTitle>
        <CardDescription>The file is evidence of the activity it lists. It does not show that the account&apos;s history is complete.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <dl className="grid gap-3 sm:grid-cols-3" aria-label="Stage summary">
          <Field label="External account">{view.accountLabel}</Field>
          <Field label="Trade dates">{view.windowLabel}</Field>
          <Field label="Source system">{stage.sourceSystem}</Field>
          <Field label="New transactions">{formatCount(view.newRows)}</Field>
          <Field label="Corrections">{formatCount(view.corrections)}</Field>
          <Field label="Higher revision, same content">{formatCount(view.acknowledged)}</Field>
          <Field label="Already retained, unchanged">{formatCount(view.unchanged)}</Field>
          <Field label="Excluded rows">{view.excludedLabel}</Field>
        </dl>
        <DenseDataTable ariaLabel="Stage diagnostics" caption="Diagnostics" rows={view.diagnostics} getRowId={(row) => row.id}
          emptyText="No diagnostics. Every row was read without a warning." columns={diagnosticColumns} />
        <DenseDataTable ariaLabel="Cash by currency" caption="Cash by currency (never converted)" rows={view.currencies} getRowId={(row) => row.id}
          emptyText="No accepted row moves cash." maxVisibleRows={null} columns={currencyColumns} />
        <DenseDataTable ariaLabel="Activity rows" caption="Rows as Meridian read them" rows={view.rows} getRowId={(row) => row.id}
          emptyText="The file has no rows." columns={rowColumns} />
        <div className="flex flex-wrap gap-2">
          <Button size="sm" variant="outline" onClick={() => onDownload("rejections")} disabled={view.excluded === 0} disabledReason="No rows were excluded.">
            Download excluded rows ({view.excluded})
          </Button>
          <Button size="sm" variant="outline" onClick={() => onDownload("csv")}>Download activity CSV</Button>
          <Button size="sm" variant="outline" onClick={() => onDownload("xlsx")}>Download activity XLSX</Button>
        </div>
        {downloadError ? <ErrorState error={downloadError} /> : null}
        <TechnicalDetails label="Audit details">
          <dl className="grid gap-3 sm:grid-cols-3">
            <Field label="Stage id">{stage.stageId}</Field>
            <Field label="Stage hash">{stage.stageHash}</Field>
            <Field label="Staged">{view.stagedLabel}</Field>
            <Field label="Profile">{`${stage.profileId}, revision ${stage.profileRevision}`}</Field>
            <Field label="Register entries when staged">{formatCount(stage.registerEntries)}</Field>
            <Field label="Columns the profile does not map">{stage.unmappedColumns.length > 0 ? stage.unmappedColumns.join(", ") : "None"}</Field>
          </dl>
        </TechnicalDetails>
      </CardContent>
    </Card>
  );
}

function RetentionSection({ stage, view, retention, onReload, onRetained, onDownloadRegister }: {
  stage: AccountActivityStage;
  view: StageView;
  retention: Load<AccountActivityStageRetention>;
  onReload: () => void;
  onRetained: (retention: AccountActivityStageRetention) => void;
  onDownloadRegister: (format: "csv" | "xlsx") => void;
}) {
  const [consent, setConsent] = useState(false);
  const [confirming, setConfirming] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<HoldingsMigrationErrorView | null>(null);
  const [cancelIds, setCancelIds] = useState<readonly string[]>([]);
  const [reason, setReason] = useState("");
  const locked = busy || confirming;
  const needsConsent = stage.status === "ReadyWithExclusions";
  const state = retention.state === "ready" ? retention.data : null;
  const receipt = state?.receipt ?? null;

  const retain = async () => {
    setBusy(true);
    setError(null);
    try {
      const result = await retainAccountActivityStage(stage.stageId, {
        expectedStageHash: stage.stageHash, retainWithExclusions: consent,
        ...(cancelIds.length > 0 ? { cancelTransactionIds: [...cancelIds], cancellationReason: reason.trim() } : {})
      });
      onRetained({ stageId: stage.stageId, state: "Retained", detail: "", registerEntries: result.registerEntries, receipt: result });
    } catch (failure) {
      const described = describeActivityError(failure, "retain");
      setError(described);
      // A conflict means the register or the profile moved on: show the state that now holds.
      if (described.kind === "conflict") onReload();
    } finally {
      setBusy(false);
      setConfirming(false);
    }
  };

  const blockedReason = needsConsent && !consent ? "Agree to leave out the excluded rows, or correct the file and stage it again."
    : cancelIds.length > 0 && !reason.trim() ? "State why the selected transactions are cancelled."
      : view.retainable === 0 && cancelIds.length === 0 ? "The file adds nothing new. Select a transaction to cancel, or leave the register as it is." : undefined;
  const dropColumns: DenseDataTableColumn<StageView["notInFile"][number]>[] = [
    { id: "cancel", label: "Cancel", render: (row) => (
      <Checkbox aria-label={`Record ${row.id} as cancelled`} checked={cancelIds.includes(row.id)} disabled={locked}
        onCheckedChange={(checked) => setCancelIds((current) => checked ? [...current, row.id] : current.filter((id) => id !== row.id))} />
    ) },
    { id: "transaction", label: "Transaction", rowHeader: true, render: (row) => <span className="font-mono">{row.id}</span> },
    { id: "type", label: "Type", render: (row) => row.typeLabel },
    { id: "trade", label: "Trade date", render: (row) => row.tradeDateLabel },
    { id: "instrument", label: "Instrument", render: (row) => <span className="font-mono">{row.instrumentLabel}</span> },
    { id: "quantity", label: "Quantity", numeric: true, render: (row) => row.quantityLabel },
    { id: "net", label: "Net cash", numeric: true, render: (row) => row.netCashLabel }
  ];

  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex flex-wrap items-center gap-2">
          4. Retain the activity {state?.state === "Retained" ? <StatusBadge status="ready" label="Retained" /> : null}
        </CardTitle>
        <CardDescription>
          Adds the new transactions and corrections to this account&apos;s activity register. Earlier observations stay in it. The register is
          evidence: positions, cash balances and journals do not change.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {retention.state === "loading" ? <StatusBanner role="status" tone="info" title="Checking the activity register" /> : null}
        {retention.state === "error" ? (
          <>
            <ErrorState error={retention.error} />
            <div><Button size="sm" variant="outline" onClick={onReload}>Try again</Button></div>
          </>
        ) : null}
        {error ? <ErrorState error={error} /> : null}

        {state?.state === "Blocked" ? <StatusBanner tone="danger" title="This file cannot be retained" detail={state.detail} /> : null}
        {state?.state === "Outdated" ? <StatusBanner tone="warning" title="This preview is outdated" detail={state.detail} /> : null}
        {state?.state === "NothingToRetain" ? <StatusBanner tone="info" title="Nothing new to retain" detail={state.detail} /> : null}

        {state?.state === "Open" ? (
          <>
            {needsConsent ? (
              <Checkbox label={`Retain without the excluded rows (${view.excludedLabel})`} checked={consent} disabled={locked}
                hint="Correct those rows at the source and stage them again later." onCheckedChange={setConsent} />
            ) : null}
            {view.notInFile.length > 0 ? (
              <>
                <StatusBanner tone="warning" title="Retained earlier, but not in this file"
                  detail="These transactions fall inside this file's dates. The source may have cancelled them, or the file may be a filtered export. They stay in the register unless you select them." />
                <DenseDataTable ariaLabel="Retained transactions not in this file" caption="Select only what the source has cancelled" rows={view.notInFile}
                  getRowId={(row) => row.id} emptyText="Every retained transaction in these dates is in the file." columns={dropColumns} />
                {cancelIds.length > 0 ? (
                  <div className="flex max-w-xl flex-col gap-1.5">
                    <Label htmlFor="cancellation-reason">Why are they cancelled?</Label>
                    <Input id="cancellation-reason" value={reason} maxLength={500} disabled={locked} onChange={(event) => setReason(event.target.value)} />
                  </div>
                ) : null}
              </>
            ) : null}
            {confirming ? (
              <div role="group" aria-label="Confirm retention" className="flex flex-col gap-3 rounded-md border border-warning p-3">
                <p className="text-sm font-semibold text-foreground">Add these observations to the register of {view.accountLabel}?</p>
                <dl className="grid gap-3 sm:grid-cols-3">
                  <Field label="New transactions">{formatCount(view.newRows)}</Field>
                  <Field label="Corrections">{formatCount(view.corrections)}</Field>
                  <Field label="Higher revisions, same content">{formatCount(view.acknowledged)}</Field>
                  <Field label="Left out">{view.excludedLabel}</Field>
                  {cancelIds.length > 0 ? <Field label="Recorded as cancelled">{cancelIds.join(", ")}</Field> : null}
                  {cancelIds.length > 0 ? <Field label="Reason">{reason.trim()}</Field> : null}
                  {view.reinstated > 0 ? <Field label="Corrections that reinstate a cancelled transaction">{formatCount(view.reinstated)}</Field> : null}
                </dl>
                <div className="flex flex-wrap gap-2">
                  <Button size="sm" onClick={() => void retain()} busy={busy} busyLabel="Retaining…">Confirm and retain</Button>
                  <Button size="sm" variant="ghost" onClick={() => setConfirming(false)} disabled={busy} disabledReason="The activity is being retained.">Cancel</Button>
                </div>
              </div>
            ) : (
              <div>
                <Button size="sm" onClick={() => { setError(null); setConfirming(true); }} disabled={Boolean(blockedReason)} disabledReason={blockedReason}>
                  Review retention
                </Button>
              </div>
            )}
          </>
        ) : null}

        {state?.state === "Retained" && receipt ? (
          <>
            <dl className="grid gap-3 sm:grid-cols-3" aria-label="Retention receipt">
              <Field label="New transactions added">{formatCount(receipt.newTransactions)}</Field>
              <Field label="Corrections added">{formatCount(receipt.revisions)}</Field>
              <Field label="Higher revisions, same content">{formatCount(receipt.acknowledgedRevisions)}</Field>
              <Field label="Unchanged">{formatCount(receipt.unchanged)}</Field>
              <Field label="Recorded as cancelled">{formatCount(receipt.cancelled)}</Field>
              <Field label="Excluded">{formatCount(receipt.excluded)}</Field>
              <Field label="Retained">{`${formatTimestamp(receipt.retainedAtUtc)} by ${receipt.retainedBy}`}</Field>
              <Field label="Observations in the register">{formatCount(receipt.registerEntries)}</Field>
            </dl>
            <div className="flex flex-wrap gap-2">
              <Button size="sm" variant="outline" onClick={() => onDownloadRegister("csv")}>Download register CSV</Button>
              <Button size="sm" variant="outline" onClick={() => onDownloadRegister("xlsx")}>Download register XLSX</Button>
            </div>
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}
