import { DenseDataTable } from "@/components/meridian/ui-kit-primitives";
import { StatusBanner } from "@/components/ui/status-banner";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import type { AlmEconomicPosition, AlmSurplusAttribution, AlmSurplusEffectKind } from "@/types/asset-liability.types";

const effectLabels: Record<AlmSurplusEffectKind, string> = {
  HoldingsChange: "Holdings bought, sold or matured",
  AssetRevaluation: "Revaluation of holdings kept",
  SettledCash: "Settled cash",
  LiabilitiesDue: "Liabilities that fell due",
  LiabilityRevision: "Revised liability flows",
  LiabilityTimePassage: "Passage of time on liabilities",
  LiabilityDiscountBasis: "Liability discount basis",
  Rounding: "Rounding"
};

/** Cash-inclusive coverage and second-order rate risk. Absent on runs retained before these measures existed. */
export function SurplusResources({ positions }: { positions: AlmEconomicPosition[] }) {
  const rows = positions.filter((p) => p.settledCash != null || p.symmetricShockSurplusChange != null);
  if (rows.length === 0) return null;
  return <DenseDataTable
    ariaLabel="Settled cash and convexity by currency"
    caption="Settled cash and convexity · the position table above counts bonds only · a negative symmetric-shock change means large rate moves in either direction cost surplus"
    emptyText="No measures." rows={rows} getRowId={(p) => p.currency}
    columns={[
      { id: "currency", label: "Currency", render: (p) => p.currency },
      { id: "cash", label: "Settled cash", align: "right", className: "font-mono", render: (p) => bondDecimalText(p.settledCash) },
      { id: "surplus", label: "Surplus including cash", align: "right", className: "font-mono", render: (p) => bondDecimalText(p.surplusIncludingCash) },
      { id: "ratio", label: "Funding ratio including cash", align: "right", className: "font-mono", render: (p) => bondDecimalText(p.fundingRatioIncludingCash) },
      { id: "assetConvexity", label: "Asset convexity", align: "right", className: "font-mono", render: (p) => bondDecimalText(p.assetConvexity) },
      { id: "liabilityConvexity", label: "Liability convexity", align: "right", className: "font-mono", render: (p) => bondDecimalText(p.liabilityConvexity) },
      { id: "symmetric", label: "Symmetric-shock surplus change", align: "right", className: "font-mono", render: (p) => bondDecimalText(p.symmetricShockSurplusChange) }
    ]}
  />;
}

/** Why the surplus moved between two retained runs, one additive table per currency. */
export function SurplusAttribution({ attributions }: { attributions?: AlmSurplusAttribution[] | null }) {
  return <>{(attributions ?? []).map((a) => a.isAvailable ? <div key={a.currency} className="space-y-1">
    <DenseDataTable
      ariaLabel={`${a.currency} surplus change attribution`}
      caption={`${a.currency} surplus ${a.includesSettledCash ? "including settled cash" : "excluding cash"} ${bondDecimalText(a.surplusBase)} → ${bondDecimalText(a.surplusCompare)} · change ${bondDecimalText(a.change)}`}
      emptyText="No effects." rows={a.effects} getRowId={(e) => e.effect}
      columns={[
        { id: "effect", label: "Effect", render: (e) => effectLabels[e.effect] ?? e.effect },
        { id: "amount", label: "Surplus change", align: "right", className: "font-mono", render: (e) => bondDecimalText(e.amount) },
        { id: "detail", label: "Detail", render: (e) => e.detail }
      ]}
    />
    <ul className="text-muted-foreground">{a.notes.map((note) => <li key={note}>{note}</li>)}</ul>
  </div> : <StatusBanner key={a.currency} tone="warning" title={`${a.currency} surplus change cannot be attributed`} detail={a.notes.join(" ")} />)}</>;
}
