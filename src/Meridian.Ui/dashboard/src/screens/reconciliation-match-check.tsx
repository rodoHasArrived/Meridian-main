import { useState } from "react";
import { Button } from "@/components/ui/button";
import { checkReconciliationMatch } from "@/lib/api/reconciliation-adjustment.api";
import { describeApiError } from "@/lib/api-errors";
import { formatUtcTimestamp } from "@/lib/format";
import type { ReconciliationBreakQueueItem } from "@/types";
import { isOpenCase } from "./reconciliation-handoff-export";

const LINK_PREFIX = "match-check://";
const CHECKABLE_SOURCES = ["statement", "broker-statement-cash"];

/** Earlier results are read back from the case's own evidence, newest first. */
export function keptMatchChecks(item: ReconciliationBreakQueueItem) {
  return (item.evidenceLinks ?? []).flatMap(link => {
    if (!link.startsWith(LINK_PREFIX) || !link.includes("?")) return [];
    const query = new URLSearchParams(link.slice(link.indexOf("?") + 1));
    const at = /^(\d{4})(\d{2})(\d{2})T(\d{2})(\d{2})(\d{2})Z$/.exec(query.get("at") ?? "");
    const matched = query.get("matched");
    const unmatched = query.get("unmatched");
    if (!at || !matched || !unmatched) return [];
    return [{ link, at: `${at[1]}-${at[2]}-${at[3]}T${at[4]}:${at[5]}:${at[6]}Z`, matched, unmatched, same: query.get("same") === "yes" }];
  }).sort((left, right) => right.at.localeCompare(left.at));
}

/** After the linked journal is posted, compares the statement with the books again. It never closes the case. */
export function ReconciliationMatchCheck({ item, disabled, onUpdated }: {
  item: ReconciliationBreakQueueItem;
  disabled: boolean;
  onUpdated: (item: ReconciliationBreakQueueItem) => void;
}) {
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState<string | null>(null);
  const checks = keptMatchChecks(item);
  const posted = item.adjustmentReview?.status === "Posted" || item.adjustmentReview?.status === "CloseLocked";
  const offered = posted && isOpenCase(item) && item.version != null && !!item.sourceImportId
    && CHECKABLE_SOURCES.includes(item.sourceType ?? "");
  if (!offered && !checks.length) return null;

  async function check() {
    if (item.version == null) return;
    setBusy(true);
    setError(null);
    try {
      const result = await checkReconciliationMatch(item.breakId, item.version);
      if (result.break.breakId !== item.breakId) throw new Error("The result belongs to another case. Reload the case.");
      onUpdated(result.break);
    } catch (err) {
      setError(describeApiError(err, "The result is not confirmed. Reload the case before checking again.").summary);
    } finally {
      setBusy(false);
    }
  }

  return <section aria-label="Match check" className="space-y-2 text-sm">
    {offered ? <>
      <p>The linked journal is posted. Compare the statement with the current books again. The result is kept on this case, and the case stays open.</p>
      <Button size="sm" variant="outline" disabled={disabled || busy} onClick={() => void check()}>{busy ? "Checking…" : "Check the match again"}</Button>
    </> : null}
    {error ? <p role="alert">{error}</p> : null}
    {checks.length ? <ul aria-label="Kept match checks" className="space-y-1">
      {checks.map(result => <li key={result.link}>
        {formatUtcTimestamp(new Date(result.at), { precision: "second" })} · Whole statement: {result.matched} matched, {result.unmatched} not matched · {result.same
          ? "Same as the original comparison" : "Different from the original comparison"}
      </li>)}
    </ul> : null}
  </section>;
}
