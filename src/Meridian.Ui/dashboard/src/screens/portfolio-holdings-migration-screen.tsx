/**
 * Portfolio → Holdings migration: a file-based opening-holdings workflow over
 * /api/portfolio/holdings-migrations.
 *
 *   1. Load a mapping profile (read-only here; profiles are authored through the API).
 *   2. Stage a holdings file. Staging is retained evidence with no financial effect.
 *   3. Review the stage: rows, as-of date, account, diagnostics, control totals and exports.
 *   4. Accept into an explicit financial account / ledger book / period after a confirmation step.
 *      This is the only step with effects: it runs the governed account import, which may queue an
 *      opening-balance draft for human approval.
 *   5. Optionally reconcile the stage against another stage or an import run.
 *
 * The URL keeps only identifiers (profileId, stageId, runId). Restoring the page re-reads those
 * records; it never re-submits an acceptance.
 */
import { useCallback, useEffect, useRef, useState } from "react";
import { Link, useSearchParams } from "react-router-dom";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { FileUpload } from "@/components/ui/file-upload";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { PageHeading } from "@/components/ui/page-heading";
import { Select } from "@/components/ui/select";
import { StatusBanner } from "@/components/ui/status-banner";
import { StatusBadge } from "@/design-system/status";
import {
  CANONICAL_HOLDINGS_PROFILE_ID,
  acceptHoldingsMigrationStage,
  downloadHoldingsMigrationRejections,
  downloadHoldingsMigrationRunHoldings,
  downloadHoldingsMigrationStageHoldings,
  getHoldingsMigrationProfile,
  getHoldingsMigrationStage,
  getPortfolioImportRun,
  reconcileHoldingsMigration,
  stageHoldingsMigrationFile,
  type HoldingsMigrationProfileRecord,
  type HoldingsMigrationStage,
  type ExchangeIdentityBasis,
  type HoldingsReconciliationReport,
  type PortfolioImportRun
} from "@/lib/api/holdings-migration.api";
import { ErrorState, Field, IdentityBasisSelect, IdentityTable, saveBlob } from "@/screens/portfolio-exchange-shared";
import { HoldingsStageListCard } from "@/screens/portfolio-retained-stages";
import { WORKSTATION_ROUTE_CATALOG } from "@/lib/workspace";
import {
  EMPTY_HOLDINGS_ACCEPT_FORM,
  buildAcceptRequest,
  buildProfileView,
  buildReconciliationView,
  buildRunView,
  buildStageView,
  describeHoldingsMigrationError,
  readHoldingsMigrationUrlState,
  validateAcceptForm,
  validateHoldingsFile,
  validateProfileId,
  validateReconciliationDestination,
  writeHoldingsMigrationUrlState,
  type HoldingsAcceptForm,
  type HoldingsAcceptFormErrors,
  type HoldingsCurrencyRow,
  type HoldingsDiagnosticRow,
  type HoldingsInstrumentRow,
  type HoldingsMigrationErrorView,
  type HoldingsMonetaryBreakRow,
  type HoldingsQuantityBreakRow,
  type ReconciliationDestinationKind
} from "@/screens/portfolio-holdings-migration.view-model";

type Load<T> =
  | { state: "idle" }
  | { state: "loading" }
  | { state: "ready"; data: T }
  | { state: "error"; error: HoldingsMigrationErrorView };

const IDLE = { state: "idle" } as const;

function newRunId(): string {
  return globalThis.crypto.randomUUID();
}

