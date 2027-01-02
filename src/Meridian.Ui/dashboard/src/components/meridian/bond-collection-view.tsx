import { RevisionReview } from "./bond-revision-view";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { DenseRowDetailPanel } from "./dense-row-detail-accessibility";
import { useId, useState } from "react";
import { DenseDataTable } from "./ui-kit-primitives";
import { bondDecimalText } from "@/lib/bond-decimal-format";
import { evidence, money, obligations, reference, type Collection, type Snapshot } from "./bond-collection-model";

function explanation(row: Collection) {
    const amount = (value: Collection["expectedAmount"]) => money(row.currency, value);
    return (
        <>
            Expected {amount(row.expectedAmount)}. Gross received {amount(row.grossCollected)}. Withholding{" "}
            {amount(row.withholdingTax)} · fees {amount(row.fees)} · net received {amount(row.netCollected)}.{" "}
            Outstanding {amount(row.remainingAmount)}. Spendable forecast{" "}
            {row.includedInSpendableForecast == null
                ? "unavailable"
                : row.includedInSpendableForecast
                  ? "included"
                  : "excluded"}
            . Revised receipt date {row.revisedReceiptDate ?? "unavailable"}.
        </>
    );
}

function Payment({ snapshot, version }: { snapshot: Snapshot; version: string }) {
    const payment = evidence(snapshot.inputs).payments.find((p) => p.versionId === version);
    return (
        <>
            {version}
            {payment ? (
                <>
                    {" "}
                    · {money(payment.currency, payment.amount)} on {payment.cashReceiptDate ?? "date unavailable"}
                    {payment.supersedesVersionId && <> · supersedes {payment.supersedesVersionId}</>} · Source{" "}
                    {reference(payment.provenance)}
                </>
            ) : (
                " · Payment details unavailable"
            )}
        </>
    );
}

function Inspector({ snapshot, row }: { snapshot: Snapshot; row: Collection }) {
    const { allocations, receiptRevisions } = evidence(snapshot.inputs);
    const revision = receiptRevisions.find((r) => r.expectedFlowId === row.obligationId);
    const obligation = obligations(snapshot.inputs).find((o) => o.obligationId === row.obligationId);
    return (
        <div className="space-y-2 break-words text-sm tabular-nums">
            <h4 className="font-semibold">
                {row.flowType} · {row.obligationId} · due {row.dueDate}
            </h4>
            <p>{explanation(row)}</p>
            <p className="text-xs text-muted-foreground">
                Gross collections reduce the amount due. Withholding and fees reduce the cash received.
            </p>
            <h5 className="font-medium">Payment versions</h5>
            {row.paymentVersionIds?.length
                ? row.paymentVersionIds.map((v) => (
                      <div key={v}>
                          <Payment snapshot={snapshot} version={v} />
                          {allocations
                              .filter((a) => a.actualVersionId === v && a.expectedFlowId === row.obligationId)
                              .map((a) => (
                                  <p key={a.allocationId}>
                                      Allocation {a.allocationId} · gross {money(row.currency, a.grossAmount)} ·
                                      withholding {money(row.currency, a.withholdingTax)} · fees{" "}
                                      {money(row.currency, a.fees)} · net {money(row.currency, a.netAmount)} ·
                                      Deduction source {reference(a.deductionEvidence)}
                                  </p>
                              ))}
                      </div>
                  ))
                : row.paymentVersionIds
                  ? "None recorded"
                  : VALUE_STATE_LABELS.unavailable}
            <p>
                Contract sources {obligation?.inputs?.map((i) => i.key).join(", ") || VALUE_STATE_LABELS.unavailable} · Revision source{" "}
                {reference(revision?.evidence)}
            </p>
        </div>
    );
}

