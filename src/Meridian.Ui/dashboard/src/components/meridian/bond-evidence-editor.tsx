import { useState } from "react";
import { Button } from "@/components/ui/button";
import { Input } from "@/components/ui/input";
import { Select } from "@/components/ui/select";
import type { BondMonitoringCaptureRequest } from "@/types/bond-workflow.types";
import { evidence, obligations, reference, money, type Source, type Evidence } from "./bond-collection-model";

function blankSource(account: string): Source {
    return {
        sourceDomain: "",
        sourceEntityId: "",
        sourceContentHash: "",
        role: 0,
        evidence: {
            evidenceId: "",
            evidenceUri: "",
            contentHashSha256: "",
            sourceSystem: "",
            sourceReference: "",
            reviewStatus: "Accepted",
            reviewedBy: "",
            reviewedAtUtc: "",
            effectiveDate: "",
            evidenceVersion: 1,
            retainedAtUtc: "",
            retainedBy: "",
            subjectType: "account",
            subjectId: account
        }
    };
}

const grid = "grid gap-3 sm:grid-cols-2 xl:grid-cols-3";
function SourceFields({ name, source, change }: { name: string; source: Source; change: (value: Source) => void }) {
    const fields = {
        sourceSystem: "Source system",
        sourceReference: "Source reference",
        evidenceId: "Document ID",
        evidenceUri: "Evidence URI",
        contentHashSha256: "SHA-256",
        evidenceVersion: "Evidence version",
        effectiveDate: "Effective date",
        reviewedBy: "Reviewed by",
        reviewedAtUtc: "Reviewed at (UTC)"
    };
    return (
        <fieldset className={grid}>
            <legend className="mb-2 font-medium">{name} · accepted account evidence</legend>
            {(Object.keys(fields) as (keyof typeof fields)[]).map((key) => (
                <label key={key}>
                    {fields[key]}
                    <Input
                        value={source.evidence[key] ?? ""}
                        type={key === "effectiveDate" ? "date" : key === "evidenceVersion" ? "number" : "text"}
                        min={1}
                        onChange={(event) => {
                            const value = event.target.value;
                            const e = {
                                ...source.evidence,
                                [key]: key === "evidenceVersion" ? Number(value) : value
                            };
                            change({
                                ...source,
                                sourceDomain: e.sourceSystem,
                                sourceEntityId: e.sourceReference,
                                sourceContentHash: e.contentHashSha256,
                                evidence: { ...e, retainedBy: e.reviewedBy, retainedAtUtc: e.reviewedAtUtc }
                            });
                        }}
                    />
                </label>
            ))}
        </fieldset>
    );
}

