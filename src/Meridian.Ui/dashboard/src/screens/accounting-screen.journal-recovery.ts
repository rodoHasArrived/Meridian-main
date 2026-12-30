import { sumAmounts } from "@/lib/exact-decimal";
import type { ManualJournalEntryDraft } from "@/types";

interface ManualJournalRecoverySnapshot {
  capturedAtUtc: string;
  draft: ManualJournalEntryDraft;
}

function manualJournalRecoveryStorageKey(draft: ManualJournalEntryDraft): string {
  const fundProfileId = draft.fundProfileId.trim() || "default-fund";
  const ledgerBookId = draft.ledgerBookId?.trim() || "default-ledger-book";
  return `meridian.manual-journal-recovery.v1:${fundProfileId}:${ledgerBookId}`;
}

// Keep the book key as the last-opened draft for existing clients. Exact entry links
// also need a separate copy so editing a second entry cannot displace pending line changes.
function entryKey(draft: ManualJournalEntryDraft): string {
  return manualJournalRecoveryStorageKey(draft) + ":entry:" + encodeURIComponent(JSON.stringify([draft.tenantId, draft.companyId, draft.journalEntryId]));
}

function getSnapshot(key: string): ManualJournalRecoverySnapshot | null {
  const raw = window.localStorage.getItem(key);
  if (!raw) return null;
  const snapshot: ManualJournalRecoverySnapshot = JSON.parse(raw);
  return snapshot?.draft && snapshot.capturedAtUtc && isManualJournalEditable(snapshot.draft.status) ? snapshot : null;
}

export function readManualJournalRecoverySnapshot(
  serverDraft: ManualJournalEntryDraft, exactDraft = false
): ManualJournalRecoverySnapshot | null {
  if (typeof window === "undefined" || serverDraft.assetAccountingDraft || !isManualJournalEditable(serverDraft.status)) return null;
  try {
    const bookKey = manualJournalRecoveryStorageKey(serverDraft);
    const exactKey = entryKey(serverDraft);
    const snapshot = exactDraft ? getSnapshot(exactKey) ?? getSnapshot(bookKey) : getSnapshot(bookKey) ?? getSnapshot(exactKey);
    if (!snapshot) return null;
    const local = snapshot.draft;
    if (local.fundProfileId !== serverDraft.fundProfileId || (local.ledgerBookId ?? null) !== (serverDraft.ledgerBookId ?? null)
      || (local.tenantId ?? null) !== (serverDraft.tenantId ?? null)
      || (local.companyId ?? null) !== (serverDraft.companyId ?? null)) return null;
    if (exactDraft && (local.journalEntryId !== serverDraft.journalEntryId || (local.periodId ?? null) !== (serverDraft.periodId ?? null))) return null;
    if (local.journalEntryId === serverDraft.journalEntryId && local.version < serverDraft.version) {
      clearManualJournalRecoverySnapshot(serverDraft);
      return null;
    }
    return buildManualJournalEditableSignature(local) === buildManualJournalEditableSignature(serverDraft) ? null : snapshot;
  } catch {
    return null;
  }
}

export function writeManualJournalRecoverySnapshot(draft: ManualJournalEntryDraft, background = false): void {
  if (typeof window === "undefined") return;
  try {
    const snapshot: ManualJournalRecoverySnapshot = {
      capturedAtUtc: new Date().toISOString(),
      draft: withManualJournalTotals(draft)
    };
    const data = JSON.stringify(snapshot);
    const bookKey = manualJournalRecoveryStorageKey(draft);
    window.localStorage.setItem(entryKey(draft), data);
    if (!background || getSnapshot(bookKey)?.draft.journalEntryId === draft.journalEntryId) {
      window.localStorage.setItem(bookKey, data);
    }
  } catch {
    // The governed server save remains authoritative when storage is unavailable.
  }
}

export function clearManualJournalRecoverySnapshot(draft: ManualJournalEntryDraft): void {
  if (typeof window === "undefined") return;
  try {
    window.localStorage.removeItem(entryKey(draft));
    const key = manualJournalRecoveryStorageKey(draft);
    if (getSnapshot(key)?.draft.journalEntryId === draft.journalEntryId) window.localStorage.removeItem(key);
  } catch {
    // A blocked storage API must not interfere with governed draft persistence.
  }
}

export function rebaseManualJournalEdits(
  latest: ManualJournalEntryDraft, saved: ManualJournalEntryDraft, attachmentId?: string
): ManualJournalEntryDraft {
  // Keep edits made during the request. Advance the version and add only the new evidence
  // so a delayed receipt can neither undo a security change nor restore removed evidence.
  const added = attachmentId && saved.evidenceAttachments?.find((item) => item.attachmentId === attachmentId);
  return withManualJournalTotals({
    ...latest,
    version: saved.version,
    updatedAtUtc: saved.updatedAtUtc,
    createdAtUtc: saved.createdAtUtc,
    preparedBy: saved.preparedBy,
    tenantId: saved.tenantId,
    companyId: saved.companyId,
    status: saved.status,
    evidenceAttachments: added ? [...(latest.evidenceAttachments ?? []), added] : latest.evidenceAttachments,
    evidenceLinks: added ? [...new Set([...latest.evidenceLinks, added.uri])] : latest.evidenceLinks
  });
}

export function isManualJournalEditable(status: ManualJournalEntryDraft["status"]): boolean {
  return status === "Draft" || status === "NeedsFix" || status === "Rejected";
}

export function withManualJournalTotals(draft: ManualJournalEntryDraft): ManualJournalEntryDraft {
  // Exact decimal sums: with floating point, 0.10 + 0.20 is not 0.30 and the draft looks unbalanced.
  const amounts = (side: "Debit" | "Credit") => draft.lines
    .filter((line) => line.side === side && Number.isFinite(line.amount))
    .map((line) => line.amount);
  const debits = amounts("Debit");
  const credits = amounts("Credit");

  return {
    ...draft,
    totalDebits: sumAmounts(debits),
    totalCredits: sumAmounts(credits),
    imbalance: sumAmounts([...debits, ...credits.map((amount) => -amount)])
  };
}

export function buildManualJournalEditableSignature(draft: ManualJournalEntryDraft): string {
  return JSON.stringify({
    journalEntryId: draft.journalEntryId,
    fundProfileId: draft.fundProfileId,
    ledgerBookId: draft.ledgerBookId ?? null,
    accountingBasis: draft.accountingBasis,
    accountingDate: draft.accountingDate,
    periodId: draft.periodId ?? null,
    entityId: draft.entityId ?? null,
    fundNodeId: draft.fundNodeId ?? null,
    currency: draft.currency,
    memo: draft.memo,
    lines: draft.lines,
    evidenceLinks: draft.evidenceLinks,
    evidenceAttachments: draft.evidenceAttachments ?? [],
    entryType: draft.entryType,
    treasuryContext: draft.treasuryContext ?? null,
    dimensions: draft.dimensions ?? null,
    tenantId: draft.tenantId ?? null,
    companyId: draft.companyId ?? null
  });
}
