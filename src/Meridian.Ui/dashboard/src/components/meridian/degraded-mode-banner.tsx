import { useId, useState } from "react";
import { buildDegradedModeNotices } from "@/lib/degraded-mode";
import type { DegradedModeStatus } from "@/types";

export interface DegradedModeBannerProps {
  degradedMode: DegradedModeStatus | null | undefined;
}

/**
 * Persistent red strip for degraded host postures: simulated market data and/or money-path stores
 * running without persistence. The postures are always written out on one line; only their
 * explanations open on demand. Driven by the backend /api/status payload, never by client-side
 * fixture state, so it reflects what the host is actually doing.
 */
export function DegradedModeBanner({ degradedMode }: DegradedModeBannerProps) {
  const [open, setOpen] = useState(false);
  const detailsId = useId();
  const notices = buildDegradedModeNotices(degradedMode);

  if (notices.length === 0) {
    return null;
  }

  return (
    <section aria-label="Degraded mode warnings" className="border-b border-l-[3px] border-b-border border-l-danger bg-danger/10 px-4 py-1 text-sm">
      <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
        {notices.map(notice => (
          <strong key={notice.key} role="alert" data-testid={`degraded-mode-${notice.key}`} className="font-semibold text-[var(--red-dim)]">
            {notice.title}
          </strong>
        ))}
        <button
          type="button"
          aria-expanded={open}
          aria-controls={detailsId}
          onClick={() => setOpen(current => !current)}
          className="ml-auto min-h-6 rounded-[2px] px-2 text-xs font-medium text-foreground underline underline-offset-2 focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-[var(--interaction-focus)]"
        >
          {open ? "Hide what this means" : "What this means"}
        </button>
      </div>
      <dl id={detailsId} hidden={!open} className="space-y-1 pb-1 pt-1 text-xs leading-5">
        {notices.map(notice => (
          <div key={notice.key}>
            <dt className="font-semibold text-foreground">{notice.title}</dt>
            <dd className="text-muted-foreground">{notice.detail}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
}
