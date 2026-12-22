/**
 * Host-scoped cost and fill presets (`/api/strategies/cost-and-fill-presets`). A preset is a named,
 * versioned set of commission, slippage, market impact, volume cap and fill timing settings; runs
 * record the preset version they used.
 */

/**
 * Cost and fill settings carried by one preset version. Enum-valued settings are .NET names
 * (`PerShare`, `NextBar`, `Conservative`, ...). Commission rate is dollars per share for `PerShare`,
 * basis points of notional for `Percentage`, and unused for `Free` and `BrokerSchedule`; a null
 * maximum means uncapped. `BrokerSchedule` names a host broker fee schedule and pins its version.
 */
export interface CostAndFillSettings {
  commissionKind: string;
  commissionRate: number;
  commissionMinimum: number;
  commissionMaximum?: number | null;
  commissionScheduleId?: string | null;
  commissionScheduleVersion?: string | null;
  slippageBasisPoints: number;
  marketImpactCoefficient: number;
  maxParticipationRate: number;
  fillTiming: string;
  fillConservatism: string;
}

/** One immutable version of a preset. */
export interface CostAndFillPresetVersion {
  version: number;
  settings: CostAndFillSettings;
  changedBy: string;
  changedAtUtc: string;
  reason: string;
}

/** A named preset with its full version history, newest first. */
export interface CostAndFillPreset {
  presetId: string;
  name: string;
  isDefault: boolean;
  isBuiltIn: boolean;
  current: CostAndFillPresetVersion;
  history: CostAndFillPresetVersion[];
}

/** All presets on this host and which one runs use when none is chosen. */
export interface CostAndFillPresetCatalog {
  defaultPresetId: string;
  presets: CostAndFillPreset[];
}

export interface CreateCostAndFillPresetRequest {
  name: string;
  settings: CostAndFillSettings;
  reason: string;
}

/** Adds a version; refused with 409 when `expectedVersion` is no longer current. */
export interface UpdateCostAndFillPresetRequest {
  expectedVersion: number;
  settings: CostAndFillSettings;
  reason: string;
}

export interface SetDefaultCostAndFillPresetRequest {
  presetId: string;
  reason: string;
}

/** The preset version a run used. */
export interface CostAndFillPresetReference {
  presetId: string;
  name: string;
  version: number;
}
