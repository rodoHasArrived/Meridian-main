import { displayChange as amount, revisions } from "./bond-revision";
import { planningId, type Snapshot } from "./bond-collection-model";

export function RevisionReview({ from, to }: { from: Snapshot; to: Snapshot }) {
    const rows = revisions(from, to);
    if (!rows?.length)
        return (
            <p>
                Cash attribution unavailable. Check scope, plan, engine, capture times and distinct snapshots
                with obligations.
            </p>
        );
    const exceptions = rows.filter((r) => !r.gaps || r.gaps.some(Boolean)).length;
    const offsets = rows.filter((r) => r.offset && !r.gaps?.some(Boolean)).length;
    return (
        <details className="space-y-2 break-words text-sm tabular-nums">
            <summary className="cursor-pointer font-medium">
                Explain cash changes · {rows.length} {rows.length === 1 ? "obligation" : "obligations"} · {exceptions} incomplete · {offsets} with
                offsetting changes
            </summary>
            <p>
                To minus From, in each obligation’s currency. Lower deductions increase cash. These are
                arithmetic checks on retained figures only. Check payment versions below before relying on a
                correction.
            </p>
            <p>
                Account {from.inputs.scope.accountId} · book {from.inputs.scope.bookId} · plan{" "}
                {planningId(from.inputs)} · {from.engineVersion}
            </p>
            <p>
                From {from.snapshotId} ({from.inputs.recordedAtUtc}) → To {to.snapshotId} (
                {to.inputs.recordedAtUtc})
            </p>
            {!!(from.issues?.length || to.issues?.length) && (
                <p>Monitoring issues recorded. Review both snapshots.</p>
            )}
            {rows.map((r) => (
                <div key={r.id} className="border-t py-2">
                    <strong>
                        {r.id || "Unknown obligation"} · {r.currency}
                    </strong>
                    {!r.gaps ? (
                        <p>Incomplete · {r.reason}</p>
                    ) : (
                        <>
                            <p>
                                Net change {amount(r.net)} · gross {amount(r.gross)} · withholding effect{" "}
                                {amount(r.withholding)} · fee effect {amount(r.fees)} · unexplained{" "}
                                {amount(r.cashResidual)}
                            </p>
                            <p>
                                Outstanding change {amount(r.due)} · expected {amount(r.expected)} · gross
                                effect {amount(-r.gross)} · unexplained {amount(r.dueResidual)}
                            </p>
                            {r.gaps.some(Boolean) ? (
                                <p>
                                    Incomplete · reported minus calculated, From → To. Net {amount(r.gaps[0])}{" "}
                                    → {amount(r.gaps[1])}. Outstanding {amount(r.gaps[2])} →{" "}
                                    {amount(r.gaps[3])}. Inspect allocations and source evidence.
                                </p>
                            ) : (
                                r.offset && (
                                    <p>
                                        Unchanged net masks offsetting changes. Compare deductions with
                                        payment advice.
                                    </p>
                                )
                            )}
                        </>
                    )}
                </div>
            ))}
        </details>
    );
}
