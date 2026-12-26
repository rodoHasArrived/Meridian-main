import { apiGetJson, apiPostJson, type ApiRequestOptions } from "@/lib/api";
import { validAmount, validRun } from "@/lib/reporting-income-comparison-api";
import type { IncomeComparisonRun } from "@/types/reporting-income-comparison";
import type {
  CorrectionProposal, CorrectionSimulation, FinancialContribution, FinancialDependencies, FinancialMeasure,
  FinancialMovement, FinancialMovementRequest, FinancialReference, FinancialSupport, ImpactDecision, ImpactRegister,
  ImpactRegistration, ImpactRevision, JournalCandidates, JournalIdentity
} from "@/types/reporting-financial-impact";

const movements = "/api/fund-structure/reporting/movements";
const impact = "/api/fund-structure/reporting/impact";
function scoped(signal: AbortSignal): ApiRequestOptions {
  return { signal, allowDevelopmentFallback: false, requireCompleteResponse: true };
}

function text(value: unknown): value is string {
  return typeof value === "string" && !!value.trim();
}
function check(condition: unknown): asserts condition {
  if (!condition) throw new Error("The response does not match the requested financial evidence.");
}
function strings(value: unknown): value is string[] {
  return Array.isArray(value) && value.every(text);
}
function validMeasure(item: FinancialMeasure) {
  return item && [item.measure, item.rowKey, item.statement, item.label].every(text);
}
function validPart(item: FinancialContribution) {
  return item && [item.contributionId, item.kind, item.category, item.sourceRunId, item.journalEntryId].every(text)
    && validAmount(item.amount) && strings(item.ledgerEntryIds) && item.ledgerEntryIds.length > 0;
}

export async function getFinancialCandidates(signal: AbortSignal) {
  const runs = await apiGetJson<IncomeComparisonRun[]>(`${movements}/candidates`, scoped(signal));
  check(Array.isArray(runs) && runs.every(validRun));
  return runs;
}

export async function getJournalCandidates(identity: JournalIdentity, signal: AbortSignal) {
  const query = new URLSearchParams({ ...identity });
  const result = await apiGetJson<JournalCandidates>(`${movements}/journal-candidates?${query}`, scoped(signal));
  check(Array.isArray(result?.reports) && result.reports.every(validRun)
    && typeof result.canPreview === "boolean" && typeof result.canRegister === "boolean");
  return result;
}

export async function getFinancialMeasures(baselineRunId: string, currentRunId: string, signal: AbortSignal) {
  const query = new URLSearchParams({ baselineRunId, currentRunId });
  const measures = await apiGetJson<FinancialMeasure[]>(`${movements}/measures?${query}`, scoped(signal));
  check(Array.isArray(measures) && measures.every(validMeasure));
  return measures;
}

export async function loadFinancialMovement(currentRunId: string, request: FinancialMovementRequest | string, signal: AbortSignal) {
  const result = typeof request === "string"
    ? await apiGetJson<FinancialMovement>(`${movements}/${encodeURIComponent(request)}`, scoped(signal))
    : await apiPostJson<FinancialMovement>(movements, request, scoped(signal));
  check(text(result?.comparisonId) && validRun(result.current?.report) && validRun(result.baseline?.report)
    && result.current.report.runId === currentRunId && result.baseline.report.runId !== currentRunId
    && validMeasure(result.measure) && ["Reconciled", "Unexplained", "Incompatible"].includes(result.status)
    && [result.baselineAmount, result.currentAmount, result.explainedAmount].every(validAmount)
    && [result.movement, result.residualAmount].every(value => result.status === "Incompatible" ? value === null : validAmount(value))
    && Array.isArray(result.differences) && result.differences.every(item => item && typeof item.compatible === "boolean")
    && strings(result.warnings) && Array.isArray(result.contributions)
    && result.contributions.every(item => validPart(item) && [result.baseline.report.runId, currentRunId].includes(item.sourceRunId)));
  check(typeof request === "string" ? request === result.comparisonId :
    result.baseline.report.runId === request.baselineRunId && result.measure.statement === request.statement
    && result.measure.measure === request.measure && result.measure.rowKey === request.rowKey);
  return result;
}

