// Wire types for one order's retained life (Meridian.Contracts.Workstation.OrderTimelineDtos).

export type OrderTimelineStage = "Intent" | "Controls" | "Approval" | "Submission" | "BrokerAcknowledgement" | "Fills" | "Booking";

export type OrderTimelineStepStatus = "Recorded" | "InProgress" | "Refused" | "Unknown" | "NotRecorded" | "NotApplicable" | "NotChecked";

export interface OrderTimelineStep {
  stage: OrderTimelineStage | string;
  status: OrderTimelineStepStatus | string;
  at: string | null;
  detail: string;
  eventIds: string[];
}

export interface OrderTimeline {
  orderId: string;
  accountId: string;
  symbol: string;
  side: string;
  quantity: string;
  filledQuantity: string;
  status: string;
  /** "OutcomeUnknown" whenever the broker outcome is not established; never shown as terminal. */
  outcome: string;
  outcomeDetail: string;
  steps: OrderTimelineStep[];
  unresolved: string[];
  asOf: string;
}
