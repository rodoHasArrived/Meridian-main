import {
  ASSET_REVIEW_ONLY_REASON,
  buildManualJournalLifecycleChecklist,
  buildManualJournalLifecycleCommands,
  formatManualJournalLifecycleCorrection,
  formatManualJournalLifecycleTransition,
  lifecycleActionNotes,
} from "./accounting-screen.journal-lifecycle";
import { getAssetAccountingDraftCapabilities } from "@/lib/api/asset-accounting-workflow.api";
import { useAssetAccountingWorkflow } from "./accounting-screen.asset-workflow";
import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  applyManualJournalEntryLifecycleAction,
  attachManualJournalEntryEvidence,
  getManualJournalEntryWorkbench,
  saveManualJournalEntryDraft,
  searchSecurities,
  submitManualJournalEntryApproval,
  validateManualJournalEntryDraft,
  type ManualJournalEntryWorkbenchQuery,
} from "@/lib/api";
import { describeApiError, isApiError, type ApiErrorDisplay } from "@/lib/api-errors";
import {
  formatDateTimeLabel,
} from "./accounting-screen.formatting";
import {
  DEFAULT_ACCOUNTING_BASIS,
  buildPrivateCapitalFundEventCommandCenterRoute,
  manualJournalPrivateCapitalReadinessTone,
  normalizeQueryValue,
} from "./accounting-screen.view-model.shared";
import type {
  AccountingConfigurationIssueViewModel,
  ManualJournalBalanceImpactRowViewModel,
  ManualJournalEvidenceAttachmentDraft,
  ManualJournalEntryWorkbenchServices,
  ManualJournalEntryWorkbenchViewModel,
  ManualJournalLineValidationBadge,
  ManualJournalLifecycleConflict,
  ManualJournalPaymentIntentWorkflowRowViewModel,
  ManualJournalPrivateCapitalAccountRowViewModel,
  ManualJournalPrivateCapitalActivityViewModel,
  ManualJournalPrivateCapitalCapitalAccountSubledgerRowViewModel,
  ManualJournalPrivateCapitalEvidenceCategoryViewModel,
  ManualJournalPrivateCapitalFundEventLedgerRecordViewModel,
  ManualJournalPrivateCapitalFundEventRowViewModel,
  ManualJournalPrivateCapitalLedgerImpactRowViewModel,
  ManualJournalPrivateCapitalReportOutputRowViewModel,
  ManualJournalPrivateCapitalSubledgerEntryRowViewModel,
} from "./accounting-screen.view-model";
import type {
  AccountingTemplateLineSide,
  ChartOfAccountsNode,
  JournalEntryLifecycleAction,
  JournalEntryLifecycleActionResult,
  ManualJournalEntryDraft,
  ManualJournalEntryEvidenceAttachment,
  ManualJournalEntryLine,
  ManualJournalEntryWorkbench,
  PaymentIntentWorkflow,
  PrivateCapitalActivityProjection,
  PrivateCapitalCapitalAccountActivity,
  PrivateCapitalCapitalAccountSubledger,
  PrivateCapitalCapitalAccountSubledgerEntry,
  PrivateCapitalEvidenceCategory,
  PrivateCapitalFundEvent,
  PrivateCapitalFundEventLedgerRecord,
  PrivateCapitalLedgerImpact,
  PrivateCapitalPaymentIntentEvidence,
  PrivateCapitalReportOutput,
  SecurityMasterEntry,
} from "@/types";
import {
  withManualJournalTotals,
  buildManualJournalEditableSignature,
  isManualJournalEditable,
  writeManualJournalRecoverySnapshot,
  readManualJournalRecoverySnapshot,
  clearManualJournalRecoverySnapshot,
  rebaseManualJournalEdits
} from "./accounting-screen.journal-recovery";
import { sumAmounts } from "@/lib/exact-decimal";
import { formatCount, formatCurrencyAmount, formatCurrencyWithCode, VALUE_STATE_LABELS } from "@/lib/format";

const defaultManualJournalEntryWorkbenchServices: ManualJournalEntryWorkbenchServices = {
  getAssetCapabilities: getAssetAccountingDraftCapabilities,
  getWorkbench: (query) => getManualJournalEntryWorkbench(query),
  searchSecurities: (query) => searchSecurities(query, 8, true),
  saveDraft: (request) => saveManualJournalEntryDraft(request),
  validateDraft: (request) => validateManualJournalEntryDraft(request),
  submitApproval: (request) => submitManualJournalEntryApproval(request),
  attachEvidence: (request) => attachManualJournalEntryEvidence(request),
  applyLifecycleAction: (request) => applyManualJournalEntryLifecycleAction(request)
};

const MANUAL_JOURNAL_AUTOSAVE_DELAY_MS = 1_200;

function journalConflictChanges(before: ManualJournalEntryDraft, after: ManualJournalEntryDraft): ManualJournalLifecycleConflict["changes"] {
  const fields: Array<[string, unknown, unknown]> = [
    ["Version", before.version, after.version], ["Status", before.status, after.status],
    ["Entity", before.entityId, after.entityId], ["Book", before.ledgerBookId, after.ledgerBookId],
    ["Period", before.periodId, after.periodId], ["Currency", before.currency, after.currency],
    ["Accounting date", before.accountingDate, after.accountingDate], ["Memo", before.memo, after.memo],
    ["Total debits", `${before.totalDebits} ${before.currency}`, `${after.totalDebits} ${after.currency}`],
    ["Total credits", `${before.totalCredits} ${before.currency}`, `${after.totalCredits} ${after.currency}`]
  ];
  const ids = new Set([...before.lines.map((line) => line.lineId), ...after.lines.map((line) => line.lineId)]);
  const describeLine = (line: ManualJournalEntryLine | undefined) => line
    ? `${line.side} ${line.amount} ${line.currency} · ${line.accountPath || "Account not recorded"} · ${line.description ?? ""}` : VALUE_STATE_LABELS.unavailable;
  for (const id of ids) fields.push([`Line ${id}`, describeLine(before.lines.find((line) => line.lineId === id)), describeLine(after.lines.find((line) => line.lineId === id))]);
  return fields.filter(([, previous, current]) => previous !== current)
    .map(([label, previous, current]) => ({ label, before: previous == null ? VALUE_STATE_LABELS.unavailable : String(previous), after: current == null ? VALUE_STATE_LABELS.unavailable : String(current) }));
}

