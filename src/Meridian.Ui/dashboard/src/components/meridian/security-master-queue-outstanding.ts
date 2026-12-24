/** What a Security Master queue last read as outstanding; a failed read carries no count. */
export type SecurityMasterQueueOutstanding =
  | { status: "ready"; count: number; detail: string }
  | { status: "unavailable" };

export interface SecurityMasterQueueOutstandingProps {
  /** Reports each read of the queue's outstanding rows. Pass a stable function. */
  onOutstandingChange?: (outstanding: SecurityMasterQueueOutstanding) => void;
}
