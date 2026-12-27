import { useLayoutEffect, useRef, useState } from "react";
import type { AccountingConfigurationWorkspace } from "@/types";
import type { AccountingChartAccountDraft, AccountingChartAccountEditorViewModel, AccountingConfigurationServices } from "./accounting-screen.view-model";

function scopeOf(workspace: AccountingConfigurationWorkspace | null) {
  return JSON.stringify([workspace?.tenantId, workspace?.companyId, workspace?.fundProfileId, workspace?.ledgerBookId]);
}

/** The configured book owns account codes. An edit cannot replace a retained code. */
export function useAccountingChartEditor(
  workspace: AccountingConfigurationWorkspace | null, loading: boolean,
  upsert: AccountingConfigurationServices["upsertChartNode"],
  onSaved: (saved: AccountingConfigurationWorkspace) => void,
  sessionKey: string
): AccountingChartAccountEditorViewModel {
  const scope = scopeOf(workspace);
  const [draft, setDraft] = useState(buildDefaultAccountingChartAccountDraft);
  const [statusText, setStatus] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);
  const pending = useRef<AbortController | null>(null);
  useLayoutEffect(() => {
    setDraft(buildDefaultAccountingChartAccountDraft());
    setStatus(null);
  }, [scope, sessionKey]);
  useLayoutEffect(() => {
    setBusy(false);
    return () => {
      pending.current?.abort();
      pending.current = null;
    };
  }, [workspace, loading, sessionKey]);

  const retainedCode = workspace?.chartOfAccounts.find(node =>
    node.nodeId.toLowerCase() === draft.nodeId.trim().toLowerCase())?.accountCode;
  const disabledReason = loading
    ? "Accounting configuration is still loading."
    : !workspace
      ? "Load accounting configuration before saving a chart account."
      : !draft.nodeId.trim()
        ? "Node id is required."
        : !draft.path.trim()
          ? "Account path is required."
          : !draft.accountName.trim()
            ? "Account name is required."
            : !draft.accountType.trim()
              ? "Account type is required."
              : !draft.evidenceText.trim() ? "Retained evidence is required." : null;

  const save = async () => {
    if (pending.current || !workspace || loading) return;
    const nodeId = draft.nodeId.trim();
    const path = draft.path.trim();
    const accountName = draft.accountName.trim();
    const accountType = draft.accountType.trim();
    const accountCode = retainedCode ?? draft.accountCode.trim();
    const evidenceLinks = draft.evidenceText.split(/\r?\n/).map(line => line.trim()).filter(Boolean);
    if (disabledReason || !evidenceLinks.length) {
      setStatus("Chart account is missing required fields.");
      return;
    }

    const request = new AbortController();
    pending.current = request;
    setBusy(true);
    setStatus(null);
    try {
      const refreshed = await upsert({
        fundProfileId: workspace.fundProfileId,
        ledgerBookId: workspace.ledgerBookId ?? null,
        actor: "browser-accounting-operator",
        correlationId: `browser-chart-account-upsert-${nodeId}-${Date.now()}`,
        evidenceLinks,
        node: {
          nodeId,
          path,
          accountName,
          accountType,
          ...(accountCode ? { accountCode } : {}),
          parentPath: draft.parentPath.trim() || null,
          financialAccountId: draft.financialAccountId.trim() || null,
          isArchived: false
        }
      }, { signal: request.signal });
      if (request.signal.aborted) return;
      if (scopeOf(refreshed) !== scope) {
        setStatus("The response did not match the active fund and book. Refresh before retrying.");
        return;
      }

      setStatus(`Saved chart account ${path}.`);
      setDraft(buildNextAccountingChartAccountDraft(refreshed));
      onSaved(refreshed);
    } catch {
      if (!request.signal.aborted) setStatus("Chart account setup failed. Check your permissions and refresh before retrying.");
    } finally {
      if (pending.current === request) {
        pending.current = null;
        setBusy(false);
      }
    }
  };

  return {
    draftScopeKey: JSON.stringify([scope, sessionKey]),
    nodeIdValue: draft.nodeId, pathValue: draft.path, accountNameValue: draft.accountName,
    accountTypeValue: draft.accountType, accountCodeValue: retainedCode ?? draft.accountCode,
    accountCodeReadOnly: retainedCode != null, parentPathValue: draft.parentPath,
    financialAccountIdValue: draft.financialAccountId, evidenceValue: draft.evidenceText,
    saveButtonLabel: busy ? "Saving chart account" : "Save chart account",
    saveDisabledReason: disabledReason, statusText, saveBusy: busy, canSave: !disabledReason && !busy,
    updateDraft: patch => {
      if (pending.current) return;
      setDraft(current => ({ ...current, ...patch }));
      setStatus(null);
    },
    save
  };
}

function buildDefaultAccountingChartAccountDraft(): AccountingChartAccountDraft {
  return {
    nodeId: "assets-cash-operating",
    path: "Assets:Cash:Operating",
    accountName: "Operating Cash",
    accountType: "Asset",
    accountCode: "",
    parentPath: "Assets:Cash",
    financialAccountId: "",
    evidenceText: "browser://accounting/configure/chart-account/setup"
  };
}

function buildNextAccountingChartAccountDraft(workspace: AccountingConfigurationWorkspace): AccountingChartAccountDraft {
  const nextIndex = workspace.chartOfAccounts.filter((node) => !node.isArchived).length + 1;
  return {
    nodeId: `chart-account-${nextIndex}`,
    path: `Assets:Configured Account ${nextIndex}`,
    accountName: `Configured Account ${nextIndex}`,
    accountType: "Asset",
    accountCode: "",
    parentPath: "Assets",
    financialAccountId: "",
    evidenceText: `browser://accounting/configure/chart-account/${nextIndex}`
  };
}
