import type { CostAndFillSettings } from "@/types/cost-and-fill-presets";
import type { StrategyDesignRiskLimits } from "@/types/workstation-8";
import {
  COMMISSION_KIND_OPTIONS,
  formFromSettings,
  settingsFromForm,
  type CostAndFillPresetForm
} from "@/screens/settings-cost-and-fill-presets.form";

/**
 * Authored cost assumptions and risk limits for a Strategy Designer document. The server is the
 * authority; these helpers mirror its bounds so the operator sees problems before saving.
 */

/** The engine's request defaults, shown until the host preset catalog loads. */
export const ENGINE_DEFAULT_COSTS: CostAndFillSettings = {
  commissionKind: "PerShare",
  commissionRate: 0.005,
  commissionMinimum: 1,
  commissionMaximum: null,
  slippageBasisPoints: 5,
  marketImpactCoefficient: 0.1,
  maxParticipationRate: 0.1,
  fillTiming: "NextBar",
  fillConservatism: "Conservative"
};

/** Commission kinds the Designer accepts: the preset kinds plus a pinned broker fee schedule. */
export const DESIGNER_COMMISSION_KIND_OPTIONS = [
  ...COMMISSION_KIND_OPTIONS,
  { value: "BrokerSchedule", label: "Broker fee schedule" }
] as const;

/** Largest accepted risk limit, matching the server's ceiling. */
export const MAX_RISK_LIMIT = 1_000_000_000_000;

/** Largest accepted per-order commission minimum or maximum, matching the server's ceiling. */
export const MAX_COMMISSION_PER_ORDER = 10_000;

export interface DesignerCostForm extends CostAndFillPresetForm {
  commissionScheduleId: string;
  commissionScheduleVersion: string;
}

export interface DesignerRiskLimitForm {
  maxPositionNotional: string;
  maxGrossExposure: string;
  maxDailyLoss: string;
}

export type DesignerRiskLimitField = keyof DesignerRiskLimitForm;

export const RISK_LIMIT_FIELDS: ReadonlyArray<{ field: DesignerRiskLimitField; label: string }> = [
  { field: "maxPositionNotional", label: "Max position notional (USD)" },
  { field: "maxGrossExposure", label: "Max gross exposure (USD)" },
  { field: "maxDailyLoss", label: "Max daily loss (USD)" }
];

export function costFormFromSettings(settings: CostAndFillSettings): DesignerCostForm {
  return {
    ...formFromSettings(settings),
    commissionScheduleId: settings.commissionScheduleId ?? "",
    commissionScheduleVersion: settings.commissionScheduleVersion ?? ""
  };
}

export function riskFormFromLimits(limits: StrategyDesignRiskLimits | null | undefined): DesignerRiskLimitForm {
  const text = (value: number | null | undefined) => value == null ? "" : String(value);
  return {
    maxPositionNotional: text(limits?.maxPositionNotional),
    maxGrossExposure: text(limits?.maxGrossExposure),
    maxDailyLoss: text(limits?.maxDailyLoss)
  };
}

export type DesignerCostFormResult =
  | { ok: true; settings: CostAndFillSettings }
  | { ok: false; problems: string[] };

/** Parses the cost editor. A broker schedule replaces the rate fields and must name an id and version. */
export function costSettingsFromForm(form: DesignerCostForm): DesignerCostFormResult {
  const isSchedule = form.commissionKind === "BrokerSchedule";
  // The preset form validates every numeric field; a schedule ignores the rates but they must still parse.
  const parsed = settingsFromForm(isSchedule ? { ...form, commissionKind: "PerShare" } : form);
  const problems = parsed.ok === false ? [...parsed.problems] : [];
  const rate = Number(form.commissionRate.trim());
  if (form.commissionKind === "PerShare" && Number.isFinite(rate) && rate > 100)
    problems.push("A per-share commission above $100 is not a realistic rate.");
  if (form.commissionKind === "Percentage" && Number.isFinite(rate) && rate > 10_000)
    problems.push("A percentage commission cannot exceed 10,000 bps (100% of notional).");
  const minimum = Number(form.commissionMinimum.trim());
  if (Number.isFinite(minimum) && minimum > MAX_COMMISSION_PER_ORDER)
    problems.push("A minimum commission above $10,000 per order is not a realistic value.");
  const maximum = form.commissionMaximum.trim() === "" ? null : Number(form.commissionMaximum.trim());
  if (maximum !== null && Number.isFinite(maximum) && maximum > MAX_COMMISSION_PER_ORDER)
    problems.push("A maximum commission above $10,000 per order is not a realistic cap. Leave it blank for no cap.");
  if (isSchedule && !form.commissionScheduleId.trim()) problems.push("Choose a broker fee schedule.");
  if (isSchedule && !form.commissionScheduleVersion.trim()) problems.push("Pin the broker fee schedule version.");
  if (problems.length > 0 || parsed.ok === false) return { ok: false, problems };
  return {
    ok: true,
    settings: isSchedule
      ? {
        ...parsed.settings,
        commissionKind: "BrokerSchedule",
        commissionScheduleId: form.commissionScheduleId.trim(),
        commissionScheduleVersion: form.commissionScheduleVersion.trim()
      }
      : parsed.settings
  };
}

export type DesignerRiskFormResult =
  | { ok: true; limits: StrategyDesignRiskLimits | null }
  | { ok: false; problems: string[] };

/** Parses the limit editor. Blank means no limit; all blank means the design authors no limits. */
export function riskLimitsFromForm(form: DesignerRiskLimitForm): DesignerRiskFormResult {
  const problems: string[] = [];
  const limits: StrategyDesignRiskLimits = {};
  for (const { field, label } of RISK_LIMIT_FIELDS) {
    const raw = form[field].trim();
    if (raw === "") continue;
    const value = Number(raw);
    const name = label.replace(" (USD)", "");
    if (!Number.isFinite(value)) problems.push(`${name} must be a number.`);
    else if (value <= 0) problems.push(`${name} must be greater than zero. Leave it blank for no limit.`);
    else if (value > MAX_RISK_LIMIT) problems.push(`${name} cannot exceed 1,000,000,000,000 USD.`);
    else limits[field] = value;
  }
  if (problems.length > 0) return { ok: false, problems };
  return { ok: true, limits: Object.keys(limits).length > 0 ? limits : null };
}

/** One-line description of the costs a run will use, for the editor's default line. */
export function describeCosts(settings: CostAndFillSettings): string {
  const commission = settings.commissionKind === "PerShare" ? `$${settings.commissionRate}/share (min $${settings.commissionMinimum})`
    : settings.commissionKind === "Percentage" ? `${settings.commissionRate} bps of notional (min $${settings.commissionMinimum})`
    : settings.commissionKind === "BrokerSchedule"
      ? `broker schedule ${settings.commissionScheduleId ?? "?"} v${settings.commissionScheduleVersion ?? "?"}`
      : "no commission";
  return `${commission}, ${settings.slippageBasisPoints} bps slippage, ${settings.fillTiming} fills`;
}