export function PortfolioHoldingsMigrationScreen() {
  const [search, setSearch] = useSearchParams();
  const [initial] = useState(() => readHoldingsMigrationUrlState(search));

  const [profileIdInput, setProfileIdInput] = useState(initial.profileId ?? CANONICAL_HOLDINGS_PROFILE_ID);
  const [profileInputError, setProfileInputError] = useState<string | null>(null);
  const [profile, setProfile] = useState<Load<HoldingsMigrationProfileRecord>>(IDLE);

  const [file, setFile] = useState<File | null>(null);
  const [fileError, setFileError] = useState<string | null>(null);
  const [stage, setStage] = useState<Load<HoldingsMigrationStage>>(IDLE);
  const [stageBusy, setStageBusy] = useState(false);
  const [stageError, setStageError] = useState<HoldingsMigrationErrorView | null>(null);

  const [acceptForm, setAcceptForm] = useState<HoldingsAcceptForm>(EMPTY_HOLDINGS_ACCEPT_FORM);
  const [acceptErrors, setAcceptErrors] = useState<HoldingsAcceptFormErrors>({});
  const [pendingRunId, setPendingRunId] = useState<string | null>(null);
  const [acceptBusy, setAcceptBusy] = useState(false);
  const [acceptError, setAcceptError] = useState<HoldingsMigrationErrorView | null>(null);
  const [run, setRun] = useState<Load<PortfolioImportRun>>(IDLE);

  const [destinationKind, setDestinationKind] = useState<ReconciliationDestinationKind>("stage");
  const [destinationId, setDestinationId] = useState("");
  const [identityBasis, setIdentityBasis] = useState<ExchangeIdentityBasis>("SourceIdentifiers");
  const [destinationError, setDestinationError] = useState<string | null>(null);
  const [reconciliation, setReconciliation] = useState<Load<HoldingsReconciliationReport>>(IDLE);

  const [downloadError, setDownloadError] = useState<HoldingsMigrationErrorView | null>(null);

  const updateUrl = useCallback((state: Parameters<typeof writeHoldingsMigrationUrlState>[1]) => {
    setSearch((current) => writeHoldingsMigrationUrlState(current, state), { replace: true });
  }, [setSearch]);

  const openRequest = useRef<AbortController | null>(null);
  const reconcileRequest = useRef<AbortController | null>(null);
  const resetStageWork = () => {
    reconcileRequest.current?.abort();
    setAcceptForm(EMPTY_HOLDINGS_ACCEPT_FORM);
    setAcceptErrors({});
    setPendingRunId(null);
    setAcceptError(null);
    setRun(IDLE);
    setReconciliation(IDLE);
  };

  const loadProfile = useCallback(async (profileId: string, signal?: AbortSignal) => {
    setProfile({ state: "loading" });
    try {
      const record = await getHoldingsMigrationProfile(profileId, { signal });
      if (!signal?.aborted) setProfile({ state: "ready", data: record });
    } catch (error) {
      if (!signal?.aborted) setProfile({ state: "error", error: describeHoldingsMigrationError(error, "profile") });
    }
  }, []);

  /** Opens a listed stage. Work on another stage (acceptance, run, comparison) does not carry over. */
  useEffect(() => () => { openRequest.current?.abort(); reconcileRequest.current?.abort(); }, []);
  const onOpenStage = async (stageId: string) => {
    openRequest.current?.abort();
    const controller = new AbortController();
    openRequest.current = controller;
    setStage({ state: "loading" });
    resetStageWork();
    updateUrl({ stageId, runId: null });
    try {
      const data = await getHoldingsMigrationStage(stageId, { signal: controller.signal });
      if (!controller.signal.aborted) setStage({ state: "ready", data });
    } catch (error) {
      if (!controller.signal.aborted) setStage({ state: "error", error: describeHoldingsMigrationError(error, "loadStage") });
    }
  };

  // Restore: read the retained records named in the URL. Never re-submits an acceptance.
  useEffect(() => {
    const controller = new AbortController();
    if (initial.profileId && validateProfileId(initial.profileId) === null) void loadProfile(initial.profileId, controller.signal);
    // Opening or staging another file supersedes the restored stage and run.
    const restore = new AbortController();
    openRequest.current = restore;
    const { signal } = restore;
    if (initial.stageId) {
      setStage({ state: "loading" });
      getHoldingsMigrationStage(initial.stageId, { signal })
        .then((data) => { if (!signal.aborted) setStage({ state: "ready", data }); })
        .catch((error: unknown) => { if (!signal.aborted) setStage({ state: "error", error: describeHoldingsMigrationError(error, "loadStage") }); });
    }
    if (initial.runId) {
      setRun({ state: "loading" });
      getPortfolioImportRun(initial.runId, { signal })
        .then((data) => { if (!signal.aborted) setRun({ state: "ready", data }); })
        .catch((error: unknown) => { if (!signal.aborted) setRun({ state: "error", error: describeHoldingsMigrationError(error, "run") }); });
    }
    return () => { controller.abort(); restore.abort(); };
  }, [initial, loadProfile]);

  const onLoadProfile = () => {
    const problem = validateProfileId(profileIdInput);
    setProfileInputError(problem);
    if (problem) return;
    const profileId = profileIdInput.trim();
    updateUrl({ profileId });
    void loadProfile(profileId);
  };

  const loadedProfile = profile.state === "ready" ? profile.data : null;

  const onStage = async () => {
    if (!loadedProfile) return;
    const problem = validateHoldingsFile(file);
    setFileError(problem);
    if (problem || !file) return;
    setStageBusy(true);
    setStageError(null);
    try {
      const staged = await stageHoldingsMigrationFile(loadedProfile.profile.profileId, file);
      openRequest.current?.abort();
      setStage({ state: "ready", data: staged });
      resetStageWork();
      updateUrl({ stageId: staged.stageId, runId: null });
    } catch (error) {
      setStageError(describeHoldingsMigrationError(error, "stage"));
    } finally {
      setStageBusy(false);
    }
  };

  const currentStage = stage.state === "ready" ? stage.data : null;
  const currentRun = run.state === "ready" ? run.data : null;
  const runForThisStage = currentRun && currentStage && currentRun.request.fileSource?.stageId === currentStage.stageId ? currentRun : null;

  const download = async (action: () => Promise<Blob>, fileName: string) => {
    setDownloadError(null);
    try {
      saveBlob(await action(), fileName);
    } catch (error) {
      setDownloadError(describeHoldingsMigrationError(error, "download"));
    }
  };

  const onReviewAcceptance = () => {
    if (!currentStage) return;
    const errors = validateAcceptForm(acceptForm, currentStage);
    setAcceptErrors(errors);
    setAcceptError(null);
    if (Object.keys(errors).length > 0) return;
    setPendingRunId(newRunId());
  };

  const onConfirmAcceptance = async () => {
    if (!currentStage || !pendingRunId || acceptBusy) return;
    setAcceptBusy(true);
    setAcceptError(null);
    try {
      // The same run id is reused on retry, so a repeated confirmation is idempotent on the server.
      const result = await acceptHoldingsMigrationStage(currentStage.stageId, buildAcceptRequest(acceptForm, currentStage, pendingRunId));
      setRun({ state: "ready", data: result });
      setPendingRunId(null);
      updateUrl({ runId: result.request.runId });
    } catch (error) {
      setAcceptError(describeHoldingsMigrationError(error, "accept"));
    } finally {
      setAcceptBusy(false);
    }
  };

  const onReconcile = async () => {
    if (!currentStage) return;
    const problem = validateReconciliationDestination(destinationKind, destinationId, currentStage.stageId);
    setDestinationError(problem);
    if (problem) return;
    reconcileRequest.current?.abort();
    const { signal } = (reconcileRequest.current = new AbortController());
    setReconciliation({ state: "loading" });
    try {
      const report = await reconcileHoldingsMigration({
        sourceStageId: currentStage.stageId,
        destinationStageId: destinationKind === "stage" ? destinationId : null,
        destinationRunId: destinationKind === "run" ? destinationId : null,
        identityBasis
      }, { signal });
      if (!signal.aborted) setReconciliation({ state: "ready", data: report });
    } catch (error) {
      if (!signal.aborted) setReconciliation({ state: "error", error: describeHoldingsMigrationError(error, "reconcile") });
    }
  };

  const updateAcceptForm = (patch: Partial<HoldingsAcceptForm>) => {
    setAcceptForm((current) => ({ ...current, ...patch }));
    // Any change after review discards the pending confirmation and its run id.
    setPendingRunId(null);
  };

  return (
    <section className="flex flex-col gap-4" aria-labelledby="holdings-migration-heading">
      <PageHeading
        id="holdings-migration-heading"
        title="Holdings migration"
        purpose="Stage a holdings file from another system, review it, and accept it into an account through the governed import."
      />

      <ProfileSection
        profileIdInput={profileIdInput}
        profileInputError={profileInputError}
        profile={profile}
        onProfileIdChange={setProfileIdInput}
        onLoad={onLoadProfile}
      />

      <Card>
        <CardHeader>
          <CardTitle>2. Stage a holdings file</CardTitle>
          <CardDescription>
            Staging interprets the file through the loaded profile and retains the result as evidence. It does not change
            accounts, subscriptions, Security Master or the ledger. Restaging identical bytes returns the retained stage.
          </CardDescription>
        </CardHeader>
        <CardContent className="flex flex-col gap-3">
          <FileUpload
            label="Holdings file"
            multiple={false}
            accept=".csv,.txt,.xlsx"
            disabled={stageBusy}
            onFilesSelected={(files) => { setFile(files[0] ?? null); setFileError(null); }}
          />
          {fileError ? <p role="alert" className="text-sm text-danger">{fileError}</p> : null}
          <div className="flex flex-wrap items-center gap-2">
            <Button
              size="sm"
              onClick={() => void onStage()}
              disabled={!loadedProfile || !file || stageBusy || acceptBusy}
              disabledReason={!loadedProfile ? "Load a mapping profile first." : !file ? "Choose a holdings file first." : acceptBusy ? "Wait for the import to finish." : null}
              busy={stageBusy}
              busyLabel="Staging…"
            >
              Stage file
            </Button>
            {loadedProfile ? <span className="text-xs text-muted-foreground">Using {loadedProfile.profile.profileId}, revision {loadedProfile.revision}</span> : null}
          </div>
          {stageError ? <ErrorState error={stageError} /> : null}
        </CardContent>
      </Card>

      <HoldingsStageListCard busyReason={acceptBusy ? "Wait for the import to finish." : null} reloadKey={currentStage?.stageId ?? null} openStageId={currentStage?.stageId ?? null} onOpen={(stageId) => void onOpenStage(stageId)} />

      {stage.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading the retained stage" /> : null}
      {stage.state === "error" ? <ErrorState error={stage.error} /> : null}
      {stage.state === "idle" ? (
        <StatusBanner tone="info" title="No stage yet" detail="Load a profile and stage a file, or open a staged file, to review its rows, totals and diagnostics." />
      ) : null}

      {currentStage ? (
        <>
          <StageReview
            stage={currentStage}
            onDownload={(kind) => {
              const id = currentStage.stageId;
              if (kind === "rejections") void download(() => downloadHoldingsMigrationRejections(id), `holdings-rejections-${id}.csv`);
              else void download(() => downloadHoldingsMigrationStageHoldings(id, kind), `holdings-stage-${id}.${kind}`);
            }}
            downloadError={downloadError}
          />
          {runForThisStage ? null : (
            <AcceptSection
              stage={currentStage}
              form={acceptForm}
              errors={acceptErrors}
              pendingRunId={pendingRunId}
              busy={acceptBusy}
              error={acceptError}
              onChange={updateAcceptForm}
              onReview={onReviewAcceptance}
              onCancel={() => { setPendingRunId(null); setAcceptError(null); }}
              onConfirm={() => void onConfirmAcceptance()}
            />
          )}
        </>
      ) : null}

      {run.state === "loading" ? <StatusBanner role="status" tone="info" title="Loading the import run" /> : null}
      {run.state === "error" ? <ErrorState error={run.error} /> : null}
      {currentRun ? (
        <RunSection
          run={currentRun}
          onDownload={(format) => {
            const id = currentRun.request.runId;
            void download(() => downloadHoldingsMigrationRunHoldings(id, format), `holdings-run-${id}.${format}`);
          }}
          onReconcileAgainstRun={currentStage ? () => { setDestinationKind("run"); setDestinationId(currentRun.request.runId); setDestinationError(null); } : null}
        />
      ) : null}

      {currentStage ? (
        <ReconciliationSection
          sourceStageId={currentStage.stageId}
          destinationKind={destinationKind}
          destinationId={destinationId}
          destinationError={destinationError}
          identityBasis={identityBasis}
          reconciliation={reconciliation}
          onKindChange={(kind) => { setDestinationKind(kind); setDestinationError(null); }}
          onIdChange={setDestinationId}
          onIdentityBasisChange={(basis) => { reconcileRequest.current?.abort(); setIdentityBasis(basis); setReconciliation(IDLE); }}
          onReconcile={() => void onReconcile()}
        />
      ) : null}

      {currentStage?.status === "Ready" ? (
        <p className="text-sm text-muted-foreground">
          Have the transactions after this snapshot?{" "}
          <Link className="underline" to={`${WORKSTATION_ROUTE_CATALOG.portfolioAccountActivity}?openingStageId=${encodeURIComponent(currentStage.stageId)}`}>
            Check them in Account activity
          </Link>{" "}
          with this file as the opening snapshot.
        </p>
      ) : null}
    </section>
  );
}

function ProfileSection({ profileIdInput, profileInputError, profile, onProfileIdChange, onLoad }: {
  profileIdInput: string;
  profileInputError: string | null;
  profile: Load<HoldingsMigrationProfileRecord>;
  onProfileIdChange: (value: string) => void;
  onLoad: () => void;
}) {
  const view = profile.state === "ready" ? buildProfileView(profile.data) : null;
  return (
    <Card>
      <CardHeader>
        <CardTitle>1. Mapping profile</CardTitle>
        <CardDescription>
          A profile maps another system&apos;s holdings columns to the Meridian holdings-snapshot contract. This page
          loads profiles read-only; profiles are authored and revised through the holdings-migration profiles API.
          The built-in Meridian holdings snapshot profile reads files already in the Meridian format.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <form className="flex flex-wrap items-end gap-2" onSubmit={(event) => { event.preventDefault(); onLoad(); }}>
          <div className="flex min-w-[16rem] flex-col gap-1.5">
            <Label htmlFor="holdings-migration-profile-id">Profile id</Label>
            <Input
              id="holdings-migration-profile-id"
              value={profileIdInput}
              onChange={(event) => onProfileIdChange(event.target.value)}
              aria-invalid={profileInputError ? true : undefined}
              aria-describedby={profileInputError ? "holdings-migration-profile-id-error" : undefined}
            />
          </div>
          <Button size="sm" variant="outline" type="submit" busy={profile.state === "loading"} busyLabel="Loading profile…">
            Load profile
          </Button>
        </form>
        {profileInputError ? <p id="holdings-migration-profile-id-error" role="alert" className="text-sm text-danger">{profileInputError}</p> : null}
        {profile.state === "error" ? <ErrorState error={profile.error} /> : null}
        {view ? (
          <>
            <dl className="grid gap-3 sm:grid-cols-3">
              <Field label="Source system">{view.sourceSystem}</Field>
              <Field label="Revision">{view.revisionLabel}</Field>
              <Field label="Profile hash">{view.profileHashLabel}</Field>
              <Field label="Saved by">{view.savedByLabel}</Field>
              <Field label="Saved">{view.savedAtLabel}</Field>
              <Field label="Conventions">{view.conventionsLabel}</Field>
            </dl>
            <DenseDataTable
              ariaLabel="Profile column mapping"
              rows={view.columns}
              getRowId={(row) => row.field}
              emptyText="This profile maps no columns."
              maxVisibleRows={null}
              columns={[
                { id: "field", label: "Contract field", rowHeader: true, render: (row) => <span className="font-mono">{row.field}</span> },
                { id: "column", label: "Source column", render: (row) => <span className="font-mono">{row.column}</span> }
              ]}
            />
            {view.constants.length > 0 ? (
              <p className="text-xs text-muted-foreground">
                File-wide constants: {view.constants.map((c) => `${c.field} = ${c.value}`).join("; ")}
              </p>
            ) : null}
          </>
        ) : null}
      </CardContent>
    </Card>
  );
}

const diagnosticColumns: DenseDataTableColumn<HoldingsDiagnosticRow>[] = [
  { id: "row", label: "Row", rowHeader: true, render: (row) => <span className="font-mono">{row.rowLabel}</span> },
  { id: "severity", label: "Severity", render: (row) => <StatusBadge status={row.severityStatus} label={row.severity} /> },
  { id: "field", label: "Field", render: (row) => <span className="font-mono">{row.fieldLabel}</span> },
  { id: "code", label: "Code", render: (row) => <span className="font-mono">{row.code}</span> },
  { id: "message", label: "Message", render: (row) => row.message }
];

const currencyColumns: DenseDataTableColumn<HoldingsCurrencyRow>[] = [
  { id: "currency", label: "Currency", rowHeader: true, render: (row) => <span className="font-mono">{row.currency}</span> },
  { id: "positions", label: "Positions", numeric: true, render: (row) => row.positionCountLabel },
  { id: "cash", label: "Cash balance", numeric: true, render: (row) => row.cashBalanceLabel },
  { id: "cost", label: "Cost basis", numeric: true, render: (row) => row.costBasisLabel },
  { id: "market", label: "Market value", numeric: true, render: (row) => row.marketValueLabel }
];

const instrumentColumns: DenseDataTableColumn<HoldingsInstrumentRow>[] = [
  { id: "instrument", label: "Instrument", rowHeader: true, sortValue: (row) => row.instrumentLabel, render: (row) => <span className="font-mono">{row.instrumentLabel}</span> },
  { id: "type", label: "Identifier type", render: (row) => row.identifierTypeLabel },
  { id: "currency", label: "Currency", render: (row) => <span className="font-mono">{row.currency}</span> },
  { id: "quantity", label: "Quantity", numeric: true, sortValue: (row) => row.quantitySort, render: (row) => row.quantityLabel },
  { id: "cost", label: "Cost basis", numeric: true, render: (row) => row.costBasisLabel },
  { id: "market", label: "Market value", numeric: true, render: (row) => row.marketValueLabel }
];

function StageReview({ stage, onDownload, downloadError }: {
  stage: HoldingsMigrationStage;
  onDownload: (kind: "rejections" | "csv" | "xlsx") => void;
  downloadError: HoldingsMigrationErrorView | null;
}) {
  const view = buildStageView(stage);
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex flex-wrap items-center gap-2">
          3. Review stage <StatusBadge status={view.status === "Ready" ? "ready" : "blocked"} label={view.statusLabel} />
        </CardTitle>
        <CardDescription>{view.historyClaimLabel}</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <dl className="grid gap-3 sm:grid-cols-3" aria-label="Stage summary">
          <Field label="External account">{view.accountLabel}</Field>
          <Field label="As-of date">{view.asOfDateLabel}</Field>
          <Field label="Source">{`${view.sourceLabel} · ${view.sourceFileName} · ${view.sourceBytesLabel}`}</Field>
          <Field label="Accepted rows">{`${view.acceptedRows} of ${view.totalRows}`}</Field>
          <Field label="Rejected rows">{view.rejectedRows}</Field>
          <Field label="Duplicate rows">{view.duplicateRows}</Field>
          <Field label="Position records">{view.positionRecordsLabel}</Field>
          <Field label="Cash records">{view.cashRecordsLabel}</Field>
          <Field label="Diagnostics">{`${view.blockingCount} blocking, ${view.warningCount} warning`}</Field>
          <Field label="Profile">{view.profileLabel}</Field>
          <Field label="Staged">{`${view.stagedAtLabel} by ${view.stagedByLabel}`}</Field>
          <Field label="Stage id">{view.stageId}</Field>
          <Field label="Stage hash">{view.stageHashLabel}</Field>
        </dl>

        <div className="flex flex-wrap gap-2">
          <Button
            size="sm"
            variant="outline"
            onClick={() => onDownload("rejections")}
            disabled={view.excludedRows === 0}
            disabledReason="No rows were rejected or excluded as duplicates."
          >
            Download rejections.csv ({view.excludedRows})
          </Button>
          <Button size="sm" variant="outline" onClick={() => onDownload("csv")}>Download staged holdings CSV</Button>
          <Button size="sm" variant="outline" onClick={() => onDownload("xlsx")}>Download staged holdings XLSX</Button>
        </div>
        {downloadError ? <ErrorState error={downloadError} /> : null}

        {view.unmappedColumns.length > 0 ? (
          <p className="text-xs text-muted-foreground">Columns not carried by the profile: {view.unmappedColumns.join(", ")}</p>
        ) : null}

        <DenseDataTable
          ariaLabel="Stage diagnostics"
          caption="Diagnostics"
          rows={view.diagnostics}
          getRowId={(row) => row.id}
          emptyText="No diagnostics. Every row was interpreted without a warning."
          columns={diagnosticColumns}
        />
        <DenseDataTable
          ariaLabel="Control totals by currency"
          caption="Control totals by currency (native currency, never converted)"
          rows={view.currencies}
          getRowId={(row) => row.id}
          emptyText="No accepted rows, so there are no control totals."
          maxVisibleRows={null}
          columns={currencyColumns}
        />
        <DenseDataTable
          ariaLabel="Staged instruments"
          caption="Accepted positions by instrument"
          rows={view.instruments}
          getRowId={(row) => row.id}
          emptyText="No accepted positions."
          columns={instrumentColumns}
        />
      </CardContent>
    </Card>
  );
}

