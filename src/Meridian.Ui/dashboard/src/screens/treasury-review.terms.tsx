import type { FacilityInput, FacilityKind } from "@/types/treasury-review";
import { calendarDay, Evidence, missing, fields, money } from "./treasury-review.shared";

export const kinds: Record<FacilityKind, string> = {
  CreditLine: "Credit line", SecuritiesBackedLine: "Securities-backed line", TermLoan: "Term loan", Repo: "Repo", Other: "Other"
};
export function rate(item: FacilityInput) {
  if (item.rateBasis === "Fixed") return item.fixedRatePercent == null ? "Fixed · Rate unknown" : "Fixed " + item.fixedRatePercent + "%";
  if (item.rateBasis === "Floating") {
    return (item.floatingIndex || "Index unknown") + " · " + (item.spreadPercent == null ? "Spread unknown" : "Spread " + item.spreadPercent + "%");
  }
  return missing;
}

export function FacilityEvidence({ item }: { item: FacilityInput }) {
  return <dl className={fields}>
    <Evidence label="Lender">{item.lenderName} · {kinds[item.facilityKind]}</Evidence>
    <Evidence label="Observation">{calendarDay(item.asOfDate)} · {item.source} · {item.currency}</Evidence>
    <Evidence label="Evidence">{item.evidenceReference}</Evidence>
    <Evidence label="Principal">{money(item.principalOutstanding, item.currency)}</Evidence>
    <Evidence label="Limit">{money(item.committedLimit, item.currency)}</Evidence>
    <Evidence label="Accrued interest">{money(item.accruedInterest, item.currency)}</Evidence>
    <Evidence label="Annual rate">{rate(item)}</Evidence>
    <Evidence label="Next rate reset">{calendarDay(item.nextRateResetDate)}</Evidence>
    <Evidence label="Maturity">{calendarDay(item.maturityDate)}</Evidence>
    <Evidence label="Collateral">{item.collateralDescription}</Evidence>
    <Evidence label="Reported value">{money(item.collateralValue, item.currency)}</Evidence>
    <Evidence label="Note">{item.note}</Evidence>
    <Evidence label="Facility ID">{item.facilityId ?? "New facility"}</Evidence>
    <Evidence label="Observation ID">{item.observationId}</Evidence>
    {item.supersedesObservationId && <Evidence label="Corrects">{item.supersedesObservationId}</Evidence>}
  </dl>;
}
