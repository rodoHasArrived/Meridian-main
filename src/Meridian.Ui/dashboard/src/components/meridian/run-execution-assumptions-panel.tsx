import { memo } from "react";
import { Badge } from "@/components/ui/badge";
import { cn } from "@/lib/utils";
import type { StrategyRunExecutionAssumptions } from "@/types/workstation-6";

export interface ExecutionAssumptionRow {
  id: string;
  label: string;
  value: string;
}

const usd = new Intl.NumberFormat("en-US", {
  style: "currency",
  currency: "USD",
  minimumFractionDigits: 2,
  maximumFractionDigits: 4
});

const plain = new Intl.NumberFormat("en-US", { maximumFractionDigits: 4 });

/** Splits a .NET enum name such as "NextBar" into "Next bar". */
export function humanizeEnumName(value: string): string {
  const words = value.trim().replace(/([a-z0-9])([A-Z])/g, "$1 $2").split(" ").filter(Boolean);
  if (words.length === 0) {
    return "Not recorded";
  }

  return words
    .map((word, index) => (index === 0 ? word : word.toLowerCase()))
    .join(" ");
}

function formatBasisPoints(value: number): string {
  return `${plain.format(value)} bps`;
}

/** Commission settings shared by run assumptions and cost and fill presets. */
export interface CommissionSettings {
  commissionKind: string;
  commissionRate: number;
  commissionMinimum: number;
  commissionMaximum?: number | null;
  /** Broker fee schedule id and pinned version when commissionKind is BrokerSchedule. */
  commissionScheduleId?: string | null;
  commissionScheduleVersion?: string | null;
}

/** "$0.005 per share, $1.00 minimum", "2 bps of notional, $1.00 minimum", or "None". */
export function formatCommission(settings: CommissionSettings): string {
  const { commissionKind, commissionRate, commissionMinimum, commissionMaximum } = settings;
  switch (commissionKind) {
    case "Free":
      return "None";
    case "BrokerSchedule":
      return settings.commissionScheduleId
        ? `Broker fee schedule ${settings.commissionScheduleId} (version ${settings.commissionScheduleVersion ?? "not recorded"})`
        : "Broker fee schedule (not recorded)";
    case "Percentage":
      return `${formatBasisPoints(commissionRate)} of notional, ${usd.format(commissionMinimum)} minimum`;
    case "PerShare": {
      const cap = commissionMaximum == null ? "" : `, ${usd.format(commissionMaximum)} maximum`;
      return `${usd.format(commissionRate)} per share, ${usd.format(commissionMinimum)} minimum${cap}`;
    }
    default:
      return `${humanizeEnumName(commissionKind)} at ${plain.format(commissionRate)}`;
  }
}

export function formatParticipation(rate: number): string {
  return rate > 0 ? `Up to ${plain.format(rate * 100)}% of each bar's volume` : "No volume cap";
}

/** Only bar-midpoint fills (the Auto default for bar data) scale slippage with the bar's range. */
function formatSlippage(assumptions: StrategyRunExecutionAssumptions): string {
  const stated = formatBasisPoints(assumptions.slippageBasisPoints);
  const multiplier = assumptions.slippageVolatilityMultiplier;
  const scales = assumptions.executionModel === "Auto" || assumptions.executionModel === "BarMidpoint";
  if (multiplier == null || !scales || assumptions.slippageBasisPoints === 0) {
    return stated;
  }
  return multiplier === 0
    ? `${stated}, not scaled by bar range`
    : `${stated} stated; ${formatBasisPoints(assumptions.slippageBasisPoints * (1 + 0.02 * multiplier))} on a bar with a 2% range (multiplier ${plain.format(multiplier)})`;
}

function formatDelisting(assumptions: StrategyRunExecutionAssumptions): string {
  const policy = humanizeEnumName(assumptions.delistingPolicy);
  const haircut = assumptions.delistingHaircutPercent > 0
    ? `, ${plain.format(assumptions.delistingHaircutPercent)}% haircut`
    : "";
  return `${policy} after ${assumptions.delistingGraceDays} days without data${haircut}`;
}

