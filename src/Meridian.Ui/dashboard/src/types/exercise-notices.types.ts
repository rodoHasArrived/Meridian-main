import type { BondDecimal } from "./bond-analytics.types";
import type { ExerciseSide } from "./contractual-cash-flow.types";

export type ExerciseNoticeState = "Recorded" | "Approved" | "Rejected";

/** Retained evidence of an issuer call or holder put. Recording is a claim; approval by another operator makes it usable. */
export interface ExerciseNotice {
  noticeId: string;
  securityId: string;
  streamId: string;
  side: ExerciseSide;
  noticeDate: string;
  exerciseDate: string;
  price: BondDecimal;
  amount: BondDecimal | null;
  sourceDocumentSha256: string;
  receivedDate: string;
  sourceReference: string;
  recordedBy: string;
  recordedAtUtc: string;
  approvalState: ExerciseNoticeState;
  decidedBy: string | null;
  decidedAtUtc: string | null;
  decisionReason: string | null;
}

export type RecordExerciseNoticeRequest = Pick<ExerciseNotice,
  "noticeId" | "streamId" | "side" | "noticeDate" | "exerciseDate" | "sourceDocumentSha256" | "receivedDate" | "sourceReference"> & {
  price: string;
  amount: string | null;
};

export interface ExerciseNoticeWindow {
  kind: string;
  exerciseDate: string;
  redemptionPrice: BondDecimal;
  earliestNoticeDate: string | null;
  latestNoticeDate: string | null;
  status: "NotStated" | "Upcoming" | "Open" | "DeadlineElapsed";
  daysToDeadline: number | null;
}

/** Notice windows the retained terms declare. A blocked result explains why there are none; it is not an empty schedule. */
export interface ExerciseNoticeWatch {
  securityId: string;
  asOf: string;
  horizonDays: number;
  windows: ExerciseNoticeWindow[];
  blockers: Array<{ code: string; reason: string }>;
}