export function useManualJournalEntryWorkbenchViewModel(
  active: boolean,
  services: ManualJournalEntryWorkbenchServices = defaultManualJournalEntryWorkbenchServices,
  search = "",
  sessionIdentity: string | null = null
): ManualJournalEntryWorkbenchViewModel {
  const [workbench, setWorkbench] = useState<ManualJournalEntryWorkbench | null>(null);
  const [draft, setDraft] = useState<ManualJournalEntryDraft>(() => createManualJournalEntryDraft());
  const [selectedLineId, setSelectedLineId] = useState(draft.lines[0]?.lineId ?? "line-1");
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState<ApiErrorDisplay | null>(null);
  const [saveBusy, setSaveBusy] = useState(false);
  const [validateBusy, setValidateBusy] = useState(false);
  const [submitBusy, setSubmitBusy] = useState(false);
  const [attachEvidenceBusy, setAttachEvidenceBusy] = useState(false);
  const [attachEvidenceStatusText, setAttachEvidenceStatusText] = useState<string | null>(null);
  const [securitySearchQuery, setSecuritySearchQuery] = useState("");
  const [securitySearchResults, setSecuritySearchResults] = useState<SecurityMasterEntry[]>([]);
  const [securitySearchBusy, setSecuritySearchBusy] = useState(false);
  const [securitySearchError, setSecuritySearchError] = useState<ApiErrorDisplay | null>(null);
  const [attachmentDraft, setAttachmentDraft] = useState<ManualJournalEvidenceAttachmentDraft>(() => createManualJournalAttachmentDraft());
  const [lifecycleBusyAction, setLifecycleBusyAction] = useState<JournalEntryLifecycleAction | null>(null);
  const [lifecycleStatusText, setLifecycleStatusText] = useState<string | null>(null);
  const [lifecycleConflict, setLifecycleConflict] = useState<ManualJournalLifecycleConflict | null>(null);
  const lifecycleRequest = useRef(0);
  const lifecycleSending = useRef(false);
  const activeRef = useRef(active);
  activeRef.current = active;
  const sessionRef = useRef(sessionIdentity);
  sessionRef.current = sessionIdentity;
  const [lifecycleCorrectionDrafts, setLifecycleCorrectionDrafts] = useState<ManualJournalEntryDraft[]>([]);
  const [validatedDraftSignature, setValidatedDraftSignature] = useState<string | null>(null);
  const [savedDraftSignature, setSavedDraftSignature] = useState<string | null>(null);
  const [saveState, setSaveState] = useState<ManualJournalEntryWorkbenchViewModel["saveState"]>("saved");
  const [lastSavedAtUtc, setLastSavedAtUtc] = useState<string | null>(null);
  const [recoveryStatusText, setRecoveryStatusText] = useState<string | null>(null);
  const [recoveryBaseline, setRecoveryBaseline] = useState<ManualJournalEntryDraft | null>(null);
  const draftRef = useRef(draft);
  const pendingSaves = useRef(new Map<string, Promise<ManualJournalEntryDraft | undefined>>());
  const attaching = useRef(false);
  const submitting = useRef(false);
  const query = useMemo(() => parseManualJournalEntryWorkbenchQuery(search), [search]);
  const queryKey = JSON.stringify(query);
  const queryKeyRef = useRef(queryKey);
  queryKeyRef.current = queryKey;
  const saveKey = useCallback((entry: ManualJournalEntryDraft) =>
    JSON.stringify([sessionRef.current, queryKeyRef.current, entry.fundProfileId, entry.ledgerBookId, entry.journalEntryId]), []);
  const refreshGeneration = useRef(0);
  const savedSignatureRef = useRef(savedDraftSignature);
  savedSignatureRef.current = savedDraftSignature;
  const [loadedQueryKey, setLoadedQueryKey] = useState<string | null>(null);

  useEffect(() => {
    lifecycleRequest.current += 1;
    lifecycleSending.current = false;
    setLifecycleBusyAction(null);
    setLifecycleConflict(null);
    setLifecycleStatusText(null);
    return () => { lifecycleRequest.current += 1; lifecycleSending.current = false; };
  }, [active, queryKey, sessionIdentity, draft.journalEntryId]);

  const openRetainedDraft = useCallback((selected: ManualJournalEntryDraft, exactRecovery = false) => {
    const recovered = readManualJournalRecoverySnapshot(selected, exactRecovery);
    const openedDraft = recovered?.draft ?? selected;
    setDraft(openedDraft);
    setSaveBusy(pendingSaves.current.has(saveKey(openedDraft)));
    setAttachmentDraft(createManualJournalAttachmentDraft());
    setAttachEvidenceStatusText(null);
    setSelectedLineId(openedDraft.lines[0]?.lineId ?? "line-1");
    setValidatedDraftSignature(null);
    setSavedDraftSignature(buildManualJournalEditableSignature(selected));
    setLastSavedAtUtc(selected.updatedAtUtc);
    setRecoveryBaseline(recovered ? selected : null);
    setRecoveryStatusText(recovered
      ? `Recovered unsaved changes captured ${formatDateTimeLabel(recovered.capturedAtUtc)}.` : null);
    setSaveState(recovered ? "recovered" : "saved");
  }, [saveKey]);

  useEffect(() => {
    draftRef.current = draft;
  }, [draft]);

  const refresh = useCallback(async () => {
    const generation = ++refreshGeneration.current;
    setLoading(true);
    setError(null);
    setValidatedDraftSignature(null);
    try {
      const next = await services.getWorkbench(query);
      if (generation !== refreshGeneration.current || queryKeyRef.current !== queryKey) return;
      const targeted = !!query.journalEntryId;
      const selected = targeted
        ? next.drafts.find((item) => item.journalEntryId.toLowerCase() === query.journalEntryId!.toLowerCase()
          && !!query.fundProfileId && next.fundProfileId === query.fundProfileId && item.fundProfileId === query.fundProfileId
          && !!query.ledgerBookId && next.ledgerBookId?.toLowerCase() === query.ledgerBookId.toLowerCase() && item.ledgerBookId?.toLowerCase() === query.ledgerBookId.toLowerCase()
          && !!query.periodId && item.periodId?.toLowerCase() === query.periodId.toLowerCase())
        : ensureManualJournalDraftScope(
          next.drafts[0] ?? createManualJournalEntryDraft(next.fundProfileId || query.fundProfileId || "default-fund", next.ledgerBookId ?? query.ledgerBookId ?? null,
            resolveLedgerBookCurrency(next, next.ledgerBookId ?? query.ledgerBookId ?? null)), next, query);
      if (!selected) throw new Error("The requested journal draft is unavailable in the selected fund, book and period.");
      const current = draftRef.current;
      if (savedSignatureRef.current !== null && buildManualJournalEditableSignature(current) !== savedSignatureRef.current) {
        writeManualJournalRecoverySnapshot(current);
      }
      setWorkbench(next);
      setLoadedQueryKey(queryKey);
      openRetainedDraft(selected, targeted);
    } catch (err) {
      if (generation !== refreshGeneration.current || queryKeyRef.current !== queryKey) return;
      setWorkbench(null);
      setError(describeApiError(err, "Manual journal entry workbench could not load."));
    } finally {
      if (generation === refreshGeneration.current && queryKeyRef.current === queryKey) setLoading(false);
    }
  }, [openRetainedDraft, query, queryKey, services]);

  useEffect(() => {
    if (active) void refresh();
    return () => { refreshGeneration.current += 1; };
  }, [active, refresh]);

  const accountOptions = useMemo(
    () => (workbench?.chartOfAccounts ?? [])
      .filter((account) => !account.isArchived)
      .map((account) => ({
        value: account.path,
        label: `${account.path} - ${account.accountName}`
      })),
    [workbench]
  );

  const applyServerDraft = useCallback((
    next: ManualJournalEntryDraft,
    validationIsCurrent = false,
    persisted = true
  ) => {
    setDraft(next);
    setValidatedDraftSignature(validationIsCurrent ? buildManualJournalValidationSignature(next) : null);
    setSelectedLineId((selected) => next.lines.some((line) => line.lineId === selected) ? selected : next.lines[0]?.lineId ?? "line-1");
    if (!persisted) return;
    setSavedDraftSignature(buildManualJournalEditableSignature(next));
    setLastSavedAtUtc(next.updatedAtUtc);
    setSaveState("saved");
    setRecoveryBaseline(null);
    setRecoveryStatusText(null);
    clearManualJournalRecoverySnapshot(next);
    setWorkbench((current) => current
      ? {
        ...current,
        drafts: [next, ...current.drafts.filter((item) => item.journalEntryId !== next.journalEntryId)]
      }
      : current);
  }, []);

  const applyLifecycleResult = useCallback((result: JournalEntryLifecycleActionResult) => {
    const generated = result.generatedJournalEntries ?? [];
    setDraft(result.journalEntry);
    setValidatedDraftSignature(null);
    setSelectedLineId(result.journalEntry.lines[0]?.lineId ?? selectedLineId);
    setLifecycleCorrectionDrafts(generated);
    setLifecycleStatusText(`${result.transition.action} recorded: ${result.transition.fromStatus} → ${result.transition.toStatus}`);
    setSavedDraftSignature(buildManualJournalEditableSignature(result.journalEntry));
    setLastSavedAtUtc(result.journalEntry.updatedAtUtc);
    setSaveState("saved");
    setRecoveryBaseline(null);
    setRecoveryStatusText(null);
    clearManualJournalRecoverySnapshot(result.journalEntry);
    setWorkbench((current) => {
      if (!current) {
        return current;
      }

      const nextDrafts = [result.journalEntry, ...generated];
      const nextIds = new Set(nextDrafts.map((item) => item.journalEntryId));
      return {
        ...current,
        drafts: [...nextDrafts, ...current.drafts.filter((item) => !nextIds.has(item.journalEntryId))]
      };
    });
  }, [selectedLineId]);

  const assetWorkflow = useAssetAccountingWorkflow({ draft, active: active && !loading && !!workbench && loadedQueryKey === queryKey, sessionIdentity,
    load: services.getAssetCapabilities, execute: services.applyLifecycleAction,
    onResult: applyLifecycleResult, refreshWorkbench: refresh });

  const updateHeader = useCallback<ManualJournalEntryWorkbenchViewModel["updateHeader"]>((field, value) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return;
    setValidatedDraftSignature(null);
    setSaveState("unsaved");
    setDraft((current) => ({ ...current, [field]: value }));
  }, []);

  const updateLine = useCallback<ManualJournalEntryWorkbenchViewModel["updateLine"]>((lineId, patch) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return;
    setValidatedDraftSignature(null);
    setSaveState("unsaved");
    setDraft((current) => ({
      ...withManualJournalTotals({
        ...current,
        lines: current.lines.map((line) => {
          if (line.lineId !== lineId) return line;
          const next = { ...line, ...patch };
          // Normalization copies the security into the posting dimensions on the first save.
          if (patch.securityId !== undefined) next.dimensions = { ...next.dimensions, instrumentId: patch.securityId };
          return next;
        })
      })
    }));
  }, []);

  const updateDraftDimensions = useCallback<ManualJournalEntryWorkbenchViewModel["updateDraftDimensions"]>((patch) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return;
    setValidatedDraftSignature(null);
    setSaveState("unsaved");
    setDraft((current) => ({
      ...current,
      dimensions: {
        ...(current.dimensions ?? {}),
        ...patch
      }
    }));
  }, []);

  const searchSecurityMaster = useCallback(async () => {
    const query = securitySearchQuery.trim();
    if (query.length < 2) {
      setSecuritySearchResults([]);
      setSecuritySearchError(null);
      return;
    }

    setSecuritySearchBusy(true);
    setSecuritySearchError(null);
    try {
      setSecuritySearchResults(await services.searchSecurities(query));
    } catch (err) {
      setSecuritySearchError(describeApiError(err, "Security Master search failed."));
      setSecuritySearchResults([]);
    } finally {
      setSecuritySearchBusy(false);
    }
  }, [securitySearchQuery, services]);

  const selectSecurity = useCallback<ManualJournalEntryWorkbenchViewModel["selectSecurity"]>((lineId, security) => {
    updateLine(lineId, {
      securityId: security.securityId,
      securityDisplayName: security.displayName
    });
    setSecuritySearchQuery(security.displayName);
    setSecuritySearchResults([]);
  }, [updateLine]);

  const clearSecurity = useCallback<ManualJournalEntryWorkbenchViewModel["clearSecurity"]>((lineId) => {
    updateLine(lineId, {
      securityId: null,
      securityDisplayName: null
    });
  }, [updateLine]);

  const addLine = useCallback((side: AccountingTemplateLineSide) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return;
    const line = createManualJournalEntryLine(side, draft.currency, accountOptions[0]?.value ?? "");
    setValidatedDraftSignature(null);
    setSaveState("unsaved");
    setDraft((current) => withManualJournalTotals({ ...current, lines: [...current.lines, line] }));
    setSelectedLineId(line.lineId);
  }, [accountOptions, draft.currency]);

  const insertLineAfter = useCallback<ManualJournalEntryWorkbenchViewModel["insertLineAfter"]>((lineId, side) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return lineId;
    const currentDraft = draftRef.current;
    const sourceIndex = currentDraft.lines.findIndex((line) => line.lineId === lineId);
    const source = sourceIndex >= 0 ? currentDraft.lines[sourceIndex] : null;
    const line = createManualJournalEntryLine(
      side ?? source?.side ?? "Debit",
      currentDraft.currency,
      source?.accountPath ?? accountOptions[0]?.value ?? ""
    );
    setValidatedDraftSignature(null);
    setSaveState("unsaved");
    setDraft((current) => {
      const index = current.lines.findIndex((item) => item.lineId === lineId);
      const insertionIndex = index >= 0 ? index + 1 : current.lines.length;
      const lines = [...current.lines];
      lines.splice(insertionIndex, 0, line);
      return withManualJournalTotals({ ...current, lines });
    });
    setSelectedLineId(line.lineId);
    return line.lineId;
  }, [accountOptions]);

  const duplicateLine = useCallback<ManualJournalEntryWorkbenchViewModel["duplicateLine"]>((lineId) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return null;
    const source = draftRef.current.lines.find((line) => line.lineId === lineId);
    if (!source) {
      return null;
    }

    const duplicate = {
      ...source,
      lineId: newClientId(),
      description: source.description ? `${source.description} (copy)` : null
    };
    setValidatedDraftSignature(null);
    setSaveState("unsaved");
    setDraft((current) => {
      const index = current.lines.findIndex((line) => line.lineId === lineId);
      const lines = [...current.lines];
      lines.splice(index >= 0 ? index + 1 : current.lines.length, 0, duplicate);
      return withManualJournalTotals({ ...current, lines });
    });
    setSelectedLineId(duplicate.lineId);
    return duplicate.lineId;
  }, []);

  const removeLine = useCallback<ManualJournalEntryWorkbenchViewModel["removeLine"]>((lineId) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return;
    setDraft((current) => {
      if (current.lines.length <= 2) {
        return current;
      }

      setValidatedDraftSignature(null);
      setSaveState("unsaved");
      const nextLines = current.lines.filter((line) => line.lineId !== lineId);
      if (selectedLineId === lineId) {
        setSelectedLineId(nextLines[0]?.lineId ?? "line-1");
      }

      return withManualJournalTotals({ ...current, lines: nextLines });
    });
  }, [selectedLineId]);

  const updateAttachmentDraft = useCallback<ManualJournalEntryWorkbenchViewModel["updateAttachmentDraft"]>((patch) => {
    setAttachmentDraft((current) => ({ ...current, ...patch }));
  }, []);

  const removeAttachment = useCallback<ManualJournalEntryWorkbenchViewModel["removeAttachment"]>((attachmentId) => {
    if (submitting.current || draftRef.current.assetAccountingDraft) return;
    setDraft((current) => {
      const nextAttachments = (current.evidenceAttachments ?? []).filter((item) => item.attachmentId !== attachmentId);
      if (nextAttachments.length === (current.evidenceAttachments ?? []).length) {
        return current;
      }

      setValidatedDraftSignature(null);
      setSaveState("unsaved");
      const retainedUris = new Set(nextAttachments.map((item) => item.uri));
      return {
        ...current,
        evidenceAttachments: nextAttachments,
        evidenceLinks: current.evidenceLinks.filter((link) => retainedUris.has(link) || !(current.evidenceAttachments ?? []).some((item) => item.uri === link))
      };
    });
  }, []);

  const selectDraft = useCallback((journalEntryId: string) => {
    if (submitting.current) return;
    const selected = workbench?.drafts.find((item) => item.journalEntryId === journalEntryId);
    if (!selected) {
      return;
    }

    const current = draftRef.current;
    if (savedDraftSignature !== null && (pendingSaves.current.has(saveKey(current))
      || buildManualJournalEditableSignature(current) !== savedDraftSignature)) {
      writeManualJournalRecoverySnapshot(current);
    }

    openRetainedDraft(selected, true);
  }, [openRetainedDraft, saveKey, savedDraftSignature, workbench?.drafts]);

  const isCurrentDraft = useCallback((candidate: ManualJournalEntryDraft, checkVersion = true) => {
    const current = draftRef.current;
    return activeRef.current && sessionRef.current === sessionIdentity && queryKeyRef.current === queryKey
      && current.journalEntryId === candidate.journalEntryId && current.fundProfileId === candidate.fundProfileId
      && current.ledgerBookId === candidate.ledgerBookId && (!checkVersion || current.version === candidate.version);
  }, [queryKey, sessionIdentity]);

  const acceptWrite = useCallback((
    candidate: ManualJournalEntryDraft, saved: ManualJournalEntryDraft, attachmentId?: string
  ) => {
    if (!isCurrentDraft(candidate)) {
      // Keep a later local selection on the original draft even if the editor has moved on.
      if (sessionRef.current === sessionIdentity && !isCurrentDraft(candidate, false)) {
        const local = readManualJournalRecoverySnapshot(candidate, true)?.draft;
        if (local?.version === candidate.version) {
          writeManualJournalRecoverySnapshot(rebaseManualJournalEdits(local, saved, attachmentId), true);
        }
      }
      // A different entry may now be open in this book. Update only the retained row.
      if (activeRef.current && sessionRef.current === sessionIdentity && queryKeyRef.current === queryKey) {
        setWorkbench((current) => current && ({
          ...current,
          drafts: current.drafts.map((item) => item.journalEntryId === saved.journalEntryId && item.version < saved.version ? saved : item)
        }));
      }
      return;
    }
    const latest = draftRef.current;
    if (buildManualJournalEditableSignature(latest) === buildManualJournalEditableSignature(candidate)) {
      draftRef.current = saved;
      applyServerDraft(saved);
      return saved;
    }

    const rebased = rebaseManualJournalEdits(latest, saved, attachmentId);
    draftRef.current = rebased;
    setDraft(rebased);
    setValidatedDraftSignature(null);
    setSavedDraftSignature(buildManualJournalEditableSignature(saved));
    setRecoveryBaseline((baseline) => baseline ? saved : null);
    setLastSavedAtUtc(saved.updatedAtUtc);
    setSaveState("unsaved");
    writeManualJournalRecoverySnapshot(rebased);
    setWorkbench((current) => current
      ? { ...current, drafts: [saved, ...current.drafts.filter((item) => item.journalEntryId !== saved.journalEntryId)] }
      : current);
    return saved;
  }, [applyServerDraft, isCurrentDraft, queryKey, sessionIdentity]);

  const writeDraft = useCallback(async (
    candidate: ManualJournalEntryDraft,
    cause: "manual" | "autosave"
  ) => {
    if (submitting.current || !isCurrentDraft(candidate) || candidate.assetAccountingDraft || !isManualJournalEditable(candidate.status)
      || lifecycleConflict && !lifecycleConflict.reviewedLatest) {
      return;
    }

    const draftForSave = withManualJournalTotals(candidate);
    setSaveBusy(true);
    setSaveState("saving");
    if (cause === "manual") {
      setError(null);
    }

    try {
      const saved = await services.saveDraft({
        draft: draftForSave,
        actor: "browser-user",
        correlationId: cause === "autosave" ? "manual-je-autosave" : "manual-je-save",
        ledgerBookId: draftForSave.ledgerBookId ?? query.ledgerBookId ?? null
      });
      return acceptWrite(draftForSave, saved);
    } catch (err) {
      if (!isCurrentDraft(draftForSave)) return;
      const errorDisplay = describeApiError(err, cause === "autosave"
        ? "Manual journal autosave failed. Your changes remain available for recovery."
        : "Manual journal entry draft could not be saved.");
      setSaveState("error");
      setRecoveryStatusText(errorDisplay.summary);
      writeManualJournalRecoverySnapshot(draftRef.current);
      if (cause === "manual") {
        setError(errorDisplay);
      }
    } finally {
      if (isCurrentDraft(candidate, false)) setSaveBusy(false);
    }
  }, [acceptWrite, isCurrentDraft, lifecycleConflict, query.ledgerBookId, services]);

  const persistDraft = useCallback((
    candidate: ManualJournalEntryDraft, cause: "manual" | "autosave" | "flush"
  ) => {
    const key = saveKey(candidate);
    const prior = pendingSaves.current.get(key);
    if (prior) return prior;
    if (attaching.current && cause !== "flush") return Promise.resolve(undefined);
    const request = writeDraft(candidate, cause === "autosave" ? cause : "manual")
      .finally(() => { pendingSaves.current.delete(key); });
    pendingSaves.current.set(key, request);
    return request;
  }, [saveKey, writeDraft]);

  // Evidence and approval requests refer only to a retained version. A selected security
  // must reach that version even when the autosave delay has not elapsed yet.
  const flushDraft = useCallback(async (candidate: ManualJournalEntryDraft) => {
    let retained = savedSignatureRef.current;
    const pending = pendingSaves.current.get(saveKey(candidate));
    if (pending) {
      const saved = await pending;
      if (!saved || !isCurrentDraft(candidate, false) || !isCurrentDraft(saved)) return;
      retained = buildManualJournalEditableSignature(saved);
      candidate = draftRef.current;
    }
    if (candidate.version !== 0 && buildManualJournalEditableSignature(candidate) === retained) return candidate;
    const saved = await persistDraft(candidate, "flush");
    if (saved && isCurrentDraft(candidate, false) && isCurrentDraft(saved)
      && buildManualJournalEditableSignature(draftRef.current) === buildManualJournalEditableSignature(saved)) return saved;
  }, [isCurrentDraft, persistDraft, saveKey]);

  const validate = useCallback(async () => {
    if (submitting.current || attaching.current || assetWorkflow.pendingAction || assetWorkflow.hasPendingPost) return;
    setValidateBusy(true);
    setError(null);
    setValidatedDraftSignature(null);
    let candidate = draftRef.current;
    try {
      const ready = await flushDraft(candidate);
      if (!ready || !isCurrentDraft(ready)) return;
      candidate = ready;
      const draftForValidation = withManualJournalTotals(ready);
      const validatedDraft = await services.validateDraft({
        draft: draftForValidation,
        actor: "browser-user",
        correlationId: "manual-je-validate",
        ledgerBookId: draftForValidation.ledgerBookId ?? query.ledgerBookId ?? null
      });
      if (isCurrentDraft(draftForValidation) && isCurrentDraft(validatedDraft)
        && buildManualJournalEditableSignature(draftRef.current) === buildManualJournalEditableSignature(draftForValidation)) {
        applyServerDraft(validatedDraft, true, false);
      }
    } catch (err) {
      if (isCurrentDraft(candidate)) setError(describeApiError(err, "Manual journal entry validation failed."));
    } finally {
      setValidateBusy(false);
    }
  }, [applyServerDraft, assetWorkflow.pendingAction, assetWorkflow.hasPendingPost, flushDraft, isCurrentDraft, query.ledgerBookId, services]);

  const addAttachment = useCallback(async () => {
    if (submitting.current || attaching.current || assetWorkflow.pendingAction || assetWorkflow.hasPendingPost) return;
    const displayName = attachmentDraft.displayName.trim();
    const uri = attachmentDraft.uri.trim();
    if (!displayName || !uri) {
      return;
    }

    let candidate = draftRef.current;
    const attachment: ManualJournalEntryEvidenceAttachment = {
      attachmentId: newClientId(),
      displayName,
      uri,
      evidenceKind: attachmentDraft.evidenceKind.trim() || "SourceDocument",
      sourceSystem: attachmentDraft.sourceSystem.trim() || "ManualUpload",
      addedAtUtc: new Date().toISOString(),
      addedBy: "browser-user",
      lineId: attachmentDraft.lineId,
      description: attachmentDraft.description.trim() || null
    };
    attaching.current = true;
    setAttachEvidenceBusy(true);
    setAttachEvidenceStatusText(null);
    setError(null);
    try {
      const ready = await flushDraft(candidate);
      if (!ready || !isCurrentDraft(ready)) {
        if (isCurrentDraft(candidate, false)) setAttachEvidenceStatusText("Save the draft and retry the attachment.");
        return;
      }
      candidate = ready;
      const attached = await services.attachEvidence({
        journalEntryId: candidate.journalEntryId,
        fundProfileId: candidate.fundProfileId,
        actor: "browser-user",
        version: candidate.version,
        attachment,
        correlationId: `manual-je-attach-evidence-${attachment.attachmentId}`,
        evidenceLinks: [uri],
        actionOrigin: "HumanOperator",
        periodIsLocked: candidate.status === "CloseLocked",
        ledgerBookId: candidate.ledgerBookId ?? query.ledgerBookId ?? null
      });
      const currentDraft = isCurrentDraft(candidate);
      acceptWrite(candidate, attached, attachment.attachmentId);
      if (!currentDraft) return;
      setAttachmentDraft((current) => current === attachmentDraft ? createManualJournalAttachmentDraft() : current);
      setAttachEvidenceStatusText(`Evidence attached: ${displayName}.`);
    } catch (err) {
      if (!isCurrentDraft(candidate)) return;
      const errorDisplay = describeApiError(err, "Manual journal evidence could not be attached.");
      setError(errorDisplay);
      setAttachEvidenceStatusText(errorDisplay.summary);
    } finally {
      attaching.current = false;
      setAttachEvidenceBusy(false);
    }
  }, [acceptWrite, assetWorkflow.pendingAction, assetWorkflow.hasPendingPost, attachmentDraft, flushDraft, isCurrentDraft, query.ledgerBookId, services]);

  const save = useCallback(async () => {
    await persistDraft(draftRef.current, "manual");
  }, [persistDraft]);

  const discardRecoveredDraft = useCallback(() => {
    if (submitting.current || !recoveryBaseline) {
      return;
    }

    const baseline = recoveryBaseline;
    setDraft(baseline);
    setSelectedLineId(baseline.lines[0]?.lineId ?? "line-1");
    setValidatedDraftSignature(null);
    setSavedDraftSignature(buildManualJournalEditableSignature(baseline));
    setLastSavedAtUtc(baseline.updatedAtUtc);
    setSaveState("saved");
    setRecoveryBaseline(null);
    setRecoveryStatusText(null);
    clearManualJournalRecoverySnapshot(baseline);
  }, [recoveryBaseline]);

  const editableDraftSignature = useMemo(
    () => buildManualJournalEditableSignature(draft),
    [draft]
  );

  useEffect(() => {
    if (!active || workbench === null || loadedQueryKey !== queryKey || draft.assetAccountingDraft || !isManualJournalEditable(draft.status)) {
      return;
    }

    if (savedDraftSignature === null) return;
    if (editableDraftSignature === savedDraftSignature) {
      // An undo can match the old baseline while a different selection is still being saved.
      // Keep the undo for that receipt. Otherwise forget the canceled edit before switching drafts.
      if (pendingSaves.current.has(saveKey(draft))) {
        writeManualJournalRecoverySnapshot(draft);
      } else if (saveState === "unsaved") {
        clearManualJournalRecoverySnapshot(draft);
        setRecoveryBaseline(null);
        setRecoveryStatusText(null);
        setSaveState("saved");
      }
      return;
    }

    writeManualJournalRecoverySnapshot(draft);
    if (attachEvidenceBusy || saveState === "saving" || saveState === "error") {
      return;
    }
    if (saveState !== "recovered") {
      setSaveState("unsaved");
    }
    const timer = window.setTimeout(() => {
      void persistDraft(draftRef.current, "autosave");
    }, MANUAL_JOURNAL_AUTOSAVE_DELAY_MS);

    return () => window.clearTimeout(timer);
  }, [active, attachEvidenceBusy, draft, editableDraftSignature, loadedQueryKey, persistDraft, queryKey, saveKey, saveState, savedDraftSignature, workbench]);

  const submit = useCallback(async () => {
    if (submitting.current || assetWorkflow.pendingAction || assetWorkflow.hasPendingPost) return;
    const draftForSubmit = withManualJournalTotals(draftRef.current);
    const validationIsCurrent = validatedDraftSignature !== null
      && !attaching.current && !pendingSaves.current.has(saveKey(draftForSubmit))
      && savedSignatureRef.current === buildManualJournalEditableSignature(draftForSubmit)
      && validatedDraftSignature === buildManualJournalValidationSignature(draftForSubmit);
    const blockedReason = getManualJournalSubmitDisabledReason(draftForSubmit, validationIsCurrent);
    if (blockedReason) {
      setError({ summary: blockedReason, details: [] });
      return;
    }

    submitting.current = true;
    setSubmitBusy(true);
    setError(null);
    try {
      const submitted = await services.submitApproval({
        journalEntryId: draftForSubmit.journalEntryId,
        fundProfileId: draftForSubmit.fundProfileId,
        actor: "browser-user",
        version: draftForSubmit.version,
        correlationId: "manual-je-submit",
        ledgerBookId: draftForSubmit.ledgerBookId ?? query.ledgerBookId ?? null
      });
      if (isCurrentDraft(draftForSubmit)) applyServerDraft(submitted);
    } catch (err) {
      if (isCurrentDraft(draftForSubmit)) setError(describeApiError(err, "Manual journal entry could not be submitted for approval."));
    } finally {
      submitting.current = false;
      setSubmitBusy(false);
    }
  }, [applyServerDraft, assetWorkflow.pendingAction, assetWorkflow.hasPendingPost, isCurrentDraft, query.ledgerBookId, saveKey, services, validatedDraftSignature]);

  const applyLifecycleAction = useCallback<ManualJournalEntryWorkbenchViewModel["applyLifecycleAction"]>(async (action, reason) => {
    if (submitting.current || !activeRef.current || queryKeyRef.current !== queryKey || sessionRef.current !== sessionIdentity) return;
    if (draft.assetAccountingDraft && (action === "Approve" || action === "Post")) {
      const blocked = assetWorkflow.blockedReason(action);
      if (blocked) { setLifecycleStatusText(blocked); return; }
      await assetWorkflow.run(action); return;
    }
    if (draft.assetAccountingDraft && (assetWorkflow.pendingAction || assetWorkflow.hasPendingPost)) return;
    if (draft.assetAccountingDraft && !["Validate", "Submit", "Reject"].includes(action)) {
      setLifecycleStatusText(ASSET_REVIEW_ONLY_REASON);
      return;
    }
    if (lifecycleSending.current || lifecycleConflict && !lifecycleConflict.reviewedLatest) {
      return;
    }

    const draftForAction = withManualJournalTotals(draft);
    const requestId = ++lifecycleRequest.current;
    const signature = buildManualJournalEditableSignature(draftForAction);
    const notes = reason?.trim() ? reason : lifecycleActionNotes(action, draftForAction);
    const sameContext = () => activeRef.current && requestId === lifecycleRequest.current
      && queryKeyRef.current === queryKey && sessionRef.current === sessionIdentity
      && draftRef.current.journalEntryId === draftForAction.journalEntryId
      && draftRef.current.fundProfileId === draftForAction.fundProfileId
      && draftRef.current.ledgerBookId === draftForAction.ledgerBookId
      && draftRef.current.periodId === draftForAction.periodId;
    lifecycleSending.current = true;
    setLifecycleBusyAction(action);
    setLifecycleStatusText(null);
    setLifecycleConflict(null);
    setError(null);
    try {
      const result = await services.applyLifecycleAction({
        journalEntryId: draftForAction.journalEntryId,
        fundProfileId: draftForAction.fundProfileId,
        action,
        actor: "browser-user",
        version: draftForAction.version,
        notes,
        correlationId: `manual-je-${action.toLowerCase()}`,
        evidenceLinks: draftForAction.evidenceLinks ?? [],
        actionOrigin: "HumanOperator",
        periodIsLocked: action === "LockAfterClose",
        rebookLines: action === "Rebook" ? draftForAction.lines : [],
        ledgerBookId: draftForAction.ledgerBookId ?? query.ledgerBookId ?? null
      });
      if (!sameContext()) return;
      if (result.journalEntry.journalEntryId !== draftForAction.journalEntryId
        || result.journalEntry.fundProfileId !== draftForAction.fundProfileId
        || result.journalEntry.ledgerBookId !== draftForAction.ledgerBookId || result.journalEntry.periodId !== draftForAction.periodId)
        throw new Error("The lifecycle result does not match the selected journal scope. Refresh before continuing.");
      if (draftRef.current.version !== draftForAction.version || buildManualJournalEditableSignature(draftRef.current) !== signature) {
        setValidatedDraftSignature(null);
        setLifecycleConflict({ action, notes, before: draftForAction, latest: result.journalEntry, loading: false,
          reviewedLatest: false, unavailableReason: null, changes: journalConflictChanges(draftForAction, result.journalEntry) });
        setLifecycleStatusText(`${action} completed, but your local draft changed. Review the returned record before continuing. Your local changes are retained.`);
        return;
      }
      applyLifecycleResult(result);
    } catch (err) {
      if (!sameContext()) return;
      const errorDisplay = describeApiError(err, `Manual journal entry lifecycle action ${action} failed.`);
      setError(errorDisplay);
      setLifecycleStatusText(errorDisplay.summary);
      if (isApiError(err) && err.status === 409) {
        setValidatedDraftSignature(null);
        setLifecycleConflict({ action, notes, before: draftForAction, latest: null, loading: true,
          unavailableReason: null, reviewedLatest: false, changes: [] });
        try {
          const next = await services.getWorkbench({ fundProfileId: draftForAction.fundProfileId,
            ledgerBookId: draftForAction.ledgerBookId ?? query.ledgerBookId ?? null,
            journalEntryId: draftForAction.journalEntryId, periodId: draftForAction.periodId });
          if (!sameContext()) return;
          const matches = next.drafts.filter((item) => item.journalEntryId === draftForAction.journalEntryId
            && item.fundProfileId === draftForAction.fundProfileId && item.ledgerBookId === draftForAction.ledgerBookId
            && item.periodId === draftForAction.periodId && item.version >= draftForAction.version);
          if (next.fundProfileId !== draftForAction.fundProfileId || next.ledgerBookId !== draftForAction.ledgerBookId || matches.length !== 1)
            throw new Error("The latest journal is unavailable in the original scope.", { cause: err });
          setLifecycleConflict({ action, notes, before: draftForAction, latest: matches[0], loading: false,
            unavailableReason: null, reviewedLatest: false, changes: journalConflictChanges(draftForAction, matches[0]) });
        } catch {
          if (!sameContext()) return;
          setLifecycleConflict({ action, notes, before: draftForAction, latest: null, loading: false,
            unavailableReason: "The latest record could not be read in this scope. Your draft and decision notes are retained; no command was retried.", reviewedLatest: false, changes: [] });
        }
      }
    } finally {
      if (requestId === lifecycleRequest.current) { lifecycleSending.current = false; setLifecycleBusyAction(null); }
    }
  }, [applyLifecycleResult, assetWorkflow, draft, lifecycleConflict, query.ledgerBookId, queryKey, services, sessionIdentity]);

  const reviewLatestLifecycleDraft = useCallback(() => {
    if (!lifecycleConflict?.latest || lifecycleConflict.loading || lifecycleConflict.reviewedLatest) return;
    applyServerDraft(lifecycleConflict.latest);
    setLifecycleConflict({ ...lifecycleConflict, reviewedLatest: true });
    setError(null);
    setLifecycleStatusText("Latest journal loaded. Validation is required again; review and confirm a new decision. The submitted snapshot and exact notes remain in the comparison.");
  }, [applyServerDraft, lifecycleConflict]);
  const discardLifecycleConflict = useCallback(() => {
    setLifecycleConflict(null);
    setError(null);
    setLifecycleStatusText("Decision discarded. The currently displayed draft has not been replaced and no command was retried.");
  }, []);

  const validationIssues = draft.validationIssues.map<AccountingConfigurationIssueViewModel>((issue, index) => ({
    id: `${issue.code}-${index}`,
    label: issue.code,
    message: issue.message,
    detail: issue.suggestedAction ?? issue.targetId ?? "Review the journal entry.",
    tone: issue.severity === "Critical" ? "danger" : issue.severity === "Warning" ? "warning" : "default",
    targetId: issue.targetId,
    severity: issue.severity
  }));
  const getLineBadges = useCallback<ManualJournalEntryWorkbenchViewModel["getLineBadges"]>((lineId) => {
    const line = draft.lines.find((item) => item.lineId === lineId);
    const serverIssues = draft.validationIssues
      .filter((issue) => issue.targetId === lineId)
      .map<ManualJournalLineValidationBadge>((issue) => ({
        id: `${lineId}-${issue.code}`,
        label: issue.severity === "Critical" ? "Blocked" : issue.severity,
        message: issue.message,
        tone: issue.severity === "Critical" ? "danger" : issue.severity === "Warning" ? "warning" : "default"
      }));
    if (!line) {
      return serverIssues;
    }

    const localBadges: ManualJournalLineValidationBadge[] = [];
    if (!line.accountPath) {
      localBadges.push({ id: `${lineId}-account-local`, label: "GL missing", message: "Select a GL account.", tone: "warning" });
    }
    if (line.amount <= 0) {
      localBadges.push({ id: `${lineId}-amount-local`, label: "Amount", message: "Enter a positive amount.", tone: "warning" });
    }
    if (line.securityId) {
      localBadges.push({ id: `${lineId}-security-local`, label: "Security", message: line.securityDisplayName ?? line.securityId, tone: "success" });
    }
    if ((draft.evidenceAttachments ?? []).some((item) => item.lineId === lineId) || line.evidenceLink) {
      localBadges.push({ id: `${lineId}-evidence-local`, label: "Evidence", message: "Line support is linked.", tone: "success" });
    }

    return [...serverIssues, ...localBadges];
  }, [draft.evidenceAttachments, draft.lines, draft.validationIssues]);
  const balancedDraft = withManualJournalTotals(draft);
  const balanceImpactRows = buildManualJournalBalanceImpactRows(balancedDraft, workbench?.chartOfAccounts ?? []);
  const validationIsCurrent = validatedDraftSignature !== null
    && editableDraftSignature === savedDraftSignature && !saveBusy && !attachEvidenceBusy
    && validatedDraftSignature === buildManualJournalValidationSignature(balancedDraft);
  const submitDisabledReason = getManualJournalSubmitDisabledReason(balancedDraft, validationIsCurrent);
  const canSubmit = submitDisabledReason === null;
  const blockingIssueCount = draft.validationIssues.filter((issue) => issue.severity === "Critical").length;
  const warningIssueCount = draft.validationIssues.filter((issue) => issue.severity === "Warning").length;
  const balanceStatusLabel = Math.abs(balancedDraft.imbalance) === 0 ? "Balanced" : "Out by " + formatCurrencyAmount(Math.abs(balancedDraft.imbalance), balancedDraft.currency);
  const saveStatusLabel = draft.assetAccountingDraft ? "Retained source draft" : saveState === "saving"
    ? "Saving draft"
    : saveState === "unsaved"
      ? "Unsaved changes"
      : saveState === "error"
        ? "Autosave failed - recovery copy retained"
        : saveState === "recovered"
          ? "Recovered unsaved changes"
          : lastSavedAtUtc
            ? `Saved ${formatDateTimeLabel(lastSavedAtUtc)}`
            : "Draft saved";
  const validationStatusLabel = validationIsCurrent
    ? blockingIssueCount > 0
      ? `${blockingIssueCount} blocking validation issue${blockingIssueCount === 1 ? "" : "s"}`
      : warningIssueCount > 0
        ? `Validated with ${warningIssueCount} warning${warningIssueCount === 1 ? "" : "s"}`
        : "Validation current"
    : "Validation required";
  const treasuryContextLabel = formatManualJournalTreasuryContext(draft);
  const privateCapitalActivity = useMemo(
    () => buildManualJournalPrivateCapitalActivityView(workbench?.privateCapitalActivity ?? null),
    [workbench?.privateCapitalActivity]
  );
  const lifecycleCommands = buildManualJournalLifecycleCommands(balancedDraft, lifecycleBusyAction ?? assetWorkflow.busyAction, assetWorkflow)
    .map((command) => lifecycleConflict && !lifecycleConflict.reviewedLatest
      ? { ...command, disabledReason: "Review the latest journal or discard the conflicting decision first." } : command);
  const lifecycleTransitions = (balancedDraft.lifecycleTransitions ?? []).slice().reverse().map(formatManualJournalLifecycleTransition);
  const lifecycleCorrectionRows = lifecycleCorrectionDrafts.map(formatManualJournalLifecycleCorrection);
  const lifecycleChecklist = buildManualJournalLifecycleChecklist(
    balancedDraft,
    lifecycleCommands,
    lifecycleTransitions,
    lifecycleCorrectionRows
  );
  const securitySearchStatusText = securitySearchBusy
    ? "Searching Security Master."
    : securitySearchError?.summary ?? (securitySearchResults.length > 0
      ? `${securitySearchResults.length} Security Master matches.`
      : securitySearchQuery.trim().length >= 2
        ? "No Security Master matches loaded."
        : "Enter at least two characters to search Security Master.");

  return {
    assetWorkflow,
    title: "Manual journal entry workbench",
    description: "Author controller-owned journal entries with GL account picks, line-level Security Master attribution, balancing validation, draft save, and approval submission.",
    available: workbench !== null && loadedQueryKey === queryKey,
    loading,
    errorText: error?.summary ?? null,
    statusLabel: `${draft.status} v${draft.version}`,
    draft: balancedDraft,
    drafts: workbench?.drafts ?? [],
    accountOptions,
    selectedLineId,
    securitySearchQuery,
    securitySearchResults,
    securitySearchBusy,
    securitySearchErrorText: securitySearchError?.summary ?? null,
    securitySearchStatusText,
    attachmentDraft,
    totalsLabel: `Debits ${formatCurrencyAmount(balancedDraft.totalDebits, balancedDraft.currency)} / Credits ${formatCurrencyAmount(balancedDraft.totalCredits, balancedDraft.currency)}`,
    totalDebitsLabel: formatCurrencyAmount(balancedDraft.totalDebits, balancedDraft.currency),
    totalCreditsLabel: formatCurrencyAmount(balancedDraft.totalCredits, balancedDraft.currency),
    imbalanceLabel: `Imbalance ${formatCurrencyAmount(balancedDraft.imbalance, balancedDraft.currency)}`,
    balanceStatusLabel,
    balanceStatusTone: Math.abs(balancedDraft.imbalance) === 0 ? "success" : "warning",
    balanceImpactRows,
    treasuryContextLabel,
    privateCapitalActivity,
    validationIssues,
    blockingIssueCount,
    warningIssueCount,
    saveState,
    saveStatusLabel,
    validationStatusLabel,
    recoveryStatusText,
    lifecycleCommands,
    lifecycleChecklist,
    lifecycleTransitions,
    lifecycleCorrectionRows,
    lifecycleStatusText: assetWorkflow.statusText ?? lifecycleStatusText,
    lifecycleConflict,
    reviewLatestLifecycleDraft,
    discardLifecycleConflict,
    lifecycleBusyAction: lifecycleBusyAction ?? assetWorkflow.busyAction,
    saveBusy,
    validateBusy,
    submitBusy,
    attachEvidenceBusy,
    attachEvidenceStatusText,
    validationIsCurrent,
    canSubmit,
    submitDisabledReason,
    refresh,
    updateHeader,
    selectDraft,
    selectLine: setSelectedLineId,
    updateLine,
    updateDraftDimensions,
    getLineBadges,
    updateSecuritySearchQuery: setSecuritySearchQuery,
    searchSecurityMaster,
    selectSecurity,
    clearSecurity,
    addLine,
    insertLineAfter,
    duplicateLine,
    removeLine,
    discardRecoveredDraft,
    updateAttachmentDraft,
    addAttachment,
    removeAttachment,
    applyLifecycleAction,
    save,
    validate,
    submit
  };
}

