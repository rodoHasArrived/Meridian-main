import { useCallback, useEffect, useMemo, useState } from "react";
import { getLedgerBookOperation } from "@/lib/api/ledger-book-operation.api";
import { formatCount } from "./accounting-screen.formatting";
import type {
  ClosePeriodPlan,
  ClosePeriodReopenResult,
  OperationsContinuityWorkflow,
  ReopenClosePeriodRequest
} from "@/types";
import type { LedgerBookOperation } from "@/types/ledger-book-operation";

export type AccountingClosePeriodReopenTone = "neutral" | "success" | "danger";

/** Operator-typed governance record for a period reopen. Evidence links are one per line. */
export interface AccountingClosePeriodReopenDraft {
  rationale: string;
  incidentId: string;
  justification: string;
  approvalReference: string;
  impactSummary: string;
  evidenceLinks: string;
}

export interface AccountingClosePeriodReopenViewModel {
  armed: boolean;
  busy: boolean;
  /** One person runs this book, so a written reason is enough and the reopen is labeled self-attested. */
  singlePerson: boolean;
  draft: AccountingClosePeriodReopenDraft;
  buttonLabel: string;
  /** Why the "Reopen period" action cannot be armed; null when it can. */
  disabledReason: string | null;
  /** Why the confirm action cannot be submitted yet; null when the draft is complete. */
  submitDisabledReason: string | null;
  statusText: string | null;
  statusTone: AccountingClosePeriodReopenTone;
  begin: () => void;
  cancel: () => void;
  updateDraft: (patch: Partial<AccountingClosePeriodReopenDraft>) => void;
  submit: () => Promise<void>;
}

export interface AccountingClosePeriodReopenOptions {
  workflow: OperationsContinuityWorkflow | null;
  closePlan: ClosePeriodPlan | null;
  setClosePlan: (plan: ClosePeriodPlan) => void;
  reopenClosePeriod?: (request: ReopenClosePeriodRequest) => Promise<ClosePeriodReopenResult>;
  /** True while another close/report-package action is in flight. */
  otherActionBusy: boolean;
  /** One person runs this book. The server checks this again. */
  singlePerson?: boolean;
}

export function createAccountingClosePeriodReopenDraft(): AccountingClosePeriodReopenDraft {
  return { rationale: "", incidentId: "", justification: "", approvalReference: "", impactSummary: "", evidenceLinks: "" };
}

export function parseClosePeriodReopenEvidenceLinks(value: string): string[] {
  return Array.from(new Set(value.split(/[\r\n,]+/).map((link) => link.trim()).filter(Boolean)));
}

const REQUIRED_REOPEN_FIELDS: ReadonlyArray<[keyof Omit<AccountingClosePeriodReopenDraft, "evidenceLinks">, string]> = [
  ["rationale", "rationale"],
  ["incidentId", "incident ID"],
  ["justification", "justification"],
  ["approvalReference", "approval reference"],
  ["impactSummary", "impact summary"]
];

/** Returns why the draft cannot be submitted, or null when every governed field is present. */
export function validateClosePeriodReopenDraft(draft: AccountingClosePeriodReopenDraft, singlePerson = false): string | null {
  if (singlePerson) {
    return draft.rationale.trim() ? null : "Write why the period needs to be reopened.";
  }
  const missing = REQUIRED_REOPEN_FIELDS.filter(([field]) => !draft[field].trim()).map(([, label]) => label);
  if (parseClosePeriodReopenEvidenceLinks(draft.evidenceLinks).length === 0) {
    missing.push("at least one evidence link");
  }
  return missing.length > 0 ? `Enter ${missing.join(", ")} before confirming the reopen.` : null;
}

export function buildClosePeriodReopenRequest(
  workflow: OperationsContinuityWorkflow,
  closePlan: ClosePeriodPlan,
  draft: AccountingClosePeriodReopenDraft
): ReopenClosePeriodRequest {
  return {
    workflowId: workflow.workflowId,
    expectedWorkflowVersion: closePlan.workflowVersion ?? workflow.version,
    // The server replaces actor and role with the authenticated controller.
    actor: "browser-accounting-controller",
    role: "Controller",
    rationale: draft.rationale.trim(),
    incidentId: draft.incidentId.trim(),
    justification: draft.justification.trim(),
    approvalReference: draft.approvalReference.trim(),
    impactSummary: draft.impactSummary.trim(),
    evidenceLinks: parseClosePeriodReopenEvidenceLinks(draft.evidenceLinks),
    correlationId: `close-period-reopen:${workflow.workflowId}:${closePlan.periodId}`,
    actionOrigin: "HumanOperator"
  };
}

function describeReopenResult(result: ClosePeriodReopenResult, periodId: string): { text: string; tone: AccountingClosePeriodReopenTone } {
  const issues = result.issues ?? [];
  const messages = issues.map((issue) => issue.message).filter(Boolean).join(" ");
  if (result.isReopened) {
    return { text: `Reopened close period ${result.plan?.periodId ?? periodId}. Posting is allowed again under the approved reopen.`, tone: "success" };
  }
  const critical = issues.filter((issue) => issue.severity === "Critical").length;
  if (critical > 0) {
    return { text: `Close period reopen blocked by ${formatCount(critical, "critical issue")}.${messages ? ` ${messages}` : ""}`, tone: "danger" };
  }
  if (messages) {
    return { text: messages, tone: "neutral" };
  }
  return { text: "Close period reopen did not complete.", tone: "danger" };
}

