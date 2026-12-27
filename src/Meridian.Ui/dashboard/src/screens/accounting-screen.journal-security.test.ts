import { act, renderHook, waitFor } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  useManualJournalEntryWorkbenchViewModel
} from "@/screens/accounting-screen.view-model";
import type {
  ManualJournalEntryWorkbenchServices
} from "@/screens/accounting-screen.view-model";
import type {
  ManualJournalEntryDraft,
  ManualJournalEntryWorkbench,
  SecurityMasterEntry,
} from "@/types";

const securityResult: SecurityMasterEntry = {
  securityId: "sec-1",
  displayName: "Apple Inc.",
  status: "Active",
  classification: {
    assetClass: "Equity",
    subType: "CommonStock",
    primaryIdentifierKind: "Ticker",
    primaryIdentifierValue: "AAPL"
  },
  economicDefinition: {
    currency: "USD",
    version: 3,
    effectiveFrom: "2024-01-01T00:00:00Z",
    effectiveTo: null,
    subType: "CommonStock",
    assetFamily: "Equity",
    issuerType: "Corporate"
  }
};

const manualJournalDraft: ManualJournalEntryDraft = {
  journalEntryId: "manual-je-1",
  status: "Draft",
  fundProfileId: "fund-alpha",
  ledgerBookId: "book-alpha",
  accountingBasis: "Primary",
  entryType: "General",
  accountingDate: "2026-06-30",
  periodId: "2026-06",
  entityId: "entity-master",
  fundNodeId: "fund-alpha",
  currency: "USD",
  memo: "Manual close adjustment",
  preparedBy: "browser-user",
  createdAtUtc: "2026-06-30T00:00:00Z",
  updatedAtUtc: "2026-06-30T00:00:00Z",
  version: 1,
  lines: [
    { lineId: "line-debit", side: "Debit", amount: 100, currency: "USD", accountPath: "Assets:Cash", securityId: null, securityDisplayName: null, description: "Cash debit" },
    { lineId: "line-credit", side: "Credit", amount: 100, currency: "USD", accountPath: "Income:Interest", securityId: null, securityDisplayName: null, description: "Interest income credit" }
  ],
  evidenceLinks: [],
  evidenceAttachments: [],
  validationIssues: [],
  totalDebits: 100,
  totalCredits: 100,
  imbalance: 0
};

const manualJournalWorkbench: ManualJournalEntryWorkbench = {
  fundProfileId: "fund-alpha",
  ledgerBookId: "book-alpha",
  loadedAtUtc: "2026-06-30T00:00:00Z",
  ledgerBooks: [],
  chartOfAccounts: [
    { nodeId: "cash", path: "Assets:Cash", accountName: "Cash", accountType: "Asset", isArchived: false },
    { nodeId: "interest-income", path: "Income:Interest", accountName: "Interest Income", accountType: "Revenue", isArchived: false }
  ],
  drafts: [manualJournalDraft],
  auditTrail: [],
};

function createJournalServices(
  overrides: Partial<ManualJournalEntryWorkbenchServices> = {}
): ManualJournalEntryWorkbenchServices {
  return {
    getWorkbench: vi.fn().mockResolvedValue(manualJournalWorkbench),
    searchSecurities: vi.fn().mockResolvedValue([]),
    saveDraft: vi.fn((request) => Promise.resolve({
      ...request.draft,
      version: request.draft.version + 1,
      updatedAtUtc: "2026-06-30T00:01:00Z"
    })),
    validateDraft: vi.fn((request) => Promise.resolve(request.draft)),
    submitApproval: vi.fn((request) => Promise.resolve({
      ...manualJournalDraft,
      journalEntryId: request.journalEntryId,
      status: "Submitted" as const,
      version: request.version + 1
    })),
    attachEvidence: vi.fn().mockResolvedValue(manualJournalDraft),
    applyLifecycleAction: vi.fn(),
    ...overrides
  };
}

beforeEach(() => {
  window.localStorage.clear();
});

afterEach(() => {
  vi.useRealTimers();
  window.localStorage.clear();
});