function parseManualJournalEntryWorkbenchQuery(search: string): ManualJournalEntryWorkbenchQuery {
  const params = new URLSearchParams(search.startsWith("?") ? search.slice(1) : search);
  return {
    fundProfileId: normalizeQueryValue(params.get("fundProfileId")),
    ledgerBookId: normalizeQueryValue(params.get("ledgerBookId")),
    ...(normalizeQueryValue(params.get("journalEntryId")) ? {
      journalEntryId: normalizeQueryValue(params.get("journalEntryId")),
      periodId: normalizeQueryValue(params.get("periodId"))
    } : {})
  };
}

function ensureManualJournalDraftScope(
  draft: ManualJournalEntryDraft,
  workbench: ManualJournalEntryWorkbench,
  query: ManualJournalEntryWorkbenchQuery
): ManualJournalEntryDraft {
  const fundProfileId = draft.fundProfileId || workbench.fundProfileId || query.fundProfileId || "default-fund";
  const ledgerBookId = draft.ledgerBookId ?? workbench.ledgerBookId ?? query.ledgerBookId ?? null;
  if (fundProfileId === draft.fundProfileId && ledgerBookId === draft.ledgerBookId) {
    return draft;
  }

  return {
    ...draft,
    fundProfileId,
    ledgerBookId
  };
}

