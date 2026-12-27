import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { Badge } from "@/components/ui/badge";
import { Callout } from "@/components/ui/callout";
import { GuardrailPanelBody, guardrailRuleLabel, guardrailSeverityLabel } from "@/components/ui/guardrail-utilization";
import { Progress } from "@/components/ui/progress";
import { TimeText } from "@/components/ui/time-text";
import { usePolledRead } from "@/hooks/use-polled-read";
import { getRiskHeadroom } from "@/lib/api/live-limits.api";
import { formatAmountWithCode, formatDecimal, formatNumber, formatPercent, pluralizeCount } from "@/lib/format";
import type { RiskGuardrail } from "@/types";
import type { RiskHeadroomBoard as Board, RiskHeadroomLimit, RiskHeadroomUnit } from "@/types/risk-headroom";

const POLL_INTERVAL_MS = 15_000;
/** Same point at which the exposure and concentration rules start to warn. */
const CLOSE_PERCENT = 80;

function amount(value: number, unit: RiskHeadroomUnit, currency: string | null): string {
  switch (unit) {
    case "money": return formatAmountWithCode(value, currency);
    case "percent": return formatPercent(value);
    case "orders-per-minute": return `${formatNumber(value)} a minute`;
    default: return formatNumber(value, { maximumFractionDigits: 6 });
  }
}

/** The room left, in the limit's own unit and, for a percentage limit, as money too. */
export function describeRoom(limit: RiskHeadroomLimit, currency: string | null): string {
  if (limit.remainingValue === null) return "Not measured";
  const over = limit.remainingValue < 0;
  const size = Math.abs(limit.remainingValue);
  // Points, not percent: 4% of room could be read as 4% of the limit.
  const own = limit.unit === "percent" ? `${formatNumber(size)} ${size === 1 ? "point" : "points"}` : amount(size, limit.unit, currency);
  const text = over ? `Over by ${own}` : own;
  return limit.remainingMoney === null ? text : `${text} (${formatAmountWithCode(Math.abs(limit.remainingMoney), currency)})`;
}

function reading(limit: RiskHeadroomLimit) {
  if (limit.isAtLimit) return { label: "At limit", bar: "bg-danger", badge: "danger" as const };
  if ((limit.utilizationPercent ?? 0) >= CLOSE_PERCENT) return { label: "Close", bar: "bg-warning", badge: "warning" as const };
  return { label: "Inside", bar: "bg-success", badge: "success" as const };
}

const outcome = (limit: RiskHeadroomLimit) =>
  limit.severity ? guardrailSeverityLabel[limit.severity as RiskGuardrail["severity"]] ?? limit.severity : "";

function rowId(limit: RiskHeadroomLimit) {
  return `${limit.ruleName}:${limit.subject ?? limit.measure}`;
}

/** The board itself, for a reading already in hand. */
export function RiskHeadroomTable({ board }: { board: Board }) {
  const tracked = board.limits.filter(limit => limit.status === "measured" || limit.status === "unavailable");
  const perOrder = board.limits.filter(limit => limit.status === "per-order");
  const unset = board.limits.filter(limit => limit.status === "not-configured");
  return (
    <div className="grid gap-3">
      {board.notices.length > 0 ? (
        <Callout tone="warning" title="Rules holding orders back now">
          <ul className="list-disc space-y-1 pl-5">
            {board.notices.map(notice => <li key={notice.ruleName}><span className="font-medium">{guardrailRuleLabel[notice.ruleName] ?? notice.ruleName}:</span> {notice.summary}</li>)}
          </ul>
        </Callout>
      ) : null}
      <DenseDataTable<RiskHeadroomLimit>
        ariaLabel="Room left before each risk limit, nearest first" rows={tracked} getRowId={rowId} emptyText="No running limit is set."
        columns={[
          { id: "limit", label: "Limit", rowHeader: true, render: limit => (
            <>
              {limit.subject ? `${limit.subject}: ` : ""}{limit.measure}
              <span className="block text-xs font-normal text-muted-foreground">{[limit.note, outcome(limit)].filter(Boolean).join(" · ")}</span>
            </>
          ) },
          { id: "used", label: "Used", numeric: true, render: limit => (
            <>
              {limit.usedValue === null ? "Not measured" : amount(limit.usedValue, limit.unit, board.currency)}
              <span className="block text-xs text-muted-foreground">of {limit.limitValue === null ? "no set limit" : amount(limit.limitValue, limit.unit, board.currency)}</span>
            </>
          ) },
          { id: "room", label: "Room left", numeric: true, render: limit => describeRoom(limit, board.currency) },
          { id: "share", label: "Share of limit used", render: limit => {
            if (limit.utilizationPercent === null) return <Badge variant="warning">Not measured</Badge>;
            const { label, bar, badge } = reading(limit);
            const share = `${formatDecimal(limit.utilizationPercent, 0)}%`;
            return (
              <span className="grid min-w-32 gap-1">
                <span className="flex items-center justify-between gap-2 text-xs">{share}<Badge variant={badge}>{label}</Badge></span>
                <Progress value={Math.min(100, limit.utilizationPercent)} indicatorClassName={bar}
                  aria-label={`${limit.subject ? `${limit.subject} ` : ""}${limit.measure}`} aria-valuetext={`${share} used, ${label}`} />
              </span>
            );
          } }
        ]} />
      {board.omittedSymbolRows > 0 ? <p className="text-xs text-muted-foreground">{pluralizeCount(board.omittedSymbolRows, "more symbol reading")}, further from the limit, not listed.</p> : null}
      {board.symbolsHidden ? <p className="text-xs text-muted-foreground">Your access covers part of the book, so only the tightest reading is shown and symbols are not named.</p> : null}
      {perOrder.length > 0 ? (
        <section aria-label="Limits checked on each order">
          <h4 className="text-sm font-semibold">Checked on each order</h4>
          <ul className="mt-1 list-disc space-y-1 pl-5 text-sm">
            {perOrder.map(limit => <li key={rowId(limit)}>{limit.measure} {amount(limit.limitValue ?? 0, limit.unit, board.currency)}</li>)}
          </ul>
        </section>
      ) : null}
      {unset.length > 0 ? <p className="text-sm">No limit is set for: {unset.map(limit => limit.measure.replace(/, (refused|needs approval) above$/, " ($1)").toLowerCase()).join("; ")}.</p> : null}
      <p className="text-xs text-muted-foreground">
        Measured at <TimeText value={board.asOf} />. Exposure and share figures include orders still working. Position size does not, so a working order can leave less room there.
        {board.currency === null ? " The book does not state its currency." : ""}
      </p>
    </div>
  );
}

/** Live headroom board. While it loads or when it cannot be read, the summary the page already has is shown instead. */
export function RiskHeadroomBoard({ guardrails, activeGuardrails }: { guardrails: RiskGuardrail[] | null | undefined; activeGuardrails: string[] }) {
  const { data, error } = usePolledRead(getRiskHeadroom, POLL_INTERVAL_MS);
  // A failed read hides the last board: old room left is worse than none.
  if (data && !error) return <RiskHeadroomTable board={data} />;
  return (
    <>
      <GuardrailPanelBody guardrails={guardrails} activeGuardrails={activeGuardrails} />
      {error ? <p role="status" className="mt-2 text-xs text-muted-foreground">Room left before each limit could not be read. The summary above is from the last page load.</p> : null}
    </>
  );
}
