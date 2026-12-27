// Diagnostic bundle panel of the Settings diagnostics section: choose contents, generate a
// redacted bundle on the host, inspect what it contains, and download it now or later.
import { useCallback, useEffect, useRef, useState } from "react";
import { Download, FileArchive, LoaderCircle, RefreshCw } from "lucide-react";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Checkbox } from "@/components/ui/checkbox";
import { ApiError } from "@/lib/api-errors";
import { formatFixed } from "@/lib/format";
import { downloadDiagnosticBundle, generateDiagnosticBundle, listDiagnosticBundles } from "@/lib/api/diagnostic-bundle.api";
import {
  DIAGNOSTIC_BUNDLE_MAX_LOG_DAYS,
  DIAGNOSTIC_BUNDLE_MIN_LOG_DAYS,
  type DiagnosticBundleReceipt,
  type DiagnosticBundleRequest,
  type RetainedDiagnosticBundle
} from "@/types/diagnostic-bundle.types";

export const DEFAULT_DIAGNOSTIC_BUNDLE_REQUEST: DiagnosticBundleRequest = {
  includeLogs: true,
  includeConfiguration: true,
  includeMetrics: true,
  includeEnvironmentVariables: true,
  logDays: 3
};

/** Mirrors the host's range check so an out-of-range value is explained before a round trip. */
export function validateLogDays(raw: string): { value: number | null; error: string | null } {
  const trimmed = raw.trim();
  const value = Number(trimmed);
  if (!trimmed || !Number.isInteger(value) || value < DIAGNOSTIC_BUNDLE_MIN_LOG_DAYS || value > DIAGNOSTIC_BUNDLE_MAX_LOG_DAYS) {
    return { value: null, error: `Enter a whole number of days from ${DIAGNOSTIC_BUNDLE_MIN_LOG_DAYS} to ${DIAGNOSTIC_BUNDLE_MAX_LOG_DAYS}.` };
  }
  return { value, error: null };
}

/** Operator copy for a failed bundle request, by the status the host returned. */
export function describeBundleFailure(reason: unknown, action: "generate" | "list" | "download"): string {
  const verb = action === "generate" ? "generate a diagnostic bundle" : action === "list" ? "list retained bundles" : "download the bundle";
  if (reason instanceof ApiError) {
    if (reason.status === 401 || reason.status === 403) {
      return `This session cannot ${verb}: it needs the View Diagnostics permission.`;
    }
    if (reason.status === 404 && action === "download") {
      return "This bundle is no longer retained on the host. Generate a new bundle.";
    }
    if (reason.status === 503 || reason.status === 501) {
      return "The diagnostic bundle service is not available on this host.";
    }
    return reason.message;
  }
  return reason instanceof Error ? reason.message : `Could not ${verb}.`;
}