function buildManualJournalPrivateCapitalActivityView(
  activity: PrivateCapitalActivityProjection | null
): ManualJournalPrivateCapitalActivityViewModel {
  if (!activity) {
    return {
      title: "Private-capital activity",
      statusLabel: "No activity loaded",
      projectedAtLabel: "Not loaded",
      emptyText: "No private-capital fund events are retained in the manual JE workbench yet.",
      // Nothing is loaded, so nothing is counted: every tile reads "Not available", never 0 or $0.
      summaryCards: [
        { id: "fund-events", label: "Fund events", value: VALUE_STATE_LABELS.unavailable, detail: "Fund-event rows not loaded", tone: "default" },
        { id: "capital-accounts", label: "Capital accounts", value: VALUE_STATE_LABELS.unavailable, detail: "Capital-account activity not loaded", tone: "default" },
        { id: "ledger-impacts", label: "Ledger impacts", value: VALUE_STATE_LABELS.unavailable, detail: "GL impact rows not loaded", tone: "default" },
        { id: "report-outputs", label: "Report outputs", value: VALUE_STATE_LABELS.unavailable, detail: "Package candidates not loaded", tone: "default" },
        { id: "payment-intents", label: "Payment intents", value: VALUE_STATE_LABELS.unavailable, detail: "Cash workflow not loaded", tone: "default" },
        { id: "net-activity", label: "Net activity", value: VALUE_STATE_LABELS.unavailable, detail: "Balance movement not loaded", tone: "default" },
        { id: "projection-issues", label: "Data quality issues", value: VALUE_STATE_LABELS.unavailable, detail: "Workbench warnings not loaded", tone: "default" }
      ],
      fundEvents: [],
      capitalAccounts: [],
      capitalAccountSubledgers: [],
      capitalAccountSubledgerEntries: [],
      ledgerImpacts: [],
      reportOutputs: [],
      fundEventLedgerRecords: [],
      paymentIntents: [],
      validationIssues: []
    };
  }

  // The projection's own currency; without one, amounts render bare rather than as dollars.
  const currency = activity.currency?.trim() || null;
  const fundEvents = activity.fundEvents ?? [];
  const capitalAccounts = activity.capitalAccounts ?? [];
  const capitalAccountSubledgers = activity.capitalAccountSubledgers ?? [];
  const capitalAccountSubledgerEntries = activity.capitalAccountSubledgerEntries ?? [];
  const ledgerImpacts = activity.ledgerImpacts ?? [];
  const reportOutputs = activity.reportOutputs ?? [];
  const fundEventLedgerRecords = activity.fundEventRecords ?? [];
  const paymentIntents = activity.paymentIntents ?? [];
  const fundEventLedgerRecordCount = fundEventLedgerRecords.length;
  const deferredPaymentIntentCount = paymentIntents.filter((item) => item.status === "ExecutionDeferred").length;
  const blockedPaymentIntentCount = paymentIntents.filter((item) => item.status === "Blocked" || item.status === "BankReturned").length;
  const postedFundEventCount = activity.postedFundEventCount ?? 0;
  const publishedReportOutputCount = activity.publishedReportOutputCount ?? 0;
  const validationIssues = (activity.validationIssues ?? []).map<AccountingConfigurationIssueViewModel>((issue, index) => ({
    id: `${issue.code}-${index}`,
    label: issue.code,
    message: issue.message,
    detail: issue.suggestedAction ?? issue.targetId ?? "Review private-capital context.",
    tone: issue.severity === "Critical" ? "danger" : issue.severity === "Warning" ? "warning" : "default"
  }));

  return {
    title: "Private-capital activity",
    statusLabel: `${activity.fundEventCount} fund events / ${activity.capitalAccountCount} capital accounts`,
    projectedAtLabel: formatDateTimeLabel(activity.projectedAtUtc),
    emptyText: "No private-capital fund events are retained in the manual JE workbench yet.",
    summaryCards: [
      {
        id: "fund-events",
        label: "Fund events",
        value: formatCount(activity.fundEventCount),
        detail: `${formatCount(postedFundEventCount)} posted / ${formatCount(activity.submittedFundEventCount)} submitted or approved`,
        tone: activity.fundEventCount > 0 ? "success" : "default"
      },
      {
        id: "posted-fund-events",
        label: "Posted events",
        value: formatCount(postedFundEventCount),
        detail: "Ledger-backed fund-event rows",
        tone: postedFundEventCount > 0 ? "success" : "default"
      },
      {
        id: "fund-event-ledger-records",
        label: "Event ledger records",
        value: formatCount(fundEventLedgerRecordCount),
        detail: "Event, subledger, GL, evidence, approval, and report output",
        tone: fundEventLedgerRecordCount === activity.fundEventCount && activity.fundEventCount > 0 ? "success" : fundEventLedgerRecordCount > 0 ? "warning" : "default"
      },
      {
        id: "capital-accounts",
        label: "Capital accounts",
        value: formatCount(activity.capitalAccountCount),
        detail: `${formatCount(activity.approvalQueueCount)} pending approval`,
        tone: activity.approvalQueueCount > 0 ? "warning" : activity.capitalAccountCount > 0 ? "success" : "default"
      },
      {
        id: "capital-account-subledger",
        label: "Subledger rows",
        value: formatCount(capitalAccountSubledgerEntries.length),
        detail: `${formatCount(capitalAccountSubledgers.length)} account-level subledger(s)`,
        tone: capitalAccountSubledgerEntries.length > 0 ? "success" : "default"
      },
      {
        id: "report-outputs",
        label: "Report outputs",
        value: formatCount(reportOutputs.length),
        detail: `${formatCount(publishedReportOutputCount)} published / ${formatCount(reportOutputs.filter((item) => item.isReportReady).length)} ready`,
        tone: reportOutputs.some((item) => !item.isReportReady) ? "warning" : reportOutputs.length > 0 ? "success" : "default"
      },
      {
        id: "payment-intents",
        label: "Payment intents",
        value: formatCount(paymentIntents.length),
        detail: `${formatCount(deferredPaymentIntentCount)} execution-deferred / ${formatCount(blockedPaymentIntentCount)} blocked or returned`,
        tone: blockedPaymentIntentCount > 0 ? "danger" : paymentIntents.some((item) => item.status !== "ExecutionDeferred") ? "warning" : paymentIntents.length > 0 ? "success" : "default"
      },
      {
        id: "published-report-outputs",
        label: "Published outputs",
        value: formatCount(publishedReportOutputCount),
        detail: "Report-pack outputs",
        tone: publishedReportOutputCount > 0 ? "success" : "default"
      },
      {
        id: "ledger-impacts",
        label: "Ledger impacts",
        value: formatCount(ledgerImpacts.length),
        detail: `${formatCount(ledgerImpacts.filter((item) => item.isPostingReady).length)} posting-ready`,
        tone: ledgerImpacts.some((item) => !item.isPostingReady) ? "warning" : ledgerImpacts.length > 0 ? "success" : "default"
      },
      {
        id: "net-activity",
        label: "Net activity",
        value: formatCurrencyWithCode(activity.netCapitalActivity, currency, { signed: true }),
        detail: "Ledger-derived capital activity",
        tone: activity.netCapitalActivity < 0 ? "warning" : activity.netCapitalActivity > 0 ? "success" : "default"
      },
      {
        id: "projection-issues",
        label: "Data quality issues",
        value: formatCount(validationIssues.length),
        detail: validationIssues.length > 0 ? "Context needs review" : "Workbench context complete",
        tone: validationIssues.length > 0 ? "warning" : "success"
      }
    ],
    fundEvents: fundEvents.map(buildManualJournalPrivateCapitalFundEventRow),
    capitalAccounts: capitalAccounts.map(buildManualJournalPrivateCapitalAccountRow),
    capitalAccountSubledgers: capitalAccountSubledgers.map(buildManualJournalPrivateCapitalCapitalAccountSubledgerRow),
    capitalAccountSubledgerEntries: capitalAccountSubledgerEntries.map(buildManualJournalPrivateCapitalSubledgerEntryRow),
    ledgerImpacts: ledgerImpacts.map(buildManualJournalPrivateCapitalLedgerImpactRow),
    reportOutputs: reportOutputs.map(buildManualJournalPrivateCapitalReportOutputRow),
    fundEventLedgerRecords: fundEventLedgerRecords.map((record) =>
      buildManualJournalPrivateCapitalFundEventLedgerRecordRow(record, activity.fundProfileId, activity.ledgerBookId)
    ),
    paymentIntents: paymentIntents.map(buildManualJournalPaymentIntentWorkflowRow),
    validationIssues
  };
}