export function EvidenceEditor({
    base,
    draft,
    change
}: {
    base: BondMonitoringCaptureRequest;
    draft: Evidence;
    change: (next: Evidence) => void;
}) {
    const [json, setJson] = useState("");
    const [error, setError] = useState("");
    const [selected, setSelected] = useState("");
    const list = obligations(base);
    const obligation = list.find((o) => o.obligationId === selected) ?? list[0];
    const original = evidence(base);
    const { payments, allocations, receiptRevisions } = draft;
    const source = () => blankSource(base.scope.accountId);
    function addPayment(prior?: Evidence["payments"][number]) {
        const versionId = crypto.randomUUID();
        const payment = {
            flowId: prior?.flowId ?? crypto.randomUUID(),
            versionId,
            accountId: base.scope.accountId,
            bookId: base.scope.bookId,
            status: 1 as const,
            securityId: prior?.securityId ?? obligation.securityId,
            flowType: prior?.flowType ?? obligation.flowType,
            currency: prior?.currency ?? obligation.currency,
            amount: prior?.amount ?? "",
            economicDate: prior?.economicDate ?? obligation.dueDate,
            settlementDate: prior?.settlementDate ?? "",
            cashReceiptDate: prior?.cashReceiptDate ?? "",
            provenance: source(),
            supersedesVersionId: prior?.versionId ?? null
        };
        change({
            ...draft,
            payments: [...payments, payment],
            allocations: prior
                ? allocations.map((a) =>
                      a.actualVersionId === prior.versionId
                          ? { ...a, actualVersionId: versionId, deductionEvidence: null }
                          : a
                  )
                : allocations
        });
    }
    function importJson() {
        try {
            const parsed = JSON.parse(json, (key, value) => {
                if (typeof value === "number" && !Number.isSafeInteger(value)) throw Error();
                if (
                    value !== null &&
                    typeof value === "object" &&
                    ![
                        "",
                        "payments",
                        "allocations",
                        "receiptRevisions",
                        "observations",
                        "provenance",
                        "evidence",
                        "deductionEvidence",
                        "factorReceipt"
                    ].includes(key) &&
                    !/^\d+$/.test(key)
                )
                    throw Error();
                return value;
            });
            if (
                !parsed ||
                typeof parsed !== "object" ||
                !Object.keys(parsed).length ||
                Object.keys(parsed).some(
                    (k) =>
                        !Object.hasOwn(original, k) ||
                        !Array.isArray(parsed[k]) ||
                        parsed[k].some((r: unknown) => !r || typeof r !== "object" || Array.isArray(r))
                )
            )
                throw Error();
            const next: Evidence = { ...draft, ...parsed };
            const validId = (v: unknown) => typeof v === "string" && v.trim().length > 0;
            if (
                next.payments.some((p) => !validId(p.versionId) || !validId(p.flowId) || !p.provenance?.evidence) ||
                next.allocations.some(
                    (a) =>
                        !validId(a.allocationId) ||
                        !validId(a.actualVersionId) ||
                        !validId(a.expectedFlowId) ||
                        (a.deductionEvidence && !a.deductionEvidence.evidence)
                ) ||
                next.receiptRevisions.some((r) => !validId(r.expectedFlowId) || !r.evidence?.evidence)
            )
                throw Error();
            change(next);
            setJson("");
            setError("");
        } catch {
            setError(
                "Check the JSON arrays and retained source fields. Quote fractional and large amounts. Only payments, allocations, receiptRevisions and observations can be imported."
            );
        }
    }
    const current = payments.filter((p) => !payments.some((q) => q.supersedesVersionId === p.versionId));
    const eligible = current.filter(
        (p) =>
            p.securityId === obligation?.securityId &&
            p.currency === obligation?.currency &&
            p.flowType === obligation?.flowType
    );
    const revision = receiptRevisions.find((r) => r.expectedFlowId === obligation?.obligationId);
    return (
        <div className="space-y-3 text-sm">
            <label>
                Obligation
                <Select value={obligation?.obligationId} onChange={(e) => setSelected(e.target.value)}>
                    {list.map((o) => (
                        <option key={o.obligationId} value={o.obligationId}>
                            {o.dueDate} · {o.flowType} · {money(o.currency, o.amount)} · {o.obligationId}
                        </option>
                    ))}
                </Select>
            </label>
            {obligation && (
                <>
                    <div className="flex flex-wrap gap-2">
                        <Button variant="outline" onClick={() => addPayment()}>
                            Add payment
                        </Button>
                        <Button
                            variant="outline"
                            disabled={!eligible.length}
                            onClick={() =>
                                change({
                                    ...draft,
                                    allocations: [
                                        ...allocations,
                                        {
                                            allocationId: crypto.randomUUID(),
                                            expectedFlowId: obligation.obligationId,
                                            actualVersionId: eligible[0].versionId,
                                            netAmount: eligible[0].amount,
                                            grossAmount: eligible[0].amount,
                                            withholdingTax: "0",
                                            fees: "0"
                                        }
                                    ]
                                })
                            }
                        >
                            Add allocation
                        </Button>
                        <Button
                            variant="outline"
                            disabled={!!revision}
                            onClick={() =>
                                change({
                                    ...draft,
                                    receiptRevisions: [
                                        ...receiptRevisions,
                                        {
                                            expectedFlowId: obligation.obligationId,
                                            receiptDate: "",
                                            evidence: source()
                                        }
                                    ]
                                })
                            }
                        >
                            Revise receipt date
                        </Button>
                    </div>
                    {eligible.map((p, index) => {
                        const locked = original.payments.some((q) => q.versionId === p.versionId);
                        const update = (patch: Partial<typeof p>) =>
                            change({ ...draft, payments: payments.map((q) => (q === p ? { ...p, ...patch } : q)) });
                        return (
                            <div key={index} className="space-y-3 rounded border p-3">
                                <p>
                                    Payment {p.versionId} · {p.currency}{" "}
                                    {p.supersedesVersionId && " · replaces " + p.supersedesVersionId}
                                </p>
                                {locked ? (
                                    <>
                                        <p>
                                            {money(p.currency, p.amount)} · {reference(p.provenance)}
                                        </p>
                                        <Button variant="outline" onClick={() => addPayment(p)}>
                                            Correct payment
                                        </Button>
                                    </>
                                ) : (
                                    <>
                                        {p.supersedesVersionId && (
                                            <p>
                                                Allocations now reference the draft version. Supply matching deduction
                                                evidence for each affected allocation.
                                            </p>
                                        )}
                                        <label>
                                            Payment version ID
                                            <Input
                                                value={p.versionId}
                                                onChange={(e) =>
                                                    change({
                                                        ...draft,
                                                        payments: payments.map((q) =>
                                                            q === p ? { ...q, versionId: e.target.value } : q
                                                        ),
                                                        allocations: allocations.map((a) =>
                                                            a.actualVersionId === p.versionId
                                                                ? { ...a, actualVersionId: e.target.value }
                                                                : a
                                                        )
                                                    })
                                                }
                                            />
                                        </label>
                                        <div className={grid}>
                                            {(
                                                [
                                                    "flowId",
                                                    "amount",
                                                    "economicDate",
                                                    "settlementDate",
                                                    "cashReceiptDate"
                                                ] as const
                                            ).map((key, i) => (
                                                <label key={key}>
                                                    {
                                                        [
                                                            "Payment flow ID",
                                                            "Payment amount",
                                                            "Economic date",
                                                            "Settlement date",
                                                            "Cash receipt date"
                                                        ][i]
                                                    }
                                                    <Input
                                                        disabled={key === "flowId" && !!p.supersedesVersionId}
                                                        type={i >= 2 ? "date" : "text"}
                                                        value={p[key] ?? ""}
                                                        onChange={(e) => update({ [key]: e.target.value })}
                                                    />
                                                </label>
                                            ))}
                                        </div>
                                        <SourceFields
                                            name="Payment"
                                            source={p.provenance}
                                            change={(provenance) => update({ provenance })}
                                        />
                                        <Button
                                            variant="ghost"
                                            onClick={() =>
                                                change({
                                                    ...draft,
                                                    payments: payments.filter((q) => q !== p),
                                                    allocations: allocations.flatMap((a) =>
                                                        a.actualVersionId !== p.versionId
                                                            ? [a]
                                                            : p.supersedesVersionId
                                                              ? [{ ...a, actualVersionId: p.supersedesVersionId }]
                                                              : []
                                                    )
                                                })
                                            }
                                        >
                                            Remove draft payment
                                        </Button>
                                    </>
                                )}
                            </div>
                        );
                    })}
                    {allocations
                        .filter((a) => a.expectedFlowId === obligation.obligationId)
                        .map((a, index) => {
                            const update = (patch: Partial<typeof a>) =>
                                change({
                                    ...draft,
                                    allocations: allocations.map((b) => (a === b ? { ...a, ...patch } : b))
                                });
                            return (
                                <div key={index} className="space-y-3 rounded border p-3">
                                    <p>
                                        Allocation {a.allocationId} · {obligation.currency}
                                    </p>
                                    <label>
                                        Allocation ID
                                        <Input
                                            value={a.allocationId}
                                            onChange={(e) => update({ allocationId: e.target.value })}
                                        />
                                    </label>
                                    <label>
                                        Payment version
                                        <Select
                                            value={a.actualVersionId}
                                            onChange={(e) => update({ actualVersionId: e.target.value })}
                                        >
                                            {eligible.map((p) => (
                                                <option key={p.versionId}>{p.versionId}</option>
                                            ))}
                                        </Select>
                                    </label>
                                    <div className={grid}>
                                        {(["grossAmount", "netAmount", "withholdingTax", "fees"] as const).map(
                                            (key, i) => (
                                                <label key={key}>
                                                    {["Gross amount", "Net amount", "Withholding tax", "Fees"][i]}
                                                    <Input
                                                        value={a[key] ?? ""}
                                                        onChange={(e) => update({ [key]: e.target.value })}
                                                    />
                                                </label>
                                            )
                                        )}
                                    </div>
                                    {([a.withholdingTax, a.fees].some((v) => /[1-9]/.test(String(v))) ||
                                        a.deductionEvidence) && (
                                        <SourceFields
                                            name="Deductions"
                                            source={a.deductionEvidence ?? source()}
                                            change={(deductionEvidence) => update({ deductionEvidence })}
                                        />
                                    )}
                                    <Button
                                        variant="ghost"
                                        onClick={() =>
                                            change({ ...draft, allocations: allocations.filter((b) => b !== a) })
                                        }
                                    >
                                        Remove allocation
                                    </Button>
                                </div>
                            );
                        })}
                    {revision && (
                        <div className="space-y-3 rounded border p-3">
                            <label>
                                Revised receipt date
                                <Input
                                    type="date"
                                    value={revision.receiptDate}
                                    onChange={(e) =>
                                        change({
                                            ...draft,
                                            receiptRevisions: receiptRevisions.map((r) =>
                                                r === revision ? { ...r, receiptDate: e.target.value } : r
                                            )
                                        })
                                    }
                                />
                            </label>
                            <SourceFields
                                name="Revision"
                                source={revision.evidence}
                                change={(value) =>
                                    change({
                                        ...draft,
                                        receiptRevisions: receiptRevisions.map((r) =>
                                            r === revision ? { ...r, evidence: value } : r
                                        )
                                    })
                                }
                            />
                            <Button
                                variant="ghost"
                                onClick={() =>
                                    change({
                                        ...draft,
                                        receiptRevisions: receiptRevisions.filter((r) => r !== revision)
                                    })
                                }
                            >
                                Remove revision
                            </Button>
                        </div>
                    )}
                </>
            )}
            <details>
                <summary className="cursor-pointer">Advanced JSON import</summary>
                <label>
                    Evidence JSON with complete selected payments, allocations, receiptRevisions and observations
                    arrays. Omitted arrays stay unchanged. Quote fractional and large amounts to preserve precision.
                    <textarea
                        className="block min-h-28 w-full rounded border bg-background p-2 font-mono text-xs"
                        value={json}
                        onChange={(e) => setJson(e.target.value)}
                    />
                </label>
                <Button variant="outline" disabled={!json.trim()} onClick={importJson}>
                    Import into draft
                </Button>
                {error && <p role="alert">{error}</p>}
            </details>
        </div>
    );
}
