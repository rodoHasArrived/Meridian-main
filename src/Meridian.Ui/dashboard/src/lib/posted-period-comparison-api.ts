import { getJson, type ApiRequestOptions } from "@/lib/api";
import { isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import { equalExactDecimals, subtractExactDecimals, sumExactDecimals } from "@/lib/exact-financial-value";

export interface PostedComparisonRange {
  periodId: string; label: string; periodStart: string; periodEnd: string;
  rangeStart: string; rangeEnd: string; isPartial: boolean; status: string;
}
export interface PostedComparisonLine {
  accountKey: string; accountName: string; accountType: string; symbol: string | null;
  financialAccountId: string | null;
  securityId?: string | null;
  currentDebit: string; currentCredit: string; currentBalance: string;
  priorDebit: string; priorCredit: string; priorBalance: string;
  change: string; percentChange: string | null;
  dimensions: Record<string, unknown> | null;
}
export interface PostedPeriodComparison {
  status: "Ready" | "Unavailable" | "Incompatible";
  reason: string | null; generatedAt: string; asOf: string;
  ledgerBookId: string; fundProfileId: string; bookName: string;
  accountingBasis: string; currency: string; accountingPolicyId: string; accountingPolicyVersion: string;
  current: PostedComparisonRange; baseline: PostedComparisonRange | null;
  lines: PostedComparisonLine[]; currentJournalIds: string[]; baselineJournalIds: string[];
  populationHash: string; dimensions: Record<string, unknown> | null;
  /** What the figures are: activity within each period, or cumulative balances at each period end. Absent from older hosts means Movements. */
  measure?: PostedComparisonMeasure;
  explanation?: PostedBalanceExplanation | null;
}
export type PostedComparisonMeasure = "Movements" | "ClosingBalances";
export interface PostedExplanationEvidence {
  evidenceId: string; uri: string; kind: string; sourceSystem: string;
  sourceReference: string | null; contentHash: string | null; retainedAtUtc: string;
  retainedBy: string; reviewStatus: string | null; reviewedBy: string | null;
  reviewedAtUtc: string | null; effectiveDate: string | null; evidenceVersion: number | null;
  subjectType: string | null; subjectId: string | null;
}
export interface PostedExplanationEntry {
  driverKey: string; journalEntryId: string; entryId: string; periodId: string; globalSequence: number;
  recordedAtUtc: string; effectiveDate: string; description: string;
  activityType: string | null; postingKind: string; ruleId: string | null; ruleVersion: string | null;
  sourceEventId: string | null; sourceJournalEntryId: string | null; securityId: string | null;
  symbol: string | null; financialAccountId: string | null;
  priorAmount: string; currentAmount: string; change: string; evidenceReferences: PostedExplanationEvidence[];
}
export interface PostedExplanationDriver {
  key: string; label: string; activityType: string | null; isClassified: boolean;
  priorAmount: string; currentAmount: string; change: string; entryCount: number; missingEvidenceCount: number;
}
export interface PostedBalanceExplanation {
  status: "Ready" | "Incomplete" | "Unavailable" | "StalePopulation";
  reason: string | null; engineVersion: string; accountKey: string; populationHash: string; explanationHash: string | null;
  measure: PostedComparisonMeasure;
  priorBalance: string | null; currentBalance: string | null; change: string | null;
  classifiedChange: string | null; unclassifiedChange: string | null; reconciliationResidual: string | null;
  arithmeticReconciled: boolean; evidenceVerification: "NotPerformed";
  missingEvidenceCount: number; unclassifiedEntryCount: number; cancelledInheritedEntryCount: number; totalEntryCount: number;
  drivers: PostedExplanationDriver[]; entries: PostedExplanationEntry[]; limitations: string[];
}
export interface PostedComparisonQuery {
  bookId: string; periodId: string; baselinePeriodId?: string | null; asOf?: string | null;
  accountingBasis?: string;
  dimensions?: Record<string, string>;
  /** Defaults to Movements on the server. */
  measure?: PostedComparisonMeasure;
  /** Explain one displayed account against exactly the population the operator inspected. */
  explainAccountKey?: string;
  expectedPopulationHash?: string;
}

export async function getPostedPeriodComparison(query: PostedComparisonQuery, options: ApiRequestOptions = {}): Promise<PostedPeriodComparison> {
  validateExplanationQuery(query);
  const params = new URLSearchParams(query.dimensions);
  if (query.baselinePeriodId) params.set("baselinePeriodId", query.baselinePeriodId);
  if (query.asOf) params.set("asOf", query.asOf);
  if (query.accountingBasis) params.set("accountingBasis", query.accountingBasis);
  if (query.measure) params.set("measure", query.measure);
  if (query.explainAccountKey) params.set("explainAccountKey", query.explainAccountKey);
  if (query.expectedPopulationHash) params.set("expectedPopulationHash", query.expectedPopulationHash);
  const suffix = params.toString();
  const result = await getJson<PostedPeriodComparison>(`/api/ledger/books/${encodeURIComponent(query.bookId)}/periods/${encodeURIComponent(query.periodId)}/comparison${suffix ? `?${suffix}` : ""}`, { ...options, allowDevelopmentFallback: false });
  return validatePostedPeriodComparison(result, query);
}

/** Also used when an injected comparison service is composed into the explanation workflow. */
export function validatePostedPeriodComparison(result: PostedPeriodComparison, query: PostedComparisonQuery): PostedPeriodComparison {
  validateExplanationQuery(query);
  const equalId = (left: string | undefined, right: string) => typeof left === "string" && left.toLowerCase() === right.toLowerCase();
  if (!result || !equalId(result.ledgerBookId, query.bookId) || !equalId(result.current?.periodId, query.periodId)
    || !["Ready", "Unavailable", "Incompatible"].includes(result.status)
    || (query.baselinePeriodId && result.baseline && !equalId(result.baseline.periodId, query.baselinePeriodId))) {
    throw new Error("The comparison response does not match the selected posted book and periods.");
  }
  if (query.accountingBasis && (typeof result.accountingBasis !== "string" || result.accountingBasis.toLowerCase() !== query.accountingBasis.toLowerCase())) {
    throw new Error("The comparison response does not match the selected accounting basis.");
  }
  // A host that ignored the measure would return movements; never show them as balances.
  if ((result.measure ?? "Movements") !== (query.measure ?? "Movements")) {
    throw new Error("The comparison response does not match the requested measure.");
  }
  if (query.asOf && (!Number.isFinite(Date.parse(query.asOf)) || Date.parse(result.asOf) !== Date.parse(query.asOf))) {
    throw new Error("The comparison response does not match the selected as-of cutoff.");
  }
  if (result.status === "Ready" && (!result.baseline || !result.currency || !result.populationHash || !Array.isArray(result.currentJournalIds) || !Array.isArray(result.baselineJournalIds) || !Array.isArray(result.lines)
    || result.lines.some((line) => ![line.currentDebit, line.currentCredit, line.currentBalance, line.priorDebit, line.priorCredit, line.priorBalance, line.change].every(isTaxDecimalText)
      || (line.percentChange !== null && !isTaxDecimalText(line.percentChange))))) {
    throw new Error("The comparison is missing exact amount or retained population evidence.");
  }
  if (result.status === "Ready" && Object.entries(query.dimensions ?? {}).some(([key, expected]) => {
    if (key === "externalGlDimensionValue") return !query.dimensions?.externalGlDimensionKey;
    const canonicalKey = key === "fundProfileId" ? "fundId" : key === "ledgerBookDimensionId" ? "bookId" : key.startsWith("dimension") && key.length > 9 ? key[9].toLowerCase() + key.slice(10) : key;
    const pairKey = key === "externalGlDimensionKey" ? expected : null;
    const actual = key.startsWith("externalGl.")
      ? (result.dimensions?.externalGlDimensions as Record<string, unknown> | undefined)?.[key.slice(11)]
      : pairKey ? (result.dimensions?.externalGlDimensions as Record<string, unknown> | undefined)?.[pairKey]
      : result.dimensions?.[canonicalKey];
    const expectedValue = pairKey ? query.dimensions?.externalGlDimensionValue : expected;
    return typeof actual !== "string" || typeof expectedValue !== "string" || actual.toLowerCase() !== expectedValue.trim().toLowerCase();
  })) {
    throw new Error("The comparison response does not match the selected dimension scope.");
  }
  if (query.explainAccountKey) validateExplanation(result, query);
  return result;
}

const nonempty = (value: unknown): value is string => typeof value === "string" && value.trim().length > 0;
const count = (value: unknown): value is number => typeof value === "number" && Number.isSafeInteger(value) && value >= 0;
const optionalText = (value: unknown) => value == null || typeof value === "string";
const zero = (value: string | null) => typeof value === "string" && /^-?0(?:\.0+)?$/.test(value);
const calendarDate = (value: unknown) => typeof value === "string" && /^\d{4}-\d{2}-\d{2}$/.test(value)
  && Number.isFinite(Date.parse(value)) && new Date(value).toISOString().slice(0, 10) === value;
const instant = (value: unknown) => typeof value === "string" && /T.*(?:Z|[+-]\d{2}:\d{2})$/i.test(value) && Number.isFinite(Date.parse(value));
const fingerprint = (value: unknown): value is string => typeof value === "string" && /^[a-f0-9]{64}$/.test(value);
const identity = (value: string | null | undefined) => value == null ? null : value.toLowerCase();

function validateExplanationQuery(query: PostedComparisonQuery): void {
  if ((query.explainAccountKey !== undefined) !== (query.expectedPopulationHash !== undefined)) {
    throw new Error("An account explanation requires both the selected account and its comparison population.");
  }
  if (query.explainAccountKey !== undefined && (!fingerprint(query.explainAccountKey) || !fingerprint(query.expectedPopulationHash))) {
    throw new Error("An account explanation requires canonical account and population fingerprints. Refresh the comparison.");
  }
}

function validateExplanation(result: PostedPeriodComparison, query: PostedComparisonQuery): void {
  const explanation = result.explanation;
  if (!explanation || !["Ready", "Incomplete", "Unavailable", "StalePopulation"].includes(explanation.status)) {
    throw new Error("This host did not return a supported account explanation. The comparison remains available.");
  }
  if (explanation.accountKey !== query.explainAccountKey || explanation.measure !== (query.measure ?? "Movements")
    || !nonempty(explanation.engineVersion) || typeof explanation.populationHash !== "string"
    || explanation.evidenceVerification !== "NotPerformed" || typeof explanation.arithmeticReconciled !== "boolean"
    || ![explanation.missingEvidenceCount, explanation.unclassifiedEntryCount, explanation.cancelledInheritedEntryCount, explanation.totalEntryCount].every(count)
    || !Array.isArray(explanation.drivers) || !Array.isArray(explanation.entries) || !Array.isArray(explanation.limitations)
    || !explanation.limitations.every(item => typeof item === "string") || !optionalText(explanation.reason)) {
    throw new Error("The explanation is missing supported account, calculation, or evidence status information.");
  }
  const totals = [explanation.priorBalance, explanation.currentBalance, explanation.change,
    explanation.classifiedChange, explanation.unclassifiedChange, explanation.reconciliationResidual];
  if (explanation.status === "Unavailable" || explanation.status === "StalePopulation") {
    if (totals.some(value => value !== null) || explanation.drivers.length || explanation.entries.length
      || explanation.arithmeticReconciled || !nonempty(explanation.reason)) {
      throw new Error("An unavailable explanation returned unsupported financial figures.");
    }
    return;
  }
  if (result.status !== "Ready" || result.populationHash !== query.expectedPopulationHash
    || explanation.populationHash !== query.expectedPopulationHash) {
    throw new Error("The posted population changed. Refresh the comparison before explaining the change.");
  }
  const matches = result.lines.filter(line => line.accountKey === explanation.accountKey);
  if (matches.length !== 1 || !fingerprint(explanation.explanationHash) || !totals.every(isTaxDecimalText)
    || explanation.priorBalance !== matches[0].priorBalance || explanation.currentBalance !== matches[0].currentBalance
    || explanation.change !== matches[0].change || explanation.totalEntryCount !== explanation.entries.length
    || explanation.totalEntryCount > 2000
    || (explanation.arithmeticReconciled && !zero(explanation.reconciliationResidual))
    || (explanation.status === "Ready" && (!explanation.arithmeticReconciled || explanation.unclassifiedEntryCount > 0))) {
    throw new Error("The explanation does not match the displayed exact amounts or retained source coverage.");
  }
  if (explanation.drivers.some(driver => !driver || !nonempty(driver.key) || !nonempty(driver.label)
    || !optionalText(driver.activityType) || typeof driver.isClassified !== "boolean"
    || ![driver.priorAmount, driver.currentAmount, driver.change].every(isTaxDecimalText)
    || !count(driver.entryCount) || !count(driver.missingEvidenceCount))
    || new Set(explanation.drivers.map(driver => driver.key)).size !== explanation.drivers.length) {
    throw new Error("The explanation contains incomplete or ambiguous recorded drivers.");
  }
  const driverKeys = new Set(explanation.drivers.map(driver => driver.key));
  const currentJournalIds = new Set(result.currentJournalIds.map(value => value.toLowerCase()));
  const baselineJournalIds = new Set(result.baselineJournalIds.map(value => value.toLowerCase()));
  const journalIds = new Set([...currentJournalIds, ...baselineJournalIds]);
  if (explanation.entries.some(entry => !entry || !driverKeys.has(entry.driverKey)
    || ![entry.journalEntryId, entry.entryId, entry.periodId, entry.postingKind].every(nonempty)
    || !journalIds.has(entry.journalEntryId.toLowerCase()) || !count(entry.globalSequence)
    || !instant(entry.recordedAtUtc) || !calendarDate(entry.effectiveDate) || typeof entry.description !== "string"
    || Date.parse(entry.recordedAtUtc) > Date.parse(result.asOf)
    || ![entry.activityType, entry.ruleId, entry.ruleVersion, entry.sourceEventId, entry.sourceJournalEntryId, entry.securityId, entry.symbol, entry.financialAccountId].every(optionalText)
    || identity(entry.securityId) !== identity(matches[0].securityId)
    || identity(entry.financialAccountId) !== identity(matches[0].financialAccountId)
    // A canonical security tolerates ticker renames; a legacy ticker is exact account identity.
    || (matches[0].securityId == null && entry.symbol !== matches[0].symbol)
    || ![entry.priorAmount, entry.currentAmount, entry.change].every(isTaxDecimalText)
    || (!zero(entry.currentAmount) && (!currentJournalIds.has(entry.journalEntryId.toLowerCase())
      || (explanation.measure === "Movements" && identity(entry.periodId) !== identity(result.current.periodId))))
    || (!zero(entry.priorAmount) && (!baselineJournalIds.has(entry.journalEntryId.toLowerCase())
      || (explanation.measure === "Movements" && identity(entry.periodId) !== identity(result.baseline!.periodId))))
    || !Array.isArray(entry.evidenceReferences) || entry.evidenceReferences.some(evidence => !validEvidence(evidence)))
    // The engine retains each immutable line once, regardless of period or GUID serialization casing.
    || new Set(explanation.entries.map(entry => identity(entry.entryId))).size !== explanation.entries.length) {
    throw new Error("The explanation contains incomplete, duplicate, or out-of-population posting evidence.");
  }
  const driverCounts = new Map<string, number>();
  const missingCounts = new Map<string, number>();
  for (const entry of explanation.entries) {
    driverCounts.set(entry.driverKey, (driverCounts.get(entry.driverKey) ?? 0) + 1);
    if (entry.evidenceReferences.length === 0) missingCounts.set(entry.driverKey, (missingCounts.get(entry.driverKey) ?? 0) + 1);
  }
  if (explanation.drivers.some(driver => (driverCounts.get(driver.key) ?? 0) !== driver.entryCount
      || (missingCounts.get(driver.key) ?? 0) !== driver.missingEvidenceCount)
    || explanation.drivers.reduce((total, driver) => total + (driver.isClassified ? 0 : driver.entryCount), 0) !== explanation.unclassifiedEntryCount
    || [...missingCounts.values()].reduce((total, value) => total + value, 0) !== explanation.missingEvidenceCount) {
    throw new Error("The recorded driver counts do not match the retained posting population.");
  }
  validateExplanationArithmetic(explanation);
}

/** Admission only: inconsistent server figures are refused, never replaced by browser calculations. */
function validateExplanationArithmetic(explanation: PostedBalanceExplanation): void {
  const byDriver = new Map<string, PostedExplanationEntry[]>();
  for (const entry of explanation.entries) {
    const entries = byDriver.get(entry.driverKey) ?? [];
    entries.push(entry);
    byDriver.set(entry.driverKey, entries);
    if (!equalExactDecimals(entry.change, subtractExactDecimals(entry.currentAmount, entry.priorAmount))) {
      throw new Error("The explanation contains inconsistent exact posting arithmetic. Refresh the comparison.");
    }
  }
  for (const driver of explanation.drivers) {
    const entries = byDriver.get(driver.key) ?? [];
    const classified = nonempty(driver.activityType);
    const expectedKey = classified ? `activity:${driver.activityType}` : "unclassified";
    if (driver.isClassified !== classified || driver.key !== expectedKey
      || (driver.activityType !== null && driver.activityType !== driver.activityType?.trim())
      || entries.some(entry => entry.activityType !== driver.activityType)) {
      throw new Error("The explanation's recorded classification does not match its retained activity metadata.");
    }
    if (!equalExactDecimals(driver.priorAmount, sumExactDecimals(entries.map(entry => entry.priorAmount)))
      || !equalExactDecimals(driver.currentAmount, sumExactDecimals(entries.map(entry => entry.currentAmount)))
      || !equalExactDecimals(driver.change, sumExactDecimals(entries.map(entry => entry.change)))
      || !equalExactDecimals(driver.change, subtractExactDecimals(driver.currentAmount, driver.priorAmount))) {
      throw new Error("The explanation contains inconsistent exact driver arithmetic. Refresh the comparison.");
    }
  }
  const classified = sumExactDecimals(explanation.drivers.filter(driver => driver.isClassified).map(driver => driver.change));
  const unclassified = sumExactDecimals(explanation.drivers.filter(driver => !driver.isClassified).map(driver => driver.change));
  const statedComponents = sumExactDecimals([explanation.classifiedChange!, explanation.unclassifiedChange!, explanation.reconciliationResidual!]);
  if (!equalExactDecimals(explanation.change, subtractExactDecimals(explanation.currentBalance, explanation.priorBalance))
    || !equalExactDecimals(explanation.classifiedChange, classified)
    || !equalExactDecimals(explanation.unclassifiedChange, unclassified)
    || !equalExactDecimals(explanation.change, statedComponents)
    || explanation.arithmeticReconciled !== equalExactDecimals(explanation.reconciliationResidual, "0")) {
    throw new Error("The explanation contains inconsistent exact bridge arithmetic. Refresh the comparison.");
  }
}

function validEvidence(evidence: PostedExplanationEvidence): boolean {
  return Boolean(evidence) && [evidence.evidenceId, evidence.uri, evidence.kind, evidence.sourceSystem, evidence.retainedBy].every(nonempty)
    && instant(evidence.retainedAtUtc)
    && [evidence.sourceReference, evidence.contentHash, evidence.reviewStatus, evidence.reviewedBy, evidence.subjectType, evidence.subjectId].every(optionalText)
    && (evidence.reviewedAtUtc == null || instant(evidence.reviewedAtUtc))
    && (evidence.effectiveDate == null || calendarDate(evidence.effectiveDate))
    && (evidence.evidenceVersion == null || count(evidence.evidenceVersion));
}

/** Freeze the resolved baseline and read cutoff, including when the first comparison used defaults. */
export function postedExplanationQuery(comparison: PostedPeriodComparison, accountKey: string, dimensions: Record<string, string> = {}): PostedComparisonQuery {
  if (comparison.status !== "Ready" || !comparison.baseline || !comparison.populationHash
    || !comparison.lines.some(line => line.accountKey === accountKey)) {
    throw new Error("Load a complete comparison before selecting an account to explain.");
  }
  return { bookId: comparison.ledgerBookId, periodId: comparison.current.periodId,
    baselinePeriodId: comparison.baseline.periodId, asOf: comparison.asOf,
    accountingBasis: comparison.accountingBasis, measure: comparison.measure ?? "Movements", dimensions,
    explainAccountKey: accountKey, expectedPopulationHash: comparison.populationHash };
}

/** The receipt retains server decimals and statuses; admission checks never replace or certify them. */
export function serializePostedExplanationReceipt(query: PostedComparisonQuery, result: PostedPeriodComparison): string {
  validatePostedPeriodComparison(result, query);
  if (result.explanation?.status !== "Ready" && result.explanation?.status !== "Incomplete") {
    throw new Error("A supported, population-bound explanation is required before exporting its receipt.");
  }
  return `${JSON.stringify({ schema: "meridian.posted-balance-explanation-receipt", schemaVersion: 1,
    evidenceScope: "Calculated read-only analysis; independent evidence verification not performed.", request: query, response: result }, null, 2)}\n`;
}
