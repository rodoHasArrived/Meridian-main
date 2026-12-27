/**
 * Retrieve one archived market-data partition back to its original location.
 *
 * Step one asks the host for a read-only preview (it re-hashes the archive and names the
 * destination). Step two, with a reason, retrieves exactly the archive the operator reviewed. The
 * host refuses a stale preview, never overwrites an existing file and never removes the archive.
 */

import { useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { StatusBanner } from "@/components/ui/status-banner";
import { ApiError } from "@/lib/api-errors";
import { getMarketDataArchiveRetrievalPreview, retrieveMarketDataArchive } from "@/lib/api/market-data-lifecycle.api";
import {
  archiveRetrievalReadinessLabel,
  buildArchiveRetrievalRequest,
  describeArchiveRetrievalResult,
  type ArchiveRetrievalMessage
} from "@/screens/data-operations-archive-retrieval.view-model";
import type { MarketDataArchiveRetrievalPreview, MarketDataArchiveRetrievalResult } from "@/types/market-data-lifecycle.types";

export interface ArchiveRetrievalControlProps {
  logicalPath: string;
}

/** The outcome stays visible after a retrieval; "Check again" on the section re-reads the archives. */
export function ArchiveRetrievalControl({ logicalPath }: ArchiveRetrievalControlProps) {
  const [preview, setPreview] = useState<MarketDataArchiveRetrievalPreview | null>(null);
  const [reason, setReason] = useState("");
  const [busy, setBusy] = useState(false);
  const [message, setMessage] = useState<ArchiveRetrievalMessage | null>(null);

  const loadPreview = async () => {
    setBusy(true);
    setMessage(null);
    try {
      setPreview(await getMarketDataArchiveRetrievalPreview(logicalPath));
    } catch (reason) {
      setMessage(failureMessage(reason, "The retrieval preview could not be prepared."));
    } finally {
      setBusy(false);
    }
  };

  const retrieve = async () => {
    if (!preview) return;
    const request = buildArchiveRetrievalRequest(preview, reason);
    if (!request) return;
    setBusy(true);
    try {
      const result = await retrieveMarketDataArchive(request);
      setMessage(describeArchiveRetrievalResult(result));
      setPreview(null);
      setReason("");
    } catch (failure) {
      const result = resultFromError(failure);
      if (result) {
        setMessage(describeArchiveRetrievalResult(result));
        setPreview(result.assessment);
      } else {
        setMessage(failureMessage(failure, "The retrieval could not be completed."));
      }
    } finally {
      setBusy(false);
    }
  };

  const request = preview ? buildArchiveRetrievalRequest(preview, reason) : null;

  return (
    <div className="mt-2 space-y-2">
      {preview === null ? (
        <Button type="button" size="sm" variant="outline" disabled={busy} onClick={() => void loadPreview()}>
          {busy ? "Preparing preview…" : "Preview retrieval"}
        </Button>
      ) : (
        <div className="space-y-2 rounded-[2px] border border-border p-2" aria-label={`Retrieval preview for ${logicalPath}`}>
          <div className="flex flex-wrap items-center gap-2">
            <Badge variant={preview.canRetrieve ? "success" : "warning"}>{archiveRetrievalReadinessLabel(preview.readiness)}</Badge>
            <span className="text-muted-foreground">{preview.explanation}</span>
          </div>
          {preview.destinationRelativePath ? (
            <div className="text-muted-foreground">
              From <span className="font-mono">{preview.archiveRelativePath}</span> to{" "}
              <span className="font-mono">{preview.destinationRelativePath}</span>
            </div>
          ) : null}
          <ul className="list-disc space-y-0.5 pl-4 text-muted-foreground" aria-label="Retrieval limitations">
            {preview.limitations.map((line) => <li key={line}>{line}</li>)}
          </ul>
          {preview.canRetrieve ? (
            <div className="flex flex-wrap items-center gap-2">
              <label className="sr-only" htmlFor={`retrieval-reason-${logicalPath}`}>Reason for retrieval</label>
              <Input
                id={`retrieval-reason-${logicalPath}`}
                value={reason}
                placeholder="Reason (required)"
                onChange={(event) => setReason(event.target.value)}
              />
              <Button type="button" size="sm" disabled={busy || request === null} onClick={() => void retrieve()}>
                {busy ? "Retrieving…" : "Retrieve verified copy"}
              </Button>
            </div>
          ) : null}
          <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={() => { setPreview(null); setReason(""); }}>
            Close preview
          </Button>
        </div>
      )}
      {message ? <StatusBanner tone={message.tone} title={message.title} detail={message.detail} /> : null}
    </div>
  );
}

function resultFromError(reason: unknown): MarketDataArchiveRetrievalResult | null {
  if (!(reason instanceof ApiError) || !reason.responseBody || (reason.status !== 409 && reason.status !== 500)) {
    return null;
  }
  try {
    const parsed = JSON.parse(reason.responseBody) as Partial<MarketDataArchiveRetrievalResult>;
    return typeof parsed.status === "string" && parsed.assessment ? (parsed as MarketDataArchiveRetrievalResult) : null;
  } catch {
    return null;
  }
}

function failureMessage(reason: unknown, fallback: string): ArchiveRetrievalMessage {
  if (reason instanceof ApiError && reason.status === 403) {
    return { tone: "warning", title: "Not permitted", detail: "Previewing needs View diagnostics or Manage storage; retrieving needs Manage storage." };
  }
  if (reason instanceof ApiError && reason.status === 409) {
    return { tone: "danger", title: "A lifecycle receipt log cannot be read", detail: "No archive can be shown as verified, so nothing was retrieved." };
  }
  return { tone: "danger", title: fallback, detail: reason instanceof Error ? reason.message : fallback };
}
