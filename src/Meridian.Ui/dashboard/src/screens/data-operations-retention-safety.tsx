/**
 * Market-data retention safety panel for Data → Storage assurance.
 *
 * The host already decides, per expired file, whether retention may delete it: a preservation
 * hold, a retained backtest that read the data, or anything it cannot establish keeps the file.
 * Those decisions, the hold register and the disposal receipts were reachable only through the
 * `/api/storage/lifecycle/*` API. This panel shows them, lets a storage manager place and release
 * holds the sweep honours, and links a preserved file to the backtest run that needs it.
 *
 * Nothing here deletes data. Disposal happens only in the Retention enforcement maintenance
 * task (run from the maintenance panel above), which re-checks every file before deleting it.
 */

import { useCallback, useEffect, useMemo, useState } from "react";
import { Link } from "react-router-dom";
import { ShieldCheck } from "lucide-react";
import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { PanelReload } from "@/components/ui/panel-reload";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { ApiError } from "@/lib/api-errors";
import { formatTimestamp as formatDisplayTimestamp } from "@/lib/format";
import {
  getMarketDataDispositionPreview,
  getMarketDataDispositionReceipts,
  getMarketDataPreservationHolds,
  placeMarketDataPreservationHold,
  releaseMarketDataPreservationHold
} from "@/lib/api/market-data-lifecycle.api";
import { ArchiveIntegritySection } from "@/screens/data-operations-archive-integrity";
import { StorageUsageSection } from "@/screens/data-operations-storage-usage";
import { formatBytes } from "@/screens/data-operations-maintenance.view-model";
import {
  EMPTY_HOLD_FORM,
  buildHoldRequest,
  buildReceiptRows,
  buildRetentionPreviewMetrics,
  countDispositionDecisions,
  describeBlockingReference,
  describeHoldScope,
  describePartitionScope,
  dispositionDecisionLabel,
  dispositionDecisionTone,
  parseWhatIfDays,
  type HoldFormInput,
  type RetentionTone
} from "@/screens/data-operations-retention-safety.view-model";
import type {
  MarketDataDispositionItem,
  MarketDataDispositionPreview,
  MarketDataDispositionReceiptLog,
  MarketDataPreservationHold,
  MarketDataPreservationHoldRegister
} from "@/types/market-data-lifecycle.types";

type Loadable<T> =
  | { kind: "loading" }
  | { kind: "ready"; value: T }
  | { kind: "unavailable"; message: string }
  | { kind: "failed"; message: string };

