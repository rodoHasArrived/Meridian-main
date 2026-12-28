import { Link } from "react-router-dom";
import { FinancialValue, FinancialValueConditionGroup } from "@/components/meridian/financial-value";
import { AsOfText } from "@/components/ui/as-of-text";
import { Button } from "@/components/ui/button";
import { amountPassportRoute } from "@/lib/amount-passport-api";
import type { InvestigationFigure, InvestigationFigureFreshness } from "@/types/investigations";

const STATUS_LABELS: Record<string, string> = {
  Unchanged: "Unchanged",
  Changed: "Changed",
  NoLongerAvailable: "No longer available",
  NotCheckable: "Not checkable",
  Unavailable: "Could not check"
};

/**
 * The figures kept with an investigation: what each one was, and what its source states now. A figure
 * the host could not compare says so and never reads as unchanged.
 */
export function InvestigationFigures({ figures, checks, busy, onOpen, onRemove }: {
  figures: InvestigationFigure[];
  /** Null until the host has answered. */
  checks: InvestigationFigureFreshness[] | null;
  busy: boolean;
  onOpen: () => void;
  onRemove: (figureId: string) => void;
}) {
  if (!figures.length) return null;
  return (
    <FinancialValueConditionGroup description="these are the amounts the source stated. Open a figure for its evidence.">
      <ul className="grid gap-1" aria-label="Figures in this investigation">
        {figures.map((figure) => {
          const check = checks?.find((item) => item.figureId === figure.figureId);
          const status = !checks ? "Checking…" : check ? STATUS_LABELS[check.status] ?? check.status : "Could not check";
          const changed = check?.status === "Changed" && check.currentValue !== null;
          const emphasis = check?.status === "Changed" || check?.status === "NoLongerAvailable";
          return (
            <li key={figure.figureId} data-figure-status={check?.status}
              className="flex items-start justify-between gap-2 rounded-md border border-border/60 px-3 py-2 text-sm">
              <div className="min-w-0 flex-1 space-y-0.5">
                <Link to={amountPassportRoute(figure.source)} onClick={onOpen}
                  className="block truncate font-medium underline-offset-4 hover:underline focus-visible:outline-hidden focus-visible:ring-2 focus-visible:ring-primary/40">
                  {figure.label}
                </Link>
                <p className="flex flex-wrap items-baseline gap-x-2">
                  <span>Was</span><FinancialValue value={figure.exactValue} currency={figure.currency} />
                  {changed ? <><span>now</span><FinancialValue value={check.currentValue} currency={check.currency} /></> : null}
                </p>
                <p className="text-xs">
                  <span className={emphasis ? "font-semibold text-foreground" : "text-muted-foreground"}>{status}</span>
                  {check && !changed ? <span className="text-muted-foreground"> · {check.detail}</span> : null}
                </p>
                <p className="text-xs text-muted-foreground">
                  <AsOfText value={figure.source.asOf} /> · {figure.source.scope.basis}
                </p>
              </div>
              <Button type="button" size="sm" variant="ghost" disabled={busy}
                aria-label={`Remove figure ${figure.label} from this investigation`} onClick={() => onRemove(figure.figureId)}>
                Remove
              </Button>
            </li>
          );
        })}
      </ul>
    </FinancialValueConditionGroup>
  );
}
