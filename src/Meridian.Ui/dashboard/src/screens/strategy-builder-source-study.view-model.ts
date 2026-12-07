// Decisions for the source comparison study: the tolerance input, and the words that say how far
// the sources agree. No scores: every statement is a count or a sign taken from the response.
import { formatCount, formatDecimal, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderProviderComparison,
  StrategyBuilderProviderDifferenceCause,
  StrategyBuilderProviderRun,
  StrategyBuilderProviderSensitivityResponse
} from "@/types";
import { parseNumberText } from "@/screens/strategy-builder-screen.view-model";

export const DEFAULT_PRICE_TOLERANCE_BASIS_POINTS = "10";
export const MAX_PRICE_TOLERANCE_BASIS_POINTS = 10_000;

export interface TolerancePlan {
  /** The tolerance to send; null while the text is not a usable number. */
  basisPoints: number | null;
  error: string | null;
}

export function parsePriceTolerance(text: string): TolerancePlan {
  const value = parseNumberText(text.trim());
  if (value === null) return { basisPoints: null, error: "Enter the tolerance as a number of basis points." };
  if (value < 0 || value > MAX_PRICE_TOLERANCE_BASIS_POINTS) {
    return { basisPoints: null, error: `The tolerance must be between 0 and ${MAX_PRICE_TOLERANCE_BASIS_POINTS} basis points.` };
  }
  return { basisPoints: value, error: null };
}

export const CAUSE_LABELS: Record<StrategyBuilderProviderDifferenceCause, string> = {
  PriceDisputedThatDay: "Their closes differ by more than the tolerance",
  BarMissingThatDay: "One has a bar and the other does not",
  EarlierDifference: "Their closes agree; the difference is from an earlier day or that day's other prices"
};

export function describeRunStatus(run: StrategyBuilderProviderRun): string {
  if (run.status === "Ran") return "Ran";
  if (run.status === "IncompleteCoverage") return `Not run: no bars for ${run.missingSymbols.join(", ")}`;
  return run.error ? `Refused: ${run.error}` : "Refused";
}

type Tone = "success" | "warning" | "danger";

export interface AgreementSummary {
  label: string;
  tone: Tone;
  detail: string;
}

const signedAmount = (value: number) => formatDecimal(value, 2, { signed: true });

/** One pair of sources in words. */
export function agreementSummary(comparison: StrategyBuilderProviderComparison): AgreementSummary {
  const { first, second } = comparison;
  const difference = `${second}'s net P&L is ${signedAmount(comparison.netPnlDifference)} against ${first}'s.`;
  if (comparison.agreement === "Identical") {
    return {
      label: "Same trades, same result",
      tone: "success",
      detail: `Both runs entered the same ${pluralizeCount(comparison.sharedEntries, "trade")} on the same days and ended with the same net P&L.`
    };
  }
  if (comparison.agreement === "SameTradesDifferentResult") {
    return {
      label: "Same trades, different result",
      tone: "warning",
      detail: `Both runs entered the same ${pluralizeCount(comparison.sharedEntries, "trade")} on the same days, at different prices. ${difference}`
    };
  }
  const parts = [
    `${formatCount(comparison.sharedEntries)} entered by both`,
    `${formatCount(comparison.onlyInFirst)} only on ${first}`,
    `${formatCount(comparison.onlyInSecond)} only on ${second}`
  ];
  if (comparison.exitDifferences > 0) parts.push(`${formatCount(comparison.exitDifferences)} shared but exited differently`);
  const sign = comparison.netPnlSignDiffers
    ? " One run made money and the other lost it."
    : comparison.ruleContributionSignDiffers
      ? " The rules added value on one source and cost it on the other."
      : "";
  return {
    label: "Different trades",
    tone: comparison.netPnlSignDiffers || comparison.ruleContributionSignDiffers ? "danger" : "warning",
    detail: `Trades: ${parts.join(", ")}. ${difference}${sign}`
  };
}

export interface SourceStudyHeadline {
  tone: "info" | "success" | "warning" | "danger";
  title: string;
  detail: string;
}

/** The study in one statement: whether there was anything to compare, and the worst disagreement found. */
export function sourceStudyHeadline(result: StrategyBuilderProviderSensitivityResponse): SourceStudyHeadline {
  const runs = result.runs ?? [];
  const comparisons = result.comparisons ?? [];
  const ran = runs.filter((run) => run.status === "Ran").length;
  if (comparisons.length === 0) {
    return {
      tone: "info",
      title: "Nothing to compare",
      detail: runs.length <= 1
        ? "Only one source was run. This says nothing about whether another source would agree."
        : `${pluralizeCount(runs.length, "source")} hold bars, and ${ran === 1 ? "only one holds" : `${formatCount(ran)} hold`} every instrument, so no two runs could be set against each other.`
    };
  }
  const pairs = pluralizeCount(comparisons.length, "pair");
  if (comparisons.some((comparison) => comparison.netPnlSignDiffers)) {
    return { tone: "danger", title: "The result changes sign with the source", detail: `Across ${pairs} of sources, at least one run made money where another lost it. Check below whether the sources dispute prices or simply hold different days.` };
  }
  if (comparisons.some((comparison) => comparison.ruleContributionSignDiffers)) {
    return { tone: "danger", title: "Whether the rules add value depends on the source", detail: `Across ${pairs} of sources, the rules' contribution over the baseline is positive on one and negative on another.` };
  }
  if (comparisons.some((comparison) => comparison.agreement === "DifferentTrades")) {
    return { tone: "warning", title: "The sources trade differently", detail: `Across ${pairs} of sources, at least one trade was made on one source and not on another. The result keeps its sign.` };
  }
  if (comparisons.some((comparison) => comparison.agreement === "SameTradesDifferentResult")) {
    return { tone: "warning", title: "Same trades, different prices", detail: `Across ${pairs} of sources the trades are the same and the results differ only through the prices filled and marked at.` };
  }
  return { tone: "success", title: "The sources agree", detail: `Across ${pairs} of sources the trades and the net P&L are the same. Agreement does not make either source right.` };
}
