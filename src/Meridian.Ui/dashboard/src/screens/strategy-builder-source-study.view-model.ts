// Decisions for the source comparison study: the tolerance input, and the words that say how far
// the sources agree. No scores: every statement is a count or a sign taken from the response.
import { formatCount, formatDecimal, formatNumber, pluralizeCount } from "@/lib/format";
import type {
  StrategyBuilderProviderComparison,
  StrategyBuilderProviderDifferenceCause,
  StrategyBuilderProviderRun,
  StrategyBuilderProviderSensitivityResponse
} from "@/types";
import { parseNumberText } from "@/screens/strategy-builder-screen.view-model";

export const DEFAULT_PRICE_TOLERANCE_BASIS_POINTS = "10";
export const MAX_PRICE_TOLERANCE_BASIS_POINTS = 10_000;

/** Omission means every stored source. An empty explicit list must never widen a request. */
export function planSources(text: string | null): { sources?: string[]; error: string | null } {
  if (text === null) return { error: null };
  const sources = text.split(/\r?\n/).map(name => name.trim()).filter(Boolean);
  const distinct = new Set(sources.map(name => name.toUpperCase()));
  if (distinct.size !== sources.length) return { error: "Enter each source only once." };
  if (sources.length < 2 || sources.length > 6) return { error: "Choose two to six distinct sources." };
  return { sources, error: null };
}

export function priceFindings(pair: StrategyBuilderProviderComparison) {
  const missing = pair.prices.some(price => price.sharedDays === 0);
  const uneven = pair.prices.some(price => price.onlyInFirst > 0 || price.onlyInSecond > 0);
  const disputed = pair.prices.some(price => price.disputedDays > 0);
  const labels = [
    !pair.prices.length && "Price comparison unavailable",
    missing && "No shared closes for at least one instrument",
    uneven && "One-sided dates",
    disputed && "Disputed closes"
  ].filter(Boolean);
  return { disputed, coverageGap: !pair.prices.length || missing || uneven, label: labels.join(" · ") || "No reported close disputes on matching dates" };
}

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
  EarlierDifference: "No disputed close flagged that day. Inspect prior days and other prices."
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

/** A signed amount that never rounds a small difference away to zero. */
export const signedExact = (value: number | null | undefined) => formatNumber(value, {
  signed: true, minimumFractionDigits: 2, maximumFractionDigits: 6,
  notation: value && Math.abs(value) < 0.000001 ? "scientific" : "standard"
});

/** One pair of sources in words. */
export function agreementSummary(comparison: StrategyBuilderProviderComparison): AgreementSummary {
  const sign = (comparison.netPnlSignDiffers ? " One run made money and the other lost it." : "")
    + (comparison.ruleContributionSignDiffers ? " The rules added value on one source and cost it on the other." : "");
  const result = decisionSummary(comparison);
  return sign ? { ...result, tone: "danger", detail: result.detail + sign } : result;
}

function decisionSummary(comparison: StrategyBuilderProviderComparison): AgreementSummary {
  const { first, second } = comparison;
  const difference = `${second}'s net P&L is ${signedAmount(comparison.netPnlDifference)} against ${first}'s.`;
  if (comparison.agreement === "Identical") {
    if (!comparison.impact || comparison.impact.needsReview || !comparison.sharedEntries) {
      return {
        label: "Similar ending P&L",
        tone: "warning",
        detail: `Entry and exit decisions match. The net results differ by less than 0.01. Check the equity and fill evidence below.`
      };
    }
    return {
      label: "Matching decisions, similar P&L",
      tone: priceFindings(comparison).coverageGap || priceFindings(comparison).disputed ? "warning" : "success",
      detail: `Both runs entered the same ${pluralizeCount(comparison.sharedEntries, "trade")} on the same days. Net P&L differs by less than 0.01.`
    };
  }
  if (comparison.agreement === "SameTradesDifferentResult") {
    return {
      label: "Same trades, different result",
      tone: "warning",
      detail: `Both runs entered the same ${pluralizeCount(comparison.sharedEntries, "trade")} on the same days. ${difference}`
    };
  }
  const parts = [
    `${formatCount(comparison.sharedEntries)} entered by both`,
    `${formatCount(comparison.onlyInFirst)} only on ${first}`,
    `${formatCount(comparison.onlyInSecond)} only on ${second}`
  ];
  if (comparison.exitDifferences > 0) parts.push(`${formatCount(comparison.exitDifferences)} shared but exited differently`);
  return {
    label: "Different trades",
    tone: "warning",
    detail: `Trades: ${parts.join(", ")}. ${difference}`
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
      detail: `${ran} of ${runs.length} source runs completed. No pair was compared. This says nothing about whether another source would agree.`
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
    return { tone: "warning", title: "The sources trade differently", detail: `Across ${pairs} of sources, at least one entry or exit differed.` };
  }
  if (comparisons.some((comparison) => comparison.agreement === "SameTradesDifferentResult")) {
    return { tone: "warning", title: "Same decisions, different P&L", detail: `Across ${pairs} of sources entry and exit decisions match but net results differ. Check marks, fills and commissions.` };
  }
  if (comparisons.some((pair) => pair.impact?.needsReview)) {
    return { tone: "warning", title: "Similar ending P&L needs a closer look", detail: "Check the equity path, drawdown, fill differences and missing observations for each pair." };
  }
  if (ran < runs.length || comparisons.some((pair) => !pair.impact || !pair.sharedEntries)) {
    return { tone: "info", title: "Limited comparison", detail: "Check for missing runs, absent path evidence or a strategy that never traded." };
  }
  if (comparisons.some(pair => priceFindings(pair).coverageGap || priceFindings(pair).disputed)) {
    return { tone: "warning", title: "Matching decisions, check the price evidence", detail: "Net results differ by less than 0.01 per pair. Review disputed closes and missing dates separately." };
  }
  return { tone: "success", title: "The measured outcomes agree", detail: `Across ${pairs} of sources the decisions match and net differences are below 0.01. No path or fill review was flagged. Agreement does not make either source right.` };
}
