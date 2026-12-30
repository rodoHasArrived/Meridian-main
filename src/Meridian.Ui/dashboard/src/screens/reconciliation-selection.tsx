import { useState } from "react";
import { Button } from "@/components/ui/button";
import { caseCommandRestriction } from "./reconciliation-break-lifecycle";
import type { ReconciliationBulkTriage } from "./reconciliation-bulk-triage-bar";

export function BreakSelectionReview({ triage }: { triage: ReconciliationBulkTriage }) {
  const [expanded, setExpanded] = useState(false);
  const hidden = triage.selection.filter(entry => entry.hidden).length;
  const preview = triage.previewIsCurrent ? triage.preview : null;
  const blocked = new Map(preview?.blocked.map(entry => [entry.breakId, entry.error]));
  const busy = triage.busy !== null;
  return (
    <div className="space-y-2 text-xs">
      <div className="flex flex-wrap items-center gap-2">
        <p role="status" className={hidden ? "text-warning" : "text-muted-foreground"}>
          {triage.selection.length - hidden} visible · {hidden} hidden
          {hidden ? ". Bulk actions include hidden selections." : null}
        </p>
        {!preview && (
          <Button type="button" size="sm" variant="outline" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>
            {expanded ? "Close review" : "Review selected"}
          </Button>
        )}
        {hidden > 0 && (
          <Button type="button" size="sm" variant="ghost" disabled={busy} onClick={triage.removeHidden}>Remove all hidden</Button>
        )}
      </div>
      {expanded || preview ? (
        <ul aria-label="Selected breaks" className="max-h-64 divide-y divide-border overflow-auto rounded-md border border-border">
          {triage.selection.map(({ id, item, hidden }) => {
            const assign = item && caseCommandRestriction(item, "Assign");
            const resolve = item && caseCommandRestriction(item, "Resolve");
            return (
              <li key={id} className="flex items-center justify-between gap-2 p-2">
                <div className="min-w-0 break-words">
                  <strong>{hidden ? "Hidden" : "Visible"} · {item?.strategyName ?? "Unavailable break"}</strong>
                  <p className="break-all"><code>{id}</code>{item ? ` · ${item.runId} · ${item.status}` : null}</p>
                  {!item ? <p>Excluded · No longer in this queue</p> : preview ? (
                    <p>{blocked.has(id) ? `Excluded · ${blocked.get(id)}` : `Eligible · Version ${item.version ?? "unavailable"}`}</p>
                  ) : (
                    <>
                      <p>Assign or route · {assign ? `Excluded · ${assign}` : "Available for check"}</p>
                      <p>Resolve · {resolve ? `Excluded · ${resolve}` : "Available for check"}</p>
                    </>
                  )}
                </div>
                <Button type="button" size="sm" variant="ghost" disabled={busy}
                  aria-label={`Remove ${id} from selection`} onClick={() => triage.toggle(id)}>Remove</Button>
              </li>
            );
          })}
        </ul>
      ) : null}
    </div>
  );
}