function buildManualJournalPrivateCapitalCapitalAccountSubledgerRow(
  subledger: PrivateCapitalCapitalAccountSubledger
): ManualJournalPrivateCapitalCapitalAccountSubledgerRowViewModel {
  const evidenceCategories = (subledger.evidenceCategories ?? []).map(buildManualJournalPrivateCapitalEvidenceCategoryRow);
  const readyEvidenceCategoryCount = evidenceCategories.filter((category) => category.statusLabel === "Ready").length;
  const paymentEvidence = buildManualJournalPaymentIntentEvidenceView(
    subledger.paymentIntentEvidence,
    subledger.evidenceLinks,
    subledger.currency,
    subledger.endingNetActivity,
    subledger.lastEffectiveDate ?? null
  );
  const hasCriticalIssue = subledger.validationIssues.some((issue) => issue.severity === "Critical");
  const hasWarnings = subledger.validationIssues.length > 0 || subledger.approvalQueueCount > 0 || evidenceCategories.some((category) => category.statusLabel !== "Ready");
  const readiness = subledger.readiness ?? (hasCriticalIssue ? "Blocked" : hasWarnings ? "ReportReview" : subledger.fundEventCount > 0 ? "Ready" : "EvidenceMissing");

  return {
    id: subledger.subledgerId,
    title: subledger.capitalAccountId,
    subtitle: `${subledger.investorId ?? "Investor not assigned"} / ${subledger.currency}`,
    statusLabel: subledger.readinessLabel || (hasCriticalIssue ? "Blocked" : hasWarnings ? "Review" : subledger.fundEventCount > 0 ? "Ready" : "Empty"),
    statusTone: manualJournalPrivateCapitalReadinessTone(readiness),
    readinessLabel: subledger.readinessLabel || readiness,
    readinessTone: manualJournalPrivateCapitalReadinessTone(readiness),
    readinessReasonLabel: subledger.readinessReason || "No subledger readiness reason",
    nextActionLabel: subledger.nextAction || "No next action",
    nextActionRouteLabel: subledger.nextActionRoute || "No next-action route",
    activityRouteLabel: subledger.activityRoute || "No subledger route",
    netActivityLabel: formatCurrencyWithCode(subledger.netCapitalActivity, subledger.currency, { signed: true }),
    openingLabel: formatCurrencyWithCode(subledger.openingNetActivity, subledger.currency, { signed: true }),
    endingLabel: formatCurrencyWithCode(subledger.endingNetActivity, subledger.currency, { signed: true }),
    contributionLabel: formatCurrencyWithCode(subledger.contributions, subledger.currency),
    distributionLabel: formatCurrencyWithCode(subledger.distributions, subledger.currency),
    otherActivityLabel: [
      `Subscriptions ${formatCurrencyWithCode(subledger.subscriptions, subledger.currency)}`,
      `Redemptions ${formatCurrencyWithCode(subledger.redemptions, subledger.currency)}`,
      `Fees ${formatCurrencyWithCode(subledger.managementFees, subledger.currency)}`
    ].join(" / "),
    eventCountLabel: `${formatCount(subledger.fundEventCount)} fund event(s)`,
    approvalQueueLabel: `${formatCount(subledger.approvalQueueCount)} approval queue`,
    postedEventLabel: `${formatCount(subledger.postedFundEventCount)} posted event(s)`,
    publishedReportLabel: `${formatCount(subledger.publishedReportOutputCount)} published report output(s)`,
    dateRangeLabel: [
      subledger.firstEffectiveDate ? `first ${subledger.firstEffectiveDate}` : "no first effective date",
      subledger.lastEffectiveDate ? `last ${subledger.lastEffectiveDate}` : "no last effective date",
      subledger.lastFundEventType ?? "no last event type"
    ].join(" / "),
    evidenceLabel: `${formatCount(subledger.evidenceLinkCount)} evidence`,
    paymentEvidenceLabel: paymentEvidence.label,
    paymentEvidenceTone: paymentEvidence.tone,
    paymentEvidenceSummaryLabel: paymentEvidence.summary,
    paymentEvidenceRequiredLabel: paymentEvidence.required,
    evidenceCategorySummaryLabel: evidenceCategories.length > 0
      ? `${formatCount(readyEvidenceCategoryCount)}/${formatCount(evidenceCategories.length)} evidence categories ready`
      : "No evidence categories",
    evidenceCategories,
    issueLabel: subledger.validationIssueCount > 0
      ? `${formatCount(subledger.validationIssueCount)} subledger issue(s)`
      : "No subledger issues"
  };
}