export async function getFinancialSupport(comparisonId: string, part: FinancialContribution, signal: AbortSignal) {
  const result = await apiGetJson<FinancialSupport>(
    `${movements}/${encodeURIComponent(comparisonId)}/contributions/${encodeURIComponent(part.contributionId)}`, scoped(signal));
  check(result?.comparisonId === comparisonId && validPart(result.contribution)
    && result.contribution.contributionId === part.contributionId && result.contribution.journalEntryId === part.journalEntryId
    && result.contribution.sourceRunId === part.sourceRunId && result.contribution.amount === part.amount
    && Array.isArray(result.records) && result.records.length === part.ledgerEntryIds.length
    && result.records.every((record, i) => record?.journalEntryId === part.journalEntryId && record.entryId === part.ledgerEntryIds[i]
      && validAmount(record.debit) && validAmount(record.credit) && Object.values(record).every(value => typeof value === "string"))
    && strings(result.evidenceReferences));
  return result;
}

export async function traceFinancialSource(runId: string, source: FinancialReference, signal: AbortSignal) {
  const result = await apiPostJson<FinancialDependencies>(`${impact}/dependencies`, { runId, source }, scoped(signal));
  check(result?.source?.kind === source.kind && result.source.id === source.id && strings(result.gaps)
    && Array.isArray(result.runs) && result.runs.every(run => validRun(run?.report) && strings(run.gaps) && Array.isArray(run.links))
    && Array.isArray(result.relatedReportLines));
  return result;
}

export function canonicalAmount(input: string): string | null {
  const value = input.trim();
  if (!/^(?:0|[1-9]\d*)(?:\.\d+)?$/.test(value)) return null;
  const [whole, decimals = ""] = value.split(".");
  const fraction = decimals.replace(/0+$/, "");
  if (fraction.length > 28 || whole.length + fraction.length > 30) return null;
  const coefficient = BigInt(whole + fraction);
  if (coefficient === 0n || coefficient > 79228162514264337593543950335n) return null;
  return fraction ? `${whole}.${fraction}` : whole;
}

export async function loadCorrection(request: CorrectionProposal | string, signal: AbortSignal) {
  const preview = typeof request === "string"
    ? await apiGetJson<CorrectionSimulation>(`${impact}/simulations/${encodeURIComponent(request)}`, scoped(signal))
    : await apiPostJson<CorrectionSimulation>(`${impact}/simulations`, request, scoped(signal));
  const result = preview?.result;
  check(text(preview?.simulationId) && text(preview?.proposal?.runId) && text(preview?.authority?.periodStatus)
    && [preview.proposal.proposedAmount].every(value => value === null || validAmount(value))
    && Array.isArray(result?.postings) && result.postings.every(row => row && [row.debit, row.credit].every(validAmount)
      && [row.transactionDebit, row.transactionCredit, row.fxRateToFunctional].every(value => value === null || validAmount(value)))
    && Array.isArray(result.effects) && result.effects.every(row => row && [row.before, row.after, row.change].every(validAmount))
    && Array.isArray(result.issues) && strings(result.requiredActions));
  check(typeof request === "string" ? preview.simulationId === request :
    preview.proposal.runId === request.runId && preview.proposal.journalEntryId.toLowerCase() === request.journalEntryId.toLowerCase()
    && preview.proposal.operation === request.operation && preview.proposal.proposedAmount === request.proposedAmount
    && preview.proposal.reason === request.reason);
  return preview;
}

function validRevision(row: ImpactRevision) {
  return text(row?.impactId) && text(row.publication?.runId) && Array.isArray(row.publication.artifacts)
    && text(row.simulationId) && text(row.status) && Number.isSafeInteger(row.version) && row.version > 0;
}

export async function loadImpactRegister(input: string | ImpactRegistration, signal: AbortSignal) {
  const result = typeof input === "string"
    ? await apiGetJson<ImpactRegister>(`${impact}/register/${encodeURIComponent(input)}`, scoped(signal))
    : await apiPostJson<ImpactRegister>(`${impact}/register`, input, scoped(signal));
  check(Array.isArray(result?.history) && result.history.every(validRevision) && Array.isArray(result.actions)
    && result.actions.every(item => text(item?.impactId) && Number.isSafeInteger(item.expectedVersion) && strings(item.decisions)));
  if (typeof input !== "string") check(result.history.length && result.history.every(item => item.simulationId === input.simulationId));
  return result;
}

export async function recordImpactDecision(command: ImpactDecision, signal: AbortSignal) {
  const result = await apiPostJson<ImpactRevision>(`${impact}/register/decisions`, command, scoped(signal));
  check(validRevision(result) && result.impactId === command.impactId && result.publication.runId === command.runId
    && result.version === command.expectedVersion + 1 && result.decision === command.decision);
  return result;
}
