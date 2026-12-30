import type { BondMonitoringCaptureRequest } from "@/types/bond-workflow.types";
import { evidence, money, obligations, reference, type Snapshot } from "./bond-collection-model";

function obligationEvidence(inputs: BondMonitoringCaptureRequest, id: string) {
    const data = evidence(inputs);
    return JSON.stringify([
        obligations(inputs).find((o) => o.obligationId === id),
        data.allocations.filter((a) => a.expectedFlowId === id),
        data.receiptRevisions.find((r) => r.expectedFlowId === id)
    ]);
}

function amounts(inputs: BondMonitoringCaptureRequest | undefined, id: string) {
    if (!inputs) return "No previous record";
    const o = obligations(inputs).find((o) => o.obligationId === id);
    if (!o) return "Not in plan";
    const data = evidence(inputs);
    const revision = data.receiptRevisions.find((r) => r.expectedFlowId === id);
    const allocations = data.allocations.filter((a) => a.expectedFlowId === id);
    return (
        <div className="space-y-1">
            <p>
                {o.securityId} · {o.flowType} · due {o.dueDate} · expected {money(o.currency, o.amount)}
            </p>
            {allocations.length
                ? allocations.map((a) => (
                      <p key={a.allocationId}>
                          Version {a.actualVersionId} · gross {money(o.currency, a.grossAmount)} · withholding{" "}
                          {money(o.currency, a.withholdingTax)} · fees {money(o.currency, a.fees)} · net{" "}
                          {money(o.currency, a.netAmount)} · deduction source {reference(a.deductionEvidence)}
                      </p>
                  ))
                : "No allocations"}
            {revision && (
                <p>
                    Revised to {revision.receiptDate} · {reference(revision.evidence)}
                </p>
            )}
        </div>
    );
}

export function RetentionReview({
    previous,
    request
}: {
    previous?: Snapshot;
    request: BondMonitoringCaptureRequest;
}) {
    const ids = [
        ...new Set(
            [...obligations(request), ...(previous ? obligations(previous.inputs) : [])].map((o) => o.obligationId)
        )
    ];
    const affected = ids.filter(
        (id) => !previous || obligationEvidence(previous.inputs, id) !== obligationEvidence(request, id)
    );
    const data = evidence(request);
    return (
        <section aria-label="Retention review" className="space-y-3 rounded border p-3 text-sm break-words">
            <h4 className="font-semibold">Review monitoring evidence</h4>
            <p>
                Parent {request.previousSnapshotId ?? "Initial record"} · Planning run{" "}
                {request.planningRunId ?? request.runId}
            </p>
            <p>Correction rationale · {request.correctionRationale || "Initial capture"}</p>
            <p>
                Retention adds a snapshot and recalculates collection status, outstanding amounts, watch issues and
                spendable forecast inclusion. Earlier evidence remains in history.
            </p>
            <p className="font-semibold">
                Retaining monitoring evidence does not create an accounting journal or bank receipt.
            </p>
            <h5 className="font-medium">Affected obligations</h5>
            {!affected.length && (
                <p>
                    No changes to expected amounts, allocations or revised dates. Monitoring will refresh for the
                    retained obligations.
                </p>
            )}
            {affected.map((id) => (
                <div className="border-t pt-2" key={id}>
                    <p className="font-mono">{id}</p>
                    <div className="grid gap-3 md:grid-cols-2">
                        <div>
                            <strong>Previous</strong>
                            {amounts(previous?.inputs, id)}
                            {previous?.collections
                                .filter((c) => c.obligationId === id)
                                .map((c) => (
                                    <p key={id}>
                                        Gross {money(c.currency, c.grossCollected)} · net{" "}
                                        {money(c.currency, c.netCollected)} · outstanding{" "}
                                        {money(c.currency, c.remainingAmount)}
                                    </p>
                                ))}
                        </div>
                        <div>
                            <strong>Proposed</strong>
                            {amounts(request, id)}
                        </div>
                    </div>
                </div>
            ))}
            {ids.length > affected.length && (
                <details>
                    <summary className="cursor-pointer">
                        Unchanged obligations ({ids.length - affected.length})
                    </summary>
                    {ids
                        .filter((id) => !affected.includes(id))
                        .map((id) => (
                            <div key={id}>
                                {id}
                                {amounts(request, id)}
                            </div>
                        ))}
                </details>
            )}
            <h5 className="font-medium">Retained evidence</h5>
            {data.payments.map((p) => (
                <p key={p.versionId}>
                    {p.versionId} · {money(p.currency, p.amount)} · {p.cashReceiptDate} · {reference(p.provenance)}{" "}
                    {p.supersedesVersionId && " · supersedes " + p.supersedesVersionId}
                </p>
            ))}
            <details>
                <summary className="cursor-pointer">
                    Source records and watch observations ({data.observations.length})
                </summary>
                <pre className="max-h-64 overflow-auto text-xs">{JSON.stringify(request, null, 2)}</pre>
            </details>
        </section>
    );
}
