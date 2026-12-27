// Reads the pre-trade risk evidence an order keeps on its audit entry. An admitted order keeps the
// verdict and every rule evaluated under `risk.` keys. A refused or parked one keeps only the rules
// that raised something, under `violation.` keys. The ticket's own refusal carries the same facts.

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
  /** What the rule said, when it raised something. */
  message?: string | null;
}

export interface RiskChecksView {
  /** Approved, ApprovedWithWarnings, or NotEvaluated when no validator ran. */
  decision: string;
  /** False when no validator ran, so there is no risk evidence at all. */
  evaluated: boolean;
  /** False when a validator decided without saying which rules it ran. */
  rulesReported: boolean;
  rules: RiskCheckRow[];
  /** True when the order was refused or parked, so `rules` holds only those that raised something. */
  refused?: boolean;
  /** Rules that passed with a figure, passed without one, and had nothing to check. */
  summary: string;
}

const RISK_PREFIX = "risk.";
const VIOLATION_KEY = /^violation\.(\d+)\.(rule|code|message|severity|observed|limit|measure)$/;
const RULE_KEY = /^risk\.rule\.(\d+)\.(name|outcome|code|observed|limit|measure)$/;

/** True for the metadata keys this view replaces, so the raw list does not repeat them. */
export function isRiskEvidenceKey(key: string): boolean {
  return key.startsWith(RISK_PREFIX) || key.startsWith("violation.") || key === "decisionSource";
}

/** The rules named on a refusal's audit entry, so a list can be filtered by them. */
export function refusingRules(metadata: Record<string, string> | null | undefined): string[] {
  const refusal = readRefusal(metadata);
  return refusal ? [...new Set(refusal.rules.filter((rule) => rule.outcome !== "Flagged").map((rule) => rule.name))] : [];
}

/** The risk evidence on an audit entry, or null when the entry carries none. */
export function readRiskChecks(metadata: Record<string, string> | null | undefined): RiskChecksView | null {
  const decision = metadata?.["risk.decision"];
  if (!metadata || !decision) return readRefusal(metadata);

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

function readRefusal(metadata: Record<string, string> | null | undefined): RiskChecksView | null {
  if (!metadata) return null;
  const byIndex = new Map<number, Partial<Record<string, string>>>();
  for (const [key, value] of Object.entries(metadata)) {
    const match = VIOLATION_KEY.exec(key);
    if (match) byIndex.set(Number(match[1]), { ...byIndex.get(Number(match[1])), [match[2]]: value });
  }
  if (byIndex.size === 0) return null;
  return refusalView(metadata.decision ?? "Rejected", [...byIndex.entries()].sort(([left], [right]) => left - right)
    .map(([, fields]) => ({
      ruleName: fields.rule, code: fields.code, message: fields.message, severity: fields.severity, measure: fields.measure,
      observedValue: parseFiniteNumber(fields.observed), limitValue: parseFiniteNumber(fields.limit)
    })));
}

export interface RiskFinding {
  ruleName?: string | null; code?: string | null; message?: string | null; severity?: string | null;
  measure?: string | null; observedValue?: number | null; limitValue?: number | null;
}

/** One view of a refusal, whether it came from the audit trail or straight back to the ticket. */
export function refusalView(decision: string, findings: RiskFinding[]): RiskChecksView {
  const parked = decision === "Escalated";
  const rules = findings.map((finding, index): RiskCheckRow => ({
    index,
    name: finding.ruleName || `Rule ${index + 1}`,
    outcome: findingOutcome(finding, parked),
    code: finding.code ?? null,
    observed: finding.observedValue ?? null,
    limit: finding.limitValue ?? null,
    measure: finding.measure ?? null,
    message: finding.message ?? null
  }));
  const stopped = rules.filter((rule) => rule.outcome !== "Flagged").length;
  const flagged = rules.length - stopped;
  return {
    decision, evaluated: true, rulesReported: rules.length > 0, refused: true, rules,
    summary: `${stopped === 0 ? "No single rule is recorded as stopping this order" : parked ? `${count(stopped, "rule")} sent this order for approval` : `${count(stopped, "rule")} stopped this order`}${
      flagged > 0 ? `, and ${flagged} more raised a warning` : ""}. Figures are as measured at that moment. Rules that passed are not listed.`
  };
}

function findingOutcome(finding: RiskFinding, parked: boolean): string {
  if (finding.severity === "Info" || finding.severity === "Warning") return "Flagged";
  // A rule that could not measure the order refuses it without a breach.
  if (/UNMEASURABLE$|_EVALUATION_FAILED$/.test(finding.code ?? "")) return "NotMeasured";
  return parked ? "Escalated" : "Refused";
}

/** A recorded figure as a number; null when the rule left none or it is not a number. */
function parseFiniteNumber(text: string | undefined): number | null {
  if (text === undefined || text.trim() === "") return null;
  const value = Number(text);
  return Number.isFinite(value) ? value : null;
}

const count = (value: number, noun: string) => `${value} ${noun}${value === 1 ? "" : "s"}`;
