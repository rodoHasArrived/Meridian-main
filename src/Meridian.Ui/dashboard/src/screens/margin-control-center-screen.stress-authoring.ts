import type { MarginStressRun, MarginStressScenario } from "@/types";
import { accountKey, adjustmentDraft, proposalDraft, type ProposalDraft } from "@/screens/margin-control-center-screen.stress-proposals";

/** One editable scenario row. Every field is text so a blank stays blank instead of becoming zero. */
export interface ScenarioDraft {
  key: number;
  name: string;
  priceChange: string;
  symbolShocks: string;
  longMaintenance: string;
  shortMaintenance: string;
  baseRate: string;
  stressedRate: string;
  horizonDays: string;
  basis: "360" | "365";
}

export const MAX_SCENARIOS = 8;

let nextKey = 1;
export function draft(partial: Partial<ScenarioDraft>): ScenarioDraft {
  return { key: nextKey++, name: "", priceChange: "", symbolShocks: "", longMaintenance: "", shortMaintenance: "", baseRate: "", stressedRate: "", horizonDays: "30", basis: "360", ...partial };
}

export const DEFAULT_DRAFTS = (): ScenarioDraft[] => [
  draft({ name: "Equity -20%", priceChange: "-20" }),
  draft({ name: "Equity -20%, financing +250bp", priceChange: "-20", baseRate: "5", stressedRate: "7.5" })
];


/** Turns editor rows into request scenarios. Blank optional fields stay null; malformed ones are errors. */
export function parseDrafts(drafts: ScenarioDraft[]): { scenarios: MarginStressScenario[]; errors: string[] } {
  const errors: string[] = [];
  const scenarios = drafts.map((item, index) => {
    const label = item.name.trim() || `Scenario ${index + 1}`;
    if (!item.name.trim()) errors.push(`Scenario ${index + 1} needs a name.`);
    const number = (text: string, what: string, required: boolean): number | null => {
      const trimmed = text.trim();
      if (!trimmed) {
        if (required) errors.push(`${label}: ${what} is required.`);
        return null;
      }
      const value = Number(trimmed);
      if (!Number.isFinite(value)) {
        errors.push(`${label}: ${what} must be a number.`);
        return null;
      }
      return value;
    };
    const maintenance = (text: string, side: string): number | null => {
      const rate = number(text, side + " maintenance", false);
      if (rate != null && (rate < 0 || rate > 500)) {
        errors.push(label + ": " + side + " maintenance must be between 0% and 500%.");
      }
      return rate;
    };
    const priceChange = number(item.priceChange, "price change", true);
    if (priceChange != null && priceChange <= -100) errors.push(`${label}: a price cannot fall 100% or more.`);
    const horizon = number(item.horizonDays, "horizon days", true);
    if (horizon != null && (!Number.isInteger(horizon) || horizon < 1)) errors.push(`${label}: horizon days must be a whole number of at least 1.`);
    const symbolShocks = item.symbolShocks.split(",").map((part) => part.trim()).filter(Boolean).map((part) => {
      const [symbol, change] = part.split("=").map((piece) => piece?.trim() ?? "");
      const value = Number(change);
      if (!symbol || !change || !Number.isFinite(value)) {
        errors.push(`${label}: symbol override "${part}" must look like XYZ=-35.`);
        return null;
      }
      return { symbol: symbol.toUpperCase(), priceChangePercent: value };
    }).filter((shock): shock is { symbol: string; priceChangePercent: number } => shock != null);
    return {
      name: item.name.trim(),
      equityPriceChangePercent: priceChange ?? 0,
      symbolShocks,
      longMaintenanceRatePercent: maintenance(item.longMaintenance, "long"),
      shortMaintenanceRatePercent: maintenance(item.shortMaintenance, "short"),
      baseFinancingRatePercent: number(item.baseRate, "base financing rate", false),
      stressedFinancingRatePercent: number(item.stressedRate, "stressed financing rate", false),
      horizonDays: horizon ?? 30,
      dayCountBasis: item.basis === "365" ? 365 : 360
    } satisfies MarginStressScenario;
  });
  return { scenarios, errors };
}

/** Restores all explicit assumptions; absent financial assumptions remain blank. */
export function restoreScenarios(run: MarginStressRun): ScenarioDraft[] {
  const text = (value: number | null | undefined) => value == null ? "" : String(value);
  return run.scenarios.map(({ scenario }) => draft({
    name: scenario.name,
    priceChange: text(scenario.equityPriceChangePercent),
    symbolShocks: (scenario.symbolShocks ?? []).map((shock) => `${shock.symbol}=${shock.priceChangePercent}`).join(", "),
    longMaintenance: text(scenario.longMaintenanceRatePercent),
    shortMaintenance: text(scenario.shortMaintenanceRatePercent),
    baseRate: text(scenario.baseFinancingRatePercent),
    stressedRate: text(scenario.stressedFinancingRatePercent),
    horizonDays: text(scenario.horizonDays),
    basis: scenario.dayCountBasis === 365 ? "365" : "360"
  }));
}

/** Proposals must be resubmitted explicitly; a source run never implicitly applies them. */
export function restoreProposals(run: MarginStressRun): ProposalDraft[] {
  const text = (value: number | null | undefined) => value == null ? "" : String(value);
  return (run.proposals ?? []).map(({ proposal }) => proposalDraft({
    name: proposal.name,
    account: accountKey(proposal.providerId, proposal.accountId),
    adjustments: proposal.adjustments.map((adjustment) => adjustmentDraft({
      kind: adjustment.kind,
      amount: text(adjustment.amount),
      symbol: adjustment.symbol ?? "",
      percent: text(adjustment.reducePercent)
    }))
  }));
}