describe("manual journal Security Master references", () => {
  it.each([false, true])("keeps the selected security when attaching evidence with a save in flight (%s)", async (saving) => {
    let retained = manualJournalDraft;
    let finishSave!: () => void;
    const gate = new Promise<void>((resolve) => { finishSave = resolve; });
    const services = createJournalServices({
      saveDraft: vi.fn(async ({ draft }) => {
        if (saving) await gate;
        retained = { ...draft, version: draft.version + 1 };
        return retained;
      }),
      attachEvidence: vi.fn(async ({ version, attachment }) => {
        if (version !== retained.version) throw new Error("Stale journal version");
        // AttachEvidenceAsync adds evidence to the retained lines. No line data travels on this request.
        retained = { ...retained, version: version + 1, evidenceLinks: [attachment.uri], evidenceAttachments: [attachment] };
        return retained;
      })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    act(() => {
      result.current.selectSecurity("line-debit", securityResult);
      result.current.updateAttachmentDraft({ displayName: "Trade", uri: "evidence://trade", lineId: "line-debit" });
    });
    let inFlight: Promise<void> | undefined;
    if (saving) act(() => { inFlight = result.current.save(); });
    await act(async () => {
      const attaching = result.current.addAttachment();
      finishSave();
      await Promise.all([inFlight, attaching]);
    });

    expect(result.current.draft.lines[0].securityId).toBe(securityResult.securityId);
    expect(result.current.draft.evidenceAttachments).toHaveLength(1);
    expect(retained.lines[0].securityId).toBe(securityResult.securityId);
    expect(retained.evidenceLinks).toEqual(["evidence://trade"]);
    expect(services.saveDraft).toHaveBeenCalledTimes(1);
    expect(services.attachEvidence).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ version: 2 }));
    expect(result.current.draft.version).toBe(3);
  });

  it.each(["edit", "switch", "save failure"])("keeps security edits and versioned evidence scoped on %s", async (action) => {
    const other = { ...manualJournalDraft, journalEntryId: "another-draft" };
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    const services = createJournalServices({
      getWorkbench: vi.fn().mockResolvedValue({ ...manualJournalWorkbench, drafts: [manualJournalDraft, other] }),
      saveDraft: vi.fn().mockRejectedValue(new Error("Could not save security")),
      attachEvidence: vi.fn(async ({ attachment }) => {
        await pending;
        return { ...manualJournalDraft, version: 2, evidenceLinks: [attachment.uri], evidenceAttachments: [attachment] };
      })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    act(() => {
      result.current.updateAttachmentDraft({ displayName: "Trade", uri: "evidence://trade", lineId: "line-debit" });
      if (action === "save failure") result.current.selectSecurity("line-debit", securityResult);
    });
    let request!: Promise<void>;
    act(() => { request = result.current.addAttachment(); });
    if (action === "edit") act(() => result.current.selectSecurity("line-debit", securityResult));
    if (action === "switch") act(() => result.current.selectDraft(other.journalEntryId));
    await act(async () => { finish(); await request; });
    expect(result.current.draft.journalEntryId).toBe(action === "switch" ? other.journalEntryId : manualJournalDraft.journalEntryId);
    expect(result.current.draft.lines[0].securityId).toBe(action === "switch" ? null : securityResult.securityId);
    expect(result.current.draft.evidenceLinks).toEqual(action === "edit" ? ["evidence://trade"] : []);
    expect(result.current.draft.version).toBe(action === "edit" ? 2 : 1);
    if (action === "save failure") {
      expect(services.attachEvidence).not.toHaveBeenCalled();
      expect(result.current.attachmentDraft.uri).toBe("evidence://trade");
      expect(result.current.saveState).toBe("error");
    }
  });

  it("persists a replacement before validation and submits that exact version", async () => {
    const credit = { ...manualJournalDraft.lines[1], securityId: "previous", dimensions: { instrumentId: "previous", sleeveId: "held" } };
    const initial = { ...manualJournalDraft, evidenceLinks: ["evidence://trade"], lines: [manualJournalDraft.lines[0], credit] };
    const services = createJournalServices({
      getWorkbench: vi.fn().mockResolvedValue({ ...manualJournalWorkbench, drafts: [initial] })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    act(() => result.current.selectLine(credit.lineId));
    act(() => result.current.selectSecurity(credit.lineId, securityResult));
    await act(async () => { await result.current.validate(); });
    expect(result.current.selectedLineId).toBe(credit.lineId);
    const instrument = expect.objectContaining({
      securityId: securityResult.securityId,
      dimensions: { instrumentId: securityResult.securityId, sleeveId: "held" }
    });
    expect(services.saveDraft).toHaveBeenCalledWith(expect.objectContaining({
      draft: expect.objectContaining({ version: 1, lines: [expect.anything(), instrument] })
    }));
    expect(services.validateDraft).toHaveBeenCalledWith(expect.objectContaining({
      draft: expect.objectContaining({ version: 2, lines: [expect.anything(), instrument] })
    }));
    expect(result.current.canSubmit).toBe(true);
    await act(async () => { await result.current.submit(); });
    expect(services.submitApproval).toHaveBeenCalledExactlyOnceWith(expect.objectContaining({ version: 2 }));
  });

  it("clears the old instrument dimension and ignores a delayed validation for that security", async () => {
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    const services = createJournalServices({
      validateDraft: vi.fn(async ({ draft }) => { await pending; return draft; })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    act(() => result.current.selectSecurity("line-debit", securityResult));
    await act(async () => { await result.current.save(); });
    let request!: Promise<void>;
    act(() => { request = result.current.validate(); });
    await waitFor(() => expect(services.validateDraft).toHaveBeenCalledOnce());
    act(() => result.current.clearSecurity("line-debit"));
    await act(async () => { finish(); await request; });
    expect(result.current.draft.lines[0]).toMatchObject({ securityId: null, dimensions: { instrumentId: null } });
    expect(result.current.validationIsCurrent).toBe(false);
    expect(result.current.canSubmit).toBe(false);
  });

  it("keeps evidence attached after validation of an older version returns", async () => {
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    const services = createJournalServices({
      validateDraft: vi.fn(async ({ draft }) => { await pending; return draft; }),
      attachEvidence: vi.fn(async ({ attachment }) => ({
        ...manualJournalDraft, version: 2, evidenceLinks: [attachment.uri], evidenceAttachments: [attachment]
      }))
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    let request!: Promise<void>;
    act(() => { request = result.current.validate(); });
    await waitFor(() => expect(services.validateDraft).toHaveBeenCalledOnce());
    act(() => result.current.updateAttachmentDraft({ displayName: "Trade", uri: "evidence://trade" }));
    await act(async () => { await result.current.addAttachment(); });
    await act(async () => { finish(); await request; });
    expect(result.current.draft.version).toBe(2);
    expect(result.current.draft.evidenceLinks).toEqual(["evidence://trade"]);
    expect(result.current.validationIsCurrent).toBe(false);
  });

  it("saves a second draft independently and retains the first receipt on switching back", async () => {
    const other = { ...manualJournalDraft, journalEntryId: "another" };
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    const services = createJournalServices({
      getWorkbench: vi.fn().mockResolvedValue({ ...manualJournalWorkbench, drafts: [manualJournalDraft, other] }),
      saveDraft: vi.fn(async ({ draft }) => {
        if (draft.journalEntryId === manualJournalDraft.journalEntryId) await pending;
        return { ...draft, version: draft.version + 1 };
      })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    act(() => result.current.selectSecurity("line-debit", securityResult));
    let first!: Promise<void>;
    act(() => { first = result.current.save(); });
    act(() => result.current.selectDraft(other.journalEntryId));
    act(() => result.current.selectSecurity("line-credit", securityResult));
    await act(async () => { await result.current.save(); });
    await act(async () => { finish(); await first; });
    expect(services.saveDraft).toHaveBeenCalledTimes(2);
    expect(result.current.draft.journalEntryId).toBe(other.journalEntryId);
    expect(result.current.draft.lines[1].securityId).toBe(securityResult.securityId);
    act(() => result.current.selectDraft(manualJournalDraft.journalEntryId));
    expect(result.current.draft.version).toBe(2);
    expect(result.current.draft.lines[0].securityId).toBe(securityResult.securityId);
  });

  it("keeps later edits to two different drafts when the first save completes after switching", async () => {
    const other = { ...manualJournalDraft, journalEntryId: "another" };
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    const services = createJournalServices({
      getWorkbench: vi.fn().mockResolvedValue({ ...manualJournalWorkbench, drafts: [manualJournalDraft, other] }),
      saveDraft: vi.fn(async ({ draft }) => { await pending; return { ...draft, version: 2 }; })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    vi.useFakeTimers();
    act(() => result.current.selectSecurity("line-debit", securityResult));
    let first!: Promise<void>;
    act(() => { first = result.current.save(); });
    act(() => result.current.selectSecurity("line-debit", { ...securityResult, securityId: "replacement" }));
    act(() => result.current.selectDraft(other.journalEntryId));
    act(() => result.current.selectSecurity("line-credit", securityResult));
    await act(async () => { finish(); await first; });
    act(() => result.current.selectDraft(manualJournalDraft.journalEntryId));
    expect(result.current.draft.version).toBe(2);
    expect(result.current.draft.lines[0].securityId).toBe("replacement");
    expect(result.current.saveState).toBe("recovered");
    act(() => result.current.selectDraft(other.journalEntryId));
    expect(result.current.draft.version).toBe(1);
    expect(result.current.draft.lines[1].securityId).toBe(securityResult.securityId);
  });

  it.each([false, true])("retains an undo back to the original security after switching drafts (saving %s)", async (saving) => {
    const original = {
      ...manualJournalDraft,
      lines: manualJournalDraft.lines.map((line) => line.lineId === "line-debit" ? {
        ...line, securityId: securityResult.securityId, securityDisplayName: securityResult.displayName,
        dimensions: { instrumentId: securityResult.securityId }
      } : line)
    };
    const other = { ...manualJournalDraft, journalEntryId: "another" };
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    const services = createJournalServices({
      getWorkbench: vi.fn().mockResolvedValue({ ...manualJournalWorkbench, drafts: [original, other] }),
      saveDraft: vi.fn(async ({ draft }) => { await pending; return { ...draft, version: draft.version + 1 }; })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    vi.useFakeTimers();
    act(() => result.current.selectSecurity("line-debit", { ...securityResult, securityId: "discarded" }));
    let first: Promise<void> | undefined;
    if (saving) act(() => { first = result.current.save(); });
    act(() => result.current.selectSecurity("line-debit", securityResult));
    act(() => result.current.selectDraft(other.journalEntryId));
    act(() => result.current.selectSecurity("line-credit", securityResult));
    await act(async () => { finish(); await first; });
    act(() => result.current.selectDraft(original.journalEntryId));
    expect(result.current.draft.version).toBe(saving ? 2 : 1);
    expect(result.current.draft.lines[0]).toEqual(original.lines[0]);
    expect(result.current.saveState).toBe(saving ? "recovered" : "saved");
    await act(async () => { await result.current.validate(); });
    expect(services.saveDraft).toHaveBeenCalledTimes(saving ? 2 : 0);
    expect(services.validateDraft).toHaveBeenCalledWith(expect.objectContaining({
      draft: expect.objectContaining({ version: saving ? 3 : 1, lines: original.lines })
    }));
    act(() => result.current.selectDraft(other.journalEntryId));
    expect(result.current.draft.lines[1].securityId).toBe(securityResult.securityId);
  });

  it("freezes the selected instrument while the validated version is submitted", async () => {
    const ready = { ...manualJournalDraft, evidenceLinks: ["evidence://trade"] };
    const other = { ...manualJournalDraft, journalEntryId: "another" };
    let finish!: () => void;
    const pending = new Promise<void>((resolve) => { finish = resolve; });
    const services = createJournalServices({
      getWorkbench: vi.fn().mockResolvedValue({ ...manualJournalWorkbench, drafts: [ready, other] }),
      submitApproval: vi.fn(async () => { await pending; return { ...ready, status: "Submitted" as const, version: 2 }; })
    });
    const { result } = renderHook(() => useManualJournalEntryWorkbenchViewModel(true, services));
    await waitFor(() => expect(result.current.available).toBe(true));
    await act(async () => { await result.current.validate(); });
    let submitting!: Promise<void>;
    act(() => { submitting = result.current.submit(); });
    expect(result.current.submitBusy).toBe(true);
    act(() => result.current.selectDraft(other.journalEntryId));
    expect(result.current.draft.journalEntryId).toBe(ready.journalEntryId);
    act(() => result.current.selectSecurity("line-debit", securityResult));
    expect(result.current.draft.lines[0].securityId).toBeNull();
    await act(async () => { finish(); await submitting; });
    expect(result.current.draft.status).toBe("Submitted");
    expect(services.saveDraft).not.toHaveBeenCalled();
  });
});
