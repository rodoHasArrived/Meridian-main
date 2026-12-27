import type { CostAndFillSettings } from "@/types/cost-and-fill-presets";

/** Choices offered by the editor, in the .NET names the API expects. */
export const COMMISSION_KIND_OPTIONS = [
  { value: "PerShare", label: "Per share" },
  { value: "Percentage", label: "Percentage of notional" },
  { value: "Free", label: "No commission" }
] as const;

export const FILL_TIMING_OPTIONS = [
  { value: "NextBar", label: "Next bar (no look-ahead)" },
  { value: "SameBar", label: "Same bar (legacy, look-ahead bias)" }
] as const;

export const FILL_CONSERVATISM_OPTIONS = [
  { value: "Conservative", label: "Conservative limit and stop fills" },
  { value: "Optimistic", label: "Optimistic limit and stop fills" }
] as const;

/**
 * Editor fields as typed text. The volume cap is a percentage here (0 to 100) and a 0 to 1 rate
 * on the wire; a blank commission maximum means uncapped.
 */
export interface CostAndFillPresetForm {
  commissionKind: string;
  commissionRate: string;
  commissionMinimum: string;
  commissionMaximum: string;
  slippageBasisPoints: string;
  marketImpactCoefficient: string;
  volumeCapPercent: string;
  fillTiming: string;
  fillConservatism: string;
}

export type CostAndFillPresetFormResult =
  | { ok: true; settings: CostAndFillSettings }
  | { ok: false; problems: string[] };

function text(value: number): string {
  return String(Number(value.toPrecision(12)));
}

export function formFromSettings(settings: CostAndFillSettings): CostAndFillPresetForm {
  return {
    commissionKind: settings.commissionKind,
    commissionRate: text(settings.commissionRate),
    commissionMinimum: text(settings.commissionMinimum),
    commissionMaximum: settings.commissionMaximum == null ? "" : text(settings.commissionMaximum),
    slippageBasisPoints: text(settings.slippageBasisPoints),
    marketImpactCoefficient: text(settings.marketImpactCoefficient),
    volumeCapPercent: text(settings.maxParticipationRate * 100),
    fillTiming: settings.fillTiming,
    fillConservatism: settings.fillConservatism
  };
}

function parseNumber(raw: string, label: string, problems: string[]): number {
  const trimmed = raw.trim();
  const value = trimmed === "" ? Number.NaN : Number(trimmed);
  if (!Number.isFinite(value)) {
    problems.push(`${label} must be a number.`);
    return 0;
  }
  return value;
}

/**
 * Converts the editor fields to settings, applying the same bounds the server enforces so the
 * operator sees every problem before saving. The server remains the authority.
 */
export function settingsFromForm(form: CostAndFillPresetForm): CostAndFillPresetFormResult {
  const problems: string[] = [];
  const commissionRate = parseNumber(form.commissionRate, "Commission rate", problems);
  const commissionMinimum = parseNumber(form.commissionMinimum, "Commission minimum", problems);
  const commissionMaximum = form.commissionMaximum.trim() === ""
    ? null
    : parseNumber(form.commissionMaximum, "Commission maximum", problems);
  const slippageBasisPoints = parseNumber(form.slippageBasisPoints, "Slippage", problems);
  const marketImpactCoefficient = parseNumber(form.marketImpactCoefficient, "Market impact coefficient", problems);
  const volumeCapPercent = parseNumber(form.volumeCapPercent, "Volume cap", problems);

  if (!COMMISSION_KIND_OPTIONS.some(option => option.value === form.commissionKind))
    problems.push("Choose a known commission type.");
  if (!FILL_TIMING_OPTIONS.some(option => option.value === form.fillTiming))
    problems.push("Choose a known fill timing.");
  if (!FILL_CONSERVATISM_OPTIONS.some(option => option.value === form.fillConservatism))
    problems.push("Choose a known limit and stop fill rule.");
  if (commissionRate < 0) problems.push("Commission rate cannot be negative.");
  if (commissionMinimum < 0) problems.push("Commission minimum cannot be negative.");
  if (commissionMaximum !== null && commissionMaximum < commissionMinimum)
    problems.push("Commission maximum cannot be below the minimum.");
  if (slippageBasisPoints < 0) problems.push("Slippage cannot be negative.");
  if (slippageBasisPoints > 10_000) problems.push("Slippage cannot exceed 10,000 bps.");
  if (marketImpactCoefficient < 0) problems.push("Market impact coefficient cannot be negative.");
  if (volumeCapPercent < 0 || volumeCapPercent > 100) problems.push("Volume cap must be between 0 (no cap) and 100%.");

  if (problems.length > 0) return { ok: false, problems };
  return {
    ok: true,
    settings: {
      commissionKind: form.commissionKind,
      commissionRate,
      commissionMinimum,
      commissionMaximum,
      slippageBasisPoints,
      marketImpactCoefficient,
      maxParticipationRate: volumeCapPercent / 100,
      fillTiming: form.fillTiming,
      fillConservatism: form.fillConservatism
    }
  };
}

/** True when two settings describe the same costs; the server refuses a version that changes nothing. */
export function sameSettings(left: CostAndFillSettings, right: CostAndFillSettings): boolean {
  return left.commissionKind === right.commissionKind
    && left.commissionRate === right.commissionRate
    && left.commissionMinimum === right.commissionMinimum
    && (left.commissionMaximum ?? null) === (right.commissionMaximum ?? null)
    && left.slippageBasisPoints === right.slippageBasisPoints
    && left.marketImpactCoefficient === right.marketImpactCoefficient
    && left.maxParticipationRate === right.maxParticipationRate
    && left.fillTiming === right.fillTiming
    && left.fillConservatism === right.fillConservatism;
}

/** The label a preset carries in pickers: "Default US equities (version 2, host default)". */
export function presetOptionLabel(preset: { name: string; current: { version: number }; isDefault: boolean }): string {
  return `${preset.name} (version ${preset.current.version}${preset.isDefault ? ", host default" : ""})`;
}
