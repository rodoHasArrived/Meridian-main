import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { TimeText } from "@/components/ui/time-text";
import { isApiError } from "@/lib/api-errors";
import type { SecurityImpactPreviewReceipt } from "@/lib/api/security-impact-preview.api";
import { getSecurityResearchLineage, type ResearchTermMatch, type SecurityResearchLineage as LineageResult } from "@/lib/api/security-research-lineage.api";
import { getStrategyBuilderEvidence } from "@/lib/api/strategy-builder.api";
import type { StrategyBuilderEvidenceRecord } from "@/types";

function readError(error: unknown): string {
  return isApiError(error) && (error.status === 401 || error.status === 403)
    ? "Permission to read this research evidence is required."
    : "Research evidence could not be verified for this selection.";
}

export function SecurityResearchLineage({ receipt }: { receipt: SecurityImpactPreviewReceipt }) {
  const [request, setRequest] = useState<{ cursor: string | null } | null>(null);
  const [result, setResult] = useState<LineageResult | null>(null);
  const [error, setError] = useState("");
  const [loading, setLoading] = useState(false);
  function loadPage() {
    setError("");
    setLoading(true);
    setRequest({ cursor: result?.nextCursor ?? null });
  }
  useEffect(() => {
    if (!request) return;
    const controller = new AbortController();
    getSecurityResearchLineage(receipt, controller.signal, request.cursor)
      .then(page => {
        if (controller.signal.aborted) return;
        setResult(previous => !previous || !request.cursor ? page : {
          ...page, matches: [...previous.matches, ...page.matches],
          scannedRecords: previous.scannedRecords + page.scannedRecords, unknownRecords: previous.unknownRecords + page.unknownRecords
        });
      })
      .catch(reason => { if (!controller.signal.aborted) setError(readError(reason)); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [receipt, request]);
  return <section aria-label="Research use of changed terms" className="space-y-2 border-t border-border pt-3">
    <h4 className="font-semibold">Research use of changed terms</h4>
    <Button type="button" size="sm" variant="outline" disabled={loading} aria-expanded={Boolean(result)} onClick={() => {
      if (!result) { loadPage(); return; }
      setResult(null); setError(""); setRequest(null);
    }}>
      {result ? "Close research evidence" : error ? "Retry research lookup" : "Inspect retained research"}
    </Button>
    {loading && <p role="status">Reading retained Strategy Builder evidence…</p>}
    {error && <p role="alert">{error} Research impact remains unknown.</p>}
    {result && <>
      <p>{result.scannedRecords} retained {result.scannedRecords === 1 ? "record" : "records"} inspected in the current tenant and company. Records with unknown coverage: {result.unknownRecords}.</p>
      {result.truncated && <p>Scan limit reached. Additional retained records may contain matches.</p>}
      {!result.changedTerms.length && <p>This comparison covers no supported changed term.</p>}
      {result.changedTerms.map(term => <p key={term.termPath} className="break-words">
        <span className="font-mono">{term.termPath}</span> · Previous stored value {term.previousValue} · Proposed {term.proposedValue ?? "cleared"}
      </p>)}
      {!result.matches.length ? <p>No matching inputs were verified in this scan. Overall research impact remains unknown.</p> :
        <><p>{result.matches.length} retained backtest {result.matches.length === 1 ? "record contains" : "records contain"} matching engine inputs. The effect of the proposed change on trades and returns is unknown.</p>
          {result.matches.map(match => <MatchEvidence key={`${match.definitionId}:${match.evidenceId}`} match={match} />)}
        </>}
      {result.nextCursor && <Button type="button" size="sm" variant="outline" disabled={loading} onClick={loadPage}>
        {error ? "Retry loading more records" : "Load more records"}</Button>}
    </>}
  </section>;
}

function MatchEvidence({ match }: { match: ResearchTermMatch }) {
  const [request, setRequest] = useState(0);
  const [record, setRecord] = useState<StrategyBuilderEvidenceRecord | null>(null);
  const [error, setError] = useState("");
  useEffect(() => {
    if (!request) return;
    const controller = new AbortController();
    getStrategyBuilderEvidence(match.definitionId, match.evidenceId, { signal: controller.signal, allowDevelopmentFallback: false })
      .then(value => {
        if (controller.signal.aborted) return;
        if (value?.evidenceId !== match.evidenceId || value.definitionId !== match.definitionId ||
          value.definitionRevision !== match.definitionRevision || value.kind !== "Backtest" || !value.assumptions)
          throw new Error("Mismatched retained record.");
        setRecord(value);
      }).catch(reason => { if (!controller.signal.aborted) setError(readError(reason)); });
    return () => controller.abort();
  }, [match, request]);
  return <article aria-label={`Research evidence ${match.evidenceId}`} className="space-y-2 rounded border border-border p-3">
    <p className="break-all"><strong>{match.definitionId}</strong> · Definition revision {match.definitionRevision}</p>
    <p className="break-all">Evidence {match.evidenceId} · Recorded <TimeText value={match.recordedAt} /></p>
    <ul className="list-inside list-disc">{match.inputs.map((input, index) => <li key={index} className="break-words">
      {input.alias} ({input.symbol}) · {input.termPath} → {input.referenceField} · Stored {input.sourceValue} · Engine input {String(input.engineValue)}
    </li>)}</ul>
    <Button type="button" size="sm" variant="outline" aria-expanded={Boolean(record)} disabled={request > 0 && !error && !record}
      onClick={() => {
        setError("");
        if (record) { setRecord(null); setRequest(0); }
        else setRequest(n => n + 1);
      }}>
      {record ? "Close retained research evidence" : error ? "Retry opening evidence" : "Open retained research evidence"}</Button>
    {request > 0 && !record && !error && <p role="status">Opening saved backtest evidence…</p>}
    {error && <p role="alert">{error}</p>}
    {record && <section aria-label="Retained backtest record" className="space-y-1 border-t border-border pt-2">
      <h5 className="font-semibold">{record.definition?.name ?? record.definitionId}</h5>
      <p>Research window {record.assumptions.from} – {record.assumptions.to}</p>
      <p className="break-all">Outcome fingerprint {record.backtest?.outcomeFingerprint ?? "Unavailable"}</p>
      {record.note && <p>{record.note}</p>}
    </section>}
  </article>;
}
