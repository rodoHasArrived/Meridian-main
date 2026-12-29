import { formatExactDecimal, parseExactDecimal } from "@/lib/exact-financial-value";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { PositionDiffObservation } from "@/types";
import type { StrategyDiffChangeRow, StrategyDiffDetailState } from "./strategy-screen.view-model";

export function formatPositionEvidence(value: string | number | null | undefined): string {
  const source = parseExactDecimal(value);
  return source ? formatExactDecimal(value, { decimals: source.scale }) ?? VALUE_STATE_LABELS.unavailable : VALUE_STATE_LABELS.unavailable;
}

export function formatPositionQuantity(quantity: string | number, unit?: string | null): string {
  return [formatPositionEvidence(quantity), unit].filter(Boolean).join(" ");
}

const positionEvidenceFields = {
  quantity: "Quantity",
  averageCostBasis: "Average cost basis",
  realizedPnl: "Realized P&L",
  unrealizedPnl: "Unrealized P&L"
};

export function formatPositionObservation(observation: PositionDiffObservation): string {
  return (Object.keys(positionEvidenceFields) as Array<keyof typeof positionEvidenceFields>)
    .map(key => `${positionEvidenceFields[key]} ${formatPositionEvidence(observation[key])}`).concat(
      observation.quantityUnit ? [`Quantity unit ${observation.quantityUnit}`] : [],
      observation.ledgerCurrency ? [`Ledger currency ${observation.ledgerCurrency}`] : [],
      observation.asOf ? [`As of ${observation.asOf}`] : []
    ).join(" · ");
}

export function buildPositionDiffDetail(row: StrategyDiffChangeRow): StrategyDiffDetailState {
  const item = row.evidence;
  const observations = [
    { label: "Quantity", base: row.baseQuantityText, target: row.targetQuantityText },
    { label: "Total P&L", base: row.basePnlText, target: row.targetPnlText }
  ];
  for (const key of ["averageCostBasis", "realizedPnl", "unrealizedPnl"] as const) {
    observations.push({
      label: positionEvidenceFields[key],
      base: item.changeType === "Added" ? "Absent" : formatPositionEvidence(item.baseObservation?.[key]),
      target: item.changeType === "Removed" ? "Absent" : formatPositionEvidence(item.targetObservation?.[key])
    });
  }
  for (const [key, label] of [["asOf", "As of"], ["ledgerCurrency", "Ledger currency"]] as const) {
    if (item.baseObservation?.[key] || item.targetObservation?.[key]) {
      observations.push({
        label,
        base: item.changeType === "Added" ? "Absent" : item.baseObservation?.[key] ?? VALUE_STATE_LABELS.unavailable,
        target: item.changeType === "Removed" ? "Absent" : item.targetObservation?.[key] ?? VALUE_STATE_LABELS.unavailable
      });
    }
  }
  const fields = item.changeType === "Modified" ? [{ label: "Changed fields", value: item.changedFields?.map(key =>
    Object.hasOwn(positionEvidenceFields, key) ? positionEvidenceFields[key as keyof typeof positionEvidenceFields] : key
  ).join(", ") || VALUE_STATE_LABELS.unavailable }] : [];
  return {
    id: row.key,
    panelId: row.detailPanelId,
    ariaLabel: `Selected position diff detail for ${row.symbolText}`,
    eyebrow: "Selected position",
    title: row.symbolText,
    subtitle: row.changeTypeText,
    description: "Snapshot amounts are shown as reported. Position currency is unverified.",
    statusLabel: row.changeTypeText,
    statusVariant: row.badgeVariant,
    observations,
    fields
  };
}
