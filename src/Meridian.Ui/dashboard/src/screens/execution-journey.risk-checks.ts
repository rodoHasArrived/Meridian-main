// Reads the pre-trade risk evidence an admitted order keeps on its submission audit entry: the
// verdict, and for each rule evaluated its outcome and the figures it reported.

export interface RiskCheckRow {
  index: number;
  name: string;
  /** PascalCase outcome as recorded: Passed, NotApplicable, Flagged, ... */
  outcome: string;
  code: string | null;
  /** Null when the rule reported no figure. That is "not reported", never zero. */
  observed: number | null;
  limit: number | null;
  measure: string | null;
}

export interface RiskChecksView {
  /** Approved, ApprovedWithWarnings, or NotEvaluated when no validator ran. */
  decision: string;
  /** False when no validator ran, so there is no risk evidence at all. */
  evaluated: boolean;
  /** False when a validator decided without saying which rules it ran. */
  rulesReported: boolean;
  rules: RiskCheckRow[];
  /** Rules that passed with a figure, passed without one, and had nothing to check. */
  summary: string;
}

const RISK_PREFIX = "risk.";
const RULE_KEY = /^risk\.rule\.(\d+)\.(name|outcome|code|observed|limit|measure)$/;

/** True for the metadata keys this view replaces, so the raw list does not repeat them. */
export function isRiskEvidenceKey(key: string): boolean {
  return key.startsWith(RISK_PREFIX);
}

/** The risk evidence on an audit entry, or null when the entry carries none. */
export function readRiskChecks(metadata: Record<string, string> | null | undefined): RiskChecksView | null {
  const decision = metadata?.["risk.decision"];
  if (!metadata || !decision) return null;

  const byIndex = new Map<number, Partial<Record<string, string>>>();
  for (const [key, value] of Object.entries(metadata)) {
    const match = RULE_KEY.exec(key);
    if (!match) continue;
    const index = Number(match[1]);
    byIndex.set(index, { ...byIndex.get(index), [match[2]]: value });
  }

  const rules: RiskCheckRow[] = [...byIndex.entries()]
    .sort(([left], [right]) => left - right)
    .map(([index, fields]) => ({
      index,
      name: fields.name ?? `Rule ${index + 1}`,
      outcome: fields.outcome ?? "Unknown",
      code: fields.code ?? null,
      observed: parseFiniteNumber(fields.observed),
      limit: parseFiniteNumber(fields.limit),
      measure: fields.measure ?? null
    }));

  const evaluated = decision !== "NotEvaluated";
  const rulesReported = evaluated && metadata["risk.rules.evaluated"] !== "NotReported" && rules.length > 0;
  return { decision, evaluated, rulesReported, rules, summary: summarize(evaluated, rulesReported, rules) };
}

function summarize(evaluated: boolean, rulesReported: boolean, rules: RiskCheckRow[]): string {
  if (!evaluated) return "No pre-trade risk validator ran for this order. Its admission carries no risk evidence.";
  if (!rulesReported) return "Pre-trade risk admitted this order, but the validator did not report which rules it ran.";

  const measured = rules.filter((rule) => rule.outcome !== "NotApplicable" && rule.observed !== null).length;
  const notApplicable = rules.filter((rule) => rule.outcome === "NotApplicable").length;
  const unquantified = rules.length - measured - notApplicable;
  const parts = [`${count(measured, "rule")} reported a figure`];
  if (unquantified > 0) parts.push(`${count(unquantified, "rule")} decided without reporting one`);
  if (notApplicable > 0) parts.push(`${count(notApplicable, "rule")} had no limit configured or did not apply`);
  return `${count(rules.length, "rule")} evaluated when this order was admitted: ${parts.join(", ")}. Figures are as measured at that moment.`;
}

/** A recorded figure as a number; null when the rule left none or it is not a number. */
function parseFiniteNumber(text: string | undefined): number | null {
  if (text === undefined || text.trim() === "") return null;
  const value = Number(text);
  return Number.isFinite(value) ? value : null;
}

const count = (value: number, noun: string) => `${value} ${noun}${value === 1 ? "" : "s"}`;