export function buildManualJournalPrivateCapitalFundEventLedgerRecordRow(
  record: PrivateCapitalFundEventLedgerRecord,
  fundProfileId: string | null | undefined,
  ledgerBookId: string | null | undefined
): ManualJournalPrivateCapitalFundEventLedgerRecordViewModel {
  const evidenceCategories = (record.evidenceCategories ?? []).map(buildManualJournalPrivateCapitalEvidenceCategoryRow);
  const readyEvidenceCategoryCount = evidenceCategories.filter((category) => category.statusLabel === "Ready").length;
  const paymentEvidence = buildManualJournalPaymentIntentEvidenceView(
    record.paymentIntentEvidence,
    record.evidenceLinks,
    record.currency,
    record.netCapitalActivity,
    record.effectiveDate
  );
  return {
    id: record.fundEventRecordId,
    title: record.fundEventType || record.fundEventId,
    subtitle: `${record.capitalAccountId}${record.investorId ? ` / ${record.investorId}` : ""}`,
    statusLabel: record.isPosted ? "Posted" : record.approvalState,
    statusTone: record.isPosted
      ? "success"
      : record.validationIssues.some((issue) => issue.severity === "Critical")
        ? "danger"
        : record.validationIssues.length > 0
          ? "warning"
          : manualJournalPrivateCapitalStatusTone(record.approvalState),
    readinessLabel: record.readinessLabel || record.readiness,
    readinessTone: manualJournalPrivateCapitalReadinessTone(record.readiness),
    readinessReasonLabel: record.readinessReason || "No readiness reason",
    nextActionLabel: record.nextAction || "No next action",
    nextActionRouteLabel: record.nextActionRoute ?? "No next-action route",
    effectiveDateLabel: record.effectiveDate,
    netActivityLabel: formatCurrencyWithCode(record.netCapitalActivity, record.currency, { signed: true }),
    grossActivityLabel: formatCurrencyWithCode(record.grossAmount, record.currency),
    capitalAccountRollForwardLabel: `${formatCurrencyWithCode(record.capitalAccountOpeningNetActivity, record.currency, { signed: true })} opening → ${formatCurrencyWithCode(record.capitalAccountEndingNetActivity, record.currency, { signed: true })} ending`,
    memoLabel: record.memo || record.journalEntryId,
    referenceLabel: [record.paymentIntentId, record.settlementReference].filter((value): value is string => Boolean(value)).join(" / ") || record.journalEntryId,
    paymentEvidenceLabel: paymentEvidence.label,
    paymentEvidenceTone: paymentEvidence.tone,
    paymentEvidenceSummaryLabel: paymentEvidence.summary,
    paymentEvidenceRequiredLabel: paymentEvidence.required,
    activityRouteLabel: record.activityRoute || "No activity route",
    commandCenterRouteLabel: buildPrivateCapitalFundEventCommandCenterRoute(fundProfileId, ledgerBookId, record.fundEventId),
    evidenceRouteLabel: record.evidenceRoute || "No supporting record link",
    approvalRouteLabel: record.approvalRoute ?? (record.approvalId ? `/accounting/approvals?approvalId=${encodeURIComponent(record.approvalId)}` : "No approval route"),
    evidenceLabel: `${formatCount(record.evidenceLinkCount)} evidence`,
    ledgerImpactLabel: `${formatCount(record.ledgerImpactCount)} ledger impact(s)${record.isPostingReady ? " / posting ready" : ""}`,
    subledgerLabel: `${formatCount(record.capitalAccountSubledgerEntryCount)} subledger movement(s)`,
    reportOutputLabel: `${formatCount(record.reportOutputCount)} report output(s)${record.isPublished ? " / published" : record.isReportReady ? " / ready" : ""}`,
    reportOutputDetailLabel: [
      record.primaryReportOutputType ?? "No primary output",
      record.reportWorkflowState ?? "No workflow state",
      `${formatCount(record.reportLineProvenanceCount)} provenance`
    ].join(" / "),
    reportOutputRouteLabel: record.primaryReportRoute ?? record.retainedManifestPath ?? record.publicationManifestId ?? "No report route",
    evidenceCategorySummaryLabel: evidenceCategories.length > 0
      ? `${formatCount(readyEvidenceCategoryCount)}/${formatCount(evidenceCategories.length)} evidence categories ready`
      : "No evidence categories",
    evidenceCategories,
    issueLabel: record.validationIssueCount > 0
      ? `${formatCount(record.validationIssueCount)} record issue(s)`
      : "No record issues"
  };
}

