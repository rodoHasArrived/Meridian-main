import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { formatEnumLabel } from "@/lib/display-labels";
import { formatNumber } from "@/lib/format";
import type { RiskCheckRow, RiskChecksView } from "@/screens/execution-journey.risk-checks";

const NOT_REPORTED = "not reported";
const figure = (value: number | null) => formatNumber(value, { maximumFractionDigits: 4, fallback: NOT_REPORTED });

/**
 * Which pre-trade rules an order was checked against, or which of them stopped it, and at what figures. A rule with
 * no figure shows "not reported": the rule decided without quantifying, which is not zero.
 */
export function RiskChecksEvidence({ checks, orderId }: { checks: RiskChecksView; orderId: string }) {
  return <section aria-label={`Pre-trade risk checks for ${orderId}`} className="mt-2 space-y-2">
    <h4 className="text-xs font-semibold">Pre-trade risk checks · {formatEnumLabel(checks.decision)}</h4>
    <p className="text-xs text-muted-foreground">{checks.summary}</p>
    {checks.rulesReported ? <DenseDataTable rows={checks.rules} getRowId={(rule) => String(rule.index)}
      maxVisibleRows={null} ariaLabel={checks.refused ? `Risk rules that stopped ${orderId}` : `Risk rules evaluated for ${orderId}`} emptyText="No rule was reported."
      columns={[
        { id: "rule", label: "Rule", render: (rule) => formatEnumLabel(rule.name) },
        { id: "outcome", label: "Outcome", render: (rule) => formatEnumLabel(rule.outcome) },
        { id: "observed", label: "Measured", numeric: true, align: "right", className: "tabular-nums", render: (rule) => rule.outcome === "NotApplicable" ? "n/a" : figure(rule.observed) },
        { id: "limit", label: "Limit", numeric: true, align: "right", className: "tabular-nums", render: (rule) => rule.outcome === "NotApplicable" ? "n/a" : figure(rule.limit) },
        { id: "measure", label: "What was measured", render: (rule) => rule.measure ?? (rule.outcome === "NotApplicable" ? "No limit configured, or the rule does not apply" : NOT_REPORTED) },
        ...(checks.refused ? [{ id: "reason", label: "Reason", render: (rule: RiskCheckRow) => rule.message ?? NOT_REPORTED }] : [])
      ]} /> : null}
  </section>;
}