export function CollectionView({ snapshot }: { snapshot: Snapshot }) {
    const id = useId();
    const [selected, setSelected] = useState("");
    const row = snapshot.collections.find((c) => c.obligationId === selected) ?? snapshot.collections[0];
    return (
        <>
            <h4 className="font-medium">Coupon and principal collections</h4>
            <DenseDataTable
                ariaLabel="Coupon and principal collections"
                emptyText="No retained collection obligations."
                rows={snapshot.collections}
                maxVisibleRows={null}
                getRowId={(r) => r.obligationId}
                selectedRowId={row?.obligationId}
                onRowSelect={(r) => setSelected(r.obligationId)}
                getRowAriaControls={() => id}
                getRowAriaExpanded={(r) => row === r}
                columns={[
                    { id: "due", label: "Due date", render: (r) => r.dueDate },
                    {
                        id: "instrument",
                        label: "Instrument",
                        rowHeader: true,
                        render: (r) => (
                            <span className="block max-w-44 break-all">{r.securityId || VALUE_STATE_LABELS.unavailable}</span>
                        )
                    },
                    { id: "type", label: "Flow type", render: (r) => r.flowType },
                    { id: "currency", label: "Currency", render: (r) => r.currency },
                    ...(["expectedAmount", "grossCollected", "netCollected", "remainingAmount"] as const).map(
                        (key, i) => ({
                            id: key,
                            label: ["Expected", "Gross received", "Net received", "Outstanding"][i],
                            className: "font-mono text-right",
                            render: (r: Collection) => bondDecimalText(r[key], VALUE_STATE_LABELS.unavailable)
                        })
                    ),
                    {
                        id: "status",
                        label: "Status",
                        render: (r) => (
                            <>
                                {r.status}
                                {r.ageDays != null && (
                                    <span className="block text-xs text-muted-foreground">{r.ageDays} days</span>
                                )}
                            </>
                        )
                    }
                ]}
            />
            {row && (
                <DenseRowDetailPanel id={id} ariaLabel="Collection explanation">
                    <Inspector row={row} snapshot={snapshot} />
                </DenseRowDetailPanel>
            )}
        </>
    );
}

export function Comparison({ left, right }: { left: Snapshot; right: Snapshot }) {
    const ids = [...new Set([...left.collections, ...right.collections].map((r) => r.obligationId))];
    const versions = [
        ...new Set(
            [left, right].flatMap((s) => [
                ...evidence(s.inputs).payments.map((p) => p.versionId),
                ...s.collections.flatMap((c) => c.paymentVersionIds ?? [])
            ])
        )
    ];
    function column(s: Snapshot, label: string) {
        return {
            id: label,
            label: label + " · " + s.snapshotId,
            className: "whitespace-normal break-all",
            render: (id: string) => {
                const row = s.collections.find((r) => r.obligationId === id);
                return row ? (
                    <>
                        {row.securityId} · {row.flowType} · {row.dueDate} · {row.status}
                        <br />
                        {explanation(row)}
                        <br />
                        Versions {row.paymentVersionIds?.join(", ") || VALUE_STATE_LABELS.unavailable}
                    </>
                ) : (
                    VALUE_STATE_LABELS.unavailable
                );
            }
        };
    }
    return (
        <section aria-label="Revision comparison" className="space-y-2">
            <RevisionReview from={left} to={right} />
            <h4 className="font-medium">Obligations</h4>
            <DenseDataTable
                ariaLabel="Compare obligations"
                emptyText="No obligations"
                rows={ids}
                maxVisibleRows={null}
                getRowId={(id) => id}
                columns={[
                    { id: "id", label: "Obligation", rowHeader: true, render: (id) => id },
                    column(left, "From"),
                    column(right, "To")
                ]}
            />
            <h4 className="font-medium">Recorded payment versions</h4>
            <DenseDataTable
                ariaLabel="Compare payment versions"
                emptyText="No recorded versions"
                rows={versions}
                maxVisibleRows={null}
                getRowId={(id) => id}
                columns={[
                    { id: "version", label: "Version", rowHeader: true, render: (id) => id },
                    ...[left, right].map((s, i) => ({
                        id: s.snapshotId,
                        label: i ? "To" : "From",
                        className: "whitespace-normal break-all",
                        render: (v: string) => {
                            const linked = s.collections.filter((c) => c.paymentVersionIds?.includes(v));
                            return linked.length || evidence(s.inputs).payments.some((p) => p.versionId === v) ? (
                                <>
                                    <Payment snapshot={s} version={v} />
                                    <br />
                                    {linked.map((c) => c.obligationId).join(", ") || "No current allocation"}
                                </>
                            ) : (
                                VALUE_STATE_LABELS.unavailable
                            );
                        }
                    }))
                ]}
            />
        </section>
    );
}
