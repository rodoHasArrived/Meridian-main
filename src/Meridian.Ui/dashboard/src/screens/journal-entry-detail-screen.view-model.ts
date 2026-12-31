import { withAttestation } from "@/lib/self-attested";
import { formatExactDecimal, parseExactDecimal } from "@/lib/exact-financial-value";
import { VALUE_STATE_LABELS } from "@/lib/format";
import type {
  JournalEntryLifecycleTransition,
  LedgerJournalLine,
  LedgerPostedJournalEntry,
  ManualJournalEntryDraft,
  ManualJournalEntryStatus
} from "@/types";

export type JournalEntryDetailDataCompleteness = "full" | "summary-only" | "not-found";
export type JournalEntryDetailStatusTone = "default" | "success" | "warning" | "danger";

export interface JournalEntryDetailSummaryField {
  label: string;
  value: string;
}

export interface JournalEntryDetailLineRow {
  lineId: string;
  account: string;
  /**
   * The date to show against this line. Posted lines carry their own timestamp, which is the only
   * date a posted entry has — there is no draft accounting date to fall back on — so the
   * projection must keep it or the detail table renders a blank Date column for the whole entry.
   */
  date: string | null;
  debit?: number;
  credit?: number;
  description: string | null;
  evidenceLink: string | null;
}

export interface JournalEntryDetailLifecycleRow {
  transitionId: string;
  label: string;
  actor: string;
  recordedAtUtc: string;
  notes: string | null;
}

export interface JournalEntryDetailEvidenceRow {
  attachmentId: string;
  displayName: string;
  uri: string;
  addedBy: string;
  addedAtUtc: string;
}

/**
 * Which record answered for this entry.
 *
 * Deliberately separate from `dataCompleteness`, which says only how much of the entry we hold.
 * A governed posted entry and a manual draft are both "full", but only the draft has an approval
 * workflow, a lifecycle and attached evidence behind it. Deciding those sections from completeness
 * made a posted entry render manual-workflow panels — including an "Approval pending" it can never
 * resolve — and label its source as the manual journal workbench.
 */
export type JournalEntryDetailSourceKind = "manual-draft" | "posted-journal" | "run-summary" | "none";

export interface JournalEntryDetailViewState {
  dataCompleteness: JournalEntryDetailDataCompleteness;
  sourceKind: JournalEntryDetailSourceKind;
  journalEntryId: string;
  title: string;
  statusLabel: string;
  statusTone: JournalEntryDetailStatusTone;
  summaryFields: JournalEntryDetailSummaryField[];
  currency: string;
  lines: JournalEntryDetailLineRow[];
  totalDebits: number;
  totalCredits: number;
  lifecycle: JournalEntryDetailLifecycleRow[];
  evidence: JournalEntryDetailEvidenceRow[];
  summaryOnlyNotice: string | null;
  notFoundText: string | null;
}

/** The run ledger carries no currency. Legacy numeric reads cannot prove the original decimal. */
export function journalSummaryAmount(value: number, exact?: string): string {
  if (!Number.isFinite(value)) return VALUE_STATE_LABELS.unavailable;
  const legacy = exact === undefined;
  if (legacy) {
    // A safe integer in major units may already have lost cents in JSON.
    if (Math.abs(value) > Number.MAX_SAFE_INTEGER / 100) return VALUE_STATE_LABELS.unavailable;
  } else if (typeof exact !== "string" || !/^-?\d+(?:\.\d+)?$/.test(exact) || Number(exact) !== value) {
    return VALUE_STATE_LABELS.unavailable;
  }
  const source = exact ?? value;
  const parsed = parseExactDecimal(source);
  if (!parsed || parsed.scale > 28) return VALUE_STATE_LABELS.unavailable;
  const amount = formatExactDecimal(source, { decimals: parsed.scale });
  if (amount === null) return VALUE_STATE_LABELS.unavailable;
  return `${legacy && value !== 0 ? "≈ " : ""}${amount} (currency unavailable)`;
}

function journalEntryStatusTone(status: ManualJournalEntryStatus): JournalEntryDetailStatusTone {
  switch (status) {
    case "Posted":
    case "Approved":
      return "success";
    case "Rejected":
    case "NeedsFix":
      return "danger";
    case "Submitted":
      return "warning";
    default:
      return "default";
  }
}

function buildLifecycleRow(transition: JournalEntryLifecycleTransition): JournalEntryDetailLifecycleRow {
  return {
    transitionId: transition.transitionId,
    label: `${transition.fromStatus} → ${transition.toStatus} (${transition.action})`,
    actor: withAttestation(transition.actor, transition),
    recordedAtUtc: transition.recordedAtUtc,
    notes: transition.notes ?? null
  };
}