function buildManualJournalPaymentIntentWorkflowRow(
  workflow: PaymentIntentWorkflow
): ManualJournalPaymentIntentWorkflowRowViewModel {
  const movement = workflow.expectedCashMovement;
  const approvedCount = workflow.approvalChain.filter((step) => step.status === "Approved").length;
  const bankConfirmedCount = workflow.bankEvidence.filter((item) => item.status === "Confirmed").length;
  const bankRetainedCount = workflow.bankEvidence.filter((item) => item.status === "Retained").length;
  const bankReturnedCount = workflow.bankEvidence.filter((item) => item.status === "Returned").length;
  const reconciliationReadyCount = workflow.reconciliationLinks.filter((item) => item.status === "Ready").length;

  return {
    id: workflow.paymentIntentId,
    title: workflow.paymentIntentId,
    subtitle: [workflow.fundEventId, movement.capitalAccountId, movement.investorId].filter(Boolean).join(" / ") || workflow.journalEntryId,
    statusLabel: workflow.statusLabel || formatPaymentIntentWorkflowStatus(workflow.status),
    statusTone: paymentIntentWorkflowTone(workflow.status),
    requestedLabel: `${workflow.requester} / ${formatDateTimeLabel(workflow.requestedAtUtc)}`,
    expectedCashLabel: [
      movement.direction,
      formatCurrencyWithCode(Math.abs(movement.amount), movement.currency),
      movement.effectiveDate,
      movement.settlementReference ?? "no settlement"
    ].join(" / "),
    requestMetadataLabel: [
      `payee ${movement.payee ?? "not assigned"}`,
      `scope ${movement.accountScope ?? "not assigned"}`,
      `purpose ${movement.businessPurpose ?? movement.purpose}`,
      `policy ${movement.approvalPolicy ?? "not assigned"}`
    ].join(" / "),
    sourceEvidenceLabel: `${formatCount((movement.sourceEvidenceLinks ?? []).length)} source evidence link(s)`,
    approvalLabel: `${formatCount(approvedCount)}/${formatCount(workflow.approvalChain.length)} approved`,
    bankEvidenceLabel: `${formatCount(bankConfirmedCount)} confirmed / ${formatCount(bankRetainedCount)} retained / ${formatCount(bankReturnedCount)} returned`,
    reconciliationLabel: `${formatCount(reconciliationReadyCount)}/${formatCount(workflow.reconciliationLinks.length)} reconciliation ready`,
    auditLabel: `${formatCount(workflow.auditHistory.length)} audit event(s)`,
    readinessReasonLabel: workflow.readinessReason || "Payment intent readiness requires review.",
    executionDeferredLabel: workflow.executionDeferredReason || "Full payment execution is deferred.",
    evidenceRouteLabel: workflow.evidenceRoute || "No supporting record link",
    workbenchRouteLabel: workflow.workbenchRoute || "No workbench route",
    approvalSteps: workflow.approvalChain.map((step) => ({
      id: `${workflow.paymentIntentId}-approval-${step.sequence}-${step.role}`,
      sequenceLabel: `Step ${formatCount(step.sequence)}`,
      roleLabel: step.role || "Approval",
      actorLabel: step.actor || "No actor assigned",
      statusLabel: step.status || "No status",
      decidedLabel: step.decidedAtUtc ? formatDateTimeLabel(step.decidedAtUtc) : "Decision pending",
      evidenceRouteLabel: step.evidenceRoute || "No approval record link"
    })),
    bankEvidence: workflow.bankEvidence.map((item) => ({
      id: item.evidenceId,
      title: item.evidenceKind || item.evidenceId,
      statusLabel: item.status || "No status",
      summaryLabel: item.summary || "No cash evidence summary",
      amountLabel: item.amount !== null && item.amount !== undefined && item.currency
        ? formatCurrencyWithCode(Math.abs(item.amount), item.currency)
        : "No amount",
      effectiveDateLabel: item.effectiveDate ?? "No effective date",
      recordedLabel: item.recordedAtUtc ? formatDateTimeLabel(item.recordedAtUtc) : "No recorded timestamp",
      recorderLabel: item.recordedBy ? `Recorded by ${item.recordedBy}` : "No retained recorder",
      referenceLabel: [
        item.bankTransactionId ? `bank ${item.bankTransactionId}` : null,
        item.transactionType ?? null,
        item.externalRef ?? null
      ].filter((value): value is string => Boolean(value)).join(" / ") || "No external reference",
      evidenceRouteLabel: item.evidenceRoute || "No bank record link"
    })),
    reconciliationLinks: workflow.reconciliationLinks.map((link) => ({
      id: link.linkId,
      statusLabel: link.status || "No status",
      summaryLabel: link.summary || "No reconciliation summary",
      routeLabel: link.evidenceRoute || "No reconciliation record link",
      caseLabel: [
        link.reconciliationCaseId ? `case ${link.reconciliationCaseId}` : null,
        link.reconciliationRunId ? `run ${link.reconciliationRunId}` : null
      ].filter((value): value is string => Boolean(value)).join(" / ") || "No reconciliation case"
    })),
    auditEvents: workflow.auditHistory.map((event) => ({
      id: event.auditEventId,
      actionLabel: event.action || "No action",
      actorLabel: event.actor || "No actor",
      recordedLabel: formatDateTimeLabel(event.recordedAtUtc),
      summaryLabel: event.summary || "No audit summary",
      evidenceLabel: `${formatCount(event.evidenceLinks.length)} evidence link(s)`,
      evidenceRouteLabels: event.evidenceLinks
    }))
  };
}

function buildManualJournalPrivateCapitalEvidenceCategoryRow(
  category: PrivateCapitalEvidenceCategory
): ManualJournalPrivateCapitalEvidenceCategoryViewModel {
  return {
    id: category.categoryId,
    label: category.label || category.categoryId,
    statusLabel: category.isReady ? "Ready" : "Missing",
    tone: category.isReady ? "success" : "warning",
    summaryLabel: category.summary || "No category summary",
    evidenceLabel: `${formatCount(category.evidenceLinkCount)} evidence`,
    requiredEvidenceLabel: (category.requiredEvidence ?? []).filter(Boolean).join(" / ") || "No required evidence listed"
  };
}

export function buildManualJournalPaymentIntentEvidenceView(
  evidence: PrivateCapitalPaymentIntentEvidence | null | undefined,
  fallbackEvidenceLinks: string[],
  currency: string,
  amount: number,
  effectiveDate: string | null
): { label: string; tone: "success" | "warning"; summary: string; required: string } {
  if (!evidence) {
    return {
      label: `Missing intent / ${formatCurrencyWithCode(Math.abs(amount), currency)} / ${effectiveDate ?? "no effective date"}`,
      tone: "warning",
      summary: "Payment intent evidence is not included in the available accounting data.",
      required: "Payment intent id / Retained bank, cash, or settlement evidence"
    };
  }

  const required = (evidence.requiredEvidence ?? []).filter(Boolean);
  const fallbackCashCount = fallbackEvidenceLinks.filter((link) => /bank|cash|custodian|payment|plaid|settlement|treasury|wire/i.test(link)).length;
  const cashEvidenceCount = evidence.cashEvidenceLinkCount ?? fallbackCashCount;
  const labelParts = [
    formatPaymentIntentEvidenceStatus(evidence),
    evidence.direction,
    formatCurrencyWithCode(Math.abs(evidence.amount), evidence.currency),
    `${formatCount(cashEvidenceCount)} cash evidence`,
    evidence.settlementReference ? "settlement linked" : "no settlement"
  ].filter(Boolean);

  return {
    label: labelParts.join(" / "),
    tone: evidence.isReady ? "success" : "warning",
    summary: evidence.summary || "No payment intent evidence summary.",
    required: required.length > 0 ? required.join(" / ") : "No additional payment evidence required"
  };
}

function formatPaymentIntentEvidenceStatus(evidence: PrivateCapitalPaymentIntentEvidence): string {
  const status = evidence.status;
  if (status === "SettlementMatched") return "Settlement matched";
  if (status === "IntentCaptured") return "Cash evidence retained";
  if (status === "CashEvidenceMissing") return "Cash evidence missing";
  if (evidence.isReady && evidence.settlementReference) return "Settlement matched";
  if (evidence.isReady) return "Cash evidence retained";
  return "Payment intent missing";
}

function formatPaymentIntentWorkflowStatus(status: PaymentIntentWorkflow["status"]): string {
  if (status === "ExecutionDeferred") return "Ready, execution deferred";
  if (status === "ReconciliationPending") return "Reconciliation pending";
  if (status === "BankEvidencePending") return "Bank evidence pending";
  if (status === "BankReturned") return "Bank return captured";
  if (status === "ApprovalPending") return "Approval pending";
  if (status === "Blocked") return "Blocked";
  return "Intent evidence missing";
}

function paymentIntentWorkflowTone(status: PaymentIntentWorkflow["status"]): ManualJournalPaymentIntentWorkflowRowViewModel["statusTone"] {
  if (status === "ExecutionDeferred") return "success";
  if (status === "Blocked" || status === "BankReturned") return "danger";
  if (status === "EvidenceMissing" || status === "BankEvidencePending" || status === "ReconciliationPending" || status === "ApprovalPending") return "warning";
  return "outline";
}

function buildManualJournalPrivateCapitalFundEventRow(
  event: PrivateCapitalFundEvent
): ManualJournalPrivateCapitalFundEventRowViewModel {
  return {
    id: event.fundEventId,
    title: event.fundEventType || event.entryType,
    subtitle: `${event.capitalAccountId}${event.investorId ? ` / ${event.investorId}` : ""}`,
    statusLabel: event.isPosted ? "Posted" : event.journalStatus,
    statusTone: event.isPosted ? "success" : manualJournalPrivateCapitalStatusTone(event.journalStatus),
    effectiveDateLabel: event.effectiveDate,
    amountLabel: formatCurrencyWithCode(event.netCapitalActivity, event.currency, { signed: true }),
    grossAmountLabel: formatCurrencyWithCode(event.grossAmount, event.currency),
    evidenceLabel: `${formatCount(event.evidenceLinks.length)} evidence`,
    memoLabel: event.memo || event.journalEntryId,
    paymentLabel: [event.paymentIntentId, event.settlementReference].filter((value): value is string => Boolean(value)).join(" / ") || "No payment link",
    validationLabel: event.validationIssues.length > 0
      ? `${formatCount(event.validationIssues.length)} validation issues`
      : "No validation issues"
  };
}

function buildManualJournalPrivateCapitalAccountRow(
  account: PrivateCapitalCapitalAccountActivity
): ManualJournalPrivateCapitalAccountRowViewModel {
  return {
    id: `${account.capitalAccountId}-${account.currency}`,
    title: account.capitalAccountId,
    subtitle: account.investorId ?? "Investor not assigned",
    netActivityLabel: formatCurrencyWithCode(account.netActivity, account.currency, { signed: true }),
    contributionLabel: formatCurrencyWithCode(account.contributions, account.currency),
    distributionLabel: formatCurrencyWithCode(account.distributions, account.currency),
    subscriptionLabel: formatCurrencyWithCode(account.subscriptions, account.currency),
    redemptionLabel: formatCurrencyWithCode(account.redemptions, account.currency),
    managementFeeLabel: formatCurrencyWithCode(account.managementFees, account.currency),
    eventCountLabel: `${formatCount(account.fundEventCount)} events`,
    lastEventLabel: account.lastEffectiveDate
      ? `${account.lastFundEventType ?? "Fund event"} / ${account.lastEffectiveDate}`
      : "No effective date"
  };
}

