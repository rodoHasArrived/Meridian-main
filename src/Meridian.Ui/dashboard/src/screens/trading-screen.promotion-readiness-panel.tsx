import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { StatusBanner } from "@/components/ui/status-banner";
import { DenseDataTable, type DenseDataTableColumn } from "@/components/meridian/ui-kit-primitives";
import * as workstationApi from "@/lib/api";
import type { ApprovePromotionRequest } from "@/lib/api";
import { describeApiError } from "@/lib/api-errors";
import { formatTimestamp } from "@/lib/format";
import type { PromotionApprovalReadiness, PromotionEvaluationResult } from "@/types";
import type { PromotionGateForm } from "@/screens/trading-screen.promotion-evidence";
import {
  buildPromotionReadinessDraft,
  buildPromotionReadinessPanel,
  isPromotionApprovalReadiness,
  promotionReadinessDraftKey,
  type PromotionReadinessItemRow
} from "@/screens/trading-screen.promotion-readiness";

const itemColumns: DenseDataTableColumn<PromotionReadinessItemRow>[] = [
  { id: "item", label: "Checklist item", rowHeader: true, render: (row) => <><span className="font-medium">{row.label}</span><p className="font-mono text-xs text-muted-foreground">{row.item}</p></> },
  { id: "evidence", label: "Evidence", render: (row) => <Badge variant={row.evidence === "Accepted" ? "success" : row.evidence === "Invalid" ? "danger" : "warning"}>{row.evidenceLabel}</Badge> },
  { id: "detail", label: "Outstanding", render: (row) => <span className="whitespace-normal">{row.detail ?? "Nothing outstanding"}</span> },
  { id: "reference", label: "Reference checked", render: (row) => <span className="break-all font-mono text-xs whitespace-normal">{row.reference ?? "None"}</span> }
];

/**
 * Asks the server what an approval of the current draft would be refused for. The answer is
 * shown against the draft it was computed for and marked out of date as soon as the draft moves.
 */
export function PromotionReadinessPanel({ form, evaluation, disabled = false, resetToken = null, check = workstationApi.getPromotionApprovalReadiness }: {
  form: PromotionGateForm;
  evaluation: PromotionEvaluationResult | null;
  /** True while the gate is writing a decision. */
  disabled?: boolean;
  /** Changes when a decision is written or the run is evaluated again; the answer is then dropped. */
  resetToken?: unknown;
  check?: (draft: ApprovePromotionRequest) => Promise<PromotionApprovalReadiness>;
}) {
  const [readiness, setReadiness] = useState<PromotionApprovalReadiness | null>(null);
  const [checkedKey, setCheckedKey] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const [errorText, setErrorText] = useState<string | null>(null);
  const requestRef = useRef(0);
  const draft = useMemo(() => buildPromotionReadinessDraft(form, evaluation), [evaluation, form]);
  const currentKey = promotionReadinessDraftKey(draft);

  useEffect(() => () => { requestRef.current += 1; }, []);

  // A different run, a new evaluation or a written decision invalidates the answer outright; it
  // is not merely out of date.
  useEffect(() => {
    requestRef.current += 1;
    setReadiness(null);
    setCheckedKey(null);
    setErrorText(null);
    setBusy(false);
  }, [draft.runId, resetToken]);

  const runCheck = useCallback(async () => {
    const request = ++requestRef.current;
    setBusy(true);
    setErrorText(null);
    try {
      const result = await check(draft);
      if (requestRef.current !== request) return;
      if (!isPromotionApprovalReadiness(result)) {
        setReadiness(null);
        setErrorText("The server returned an approval check this screen cannot read.");
        return;
      }
      setReadiness(result);
      setCheckedKey(promotionReadinessDraftKey(draft));
    } catch (error) {
      if (requestRef.current !== request) return;
      setReadiness(null);
      setErrorText(describeApiError(error, "The approval check failed.").summary);
    } finally {
      if (requestRef.current === request) setBusy(false);
    }
  }, [check, draft]);

  const model = buildPromotionReadinessPanel({ runId: form.runId, readiness, checkedKey, currentKey, busy, errorText });
  const blockedGates = model.gates.filter((gate) => gate.blocked);

  return (
    <section aria-label="Approval readiness" aria-busy={busy} className="space-y-3 rounded-lg border border-border/60 p-3 text-xs">
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div>
          <p className="font-semibold">Approval readiness</p>
          <p className="text-muted-foreground">Checked by the server against this draft. It decides nothing and records nothing.</p>
        </div>
        <Button
          size="sm"
          variant="outline"
          disabled={!model.canCheck || disabled}
          disabledReason={disabled ? "A promotion decision is being written." : model.checkDisabledReason}
          busy={busy}
          busyLabel="Checking…"
          onClick={() => void runCheck()}
        >
          {model.checkLabel}
        </Button>
      </div>
      <StatusBanner
        tone={model.tone}
        role={model.phase === "error" ? "alert" : "status"}
        aria-live="polite"
        aria-label="Approval readiness result"
        title={model.title}
        detail={model.detail}
      />
      {model.checkedAt && Number.isFinite(Date.parse(model.checkedAt)) ? (
        <p className="text-muted-foreground">Checked {formatTimestamp(model.checkedAt, { precision: "second" })}.</p>
      ) : null}
      {model.gates.length > 0 ? (
        <ul aria-label="Approval gates" className="space-y-1">
          {model.gates.map((gate) => (
            <li key={`${gate.code}:${gate.label}`} className="flex flex-wrap items-start gap-2">
              <Badge variant={gate.blocked ? "danger" : "success"}>{gate.statusLabel}</Badge>
              <span className="font-medium">{gate.label}</span>
              {gate.reasons.length > 0 ? <span className="min-w-0 flex-1 text-muted-foreground">{gate.reasons.join(" · ")}</span> : null}
            </li>
          ))}
        </ul>
      ) : null}
      {model.items.length > 0 ? (
        <DenseDataTable<PromotionReadinessItemRow>
          ariaLabel="Approval checklist evidence"
          columns={itemColumns}
          rows={model.items}
          getRowId={(row) => row.item}
          emptyText="The server listed no checklist items."
        />
      ) : model.phase === "blocked" && blockedGates.length > 0 ? (
        <p className="text-muted-foreground">The checklist is not evaluated until the source run can be promoted.</p>
      ) : null}
      {model.unusedEvidenceReferences.length > 0 ? (
        <p className="text-muted-foreground">
          Not filed under a required item, so not counted: <span className="break-all font-mono">{model.unusedEvidenceReferences.join(", ")}</span>
        </p>
      ) : null}
    </section>
  );
}
