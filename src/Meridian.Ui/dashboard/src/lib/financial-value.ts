import type { WorkstationFinancialValueDto } from "@/types";
import { isTaxDecimalText as isExactDecimal } from "./ledger-tax-results-format";

function isCount(value: unknown): boolean {
  return value == null || (typeof value === "number" && Number.isInteger(value) && value >= 0 && value <= 2147483647);
}

/** Validate the wire value before rendering. Legacy display text and JSON numbers are never inputs. */
export function isFinancialValue(input: unknown): input is WorkstationFinancialValueDto {
  if (!input || typeof input !== "object" || Array.isArray(input)) return false;
  const {
    exactValue, currency, basis, observedAtUtc, availability, coveredCount, totalCount, unavailableReason
  } = input as Partial<WorkstationFinancialValueDto>;
  if (currency != null && (typeof currency !== "string" || !/^[A-Z]{3}$/.test(currency))) return false;
  if (basis != null && typeof basis !== "string") return false;
  if (unavailableReason != null && typeof unavailableReason !== "string") return false;
  if (observedAtUtc != null && (typeof observedAtUtc !== "string"
    || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|\+00:00)$/.test(observedAtUtc)
    || !Number.isFinite(Date.parse(observedAtUtc))
    || new Date(observedAtUtc).toISOString().slice(0, 19) !== observedAtUtc.slice(0, 19))) return false;
  if (!isCount(coveredCount) || !isCount(totalCount)) return false;
  const covered = coveredCount ?? null;
  const total = totalCount ?? null;
  if ((covered == null) !== (total == null) || (covered != null && total != null && covered > total)) return false;

  switch (availability) {
    case "Unavailable":
      return exactValue == null;
    case "Complete":
      return isExactDecimal(exactValue) && covered === total;
    case "Partial":
      return isExactDecimal(exactValue) && covered != null && covered > 0 && total != null && covered < total;
    case "Stale":
      return isExactDecimal(exactValue);
    default:
      return false;
  }
}