export function MarketDataRetentionSafety() {
  const [preview, setPreview] = useState<Loadable<MarketDataDispositionPreview>>({ kind: "loading" });
  const [register, setRegister] = useState<Loadable<MarketDataPreservationHoldRegister>>({ kind: "loading" });
  const [receipts, setReceipts] = useState<Loadable<MarketDataDispositionReceiptLog>>({ kind: "loading" });
  const [whatIfInput, setWhatIfInput] = useState("");
  const [appliedWhatIf, setAppliedWhatIf] = useState<number | undefined>(undefined);
  const [whatIfError, setWhatIfError] = useState<string | null>(null);
  const [form, setForm] = useState<HoldFormInput>(EMPTY_HOLD_FORM);
  const [formError, setFormError] = useState<string | null>(null);
  const [releasing, setReleasing] = useState<{ holdId: string; reason: string } | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [actionError, setActionError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [showReleased, setShowReleased] = useState(false);

  const refresh = useCallback(async () => {
    const [previewResult, registerResult, receiptResult] = await Promise.allSettled([
      getMarketDataDispositionPreview(appliedWhatIf),
      getMarketDataPreservationHolds(),
      getMarketDataDispositionReceipts()
    ]);
    setPreview(toReadState(previewResult));
    setRegister(toReadState(registerResult));
    setReceipts(toReadState(receiptResult));
  }, [appliedWhatIf]);

  useEffect(() => { void refresh(); }, [refresh]);

  const holds = register.kind === "ready" ? register.value.holds : [];
  const activeHolds = holds.filter((hold) => !hold.releasedAtUtc);
  const releasedHolds = holds.filter((hold) => hold.releasedAtUtc);
  const loadFailed = [preview, register, receipts].some((state) => state.kind === "failed");
  // The reason is not part of the scope; a placeholder keeps the summary visible while it is blank.
  const formScope = buildHoldRequest({ ...form, reason: form.reason.trim() || "-" });

  function applyWhatIf() {
    const parsed = parseWhatIfDays(whatIfInput);
    if ("error" in parsed) {
      setWhatIfError(parsed.error);
      return;
    }
    setWhatIfError(null);
    setAppliedWhatIf(parsed.days);
  }

  function useHostPolicy() {
    setWhatIfInput("");
    setWhatIfError(null);
    setAppliedWhatIf(undefined);
  }

  async function placeHold() {
    const built = buildHoldRequest(form);
    if ("error" in built) {
      setFormError(built.error);
      return;
    }

    setFormError(null);
    setActionError(null);
    setNotice(null);
    setBusy("place");
    try {
      const hold = await placeMarketDataPreservationHold(built.request);
      setForm(EMPTY_HOLD_FORM);
      setNotice(`Hold placed by ${hold.placedBy} on ${describeHoldScope(hold)}. Retention will keep the data it covers until it is released.`);
      await refresh();
    } catch (reason) {
      setActionError(actionMessage(reason, "place"));
    } finally {
      setBusy(null);
    }
  }

  async function releaseHold() {
    if (!releasing) {
      return;
    }
    const reason = releasing.reason.trim();
    if (!reason) {
      setActionError("Give a reason for releasing the hold. The host keeps it with the released record.");
      return;
    }

    setActionError(null);
    setNotice(null);
    setBusy(`release:${releasing.holdId}`);
    try {
      const released = await releaseMarketDataPreservationHold(releasing.holdId, reason);
      setReleasing(null);
      setNotice(`Hold "${released.reason}" released by ${released.releasedBy ?? "the host"}. Its record is kept; data it covered becomes subject to the other checks again.`);
      await refresh();
    } catch (reason) {
      setActionError(actionMessage(reason, "release"));
      if (reason instanceof ApiError && reason.status === 404) {
        setReleasing(null);
        await refresh();
      }
    } finally {
      setBusy(null);
    }
  }

  return (
    <section aria-labelledby="retention-safety-title" id="retention-safety" className="workspace-region space-y-3">
      <CardHeader>
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <CardTitle id="retention-safety-title">Market-data retention safety</CardTitle>
            <CardDescription>
              What the retention sweep may delete, what it must keep and why, the preservation holds it honours,
              and the receipts it kept. This panel never deletes data; the Retention enforcement maintenance task does,
              after re-checking each file.
            </CardDescription>
          </div>
          <PanelReload reload={refresh} failed={loadFailed} what="market-data retention safety" />
        </div>
      </CardHeader>
      <CardContent className="space-y-5">
        {actionError ? <StatusBanner tone="danger" title="Hold change not applied" detail={actionError} /> : null}
        {notice ? <StatusBanner tone="success" title="Hold register updated" detail={notice} /> : null}

        <DispositionPreviewSection
          state={preview}
          holds={holds}
          whatIfInput={whatIfInput}
          whatIfError={whatIfError}
          appliedWhatIf={appliedWhatIf}
          onWhatIfInputChange={setWhatIfInput}
          onApplyWhatIf={applyWhatIf}
          onUseHostPolicy={useHostPolicy}
        />

        <section aria-labelledby="retention-holds-title" className="space-y-3">
          <div>
            <h3 id="retention-holds-title" className="text-sm font-semibold">Preservation holds</h3>
            <p className="text-xs text-muted-foreground">
              Holds are kept by the host and honoured by every retention run. They never expire; releasing one needs a reason,
              and the released record is kept. Leave symbols blank to cover every symbol, and dates blank to leave that side open.
            </p>
          </div>
          <ReadStateBanner state={register} what="The hold register" />
          {register.kind === "ready" ? (
            <div className="text-xs text-muted-foreground">
              Register revision {register.value.revision} · {register.value.activeCount} active · {releasedHolds.length} released
            </div>
          ) : null}

          <form
            className="grid gap-2 rounded-[2px] border border-border p-3 md:grid-cols-6"
            aria-label="Place a preservation hold"
            onSubmit={(event) => { event.preventDefault(); void placeHold(); }}
          >
            <label className="flex flex-col gap-1 text-xs font-medium md:col-span-2">
              Reason
              <Input value={form.reason} onChange={(event) => setForm({ ...form, reason: event.target.value })} placeholder="Vendor price challenge" />
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium">
              Symbols
              <Input value={form.symbols} onChange={(event) => setForm({ ...form, symbols: event.target.value })} placeholder="SPY, QQQ" />
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium">
              From
              <Input type="date" value={form.from} onChange={(event) => setForm({ ...form, from: event.target.value })} />
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium">
              To
              <Input type="date" value={form.to} onChange={(event) => setForm({ ...form, to: event.target.value })} />
            </label>
            <label className="flex flex-col gap-1 text-xs font-medium">
              Event types
              <Input value={form.eventTypes} onChange={(event) => setForm({ ...form, eventTypes: event.target.value })} placeholder="Trade, Quote" />
            </label>
            <div className="flex flex-wrap items-center gap-2 md:col-span-6">
              <Button type="submit" size="sm" disabled={busy === "place"} disabledReason="The hold is being placed.">
                <ShieldCheck className="mr-2 h-4 w-4" />
                {busy === "place" ? "Placing…" : "Place hold"}
              </Button>
              <span className="text-xs text-muted-foreground">
                {"error" in formScope ? formScope.error : `Covers: ${formScope.scopeSummary}`}
              </span>
            </div>
            {formError ? <div role="alert" className="text-xs text-danger md:col-span-6">{formError}</div> : null}
          </form>

          {register.kind === "ready" && activeHolds.length === 0 ? (
            <p className="text-xs text-muted-foreground">No active preservation holds. Retention is limited only by retained work and the checks it cannot complete.</p>
          ) : null}
          <ul className="space-y-2" aria-label="Active preservation holds">
            {activeHolds.map((hold) => (
              <li key={hold.holdId} className="rounded-[2px] border border-border p-3 text-sm">
                <div className="flex flex-wrap items-start justify-between gap-2">
                  <div>
                    <div className="font-medium" title={`Hold id ${hold.holdId}`}>{hold.reason}</div>
                    <div className="text-xs text-muted-foreground">{describeHoldScope(hold)}</div>
                    <div className="text-xs text-muted-foreground">Placed by {hold.placedBy} · {formatTimestamp(hold.placedAtUtc)}</div>
                  </div>
                  {releasing?.holdId === hold.holdId ? null : (
                    <Button type="button" size="sm" variant="outline" onClick={() => { setActionError(null); setReleasing({ holdId: hold.holdId, reason: "" }); }}>
                      Release…
                    </Button>
                  )}
                </div>
                {releasing?.holdId === hold.holdId ? (
                  <div className="mt-2 flex flex-wrap items-end gap-2">
                    <label className="flex flex-1 flex-col gap-1 text-xs font-medium">
                      Release reason
                      <Input value={releasing.reason} onChange={(event) => setReleasing({ holdId: hold.holdId, reason: event.target.value })} />
                    </label>
                    <Button
                      type="button"
                      size="sm"
                      variant="destructive"
                      disabled={!releasing.reason.trim() || busy === `release:${hold.holdId}`}
                      disabledReason={!releasing.reason.trim() ? "Give a reason for releasing the hold." : "The hold is being released."}
                      onClick={() => void releaseHold()}
                    >
                      Release hold
                    </Button>
                    <Button type="button" size="sm" variant="outline" onClick={() => setReleasing(null)}>Keep hold</Button>
                  </div>
                ) : null}
              </li>
            ))}
          </ul>
          {releasedHolds.length > 0 ? (
            <div className="space-y-2">
              <Button type="button" size="sm" variant="outline" aria-expanded={showReleased} onClick={() => setShowReleased((value) => !value)}>
                {showReleased ? "Hide released holds" : `Show ${releasedHolds.length} released hold${releasedHolds.length === 1 ? "" : "s"}`}
              </Button>
              {showReleased ? (
                <ul className="space-y-2" aria-label="Released preservation holds">
                  {releasedHolds.map((hold) => (
                    <li key={hold.holdId} className="rounded-[2px] border border-border bg-secondary/20 p-3 text-xs text-muted-foreground">
                      <div className="font-medium text-foreground">{hold.reason}</div>
                      <div>{describeHoldScope(hold)}</div>
                      <div>Placed by {hold.placedBy} · {formatTimestamp(hold.placedAtUtc)}</div>
                      <div>Released by {hold.releasedBy ?? "unknown"} · {hold.releasedAtUtc ? formatTimestamp(hold.releasedAtUtc) : ""} · {hold.releaseReason ?? "no reason recorded"}</div>
                    </li>
                  ))}
                </ul>
              ) : null}
            </div>
          ) : null}
        </section>

        <DispositionReceiptsSection state={receipts} />

        <ArchiveIntegritySection />

        <StorageUsageSection />
      </CardContent>
    </section>
  );
}

type DispositionRow = MarketDataDispositionItem & { references: ReturnType<typeof describeBlockingReference>[] };

function DispositionPreviewSection({
  state,
  holds,
  whatIfInput,
  whatIfError,
  appliedWhatIf,
  onWhatIfInputChange,
  onApplyWhatIf,
  onUseHostPolicy
}: {
  state: Loadable<MarketDataDispositionPreview>;
  holds: readonly MarketDataPreservationHold[];
  whatIfInput: string;
  whatIfError: string | null;
  appliedWhatIf: number | undefined;
  onWhatIfInputChange: (value: string) => void;
  onApplyWhatIf: () => void;
  onUseHostPolicy: () => void;
}) {
  const preview = state.kind === "ready" ? state.value : null;
  const metrics = useMemo(() => (preview ? buildRetentionPreviewMetrics(preview) : []), [preview]);
  const decisionCounts = useMemo(() => (preview ? countDispositionDecisions(preview.items) : []), [preview]);
  const rows: DispositionRow[] = useMemo(
    () => (preview?.items ?? []).map((item) => ({ ...item, references: item.blockingReferences.map((reference) => describeBlockingReference(reference, holds)) })),
    [preview, holds]
  );

  const columns: TableWorkbenchColumn<DispositionRow>[] = [
    { id: "path", label: "File", render: (row) => <span className="font-mono text-xs">{row.relativePath}</span>, exportValue: (row) => row.relativePath },
    { id: "scope", label: "Covers", render: (row) => describePartitionScope(row), exportValue: (row) => describePartitionScope(row) },
    {
      id: "decision", label: "Decision", exportValue: (row) => row.decision, render: (row) => (
        <>
          <Badge variant={badgeVariant(dispositionDecisionTone(row.decision))}>{dispositionDecisionLabel(row.decision)}</Badge>
          <div className="mt-1 text-xs text-muted-foreground">{row.explanation}</div>
        </>
      )
    },
    {
      id: "references", label: "Kept for", exportValue: (row) => row.blockingReferences.join(" "), render: (row) => row.references.length === 0 ? null : (
        <ul className="space-y-1 text-xs">
          {row.references.map((reference) => (
            <li key={reference.id} title={reference.id}>
              {reference.href ? <Link className="underline" to={reference.href}>{reference.label}</Link> : reference.label}
            </li>
          ))}
        </ul>
      )
    },
    { id: "size", label: "Size", numeric: true, render: (row) => formatBytes(row.sizeBytes), exportValue: (row) => row.sizeBytes },
    { id: "lastWrite", label: "Last written", render: (row) => <span className="font-mono text-xs">{formatTimestamp(row.lastWriteUtc)}</span>, exportValue: (row) => row.lastWriteUtc }
  ];

  return (
    <section aria-labelledby="retention-preview-title" className="space-y-3">
      <div>
        <h3 id="retention-preview-title" className="text-sm font-semibold">Disposition preview</h3>
        <p className="text-xs text-muted-foreground">
          Read-only. The same checks the retention sweep runs before deleting anything. Try a what-if period to see what a
          different retention would do; it does not change the host's policy.
        </p>
      </div>
      <form
        className="flex flex-wrap items-end gap-2"
        aria-label="Disposition preview period"
        onSubmit={(event) => { event.preventDefault(); onApplyWhatIf(); }}
      >
        <label className="flex flex-col gap-1 text-xs font-medium">
          What-if period (days)
          <Input inputMode="numeric" value={whatIfInput} onChange={(event) => onWhatIfInputChange(event.target.value)} placeholder="Host policy" />
        </label>
        <Button type="submit" size="sm" variant="outline">Preview</Button>
        {appliedWhatIf !== undefined ? <Button type="button" size="sm" variant="outline" onClick={onUseHostPolicy}>Use host policy</Button> : null}
        {whatIfError ? <div role="alert" className="w-full text-xs text-danger">{whatIfError}</div> : null}
      </form>
      <ReadStateBanner state={state} what="The disposition preview" />
      {preview ? (
        <>
          <div className="grid gap-2 md:grid-cols-4" aria-label="Retention disposition summary">
            {metrics.map((metric) => (
              <div key={metric.id} className="rounded-[2px] border border-border bg-secondary/20 p-3">
                <div className="text-xs text-muted-foreground">{metric.label}</div>
                <div className={toneTextClassName(metric.tone)}>{metric.value}</div>
                <div className="mt-1 text-xs text-muted-foreground">{metric.detail}</div>
              </div>
            ))}
          </div>
          <div className="text-xs text-muted-foreground">
            {preview.policy.explanation} Files last written before {formatTimestamp(preview.cutoffUtc)} are candidates;
            {" "}{preview.candidateCount} found{preview.truncated ? `, first ${preview.items.length} shown` : ""}. Assessed {formatTimestamp(preview.generatedAtUtc)}.
          </div>
          {preview.holdRegisterProblem ? (
            <StatusBanner tone="danger" title="Hold register unreadable: every candidate is kept" detail={preview.holdRegisterProblem} />
          ) : null}
          {preview.coverage.some((source) => source.status !== "Complete") ? (
            <StatusBanner
              tone="warning"
              title="Some retained work could not be checked"
              detail={preview.coverage.filter((source) => source.status !== "Complete").map((source) => `${source.sourceName}: ${source.detail ?? "unavailable"}`).join(" · ")}
            />
          ) : null}
          {decisionCounts.length > 0 ? (
            <div className="flex flex-wrap gap-2" aria-label="Decisions in this preview">
              {decisionCounts.map((entry) => (
                <Badge key={entry.decision} variant={badgeVariant(entry.tone)}>{entry.label}: {entry.count}</Badge>
              ))}
            </div>
          ) : null}
          <TableWorkbench
            workbenchId="data-retention-disposition-preview"
            sourceKey={String(appliedWhatIf ?? "host")}
            sourceDescription={`Host disposition preview ${preview.truncated ? `(first ${preview.items.length} of ${preview.candidateCount} candidates)` : `(all ${preview.candidateCount} candidates)`}; basis ${preview.basisFingerprint}.`}
            completePopulation={!preview.truncated}
            exportContext={{ retentionDays: String(preview.policy.retentionDays), authority: preview.policy.authority, basisFingerprint: preview.basisFingerprint, generatedAtUtc: preview.generatedAtUtc }}
            rows={rows}
            getRowId={(row) => row.relativePath}
            getSearchText={(row) => `${row.relativePath} ${describePartitionScope(row)} ${dispositionDecisionLabel(row.decision)} ${row.blockingReferences.join(" ")}`}
            ariaLabel="Expired market-data files and their retention decisions"
            emptyText="No market-data files are past the retention period."
            columns={columns}
            maxVisibleRows={null}
          />
          {preview.limitations.length > 0 ? (
            <ul className="list-disc space-y-1 pl-5 text-xs text-muted-foreground" aria-label="Preview limitations">
              {preview.limitations.map((limitation) => <li key={limitation}>{limitation}</li>)}
            </ul>
          ) : null}
        </>
      ) : null}
    </section>
  );
}

function DispositionReceiptsSection({ state }: { state: Loadable<MarketDataDispositionReceiptLog> }) {
  const rows = useMemo(() => (state.kind === "ready" ? buildReceiptRows(state.value) : []), [state]);
  const [expanded, setExpanded] = useState<string | null>(null);

  return (
    <section aria-labelledby="retention-receipts-title" className="space-y-3">
      <div>
        <h3 id="retention-receipts-title" className="text-sm font-semibold">Disposal receipts</h3>
        <p className="text-xs text-muted-foreground">
          Each retention run records an intent receipt before deleting and an outcome receipt after. Receipts prove what was
          deleted and its content hash; they do not make deleted files recoverable.
        </p>
      </div>
      <ReadStateBanner state={state} what="The disposal receipt log" />
      {state.kind === "ready" ? (
        <>
          <div className="text-xs text-muted-foreground">
            {state.value.totalReceipts} receipt{state.value.totalReceipts === 1 ? "" : "s"} retained{state.value.receipts.length < state.value.totalReceipts ? `, latest ${state.value.receipts.length} shown` : ""}.
          </div>
          {state.value.interruptedReceiptIds.length > 0 ? (
            <StatusBanner
              tone="warning"
              title={`${state.value.interruptedReceiptIds.length} retention run${state.value.interruptedReceiptIds.length === 1 ? "" : "s"} did not record an outcome`}
              detail="An intent receipt without an outcome marks a run that stopped part-way. Its listed files may or may not have been deleted; compare against storage before relying on them."
            />
          ) : null}
          {rows.length === 0 ? <p className="text-xs text-muted-foreground">No retention run has deleted or attempted to delete market data on this host.</p> : null}
          <ul className="space-y-2" aria-label="Retained disposal receipts">
            {rows.map((row) => (
              <li key={`${row.receiptId}:${row.phase}`} className="rounded-[2px] border border-border p-3 text-xs">
                <div className="flex flex-wrap items-start justify-between gap-2">
                  <div className="space-y-1">
                    <div className="flex flex-wrap items-center gap-2 text-sm font-medium">
                      <Badge variant={row.interrupted ? "warning" : "default"}>{row.interrupted ? "Intent · no outcome" : row.phase}</Badge>
                      <span>{formatTimestamp(row.recordedAtUtc)}</span>
                    </div>
                    <div className="text-muted-foreground">
                      <span title={`Maintenance execution ${row.executionId} · receipt ${row.receiptId}`}>Retention run</span> · {row.policyLabel}
                    </div>
                    <div className="text-muted-foreground">
                      {row.phase === "Outcome"
                        ? `${row.deletedCount} of ${row.fileCount} files deleted (${formatBytes(row.deletedBytes)}) · ${row.preservedCount} preserved`
                        : `${row.fileCount} files planned · ${row.preservedCount} preserved`}
                    </div>
                    {row.note ? <div className="text-muted-foreground">{row.note}</div> : null}
                  </div>
                  {row.fileCount > 0 ? (
                    <Button
                      type="button"
                      size="sm"
                      variant="outline"
                      aria-expanded={expanded === `${row.receiptId}:${row.phase}`}
                      onClick={() => setExpanded((current) => current === `${row.receiptId}:${row.phase}` ? null : `${row.receiptId}:${row.phase}`)}
                    >
                      {expanded === `${row.receiptId}:${row.phase}` ? "Hide files" : "Show files"}
                    </Button>
                  ) : null}
                </div>
                {expanded === `${row.receiptId}:${row.phase}` ? (
                  <ul className="mt-2 space-y-1" aria-label={`Files in receipt ${row.receiptId} ${row.phase}`}>
                    {row.files.map((file) => (
                      <li key={file.relativePath} className="font-mono">
                        {file.relativePath} · {formatBytes(file.sizeBytes)} · {file.outcome}{file.contentSha256 ? ` · sha256 ${file.contentSha256}` : ""}{file.detail ? ` · ${file.detail}` : ""}
                      </li>
                    ))}
                  </ul>
                ) : null}
              </li>
            ))}
          </ul>
        </>
      ) : null}
    </section>
  );
}

function ReadStateBanner<T>({ state, what }: { state: Loadable<T>; what: string }) {
  switch (state.kind) {
    case "loading":
      return <p className="text-xs text-muted-foreground" role="status">Loading…</p>;
    case "unavailable":
      return <StatusBanner tone="warning" title={`${what} is not available on this host`} detail={state.message} />;
    case "failed":
      return <StatusBanner tone="danger" title={`${what} could not be read`} detail={state.message} />;
    default:
      return null;
  }
}

function toReadState<T>(result: { status: "fulfilled"; value: T } | { status: "rejected"; reason: unknown }): Loadable<T> {
  if (result.status === "fulfilled") {
    return { kind: "ready", value: result.value };
  }
  const reason = result.reason;
  if (reason instanceof ApiError && reason.status === 503) {
    return { kind: "unavailable", message: "Market-data lifecycle services are not registered on this host, so retention decisions, holds and receipts cannot be shown." };
  }
  if (reason instanceof ApiError && reason.status === 403) {
    return { kind: "failed", message: "Viewing retention decisions needs the View diagnostics or Manage storage permission." };
  }
  return { kind: "failed", message: reason instanceof Error ? reason.message : "The read could not be completed." };
}

function actionMessage(reason: unknown, action: "place" | "release"): string {
  if (reason instanceof ApiError) {
    if (reason.status === 403) {
      return `You cannot ${action} preservation holds: it needs the Manage storage permission and a signed-in operator.`;
    }
    if (reason.status === 404) {
      return "The host has no hold with that id. It may have been changed elsewhere; the register has been reloaded.";
    }
    if (reason.status === 503) {
      return "Market-data lifecycle services are not registered on this host.";
    }
  }
  return reason instanceof Error ? reason.message : "The hold change could not be completed.";
}

function toneTextClassName(tone: RetentionTone): string {
  switch (tone) {
    case "success":
      return "mt-1 text-xl font-semibold text-success";
    case "warning":
      return "mt-1 text-xl font-semibold text-[var(--severity-action-fg)]";
    case "danger":
      return "mt-1 text-xl font-semibold text-danger";
    default:
      return "mt-1 text-xl font-semibold";
  }
}

function badgeVariant(tone: RetentionTone): "default" | "success" | "warning" | "danger" {
  return tone === "default" ? "default" : tone;
}

function formatTimestamp(value: string): string {
  return formatDisplayTimestamp(new Date(value));
}