function AcceptSection({ stage, form, errors, pendingRunId, busy, error, onChange, onReview, onCancel, onConfirm }: {
  stage: HoldingsMigrationStage;
  form: HoldingsAcceptForm;
  errors: HoldingsAcceptFormErrors;
  pendingRunId: string | null;
  busy: boolean;
  error: HoldingsMigrationErrorView | null;
  onChange: (patch: Partial<HoldingsAcceptForm>) => void;
  onReview: () => void;
  onCancel: () => void;
  onConfirm: () => void;
}) {
  const view = buildStageView(stage);
  const openingBlocked = view.openingBalanceBlockers.length > 0;
  const field = (id: "financialAccountId" | "ledgerBookId" | "periodId", label: string) => (
    <div className="flex flex-col gap-1.5">
      <Label htmlFor={`holdings-accept-${id}`}>{label}</Label>
      <Input
        id={`holdings-accept-${id}`}
        className="font-mono"
        value={form[id]}
        disabled={busy || pendingRunId !== null}
        placeholder="00000000-0000-0000-0000-000000000000"
        onChange={(event) => onChange({ [id]: event.target.value })}
        aria-invalid={errors[id] ? true : undefined}
        aria-describedby={errors[id] ? `holdings-accept-${id}-error` : undefined}
      />
      {errors[id] ? <p id={`holdings-accept-${id}-error`} className="text-xs text-danger">{errors[id]}</p> : null}
    </div>
  );

  return (
    <Card>
      <CardHeader>
        <CardTitle>4. Accept into an account</CardTitle>
        <CardDescription>
          Acceptance runs the governed account import for exactly this reviewed stage, effective on its as-of date. When
          opening balances are requested, the import queues an opening-balance draft that a human must approve before it
          posts. Nothing is posted by this page.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        {view.acceptBlockedReason ? (
          <StatusBanner tone="warning" title="This stage cannot be accepted" detail={view.acceptBlockedReason} />
        ) : (
          <>
            <div className="grid gap-3 sm:grid-cols-3">
              {field("financialAccountId", "Financial account id")}
              {field("ledgerBookId", "Ledger book id")}
              {field("periodId", "Accounting period id")}
            </div>
            <Checkbox
              label="Prepare an opening-balance draft (queued for human approval)"
              checked={form.prepareOpeningBalances}
              disabled={busy || pendingRunId !== null || openingBlocked}
              onCheckedChange={(checked) => onChange({ prepareOpeningBalances: checked })}
              error={errors.prepareOpeningBalances}
            />
            {openingBlocked ? (
              <StatusBanner
                tone="warning"
                title="Opening balances are not available for this stage"
                detail={view.openingBalanceBlockers.join(" ")}
              />
            ) : null}
            {pendingRunId === null ? (
              <div>
                <Button size="sm" onClick={onReview}>Review acceptance</Button>
              </div>
            ) : (
              <div role="group" aria-label="Confirm acceptance" className="flex flex-col gap-3 rounded-md border border-warning p-3">
                <p className="text-sm font-semibold text-foreground">Confirm the governed import</p>
                <dl className="grid gap-3 sm:grid-cols-3">
                  <Field label="Stage">{view.stageId}</Field>
                  <Field label="Stage hash">{view.stageHashLabel}</Field>
                  <Field label="External account">{view.accountLabel}</Field>
                  <Field label="Effective date">{view.asOfDateLabel}</Field>
                  <Field label="Accepted rows">{view.acceptedRows}</Field>
                  <Field label="Opening-balance draft">{form.prepareOpeningBalances ? "Requested (queued for approval)" : "Not requested"}</Field>
                  <Field label="Financial account">{form.financialAccountId.trim()}</Field>
                  <Field label="Ledger book">{form.ledgerBookId.trim()}</Field>
                  <Field label="Period">{form.periodId.trim()}</Field>
                </dl>
                <div className="flex flex-wrap gap-2">
                  <Button size="sm" onClick={onConfirm} busy={busy} busyLabel="Running the import…">Confirm and run import</Button>
                  <Button size="sm" variant="ghost" onClick={onCancel} disabled={busy} disabledReason="The import is running.">Cancel</Button>
                </div>
              </div>
            )}
          </>
        )}
        {error ? <ErrorState error={error} /> : null}
      </CardContent>
    </Card>
  );
}