export function useAccountingClosePeriodReopenViewModel({
  workflow,
  closePlan,
  setClosePlan,
  reopenClosePeriod,
  otherActionBusy,
  singlePerson = false
}: AccountingClosePeriodReopenOptions): AccountingClosePeriodReopenViewModel {
  const [armed, setArmed] = useState(false);
  const [busy, setBusy] = useState(false);
  const [draft, setDraft] = useState<AccountingClosePeriodReopenDraft>(createAccountingClosePeriodReopenDraft);
  const [statusText, setStatusText] = useState<string | null>(null);
  const [statusTone, setStatusTone] = useState<AccountingClosePeriodReopenTone>("neutral");
  const scopeKey = `${workflow?.workflowId ?? ""}|${closePlan?.periodId ?? ""}`;

  // A different workflow or period invalidates an armed reopen and its typed record.
  useEffect(() => {
    setArmed(false);
    setDraft(createAccountingClosePeriodReopenDraft());
    setStatusText(null);
    setStatusTone("neutral");
  }, [scopeKey]);

  const disabledReason = !reopenClosePeriod
    ? "Period reopen is not available in this session."
    : !workflow
      ? "A close workflow must be loaded before reopening the period."
      : !closePlan
        ? "A close plan must be loaded before reopening the period."
        : !closePlan.isPeriodLocked
          ? "Only a locked close period can be reopened."
          : busy || otherActionBusy
            ? "Close/report package action is running."
            : null;
  const draftReason = validateClosePeriodReopenDraft(draft, singlePerson);
  const submitDisabledReason = disabledReason ?? draftReason;

  const begin = useCallback(() => {
    if (disabledReason || !closePlan) {
      setStatusText(disabledReason);
      setStatusTone("danger");
      return;
    }
    setArmed(true);
    setStatusText(
      singlePerson
        ? `Reopening close period ${closePlan.periodId} allows posting again. Write the reason, then select Confirm reopen period.`
        : `Reopening close period ${closePlan.periodId} allows posting again. Record the incident, approval and evidence, then select Confirm reopen period.`
    );
    setStatusTone("neutral");
  }, [closePlan, disabledReason, singlePerson]);

  const cancel = useCallback(() => {
    setArmed(false);
    setStatusText(null);
    setStatusTone("neutral");
  }, []);

  const updateDraft = useCallback((patch: Partial<AccountingClosePeriodReopenDraft>) => {
    setDraft((current) => ({ ...current, ...patch }));
  }, []);

  const submit = useCallback(async () => {
    if (!armed || !workflow || !closePlan || !reopenClosePeriod) {
      return;
    }
    if (submitDisabledReason) {
      setStatusText(submitDisabledReason);
      setStatusTone("danger");
      return;
    }

    setBusy(true);
    setStatusText(null);
    setStatusTone("neutral");
    try {
      const result = await reopenClosePeriod(buildClosePeriodReopenRequest(workflow, closePlan, draft));
      if (result.plan) {
        setClosePlan(result.plan);
      }
      const described = describeReopenResult(result, closePlan.periodId);
      setStatusText(described.text);
      setStatusTone(described.tone);
      if (result.isReopened) {
        setArmed(false);
        setDraft(createAccountingClosePeriodReopenDraft());
      }
    } catch (error) {
      setStatusText(error instanceof Error && error.message ? error.message : "Close period could not be reopened.");
      setStatusTone("danger");
    } finally {
      setBusy(false);
    }
  }, [armed, closePlan, draft, reopenClosePeriod, setClosePlan, submitDisabledReason, workflow]);

  return useMemo(() => ({
    armed,
    busy,
    singlePerson,
    draft,
    buttonLabel: armed ? "Reopen armed" : "Reopen period",
    disabledReason,
    submitDisabledReason,
    statusText,
    statusTone,
    begin,
    cancel,
    updateDraft,
    submit
  }), [armed, begin, busy, cancel, disabledReason, draft, singlePerson, statusText, statusTone, submit, submitDisabledReason, updateDraft]);
}

/** One book's approval setting, or null until it is known. A failed read leaves the stricter screen in place. */
export function useLedgerBookOperation(ledgerBookId: string | null | undefined): LedgerBookOperation | null {
  const [operation, setOperation] = useState<LedgerBookOperation | null>(null);
  useEffect(() => {
    if (!ledgerBookId) return;
    const controller = new AbortController();
    getLedgerBookOperation(ledgerBookId, controller.signal)
      .then(result => { if (!controller.signal.aborted) setOperation(result); })
      .catch(() => { if (!controller.signal.aborted) setOperation(null); });
    return () => controller.abort();
  }, [ledgerBookId]);
  return operation?.ledgerBookId.toLowerCase() === ledgerBookId?.toLowerCase() ? operation : null;
}