/** Rows shown on the run-detail assumptions card, in reading order. */
export function buildExecutionAssumptionRows(assumptions: StrategyRunExecutionAssumptions): ExecutionAssumptionRow[] {
  return [
    { id: "commission", label: "Commission", value: formatCommission(assumptions) },
    { id: "slippage", label: "Slippage", value: formatSlippage(assumptions) },
    {
      id: "fill-timing",
      label: "Fill timing",
      value: `${humanizeEnumName(assumptions.fillTiming)}, ${humanizeEnumName(assumptions.fillConservatism).toLowerCase()} limit and stop fills`
    },
    { id: "execution-model", label: "Fill model", value: humanizeEnumName(assumptions.executionModel) },
    { id: "participation", label: "Volume cap", value: formatParticipation(assumptions.maxParticipationRate) },
    {
      id: "corporate-actions",
      label: "Corporate actions",
      value: assumptions.adjustForCorporateActions ? "Prices adjusted" : "Raw prices"
    },
    { id: "delisting", label: "Delisting", value: formatDelisting(assumptions) }
  ];
}

/**
 * Read-only card listing the cost, fill, and corporate-action settings a run's numbers depend on,
 * so two runs that differ only in these settings are not mistaken for the same experiment.
 */
function RunExecutionAssumptionsPanelComponent({
  assumptions,
  loading = false,
  className
}: {
  assumptions: StrategyRunExecutionAssumptions | null | undefined;
  loading?: boolean;
  className?: string;
}) {
  if (!assumptions) {
    return (
      <section
        aria-label="Run assumptions"
        data-testid="run-execution-assumptions-panel"
        className={cn("rounded-md border border-border/70 bg-background/45 px-4 py-3", className)}
      >
        <span className="eyebrow-label">Assumptions</span>
        <p role="status" aria-live="polite" className="mt-2 text-sm text-muted-foreground">
          {loading
            ? "Loading the cost and fill assumptions for this run."
            : "No cost or fill assumptions were recorded for this run."}
        </p>
      </section>
    );
  }

  const derived = assumptions.origin === "DerivedFromRequest";
  return (
    <section
      aria-label="Run assumptions"
      data-testid="run-execution-assumptions-panel"
      className={cn("rounded-md border border-border/70 bg-background/45 px-4 py-3", className)}
    >
      <div className="flex flex-wrap items-center justify-between gap-2">
        <span className="eyebrow-label">Assumptions</span>
        <Badge variant="outline">{derived ? "From stored request" : "Recorded with run"}</Badge>
      </div>
      <p className="mt-2 text-xs leading-5 text-muted-foreground">
        {derived
          ? "Read from the backtest request kept with this run's result; the run did not store its own copy."
          : "Cost and fill settings recorded when this run was created."}
      </p>
      {assumptions.costPreset ? (
        <p className="mt-2 text-xs text-muted-foreground" data-testid="run-assumption-preset">
          Preset: <span className="font-medium text-foreground">{assumptions.costPreset.name}</span> (version {assumptions.costPreset.version})
        </p>
      ) : null}
      <dl className="mt-3 grid gap-2">
        {buildExecutionAssumptionRows(assumptions).map((row) => (
          <div
            key={row.id}
            data-testid={`run-assumption-${row.id}`}
            className="grid gap-1 sm:grid-cols-[9rem_minmax(0,1fr)] sm:items-baseline"
          >
            <dt className="text-xs font-medium text-muted-foreground">{row.label}</dt>
            <dd className="text-sm text-foreground">{row.value}</dd>
          </div>
        ))}
      </dl>
    </section>
  );
}

export const RunExecutionAssumptionsPanel = memo(RunExecutionAssumptionsPanelComponent);