function RunSection({ run, onDownload, onReconcileAgainstRun }: {
  run: PortfolioImportRun;
  onDownload: (format: "csv" | "xlsx") => void;
  onReconcileAgainstRun: (() => void) | null;
}) {
  const view = buildRunView(run);
  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex flex-wrap items-center gap-2">
          Import run <StatusBadge status={view.status} label={view.statusLabel} />
        </CardTitle>
        <CardDescription>The retained governed account-import run for this stage. Restoring this page re-reads it; it is never re-run.</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <dl className="grid gap-3 sm:grid-cols-3" aria-label="Import run summary">
          <Field label="Run id">{view.runId}</Field>
          <Field label="Effective date">{view.effectiveDateLabel}</Field>
          <Field label="Started">{view.startedAtLabel}</Field>
          <Field label="Updated">{view.updatedAtLabel}</Field>
          <Field label="Opening balances">{view.openingBalancesLabel}</Field>
          {view.openingJournalEntryId ? <Field label="Opening draft journal entry">{view.openingJournalEntryId}</Field> : null}
          <Field label="Planned symbols">{view.plannedSymbolsLabel}</Field>
        </dl>
        {view.error ? <StatusBanner tone="danger" title="The import reported an error" detail={view.error} /> : null}
        <div className="flex flex-wrap gap-2">
          <Button size="sm" variant="outline" onClick={() => onDownload("csv")}>Download run holdings CSV</Button>
          <Button size="sm" variant="outline" onClick={() => onDownload("xlsx")}>Download run holdings XLSX</Button>
          {onReconcileAgainstRun ? <Button size="sm" variant="outline" onClick={onReconcileAgainstRun}>Reconcile stage against this run</Button> : null}
        </div>
      </CardContent>
    </Card>
  );
}

