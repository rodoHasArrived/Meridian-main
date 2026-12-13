import type { DesignSystemSeverity } from "@/design-system/status";
import type {
  ApplySetupDataRootRequestDto,
  SetupDataRootFindingDto,
  SetupDataRootFindingSeverity,
  SetupDataRootPreviewDto,
  SetupDataRootPreviewStatus
} from "@/types";

export const SETUP_ASSISTANT_DATA_ROOT_PREVIEW_ROUTE = "/api/workstation/setup-assistant/data-root/preview";
export const SETUP_ASSISTANT_DATA_ROOT_ROUTE = "/api/workstation/setup-assistant/data-root";

interface Presentation {
  label: string;
  severity: DesignSystemSeverity;
}

const previewStatus: Record<SetupDataRootPreviewStatus, Presentation> = {
  NoChange: { label: "No change", severity: "info" },
  CanApply: { label: "Can be saved", severity: "ready" },
  NeedsAcknowledgement: { label: "Review consequences", severity: "action" },
  Rejected: { label: "Cannot be used", severity: "blocked" }
};

const findingSeverity: Record<SetupDataRootFindingSeverity, Presentation> = {
  Blocking: { label: "Blocks change", severity: "blocked" },
  Attention: { label: "Acknowledge", severity: "action" },
  Info: { label: "Note", severity: "info" }
};

const order: Record<SetupDataRootFindingSeverity, number> = { Blocking: 0, Attention: 1, Info: 2 };

export function presentDataRootPreviewStatus(status: SetupDataRootPreviewStatus): Presentation {
  return previewStatus[status] ?? { label: status, severity: "info" };
}

export function presentDataRootFinding(severity: SetupDataRootFindingSeverity): Presentation {
  return findingSeverity[severity] ?? { label: severity, severity: "info" };
}

export interface DataDirectoryPreviewViewModel {
  status: Presentation;
  /** Most severe first, keeping the host's order within one severity. */
  findings: Array<{ finding: SetupDataRootFindingDto; presentation: Presentation }>;
  /** Whether the preview allows a save at all. */
  canSave: boolean;
  /** Whether the save needs the operator's explicit acknowledgement first. */
  needsAcknowledgement: boolean;
}

export function buildDataDirectoryPreviewViewModel(preview: SetupDataRootPreviewDto): DataDirectoryPreviewViewModel {
  const findings = preview.findings
    .map((finding, index) => ({ finding, index, presentation: presentDataRootFinding(finding.severity) }))
    .sort((left, right) => (order[left.finding.severity] ?? 3) - (order[right.finding.severity] ?? 3) || left.index - right.index)
    .map(({ finding, presentation }) => ({ finding, presentation }));
  return {
    status: presentDataRootPreviewStatus(preview.status),
    findings,
    canSave: preview.status === "CanApply" || preview.status === "NeedsAcknowledgement",
    needsAcknowledgement: preview.status === "NeedsAcknowledgement"
  };
}

/** The save is bound to the saved value the preview was produced against, so a concurrent change is refused. */
export function applyDataRootRequest(preview: SetupDataRootPreviewDto, acknowledged: boolean): ApplySetupDataRootRequestDto {
  return {
    proposedDataRoot: preview.proposedValue,
    expectedCurrentValue: preview.currentValue,
    acknowledgeConsequences: acknowledged
  };
}
