import { isUnavailableLabel, VALUE_STATE_LABELS } from "@/lib/format";
import { parseExactDecimal } from "@/lib/exact-decimal";
import type { AccountCashFlow, AccountCashProvenance } from "@/types/account-oversight";
import type { BondMonitoringCaptureRequest, BondMonitoringSnapshot } from "@/types/bond-workflow.types";
import type { BondDecimal } from "@/types/bond-analytics.types";
import { bondDecimalText, DECIMAL_LITERAL } from "@/lib/bond-decimal-format";

export type Snapshot = BondMonitoringSnapshot;
export type Collection = Snapshot["collections"][number];
export type Source = AccountCashProvenance;
export interface Obligation {
    obligationId: string;
    securityId: string;
    currency: string;
    flowType: string;
    dueDate: string;
    amount: BondDecimal;
    inputs?: { key: string }[];
}
export interface Allocation {
    allocationId: string;
    expectedFlowId: string;
    actualVersionId: string;
    netAmount: BondDecimal;
    grossAmount: BondDecimal;
    withholdingTax: BondDecimal;
    fees: BondDecimal;
    deductionEvidence?: Source | null;
}
export interface Revision {
    expectedFlowId: string;
    receiptDate: string;
    evidence: Source;
}
export interface Evidence {
    payments: AccountCashFlow[];
    allocations: Allocation[];
    receiptRevisions: Revision[];
    observations: unknown[];
}

export function evidence(inputs: BondMonitoringCaptureRequest): Evidence {
    const { payments, allocations, receiptRevisions, observations } = inputs;
    return { payments, allocations, receiptRevisions, observations } as Evidence;
}

export function obligations(inputs: BondMonitoringCaptureRequest) {
    return inputs.obligations as Obligation[];
}

export function money(currency: string, amount?: BondDecimal | null) {
    const value = bondDecimalText(amount, VALUE_STATE_LABELS.unavailable);
    return isUnavailableLabel(value) ? VALUE_STATE_LABELS.unavailable : [currency, value].filter(Boolean).join(" ");
}

export function reference(source?: Source | null) {
    return (
        [
            ...new Set([
                source?.evidence?.sourceSystem,
                source?.evidence?.sourceReference,
                source?.evidence?.evidenceId,
                source?.sourceEntityId
            ])
        ]
            .filter(Boolean)
            .join(" · ") || VALUE_STATE_LABELS.unavailable
    );
}

export function planningId(inputs: BondMonitoringCaptureRequest) {
    return inputs.planningRunId ?? inputs.runId;
}

export function current(history: Snapshot[]) {
    const parents = new Set(history.map((s) => s.inputs.previousSnapshotId));
    return history
        .filter((s) => !parents.has(s.snapshotId))
        .sort((a, b) => Date.parse(b.inputs.recordedAtUtc) - Date.parse(a.inputs.recordedAtUtc))[0];
}

function complete(source?: Source | null) {
    const e = source?.evidence;
    return (
        e?.sourceReference &&
        e.evidenceId &&
        e.sourceSystem &&
        e.contentHashSha256 &&
        e.evidenceUri &&
        e.evidenceVersion > 0 &&
        e.reviewedBy &&
        e.reviewedAtUtc &&
        e.effectiveDate
    );
}

export function validateDraft(base: BondMonitoringCaptureRequest, draft: Evidence) {
    const previous = evidence(base);
    for (const key of ["payments", "observations"] as const)
        if (previous[key].some((item) => !draft[key].some((next) => JSON.stringify(item) === JSON.stringify(next))))
            return "Keep all retained payment versions and observations. Add a superseding version to correct one.";
    const { payments, allocations, receiptRevisions } = draft;
    for (const ids of [
        payments.map((p) => p.versionId),
        allocations.map((a) => a.allocationId),
        receiptRevisions.map((r) => r.expectedFlowId)
    ])
        if (ids.some((id) => !id?.trim()) || new Set(ids).size !== ids.length)
            return "Payment versions, allocation IDs and revised obligations must each be unique and nonempty.";
    for (const p of payments) {
        if (
            !p.flowId ||
            !p.cashReceiptDate ||
            !p.economicDate ||
            !p.settlementDate ||
            !complete(p.provenance) ||
            !DECIMAL_LITERAL.test(String(p.amount)) ||
            p.accountId !== base.scope.accountId ||
            p.bookId !== base.scope.bookId
        )
            return "Complete the payment identity, scope, amount, dates and accepted source evidence.";
    }
    for (const a of allocations) {
        const o = obligations(base).find((o) => o.obligationId === a.expectedFlowId);
        const p = payments.find((p) => p.versionId === a.actualVersionId);
        if (
            !o ||
            !p ||
            payments.some((q) => q.supersedesVersionId === p.versionId) ||
            p.currency !== o.currency ||
            p.securityId !== o.securityId ||
            p.flowType !== o.flowType
        )
            return "Link each allocation to a current payment version for the same instrument, flow type and currency.";
        const values = [a.grossAmount, a.netAmount, a.withholdingTax, a.fees];
        if (values.some((v) => !DECIMAL_LITERAL.test(String(v)) || String(v).length > 32))
            return "Enter decimal amounts for gross, net, withholding and fees.";
        const [gross, net, tax, fees] = values.map((v) => {
            const d = parseExactDecimal(v)!;
            return (d.negative ? -d.units : d.units) * 10n ** BigInt(32 - d.scale);
        });
        if (!gross || !net || gross !== net + tax + fees || tax < 0n || fees < 0n)
            return "Gross must equal net plus nonnegative withholding and fees. Gross and net must be nonzero.";
        if ((tax || fees || a.deductionEvidence) && !complete(a.deductionEvidence))
            return "Complete the retained deduction evidence.";
    }
    if (
        receiptRevisions.some(
            (r) =>
                !r.receiptDate ||
                !complete(r.evidence) ||
                !obligations(base).some((o) => o.obligationId === r.expectedFlowId)
        )
    )
        return "Complete each revised receipt date, obligation and source.";
    return "";
}