const quantityBreakColumns: DenseDataTableColumn<HoldingsQuantityBreakRow>[] = [
  { id: "instrument", label: "Instrument", rowHeader: true, render: (row) => <span className="font-mono">{row.instrumentKey}</span> },
  { id: "source", label: "Source quantity", numeric: true, render: (row) => row.sourceLabel },
  { id: "destination", label: "Destination quantity", numeric: true, render: (row) => row.destinationLabel },
  { id: "difference", label: "Difference", numeric: true, render: (row) => row.differenceLabel },
  { id: "note", label: "Note", render: (row) => row.note }
];

const monetaryBreakColumns: DenseDataTableColumn<HoldingsMonetaryBreakRow>[] = [
  { id: "currency", label: "Currency", rowHeader: true, render: (row) => <span className="font-mono">{row.currency}</span> },
  { id: "measure", label: "Measure", render: (row) => row.measure },
  { id: "source", label: "Source", numeric: true, render: (row) => row.sourceLabel },
  { id: "destination", label: "Destination", numeric: true, render: (row) => row.destinationLabel },
  { id: "difference", label: "Difference", numeric: true, render: (row) => row.differenceLabel },
  { id: "note", label: "Note", render: (row) => row.note }
];

const RECONCILIATION_SEVERITY = { Reconciled: "ready", Breaks: "action", NotComparable: "blocked" } as const;