function buildManualJournalPrivateCapitalSubledgerEntryRow(
  entry: PrivateCapitalCapitalAccountSubledgerEntry
): ManualJournalPrivateCapitalSubledgerEntryRowViewModel {
  return {
    id: entry.subledgerEntryId,
    title: entry.fundEventType || entry.entryType,
    subtitle: `${entry.capitalAccountId}${entry.investorId ? ` / ${entry.investorId}` : ""}`,
    statusLabel: entry.isPosted ? "Posted" : entry.approvalState,
    statusTone: entry.isPosted ? "success" : manualJournalPrivateCapitalStatusTone(entry.approvalState),
    effectiveDateLabel: entry.effectiveDate,
    netActivityLabel: formatCurrencyWithCode(entry.netCapitalActivity, entry.currency, { signed: true }),
    runningBalanceLabel: formatCurrencyWithCode(entry.runningNetActivity, entry.currency, { signed: true }),
    grossAmountLabel: formatCurrencyWithCode(entry.grossAmount, entry.currency),
    evidenceLabel: `${formatCount(entry.evidenceLinks.length)} evidence`,
    memoLabel: entry.memo || entry.journalEntryId,
    issueLabel: entry.validationIssues.length > 0
      ? `${formatCount(entry.validationIssues.length)} subledger issues`
      : "No subledger issues"
  };
}

function buildManualJournalPrivateCapitalLedgerImpactRow(
  impact: PrivateCapitalLedgerImpact
): ManualJournalPrivateCapitalLedgerImpactRowViewModel {
  return {
    id: impact.ledgerImpactId,
    title: impact.fundEventType || impact.fundEventId,
    subtitle: `${impact.capitalAccountId}${impact.investorId ? ` / ${impact.investorId}` : ""}`,
    readinessLabel: impact.isPostingReady ? "Posting ready" : impact.isBalanced ? "Review" : "Unbalanced",
    readinessTone: impact.isPostingReady ? "success" : impact.validationIssues.some((issue) => issue.severity === "Critical") ? "danger" : "warning",
    effectiveDateLabel: impact.effectiveDate,
    debitLabel: formatCurrencyWithCode(impact.totalDebits, impact.currency),
    creditLabel: formatCurrencyWithCode(impact.totalCredits, impact.currency),
    imbalanceLabel: formatCurrencyWithCode(impact.imbalance, impact.currency, { signed: true }),
    evidenceLabel: `${formatCount(impact.evidenceLinks.length)} evidence`,
    lineLabel: `${formatCount(impact.lineCount)} GL lines`,
    issueLabel: impact.validationIssues.length > 0
      ? `${formatCount(impact.validationIssues.length)} ledger issues`
      : "No ledger issues"
  };
}

function buildManualJournalPrivateCapitalReportOutputRow(
  output: PrivateCapitalReportOutput
): ManualJournalPrivateCapitalReportOutputRowViewModel {
  return {
    id: output.reportOutputId,
    title: output.displayName || output.reportOutputType,
    subtitle: `${output.capitalAccountId}${output.investorId ? ` / ${output.investorId}` : ""}`,
    readinessLabel: output.readinessLabel || (output.isPublished ? "Published" : output.isReportReady ? "Ready" : "Review"),
    readinessTone: output.isPublished || output.isReportReady ? "success" : output.validationIssues.some((issue) => issue.severity === "Critical") ? "danger" : "warning",
    readinessReasonLabel: output.readinessReason || "No report-output readiness reason",
    nextActionLabel: output.nextAction || "No next action",
    nextActionRouteLabel: output.nextActionRoute ?? output.reportOutputRoute ?? output.reportRoute,
    effectiveDateLabel: output.effectiveDate,
    amountLabel: formatCurrencyWithCode(output.netCapitalActivity, output.currency, { signed: true }),
    evidenceLabel: `${formatCount(output.evidenceLinkCount)} evidence`,
    routeLabel: output.reportOutputRoute ?? output.reportRoute,
    issueLabel: output.validationIssues.length > 0
      ? `${formatCount(output.validationIssues.length)} readiness issues`
      : "No readiness issues",
    workflowLabel: [output.reportPackId, output.reportWorkflowState].filter((value): value is string => Boolean(value)).join(" / ") || output.reportOutputType,
    publicationLabel: output.publishedAtUtc
      ? `${output.publishedBy ?? "publisher"} / ${formatDateTimeLabel(output.publishedAtUtc)}`
      : output.publicationManifestId ?? "No publication manifest",
    provenanceLabel: `${formatCount((output.reportLineProvenanceCount ?? 0))} provenance line(s)`
  };
}

function manualJournalPrivateCapitalStatusTone(
  status: PrivateCapitalFundEvent["journalStatus"]
): ManualJournalPrivateCapitalFundEventRowViewModel["statusTone"] {
  if (status === "Approved") {
    return "success";
  }

  if (status === "Submitted") {
    return "warning";
  }

  if (status === "NeedsFix" || status === "Rejected") {
    return "danger";
  }

  return "outline";
}

function resolveLedgerBookCurrency(workbench: ManualJournalEntryWorkbench, ledgerBookId: string | null): string {
  const books = workbench.ledgerBooks ?? [];
  const book = ledgerBookId
    ? books.find((item) => item.ledgerBookId.toLowerCase() === ledgerBookId.toLowerCase())
    : books.length === 1 ? books[0] : undefined;
  return book?.baseCurrency?.trim().toUpperCase() ?? "";
}

function createManualJournalEntryDraft(
  fundProfileId = "default-fund",
  ledgerBookId: string | null = null,
  /**
   * The selected ledger book's base currency. A draft never assumes USD: with no book selected
   * the currency stays blank for the preparer to enter, and validation reports it as missing.
   */
  currency = ""
): ManualJournalEntryDraft {
  const now = new Date().toISOString();
  return {
    journalEntryId: newClientId(),
    status: "Draft",
    fundProfileId,
    ledgerBookId,
    accountingBasis: DEFAULT_ACCOUNTING_BASIS,
    accountingDate: now.slice(0, 10),
    periodId: null,
    entityId: null,
    fundNodeId: null,
    currency,
    memo: "Manual close adjustment",
    preparedBy: "browser-user",
    createdAtUtc: now,
    updatedAtUtc: now,
    version: 0,
    lines: [
      createManualJournalEntryLine("Debit", currency, ""),
      createManualJournalEntryLine("Credit", currency, "")
    ],
    evidenceLinks: [],
    evidenceAttachments: [],
    validationIssues: [],
    totalDebits: 0,
    totalCredits: 0,
    imbalance: 0,
    approvalId: null,
    submittedAtUtc: null,
    submittedBy: null,
    entryType: "General",
    treasuryContext: null,
    dimensions: null,
    lifecycleTransitions: [],
    reversalOfJournalEntryId: null,
    rebookedFromJournalEntryId: null,
    approvedAtUtc: null,
    approvedBy: null,
    postedAtUtc: null,
    postedBy: null,
    closedLockedAtUtc: null,
    closeLockedBy: null
  };
}

function buildManualJournalValidationSignature(draft: ManualJournalEntryDraft): string {
  return JSON.stringify(withManualJournalTotals(draft));
}

function getManualJournalSubmitDisabledReason(
  draft: ManualJournalEntryDraft,
  validationIsCurrent: boolean
): string | null {
  if (!validationIsCurrent) {
    return "Run Validate on the current draft before approval submission.";
  }

  if (draft.validationIssues.some((issue) => issue.severity === "Critical")) {
    return "Resolve critical validation issues before approval submission.";
  }

  if (Math.abs(draft.imbalance) !== 0) {
    return "Balance debits and credits before approval submission.";
  }

  if (draft.lines.length < 2) {
    return "Add at least two journal lines before approval submission.";
  }

  const evidenceCount = new Set([
    ...(draft.evidenceLinks ?? []),
    ...(draft.evidenceAttachments ?? []).map((attachment) => attachment.uri)
  ].filter((value) => value.trim().length > 0)).size;
  if (evidenceCount === 0) {
    return "Attach source evidence before approval submission.";
  }

  return null;
}

function buildManualJournalBalanceImpactRows(
  draft: ManualJournalEntryDraft,
  chartOfAccounts: ChartOfAccountsNode[]
): ManualJournalBalanceImpactRowViewModel[] {
  const accountsByPath = new Map(chartOfAccounts.map((account) => [account.path, account]));
  const groups = new Map<string, { debits: number[]; credits: number[]; count: number }>();

  for (const line of draft.lines) {
    const accountPath = line.accountPath.trim();
    if (!accountPath) {
      continue;
    }

    const current = groups.get(accountPath) ?? { debits: [], credits: [], count: 0 };
    const amount = Number.isFinite(line.amount) ? Math.max(line.amount, 0) : 0;
    if (line.side === "Debit") {
      current.debits.push(amount);
    } else {
      current.credits.push(amount);
    }

    current.count += 1;
    groups.set(accountPath, current);
  }

  return [...groups.entries()]
    .sort(([left], [right]) => left.localeCompare(right))
    .map(([accountPath, totals]) => {
      const account = accountsByPath.get(accountPath);
      const normalBalanceSide = manualJournalNormalBalanceSide(account?.accountType);
      const debit = sumAmounts(totals.debits);
      const credit = sumAmounts(totals.credits);
      const netEffect = normalBalanceSide === "Debit"
        ? sumAmounts([debit, -credit])
        : sumAmounts([credit, -debit]);
      const direction = netEffect > 0 ? "increases" : netEffect < 0 ? "decreases" : "does not change";
      const absoluteEffect = formatCurrencyAmount(Math.abs(netEffect), draft.currency);

      return {
        id: accountPath,
        accountPath,
        accountName: account?.accountName ?? accountPath,
        accountType: account?.accountType ?? "Unclassified",
        debitLabel: formatCurrencyAmount(debit, draft.currency),
        creditLabel: formatCurrencyAmount(credit, draft.currency),
        netEffectLabel: `${netEffect >= 0 ? "+" : "-"}${absoluteEffect}`,
        balanceDirectionLabel: `This draft ${direction} the ${normalBalanceSide.toLowerCase()}-normal account balance by ${absoluteEffect}.`,
        lineCountLabel: `${totals.count} line${totals.count === 1 ? "" : "s"}`,
        tone: netEffect === 0 ? "default" : debit > 0 && credit > 0 ? "warning" : "success"
      };
    });
}

function manualJournalNormalBalanceSide(accountType?: string | null): AccountingTemplateLineSide {
  const normalized = (accountType ?? "").toLowerCase();
  return normalized.includes("liabil")
    || normalized.includes("equity")
    || normalized.includes("revenue")
    || normalized.includes("income")
    ? "Credit"
    : "Debit";
}

function formatManualJournalTreasuryContext(draft: ManualJournalEntryDraft): string {
  const context = draft.treasuryContext;
  if (!context) {
    return `${draft.entryType} | No treasury context`;
  }

  const parts = [
    draft.entryType,
    context.effectiveDate ? `effective ${context.effectiveDate}` : null,
    context.fundEventType ?? context.fundEventId ?? null,
    context.capitalAccountId ? `capital ${context.capitalAccountId}` : null,
    context.paymentIntentId || context.settlementReference ? "payment-linked" : null,
    context.idempotencyKey ? "idempotent" : null
  ].filter((part): part is string => Boolean(part));

  return parts.join(" | ");
}

function createManualJournalAttachmentDraft(): ManualJournalEvidenceAttachmentDraft {
  return {
    displayName: "",
    uri: "",
    evidenceKind: "SourceDocument",
    sourceSystem: "ManualUpload",
    lineId: null,
    description: ""
  };
}

function createManualJournalEntryLine(
  side: AccountingTemplateLineSide,
  currency: string,
  accountPath: string
): ManualJournalEntryLine {
  return {
    lineId: newClientId(),
    side,
    amount: 0,
    currency,
    accountPath,
    entityId: null,
    fundAllocationId: null,
    securityId: null,
    securityDisplayName: null,
    taxLotId: null,
    description: null,
    evidenceLink: null
  };
}

function newClientId(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return crypto.randomUUID();
  }

  return `manual-je-${Date.now()}-${Math.round(Math.random() * 1_000_000)}`;
}
