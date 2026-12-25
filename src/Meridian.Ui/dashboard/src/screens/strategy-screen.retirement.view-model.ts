import { isApiError } from "@/lib/api-errors";
import { formatCount, formatCurrency, formatNumber, formatRatioAsPercent, formatTimestamp, VALUE_STATE_LABELS } from "@/lib/format";
import type { StrategyRetirementReasonCode, StrategyRunPostMortem } from "@/types/strategy-governance-evidence";

/** The server's retirement taxonomy (StrategyRetirementReasons.All), in its order. */
export const RETIREMENT_REASONS: Record<StrategyRetirementReasonCode, { label: string; hint: string }> = {
  Decay: { label: "Edge decayed", hint: "Realized behaviour drifted away from the research." },
  Data: { label: "Data problem", hint: "The data the strategy depends on became unreliable or unavailable." },
  ExecutionCost: { label: "Execution cost", hint: "Costs or slippage consumed the return." },
  Capacity: { label: "Capacity", hint: "The strategy cannot absorb the capital or liquidity it would need." },
  Operator: { label: "Operator decision", hint: "Stopped by choice: risk appetite, focus, or an error." },
  Other: { label: "Other", hint: "Say what it is in the text." }
};

export const RETIREMENT_REASON_CODES = Object.keys(RETIREMENT_REASONS) as StrategyRetirementReasonCode[];

/** StrategyRetirementService.MaxReasonTextLength. */
export const RETIREMENT_REASON_TEXT_MAX = 4000;

export function retirementReasonLabel(code: string): string {
  return RETIREMENT_REASONS[code as StrategyRetirementReasonCode]?.label ?? code;
}

/** Why the retirement cannot be put forward yet; null when it can. Every retirement needs a reason and the operator's words. */
export function retirementBlocker(reasonCode: StrategyRetirementReasonCode | "", reasonText: string): string | null {
  if (!reasonCode) return "Choose why the run is being retired.";
  const text = reasonText.trim();
  if (!text) return "Say in your own words why the run is being retired.";
  if (text.length > RETIREMENT_REASON_TEXT_MAX) return `Keep the reason within ${formatCount(RETIREMENT_REASON_TEXT_MAX)} characters.`;
  return null;
}

export function retirementConfirmationText(runId: string, runMode: string): string {
  return `Retiring ${runMode.toLowerCase()} run ${runId} is permanent: it is not promoted again. If the run is still open it is stopped first; if it cannot be stopped, nothing is retired. A live authorization is not withdrawn by retirement; revoke it separately.`;
}

/** The post-mortem a refused retirement sent back (the run was already retired), if any. */
export function readPostMortemFromRefusal(failure: unknown): StrategyRunPostMortem | null {
  if (!isApiError(failure) || failure.status !== 409 || !failure.responseBody) return null;
  try {
    const body = JSON.parse(failure.responseBody) as { postMortem?: StrategyRunPostMortem | null };
    return body.postMortem && typeof body.postMortem.runId === "string" ? body.postMortem : null;
  } catch {
    return null;
  }
}

/**
 * True when the server definitely did not retire the run: it answered with a client refusal
 * (validation, permission, unknown run, conflict, rate limit). A network failure, a timeout or a
 * server error is not definite: the server may already have stopped the run and kept its
 * post-mortem before the answer was lost.
 */
export function isDefiniteRetirementRefusal(failure: unknown): boolean {
  return isApiError(failure) && failure.status >= 400 && failure.status < 500 && failure.status !== 408;
}

/** Said when the retained net figures are absent, so an absent figure is never read as zero. */
export function postMortemFiguresNote(postMortem: StrategyRunPostMortem): string | null {
  return postMortem.realized.netPnl == null
    ? "Net figures are not available: the run retained none, or they describe the whole account it traded in and are withheld."
    : null;
}

export interface PostMortemField {
  label: string;
  value: string;
}

/** The retained facts of a retirement, as read at that moment. Withheld figures stay withheld. */
export function buildPostMortemFields(postMortem: StrategyRunPostMortem): PostMortemField[] {
  const realized = postMortem.realized;
  return [
    { label: "Reason", value: retirementReasonLabel(postMortem.reasonCode) },
    { label: "Retired by", value: postMortem.retiredBy },
    { label: "Retired at", value: formatTimestamp(postMortem.retiredAt) },
    {
      label: "Stop",
      value: postMortem.stoppedByRetirement
        ? `The run was open and the retirement stopped it${postMortem.stopOperationId ? ` (operation ${postMortem.stopOperationId})` : ""}.`
        : "The run had already ended."
    },
    { label: "Strategy version", value: postMortem.strategyArtifactId ?? VALUE_STATE_LABELS.unavailable },
    {
      label: "Ran",
      value: `${formatTimestamp(realized.startedAt)} to ${realized.endedAt ? formatTimestamp(realized.endedAt) : "still open"}${realized.terminalStatus ? ` (${realized.terminalStatus})` : ""}`
    },
    { label: "Net P&L", value: formatCurrency(realized.netPnl) },
    { label: "Total return", value: formatRatioAsPercent(realized.totalReturn, { maximumFractionDigits: 2 }) },
    { label: "Max drawdown", value: formatCurrency(realized.maxDrawdown) },
    { label: "Sharpe", value: formatNumber(realized.sharpeRatio, { maximumFractionDigits: 2 }) },
    { label: "Fills", value: formatCount(realized.fillCount) },
    { label: "Commissions", value: formatCurrency(realized.totalCommissions) }
  ];
}