function ReconciliationSection({ sourceStageId, destinationKind, destinationId, destinationError, identityBasis, reconciliation, onKindChange, onIdChange, onIdentityBasisChange, onReconcile }: {
  sourceStageId: string;
  destinationKind: ReconciliationDestinationKind;
  destinationId: string;
  destinationError: string | null;
  identityBasis: ExchangeIdentityBasis;
  reconciliation: Load<HoldingsReconciliationReport>;
  onKindChange: (kind: ReconciliationDestinationKind) => void;
  onIdChange: (value: string) => void;
  onIdentityBasisChange: (basis: ExchangeIdentityBasis) => void;
  onReconcile: () => void;
}) {
  const view = reconciliation.state === "ready" ? buildReconciliationView(reconciliation.data) : null;
  return (
    <Card>
      <CardHeader>
        <CardTitle>5. Reconcile (optional)</CardTitle>
        <CardDescription>
          Compare this stage ({sourceStageId}) with another stage or an account-import run, instrument by instrument and
          currency by currency at zero tolerance. Breaks are reported, never adjusted. Read-only.
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-3">
        <form className="flex flex-wrap items-end gap-2" onSubmit={(event) => { event.preventDefault(); onReconcile(); }}>
          <div className="flex flex-col gap-1.5">
            <Label htmlFor="holdings-reconcile-kind">Destination</Label>
            <Select id="holdings-reconcile-kind" value={destinationKind} onChange={(event) => onKindChange(event.target.value === "run" ? "run" : "stage")}>
              <option value="stage">Another stage</option>
              <option value="run">Import run</option>
            </Select>
          </div>
          <div className="flex min-w-[18rem] flex-col gap-1.5">
            <Label htmlFor="holdings-reconcile-id">{destinationKind === "run" ? "Destination run id" : "Destination stage id"}</Label>
            <Input
              id="holdings-reconcile-id"
              className="font-mono"
              value={destinationId}
              onChange={(event) => onIdChange(event.target.value)}
              aria-invalid={destinationError ? true : undefined}
            />
          </div>
          <IdentityBasisSelect id="holdings-reconcile-identity" value={identityBasis} onChange={onIdentityBasisChange} />
          <Button size="sm" variant="outline" type="submit" busy={reconciliation.state === "loading"} busyLabel="Reconciling…">Reconcile</Button>
        </form>
        {destinationError ? <p role="alert" className="text-sm text-danger">{destinationError}</p> : null}
        {reconciliation.state === "error" ? <ErrorState error={reconciliation.error} /> : null}
        {view ? (
          <section aria-label="Reconciliation report" className="flex flex-col gap-3">
            <div className="flex flex-wrap items-center gap-2">
              <StatusBadge status={RECONCILIATION_SEVERITY[view.status] ?? "action"} label={view.statusLabel} />
              <span className="text-sm text-muted-foreground">{view.recordCountsLabel}; {view.matchedInstrumentsLabel} instruments matched</span>
            </div>
            <dl className="grid gap-3 sm:grid-cols-2">
              <Field label="Source">{`${view.sourceLabel} · as of ${view.sourceAsOfLabel}`}</Field>
              <Field label="Destination">{`${view.destinationLabel} · as of ${view.destinationAsOfLabel}`}</Field>
            </dl>
            <DenseDataTable ariaLabel="Quantity breaks" caption="Quantity breaks" rows={view.quantityBreaks} getRowId={(row) => row.id}
              emptyText="No quantity breaks." columns={quantityBreakColumns} />
            <DenseDataTable ariaLabel="Monetary breaks" caption="Cash and cost-basis breaks" rows={view.monetaryBreaks} getRowId={(row) => row.id}
              emptyText="No cash or cost-basis breaks." columns={monetaryBreakColumns} />
            <IdentityTable rows={view.identities} />
            {view.notes.length > 0 ? (
              <ul className="list-disc pl-5 text-xs text-muted-foreground">
                {view.notes.map((note) => <li key={note}>{note}</li>)}
              </ul>
            ) : null}
          </section>
        ) : null}
      </CardContent>
    </Card>
  );
}