export function formatBundleSize(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes < 0) return "Unknown size";
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${formatFixed(bytes / 1024, 1)} KB`;
  return `${formatFixed(bytes / (1024 * 1024), 1)} MB`;
}

function formatGeneratedAt(value: string | null | undefined): string {
  if (!value) return "Time not reported";
  const parsed = new Date(value);
  return Number.isNaN(parsed.getTime()) ? value : `${parsed.toISOString().replace("T", " ").slice(0, 19)} UTC`;
}

function saveBlob(blob: Blob, fileName: string): void {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = fileName;
  document.body.append(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 0);
}

type RetainedState =
  | { kind: "loading" }
  | { kind: "ready"; bundles: RetainedDiagnosticBundle[] }
  | { kind: "error"; message: string };

const contentOptions: { key: keyof Omit<DiagnosticBundleRequest, "logDays">; label: string; hint: string }[] = [
  { key: "includeLogs", label: "Logs", hint: "Recent host log files, with secrets redacted line by line." },
  { key: "includeConfiguration", label: "Configuration", hint: "Effective settings; credentials appear only as present or absent." },
  { key: "includeMetrics", label: "Metrics", hint: "Pipeline counters and the latest tracked errors." },
  { key: "includeEnvironmentVariables", label: "Environment variables", hint: "Names kept; secret-bearing values redacted." }
];

export function DiagnosticBundlePanel() {
  const [request, setRequest] = useState<DiagnosticBundleRequest>(DEFAULT_DIAGNOSTIC_BUNDLE_REQUEST);
  const [logDaysText, setLogDaysText] = useState(String(DEFAULT_DIAGNOSTIC_BUNDLE_REQUEST.logDays));
  const [generating, setGenerating] = useState(false);
  const [generateError, setGenerateError] = useState<string | null>(null);
  const [receipt, setReceipt] = useState<DiagnosticBundleReceipt | null>(null);
  const [retained, setRetained] = useState<RetainedState>({ kind: "loading" });
  const [downloadingId, setDownloadingId] = useState<string | null>(null);
  const [downloadMessage, setDownloadMessage] = useState<{ tone: "status" | "alert"; text: string } | null>(null);
  const alive = useRef(true);
  useEffect(() => {
    alive.current = true;
    return () => {
      alive.current = false;
    };
  }, []);

  const logDays = validateLogDays(logDaysText);

  const refreshRetained = useCallback(async (signal?: AbortSignal) => {
    setRetained({ kind: "loading" });
    try {
      const listing = await listDiagnosticBundles({ signal });
      if (!signal?.aborted && alive.current) setRetained({ kind: "ready", bundles: listing.bundles ?? [] });
    } catch (reason) {
      if (!signal?.aborted && alive.current) setRetained({ kind: "error", message: describeBundleFailure(reason, "list") });
    }
  }, []);

  useEffect(() => {
    const controller = new AbortController();
    void refreshRetained(controller.signal);
    return () => controller.abort();
  }, [refreshRetained]);

  async function generate() {
    if (request.includeLogs && logDays.value === null) return;
    setGenerating(true);
    setGenerateError(null);
    setDownloadMessage(null);
    try {
      const result = await generateDiagnosticBundle({ ...request, logDays: logDays.value ?? request.logDays });
      if (!alive.current) return;
      setReceipt(result);
      void refreshRetained();
    } catch (reason) {
      if (alive.current) setGenerateError(describeBundleFailure(reason, "generate"));
    } finally {
      if (alive.current) setGenerating(false);
    }
  }

  async function download(bundleId: string, fileName: string) {
    setDownloadingId(bundleId);
    setDownloadMessage(null);
    try {
      const blob = await downloadDiagnosticBundle(bundleId);
      if (!alive.current) return;
      saveBlob(blob, fileName);
      setDownloadMessage({ tone: "status", text: `Download of ${fileName} started.` });
    } catch (reason) {
      if (alive.current) setDownloadMessage({ tone: "alert", text: describeBundleFailure(reason, "download") });
    } finally {
      if (alive.current) setDownloadingId(null);
    }
  }

  const nothingSelected = !contentOptions.some((option) => request[option.key]);

  return (
    <Card id="diagnostic-bundle" aria-label="Diagnostic bundle" className="panel-surface scroll-mt-6">
      <CardHeader>
        <div className="eyebrow-label">Support evidence</div>
        <CardTitle className="flex items-center gap-2 text-base">
          <FileArchive className="h-4 w-4 text-primary" />
          Diagnostic bundle
        </CardTitle>
        <CardDescription className="mt-2">
          The host packs system state into a zip you can download and attach to a support request. Secrets, tokens,
          account identifiers, and connection strings are always redacted by the host.
        </CardDescription>
      </CardHeader>
      <CardContent className="space-y-5">
        <fieldset className="space-y-3">
          <legend className="text-sm font-medium">Contents</legend>
          <div className="grid gap-3 sm:grid-cols-2">
            {contentOptions.map((option) => (
              <Checkbox
                key={option.key}
                label={option.label}
                hint={option.hint}
                checked={request[option.key]}
                onCheckedChange={(checked) => setRequest((current) => ({ ...current, [option.key]: checked }))}
              />
            ))}
          </div>
          <div className="flex flex-col gap-1">
            <label htmlFor="diagnostic-bundle-log-days" className="text-sm">
              Log days ({DIAGNOSTIC_BUNDLE_MIN_LOG_DAYS}–{DIAGNOSTIC_BUNDLE_MAX_LOG_DAYS})
            </label>
            <input
              id="diagnostic-bundle-log-days"
              inputMode="numeric"
              className="h-9 w-24 rounded-md border border-border bg-background px-2 text-sm"
              value={logDaysText}
              disabled={!request.includeLogs}
              aria-invalid={request.includeLogs && logDays.error ? true : undefined}
              aria-describedby={request.includeLogs && logDays.error ? "diagnostic-bundle-log-days-error" : undefined}
              onChange={(event) => setLogDaysText(event.target.value)}
            />
            {request.includeLogs && logDays.error ? (
              <p id="diagnostic-bundle-log-days-error" className="text-xs text-danger">{logDays.error}</p>
            ) : null}
          </div>
          <p className="text-xs text-muted-foreground">
            A runtime summary, system information, and storage layout are always included so the bundle can be read.
            {nothingSelected ? " With nothing above selected, only those are packed." : ""}
          </p>
        </fieldset>

        <div className="flex flex-wrap items-center gap-2">
          <Button
            type="button"
            size="sm"
            disabled={generating || (request.includeLogs && logDays.value === null)}
            onClick={() => void generate()}
          >
            {generating ? <LoaderCircle className="h-4 w-4 animate-spin" /> : <FileArchive className="h-4 w-4" />}
            {generating ? "Generating bundle…" : "Generate diagnostic bundle"}
          </Button>
        </div>
        {generateError ? <p role="alert" className="text-sm text-danger">{generateError}</p> : null}

        {receipt ? (
          <section aria-label="Generated bundle" className="space-y-3 rounded-md border border-border p-3">
            <div className="flex flex-wrap items-start justify-between gap-2">
              <div className="space-y-1 text-sm">
                <div className="font-medium">{receipt.fileName}</div>
                <div className="text-muted-foreground">
                  {formatGeneratedAt(receipt.generatedAtUtc)} · {formatBundleSize(receipt.sizeBytes)} · {receipt.filesIncluded.length} file(s)
                  {receipt.redactionApplied ? " · secrets redacted by host" : ""}
                </div>
              </div>
              <Button
                type="button"
                size="sm"
                variant="outline"
                disabled={downloadingId !== null}
                onClick={() => void download(receipt.bundleId, receipt.fileName)}
              >
                <Download className="h-4 w-4" />
                Download
              </Button>
            </div>
            <details>
              <summary className="cursor-pointer text-xs text-muted-foreground">Files in this bundle</summary>
              <ul className="mt-2 space-y-0.5 font-mono text-xs" aria-label="Files in this bundle">
                {receipt.filesIncluded.map((file) => <li key={file}>{file}</li>)}
              </ul>
            </details>
          </section>
        ) : null}

        {downloadMessage ? (
          <p role={downloadMessage.tone} className={downloadMessage.tone === "alert" ? "text-sm text-danger" : "text-sm text-success"}>
            {downloadMessage.text}
          </p>
        ) : null}

        <section aria-label="Bundles retained on the host" className="space-y-2">
          <div className="flex items-center justify-between gap-2">
            <h3 className="text-sm font-medium">Retained on the host</h3>
            <Button type="button" size="sm" variant="ghost" onClick={() => void refreshRetained()} aria-label="Refresh retained bundles">
              <RefreshCw className="h-4 w-4" />
            </Button>
          </div>
          {retained.kind === "loading" ? (
            <p role="status" className="text-sm text-muted-foreground">Loading retained bundles…</p>
          ) : retained.kind === "error" ? (
            <p role="alert" className="text-sm text-danger">{retained.message}</p>
          ) : retained.bundles.length === 0 ? (
            <p className="text-sm text-muted-foreground">No bundles are retained on this host yet.</p>
          ) : (
            <ul className="divide-y divide-border rounded-md border border-border">
              {retained.bundles.map((bundle) => (
                <li key={bundle.bundleId} className="flex flex-wrap items-center justify-between gap-2 p-2 text-sm">
                  <span>
                    <span className="font-mono text-xs">{bundle.fileName}</span>
                    <span className="ml-2 text-muted-foreground">
                      {formatGeneratedAt(bundle.generatedAtUtc)} · {formatBundleSize(bundle.sizeBytes)}
                    </span>
                  </span>
                  <Button
                    type="button"
                    size="sm"
                    variant="outline"
                    disabled={downloadingId !== null}
                    aria-label={`Download ${bundle.fileName}`}
                    onClick={() => void download(bundle.bundleId, bundle.fileName)}
                  >
                    {downloadingId === bundle.bundleId ? <LoaderCircle className="h-4 w-4 animate-spin" /> : <Download className="h-4 w-4" />}
                    Download
                  </Button>
                </li>
              ))}
            </ul>
          )}
        </section>
      </CardContent>
    </Card>
  );
}