export function buildJournalEntryDetailViewState({
  journalEntryId,
  draft,
  journalLine,
  postedEntry = null,
  postedCurrency = null
}: {
  journalEntryId: string;
  draft: ManualJournalEntryDraft | null;
  journalLine: LedgerJournalLine | null;
  /**
   * The governed period's own entry, when the drill-through came from a posted journal. It
   * carries full posting lines, so a posted entry is not reduced to a summary that discards
   * detail the response already contained.
   */
  postedEntry?: LedgerPostedJournalEntry | null;
  /**
   * Base currency of the ledger book the posted entry belongs to. The posted payload carries a
   * `ledgerBookId` but no currency, and its amounts are in the book's own units, so the caller
   * resolves the book and passes the currency here. Without it the table labelled a EUR or GBP
   * book's debits and credits as dollars.
   */
  postedCurrency?: string | null;
}): JournalEntryDetailViewState {
  if (draft) {
    const attachedEvidence = (draft.evidenceAttachments ?? []).map((attachment) => ({
      attachmentId: attachment.attachmentId,
      displayName: attachment.displayName,
      uri: attachment.uri,
      addedBy: attachment.addedBy,
      addedAtUtc: attachment.addedAtUtc
    }));
    const attachedUris = new Set(attachedEvidence.map((attachment) => attachment.uri));
    const linkedEvidence = (draft.evidenceLinks ?? [])
      .filter((uri) => !attachedUris.has(uri))
      .map((uri, index) => ({
        attachmentId: `retained-evidence-${index + 1}`,
        displayName: `Retained posting evidence ${index + 1}`,
        uri,
        addedBy: draft.preparedBy,
        addedAtUtc: draft.updatedAtUtc
      }));

    return {
      dataCompleteness: "full",
      sourceKind: "manual-draft",
      journalEntryId,
      title: draft.memo || draft.journalEntryId,
      statusLabel: draft.status,
      statusTone: journalEntryStatusTone(draft.status),
      summaryFields: [
        { label: "Journal entry", value: draft.journalEntryId },
        { label: "Accounting date", value: draft.accountingDate },
        { label: "Fund", value: draft.fundProfileId },
        { label: "Ledger book", value: draft.ledgerBookId ?? "Unassigned" },
        { label: "Basis", value: draft.accountingBasis },
        { label: "Prepared by", value: draft.preparedBy },
        { label: "Currency", value: draft.currency }
      ],
      currency: draft.currency,
      lines: draft.lines.map((line) => ({
        lineId: line.lineId,
        account: line.accountPath,
        date: draft.accountingDate ?? null,
        debit: line.side === "Debit" ? line.amount : undefined,
        credit: line.side === "Credit" ? line.amount : undefined,
        description: line.description ?? null,
        evidenceLink: line.evidenceLink ?? null
      })),
      totalDebits: draft.totalDebits,
      totalCredits: draft.totalCredits,
      lifecycle: (draft.lifecycleTransitions ?? []).map(buildLifecycleRow),
      evidence: [...attachedEvidence, ...linkedEvidence],
      summaryOnlyNotice: null,
      notFoundText: null
    };
  }

  if (postedEntry && postedEntry.lines.length > 0) {
    const currency = postedCurrency?.trim().toUpperCase() ?? "";
    return {
      dataCompleteness: "full",
      sourceKind: "posted-journal",
      journalEntryId,
      title: postedEntry.description || postedEntry.journalEntryId,
      statusLabel: "Posted",
      statusTone: "default",
      summaryFields: [
        { label: "Journal entry", value: postedEntry.journalEntryId },
        { label: "Posted at", value: postedEntry.timestamp },
        { label: "Ledger book", value: postedEntry.ledgerBookId ?? "Unassigned" },
        { label: "Basis", value: postedEntry.accountingBasis || "Unknown" },
        { label: "Line count", value: String(postedEntry.lines.length) },
        { label: "Currency", value: currency || "Unknown" }
      ],
      // Posted amounts are in the book's own base currency. Falling back to the empty string
      // rather than USD when the book could not be resolved: an unlabelled number is honest,
      // a number labelled as dollars it is not is a misstatement.
      currency,
      lines: postedEntry.lines.map((line, index) => ({
        lineId: line.entryId || `posted-line-${index + 1}`,
        account: line.accountName,
        date: line.timestamp || postedEntry.timestamp || null,
        debit: line.debit > 0 ? line.debit : undefined,
        credit: line.credit > 0 ? line.credit : undefined,
        description: line.description ?? null,
        evidenceLink: null
      })),
      totalDebits: postedEntry.totalDebits,
      totalCredits: postedEntry.totalCredits,
      lifecycle: [],
      evidence: [],
      summaryOnlyNotice: null,
      notFoundText: null
    };
  }

  if (journalLine) {
    return {
      dataCompleteness: "summary-only",
      sourceKind: "run-summary",
      journalEntryId,
      title: journalLine.description || journalLine.journalEntryId,
      statusLabel: "Posted (summary only)",
      statusTone: "default",
      summaryFields: [
        { label: "Journal entry", value: journalLine.journalEntryId },
        { label: "Posted at", value: journalLine.timestamp },
        { label: "Line count", value: String(journalLine.lineCount) }
      ],
      currency: "",
      lines: [],
      totalDebits: journalLine.totalDebits,
      totalCredits: journalLine.totalCredits,
      lifecycle: [],
      evidence: [],
      summaryOnlyNotice: "This entry isn't in the manual workbench, so only the run-ledger summary is available. Line-level detail, lifecycle history, and evidence are not shown for system-posted entries.",
      notFoundText: null
    };
  }

  return {
    dataCompleteness: "not-found",
    sourceKind: "none",
    journalEntryId,
    title: "Journal entry not found",
    statusLabel: "Not found",
    statusTone: "warning",
    summaryFields: [],
    currency: "",
    lines: [],
    totalDebits: 0,
    totalCredits: 0,
    lifecycle: [],
    evidence: [],
    summaryOnlyNotice: null,
    notFoundText: "No matching journal entry was found in the manual workbench or the selected run's ledger."
  };
}
