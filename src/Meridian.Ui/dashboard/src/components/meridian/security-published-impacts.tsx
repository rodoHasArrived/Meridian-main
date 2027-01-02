import { useEffect, useState } from "react";
import { Button } from "@/components/ui/button";
import { TimeText } from "@/components/ui/time-text";
import { getPublishedSecurityImpacts, type PublishedImpact } from "@/lib/api/security-research-lineage.api";
import { SecurityImpactPreview } from "./security-impact-preview";

/** Browse only the authorized, reviewed receipts discovered for this instrument. */
export function SecurityPublishedImpacts({ securityId }: { securityId: string }) {
  const [rows, setRows] = useState<PublishedImpact[] | null>(null);
  const [selection, setSelection] = useState<PublishedImpact | null>(null);
  const [request, setRequest] = useState<{ beforeReceiptId?: string } | null>(null);
  const [loading, setLoading] = useState(false);
  const [more, setMore] = useState(false);
  const [error, setError] = useState(false);
  function load(beforeReceiptId?: string) {
    setError(false);
    setLoading(true);
    setRequest({ beforeReceiptId });
  }
  useEffect(() => {
    if (!request) return;
    const controller = new AbortController();
    getPublishedSecurityImpacts(securityId, controller.signal, request.beforeReceiptId)
      .then(page => {
        if (controller.signal.aborted) return;
        setRows(previous => request.beforeReceiptId ? [...(previous ?? []), ...page] : page);
        setMore(page.length === 20);
      })
      .catch(() => { if (!controller.signal.aborted) setError(true); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [securityId, request]);

  return <section aria-label="Published correction evidence" className="space-y-2">
    <Button size="sm" variant="outline" type="button" aria-expanded={rows !== null}
      disabled={loading} onClick={() => {
        setError(false);
        if (rows) { setRows(null); setSelection(null); setRequest(null); setMore(false); }
        else load();
      }}>
      {rows ? "Close published corrections" : error ? "Retry published corrections" : "Inspect published corrections"}
    </Button>
    {loading && <p role="status">Reading reviewed correction history…</p>}
    {error && <p role="alert">Published correction evidence could not be loaded for this instrument.</p>}
    {rows && (rows.length ? <>
      <p className="text-sm">Recent published revisions with accessible reviewed receipts</p>
      <ul className="space-y-2">{rows.map(row => <li key={row.revisionId} className="space-y-1">
        <Button size="sm" type="button" variant="outline" aria-expanded={selection?.revisionId === row.revisionId}
          onClick={() => setSelection(current => current?.revisionId === row.revisionId ? null : row)}>
          {row.fieldPath ?? "Published correction"} · reviewed version {row.canonicalVersion}
        </Button>
        <p className="break-all text-xs text-muted-foreground">Revision {row.revisionId} · Published <TimeText value={row.publishedAt} /></p>
      </li>)}</ul>
    </> : <p className="text-sm">No accessible published impact receipt was returned for this instrument.</p>)}
    {more && rows?.length ? <Button type="button" size="sm" variant="outline" disabled={loading}
      onClick={() => load(rows[rows.length - 1].receiptId)}>Load earlier published corrections</Button> : null}
    {selection && <SecurityImpactPreview key={selection.receiptId} receiptId={selection.receiptId} expectedSecurityId={securityId}
      expectedRevisionId={selection.revisionId} expectedCanonicalVersion={selection.canonicalVersion} showReviewedUsage />}
  </section>;
}
