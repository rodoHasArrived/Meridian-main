import { DecisionReviewDialog } from "@/components/meridian/decision-review";
import type { DecisionReviewOutcome } from "@/components/meridian/decision-review.view-model";
import type { DetailField } from "@/components/meridian/detail-pane.view-model";
import type {
  ReportingTemplateLifecycleActionRow,
  ReportingTemplateRow
} from "@/screens/reporting-screen.view-model";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type { ReportTemplateDecisionRequest, ReportTemplateGovernanceRecord } from "@/types";

export interface ReportingTemplateDecision {
  template: ReportingTemplateRow;
  action: ReportingTemplateLifecycleActionRow;
  /** Exactly what the operator typed; it is sent as the decision's rationale. */
  rationale: string;
  outcome: DecisionReviewOutcome;
}

const DECISION_COPY: Record<ReportingTemplateLifecycleActionRow["kind"], {
  title: string;
  description: string;
  statements: string[];
  rationaleHint: string;
  confirm: string;
}> = {
  approve: {
    title: "Approve report template",
    description: "Check the template version before approving it. Your rationale is kept in the template's audit trail.",
    statements: [
      "This version becomes approved and can be used for new report runs.",
      "The server refuses an approval by the person who created or submitted this version."
    ],
    rationaleHint: "Say what you checked. This text is recorded as written.",
    confirm: "Approve"
  },
  reject: {
    title: "Reject report template",
    description: "Check the template version before returning it. Your rationale is kept in the template's audit trail.",
    statements: ["This version is returned to its author and cannot be used for report runs until it is resubmitted."],
    rationaleHint: "Say what has to change. This text is recorded as written.",
    confirm: "Reject"
  },
  submit: {
    title: "Submit report template for review",
    description: "Check the template version before sending it for review. Your note is kept in the template's audit trail.",
    statements: ["This version is sent for independent review. It cannot be used for report runs until it is approved."],
    rationaleHint: "Say what the reviewer should look at. This text is recorded as written.",
    confirm: "Submit"
  }
};

/** The request carries the operator's own words; only the approval reference is generated. */
export function buildReportTemplateDecisionRequest(
  template: ReportingTemplateRow,
  action: ReportingTemplateLifecycleActionRow,
  rationale: string
): ReportTemplateDecisionRequest {
  const typed = rationale.trim();
  return action.kind === "approve"
    ? { rationale: typed, approvalReference: `browser-template-approval:${template.templateName}:v${template.versionNumber}` }
    : { rationale: typed };
}

export function buildTemplateDecisionSubjectFields(
  template: ReportingTemplateRow,
  action: ReportingTemplateLifecycleActionRow
): DetailField[] {
  return [
    { label: "Template", value: template.name, kind: "text" },
    { label: "Version", value: `v${template.versionNumber}`, kind: "code" },
    { label: "Family", value: template.family, kind: "text" },
    { label: "Current status", value: template.statusLabel, kind: "text" },
    { label: "Status after this decision", value: action.targetStatus, kind: "text" },
    { label: "Access", value: template.accessSummary, kind: "text" },
    { label: "Review history", value: template.approvalSummary, kind: "text" }
  ];
}

export function buildTemplateDecisionReceiptFields(
  record: ReportTemplateGovernanceRecord,
  action: ReportingTemplateLifecycleActionRow
): DetailField[] {
  const decidedBy = action.kind === "approve" ? record.approvedBy
    : action.kind === "reject" ? record.rejectedBy : record.submittedBy;
  return [
    { label: "Decision", value: action.label, kind: "text" },
    { label: "Template", value: `${record.definition.templateId.name} v${record.definition.templateId.version}`, kind: "text" },
    { label: "Status", value: record.status, kind: "text" },
    { label: "Recorded by", value: decidedBy ?? record.updatedBy ?? VALUE_STATE_LABELS.unavailable, kind: "text" },
    { label: "Rationale", value: record.decisionRationale ?? "Not returned by the server", kind: "text" },
    { label: "Approval reference", value: record.approvalReference ?? "", kind: "code" }
  ];
}

export function ReportingTemplateDecisionReview({
  decision,
  onRationaleChange,
  onConfirm,
  onClose
}: {
  decision: ReportingTemplateDecision | null;
  onRationaleChange: (value: string) => void;
  onConfirm: () => void;
  onClose: () => void;
}) {
  if (!decision) {
    return null;
  }
  const { template, action, rationale, outcome } = decision;
  const copy = DECISION_COPY[action.kind];

  return (
    <DecisionReviewDialog
      open
      onClose={onClose}
      title={copy.title}
      description={copy.description}
      subject={buildTemplateDecisionSubjectFields(template, action)}
      consequence={{ statements: copy.statements }}
      rationale={{
        label: "Rationale",
        value: rationale,
        onChange: onRationaleChange,
        required: true,
        hint: copy.rationaleHint,
        maxLength: 4000
      }}
      confirmLabel={`${copy.confirm} ${template.name} v${template.versionNumber}`}
      onConfirm={onConfirm}
      outcome={outcome}
    />
  );
}
