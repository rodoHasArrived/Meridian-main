export type WorkstationFinancialAvailability = "Complete" | "Partial" | "Stale" | "Unavailable";

/** Exact text only. Availability describes this value, never the rest of a row or workspace. */
export interface WorkstationFinancialValueDto {
  exactValue?: string | null;
  currency?: string | null;
  basis?: string | null;
  observedAtUtc?: string | null;
  availability: WorkstationFinancialAvailability;
  coveredCount?: number | null;
  totalCount?: number | null;
  unavailableReason?: string | null;
}
