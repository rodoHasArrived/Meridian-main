import { useEffect, useRef, useState } from "react";
import { Button } from "@/components/ui/button";
import { describeApiError } from "@/lib/api-errors";
import { findPassingOrderSize, type OrderSizeSuggestion, type ServerOrderPreview } from "@/lib/api/execution-workflows.api";
import type { OrderSubmitRequest } from "@/types";

type Read = { preview: ServerOrderPreview; suggestion?: OrderSizeSuggestion; error?: string };

/**
 * Asks the server for a smaller size when the checks blocked this one. Using it only edits the draft:
 * the ticket then needs a new preview and a new acknowledgement like any other edit. An answer belongs
 * to the preview it was asked about and disappears with it.
 */
export function SizeSuggestionPanel({ preview, buildRequest, onUse }: {
  preview: ServerOrderPreview | null;
  buildRequest: () => OrderSubmitRequest;
  onUse: (quantity: string) => void;
}) {
  const [read, setRead] = useState<Read | null>(null);
  const pending = useRef<AbortController | null>(null);
  useEffect(() => () => pending.current?.abort(), [preview]);
  if (!preview || preview.canSubmit) return null;
  const current = read?.preview === preview ? read : null;
  const loading = current !== null && !current.suggestion && !current.error;
  const suggestion = current?.suggestion;

  async function find(target: ServerOrderPreview) {
    pending.current?.abort();
    const controller = new AbortController();
    pending.current = controller;
    setRead({ preview: target });
    try {
      const found = await findPassingOrderSize(buildRequest(), controller.signal);
      if (!controller.signal.aborted) setRead({ preview: target, suggestion: found });
    } catch (reason) {
      if (!controller.signal.aborted) setRead({ preview: target, error: describeApiError(reason, "A size could not be checked.").summary });
    }
  }

  return <section className="rounded-lg border border-border p-3 text-xs" aria-label="Size that passes">
    <div className="flex flex-wrap items-center justify-between gap-2">
      <h4 className="font-semibold">A size that passes</h4>
      <Button type="button" size="sm" variant="outline" onClick={() => void find(preview)} disabled={loading}
        busy={loading} busyLabel="Checking sizes…">{suggestion || current?.error ? "Check sizes again" : "Find a size that passes"}</Button>
    </div>
    <p role="status" className="mt-2">
      {loading ? "Checking smaller sizes against every rule. Nothing is sent or reserved."
        : current?.error ?? (suggestion
          ? suggestion.quantity ? <><strong className="tabular-nums">{suggestion.quantity}</strong> of {suggestion.requestedQuantity}. {suggestion.detail}</> : suggestion.detail
          : "This order is blocked at the size you entered. A smaller one may pass.")}
    </p>
    {suggestion?.quantity ? <div className="mt-2 flex flex-wrap items-center gap-2">
      <Button type="button" size="sm" onClick={() => onUse(suggestion.quantity!)}>Use this size</Button>
      <span className="text-muted-foreground">Changes the quantity only. The checks run again before you can submit.</span>
    </div> : null}
  </section>;
}
