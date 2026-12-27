import type { CloseWorkflowQuery } from "./accounting-screen.close-sources";

const SECURITY_MASTER_DRILL_IN_TAB_IDS = ["identity", "reference", "schedules", "lots", "passport", "evidence"] as const;

type SecurityMasterDrillInTabId = (typeof SECURITY_MASTER_DRILL_IN_TAB_IDS)[number];

export function isSecurityMasterDrillInTabId(value: string | null): value is SecurityMasterDrillInTabId {
  return SECURITY_MASTER_DRILL_IN_TAB_IDS.includes(value as SecurityMasterDrillInTabId);
}

export function resolveSecurityMasterDrillInTab(search: string): SecurityMasterDrillInTabId {
  const requested = new URLSearchParams(search).get("tab");
  return isSecurityMasterDrillInTabId(requested) ? requested : "identity";
}

export function buildSecurityMasterDrillInSearch(search: string, tabId: SecurityMasterDrillInTabId): string {
  const params = new URLSearchParams(search);
  params.set("tab", tabId);
  const serialized = params.toString();
  return serialized ? `?${serialized}` : "";
}

export type SecurityMasterView = "attention" | "securities" | "tools";

export const securityMasterViews: { id: SecurityMasterView; label: string; panelId: string }[] = [
  { id: "attention", label: "Needs attention", panelId: "security-master-attention-view" },
  { id: "securities", label: "Securities", panelId: "security-master-securities-view" },
  { id: "tools", label: "Bonds & curves", panelId: "security-master-tools-view" }
];

export function isSecurityMasterView(value: string | null): value is SecurityMasterView {
  return securityMasterViews.some((view) => view.id === value);
}

// Written by the operator inbox and by the rate-repair queue itself; closing that queue keeps its hash.
const securityMasterToolHashes = ["#saved-bond-studies", "#security-rate-repairs"];

/** The named view, else the one an existing deep link points into, else what needs attention. */
export function resolveSecurityMasterView(search: string, hash: string): SecurityMasterView {
  const params = new URLSearchParams(search);
  const requested = params.get("view");
  if (isSecurityMasterView(requested)) return requested;
  if (hash.startsWith("#bond-ladder") || securityMasterToolHashes.includes(hash) || params.get("rateRepair") === "queue") return "tools";
  if (hash === "#security-detail-page-title") return "securities";
  return ["securityId", "tab", "bondAction"].some((key) => params.get(key)?.trim()) ? "securities" : "attention";
}

export function buildSecurityMasterViewSearch(search: string, view: SecurityMasterView): string {
  const params = new URLSearchParams(search);
  params.set("view", view);
  return `?${params}`;
}

export function resolveExplorerSecurityId(recordId: string): string | null {
  const [recordType, securityId, ...extraSegments] = recordId.split(":");
  return (recordType === "security" || recordType === "security-instrument") && securityId && extraSegments.length === 0
    ? securityId
    : null;
}

export function parseCloseWorkflowQuery(search: string): CloseWorkflowQuery {
  const params = new URLSearchParams(search);
  return {
    fundProfileId: normalizeOptionalQueryValue(params.get("fundProfileId")),
    entityId: normalizeOptionalQueryValue(params.get("entityId")),
    fundAccountId: normalizeOptionalQueryValue(params.get("fundAccountId")),
    ledgerBookId: normalizeOptionalQueryValue(params.get("ledgerBookId")),
    periodId: normalizeOptionalQueryValue(params.get("periodId")),
    status: normalizeOptionalQueryValue(params.get("workflowStatus"))
  };
}

function normalizeOptionalQueryValue(value: string | null): string | undefined {
  const normalized = value?.trim();
  return normalized ? normalized : undefined;
}
