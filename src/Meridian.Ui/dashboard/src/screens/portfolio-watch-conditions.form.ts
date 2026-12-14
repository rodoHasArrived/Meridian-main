// Pure editor state for portfolio watch conditions. Ranges and units come from the host's metric
// catalog, so the browser never keeps its own copy of what a metric accepts; the host re-validates.
import type {
  PortfolioWatchConditionDefinition,
  PortfolioWatchConditionRevision,
  PortfolioWatchMetricDescriptor
} from "@/types/portfolio-watch-conditions";

export interface WatchConditionForm {
  visibility: "personal" | "shared";
  name: string;
  metric: string;
  comparator: "above" | "below";
  threshold: string;
  symbol: string;
  note: string;
  reason: string;
}

export const EMPTY_WATCH_CONDITION_FORM: WatchConditionForm = {
  visibility: "personal",
  name: "",
  metric: "",
  comparator: "above",
  threshold: "",
  symbol: "",
  note: "",
  reason: ""
};

export function formFromRevision(revision: PortfolioWatchConditionRevision, visibility: string): WatchConditionForm {
  const definition = revision.definition;
  return {
    visibility: visibility === "shared" ? "shared" : "personal",
    name: definition.name,
    metric: definition.metric,
    comparator: definition.comparator === "below" ? "below" : "above",
    threshold: String(definition.threshold),
    symbol: definition.symbol ?? "",
    note: definition.note ?? "",
    reason: ""
  };
}

export function unitLabel(unit: string | undefined): string {
  switch (unit) {
    case "percent": return "percent of gross (0 to 100)";
    case "count": return "positions";
    case "money": return "base currency, at cost basis";
    default: return "";
  }
}

export type ParsedWatchCondition =
  | { ok: true; definition: PortfolioWatchConditionDefinition; reason: string }
  | { ok: false; problems: string[] };

/**
 * Turns the editor into a definition, or lists what to fix. Amounts accept thousands separators and a
 * trailing `%` for percentages; anything else that is not a plain number is refused rather than guessed.
 */
export function parseWatchConditionForm(
  form: WatchConditionForm,
  metrics: PortfolioWatchMetricDescriptor[],
  options: { requireReason: boolean }
): ParsedWatchCondition {
  const problems: string[] = [];
  const name = form.name.trim();
  if (!name) problems.push("Give the condition a name.");
  else if (name.length > 80) problems.push("Keep the name to 80 characters.");

  const descriptor = metrics.find(metric => metric.metric === form.metric);
  if (!descriptor) problems.push("Choose what to watch.");

  const raw = form.threshold.trim().replace(/,/g, "").replace(/%$/, "").trim();
  const threshold = raw === "" || !/^-?\d+(\.\d+)?$/.test(raw) ? Number.NaN : Number(raw);
  if (Number.isNaN(threshold)) {
    problems.push("Enter the threshold as a number.");
  } else if (descriptor) {
    if (descriptor.minimumThreshold !== null && threshold < descriptor.minimumThreshold)
      problems.push(`${descriptor.label} thresholds start at ${descriptor.minimumThreshold}.`);
    if (descriptor.maximumThreshold !== null && threshold > descriptor.maximumThreshold)
      problems.push(`${descriptor.label} thresholds go up to ${descriptor.maximumThreshold}.`);
    if (descriptor.unit === "count" && !Number.isInteger(threshold))
      problems.push("A position count threshold must be a whole number.");
  }

  const symbol = form.symbol.trim().toUpperCase();
  if (symbol && descriptor && !descriptor.allowsSymbol)
    problems.push(`${descriptor.label} covers the whole portfolio; remove the symbol.`);

  const note = form.note.trim();
  if (note.length > 500) problems.push("Keep the note to 500 characters.");

  const reason = form.reason.trim();
  if (options.requireReason && !reason) problems.push("Say why you are saving this change.");

  if (problems.length > 0) return { ok: false, problems };
  return {
    ok: true,
    reason,
    definition: {
      name,
      metric: descriptor!.metric,
      comparator: form.comparator,
      threshold,
      symbol: symbol || null,
      action: "flag-for-investigation",
      note: note || null
    }
  };
}
