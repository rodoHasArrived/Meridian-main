// Wire types for one order's retained life (Meridian.Contracts.Workstation.OrderTimelineDtos).

export type OrderTimelineStage = "Intent" | "Controls" | "Approval" | "Submission" | "BrokerAcknowledgement" | "Fills" | "Booking";

export type OrderTimelineStepStatus = "Recorded" | "InProgress" | "Refused" | "Failed" | "Unknown" | "NotRecorded" | "NotApplicable" | "NotChecked";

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
  /** Null when nothing filled or the ledger was not read; the Booking stage says which. */
  booking?: OrderBooking | null;
}

export type OrderFillBookingStatus = "Booked" | "HandedOff" | "Failed" | "NotBooked" | "NotChecked";

export interface OrderBooking {
  ledgerBookId: string;
  bookedQuantity: string;
  /** Null when it could not be established; never read as zero. */
  unbookedQuantity?: string | null;
  fills: OrderFillBooking[];
}

export interface OrderFillBooking {
  /** Null for a remainder that cannot be tied to one fill. */
  fillId?: string | null;
  quantity: string;
  status: OrderFillBookingStatus | string;
  detail: string;
  entries: Array<{ journalEntryId: string; periodId: string; postedAt: string; reversedBy?: string | null }>;
}
