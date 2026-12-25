import type { DesignSystemSeverity } from "@/design-system/status";
import type {
  StrategyDecisionTimeline,
  StrategyDecisionTimelineStage,
  StrategyDecisionTimelineStepStatus
} from "@/types/strategy-decision-timeline";

/** Decisions requested per page. The server caps a page at 200. */
export const DECISION_TIMELINE_PAGE_SIZE = 25;

export const DECISION_TIMELINE_STAGE_LABELS: Record<StrategyDecisionTimelineStage, string> = {
  signal: "Signal",
  intent: "Order / intent",
  risk: "Risk verdict",
  broker: "Broker",
  fill: "Fill",
  posting: "Posting"
};

const STEP_STATUS: Record<StrategyDecisionTimelineStepStatus, { label: string; severity: DesignSystemSeverity }> = {
  retained: { label: "Retained", severity: "ready" },
  // placeholder-vocabulary-ignore: the label of the server's "not-retained" step status, not a missing value.
  "not-retained": { label: "Not retained", severity: "action" },
  "not-applicable": { label: "Does not apply", severity: "info" },
  unavailable: { label: "Source unavailable", severity: "blocked" }
};

/** How a step's status reads on screen. An unknown status is shown as itself, never as retained. */
export function decisionStepStatus(status: string): { label: string; severity: DesignSystemSeverity } {
  return STEP_STATUS[status as StrategyDecisionTimelineStepStatus] ?? { label: status, severity: "info" };
}

export function decisionStageLabel(stage: string): string {
  return DECISION_TIMELINE_STAGE_LABELS[stage as StrategyDecisionTimelineStage] ?? stage;
}

export interface DecisionTimelinePageState {
  summary: string;
  canGoBack: boolean;
  canGoForward: boolean;
  previousOffset: number;
  nextOffset: number;
  notices: string[];
}

/**
 * Paging text and the notices a reader must see before trusting the page as complete. With
 * `clientOrderId`, the page is the decision behind that one order, and an empty page says the
 * run's trace does not name the order rather than that the run decided nothing.
 */
export function decisionTimelinePage(
  timeline: StrategyDecisionTimeline,
  filter: { clientOrderId?: string | null } = {}
): DecisionTimelinePageState {
  const shown = timeline.decisions.length;
  const first = shown === 0 ? 0 : timeline.offset + 1;
  const last = timeline.offset + shown;
  const notices: string[] = [];
  const orderFilter = filter.clientOrderId?.trim() || null;
  if (!timeline.traceRetained) {
    notices.push("This run retained no decision trace. Its strategy may not record decisions, the run predates trace retention, or the host's retention policy removed the trace after the run ended.");
  } else if (orderFilter && timeline.totalDecisions === 0) {
    notices.push(`The run's retained decisions do not name order ${orderFilter}. The order may have been placed outside the strategy (manually or by another run), or its decision was recorded after the trace reached its retention cap.`);
  }
  if (timeline.truncated) {
    notices.push(timeline.truncationNote ?? "The run reached its decision trace retention cap; later decisions are not retained.");
  }
  if (timeline.unreadableLines > 0) {
    notices.push(`${timeline.unreadableLines} retained trace line(s) could not be read and are not shown.`);
  }
  return {
    summary: timeline.totalDecisions === 0
      ? (orderFilter && timeline.traceRetained ? `No retained decision placed order ${orderFilter}.` : "No decisions retained.")
      : `Decisions ${first}–${last} of ${timeline.totalDecisions}`,
    canGoBack: timeline.offset > 0,
    canGoForward: last < timeline.totalDecisions,
    previousOffset: Math.max(0, timeline.offset - timeline.limit),
    nextOffset: last,
    notices
  };
}
