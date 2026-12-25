import { useState } from "react";
import { act, renderHook, waitFor } from "@testing-library/react";
import {
  getStrategyDesignerDraft,
  getStrategyDesignerDrafts,
  getStrategyDesignerTemplates,
  listEvidenceVaultDocuments,
  runStrategyDesignerBacktest,
  saveStrategyDesignerDraft
} from "@/lib/api";
import { getCostAndFillPresetCatalog } from "@/lib/api/cost-and-fill-presets.api";
import type { StrategyDesignRunBacktestResponse } from "@/types";
import type { CostAndFillPresetCatalog } from "@/types/cost-and-fill-presets";
import type { StrategyBuilderDocument } from "./strategy-designer-screen.view-model";
import { designerHostDefaultPresetLabel, toStrategyDesignDocument, useHostedDesigner } from "./strategy-designer-hosted";

vi.mock("@/lib/api", () => ({
  getStrategyDesignerDraft: vi.fn(),
  getStrategyDesignerDrafts: vi.fn(),
  getStrategyDesignerTemplates: vi.fn(),
  listEvidenceVaultDocuments: vi.fn(),
  runStrategyDesignerBacktest: vi.fn(),
  saveStrategyDesignerDraft: vi.fn()
}));

vi.mock("@/lib/api/cost-and-fill-presets.api", () => ({
  getCostAndFillPresetCatalog: vi.fn()
}));

const presetSettings = {
  commissionKind: "PerShare", commissionRate: 0.005, commissionMinimum: 1, commissionMaximum: null,
  slippageBasisPoints: 5, marketImpactCoefficient: 0.1, maxParticipationRate: 0,
  fillTiming: "NextBar", fillConservatism: "Conservative"
};

function presetCatalog(): CostAndFillPresetCatalog {
  const version = (number: number, slippage: number) => ({
    version: number, settings: { ...presetSettings, slippageBasisPoints: slippage },
    changedBy: "controller", changedAtUtc: "2026-12-01T09:00:00Z", reason: "Seed"
  });
  return {
    defaultPresetId: "default-us-equities",
    presets: [
      { presetId: "default-us-equities", name: "Default US equities", isDefault: true, isBuiltIn: true,
        current: version(2, 8), history: [version(2, 8), version(1, 5)] },
      { presetId: "high-friction", name: "High friction", isDefault: false, isBuiltIn: false,
        current: version(1, 25), history: [version(1, 25)] }
    ]
  };
}

const accountA = "10000000-0000-0000-0000-000000000001";
const accountB = "20000000-0000-0000-0000-000000000002";
const validation = { isValid: true, summary: "Valid", messages: [] };

function design(): StrategyBuilderDocument {
  return {
    documentId: "saved-equity-design", name: "Equity filter", description: "Retained draft",
    version: "1", revision: "revision-1", dirty: false, datasetReference: "daily-bars",
    universe: ["TESTX"], createdAt: "2024-01-01T00:00:00Z", updatedAt: "2024-01-01T00:00:00Z",
    metadata: { original: "retained evidence metadata" },
    cells: [
      { cellId: "price-filter", label: "Filter", kind: "visual", purpose: "filter", source: "PRICE > 100", fieldRefs: ["PRICE"] },
      { cellId: "fixed-shares", label: "Buy", kind: "trade", purpose: "trade", source: "Buy", fieldRefs: [], parameters: { sizingValue: "10" } }
    ],
    transitions: []
  };
}

function outcome(runId = "retained-run"): StrategyDesignRunBacktestResponse {
  return {
    success: true, runId, strategyId: "saved-equity-design", strategyName: "Equity filter",
    validation, compiled: { source: "", datasetFingerprint: "snapshot-1", fieldRefs: [], disabledFieldRefs: [] },
    trace: [], previewRows: [], metrics: { "Net P&L": "19" }, runtimeError: null,
    promotionCandidatePath: null, reviewPacketPath: null, strategyVersionSha256: "strategy-version",
    dataSnapshotSha256: "retained-data-snapshot", dataProvenanceToken: "simulated"
  };
}

function deferred<T>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((yes, no) => { resolve = yes; reject = no; });
  return { promise, resolve, reject };
}

function mount(document = design(), account = accountA) {
  const applyDocument = vi.fn();
  const hook = renderHook(({ selectedDocument, selectedAccount }) => useHostedDesigner(selectedDocument, applyDocument, selectedAccount), {
    initialProps: { selectedDocument: document, selectedAccount: account }
  });
  act(() => {
    hook.result.current.setFrom("2024-01-02");
    hook.result.current.setTo("2024-01-05");
    hook.result.current.setCriteria("Retain the result");
    hook.result.current.setVaultReference("evidence://evidence-vault/ev-0123456789abcdef01234567");
  });
  expect(hook.result.current.blocker).toBeNull();
  return { ...hook, applyDocument };
}

beforeEach(() => {
  vi.resetAllMocks();
  vi.mocked(getStrategyDesignerDrafts).mockResolvedValue([]);
  vi.mocked(getStrategyDesignerTemplates).mockResolvedValue([]);
  vi.mocked(listEvidenceVaultDocuments).mockResolvedValue([]);
  vi.mocked(getCostAndFillPresetCatalog).mockResolvedValue(presetCatalog());
});

describe("useHostedDesigner cost and fill preset", () => {
  it("leaves the preset to the host default unless the operator picks one", async () => {
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(outcome());
    const hook = mount();
    await waitFor(() => expect(hook.result.current.costPresets?.presets).toHaveLength(2));

    await act(async () => { hook.result.current.runBacktest(); });

    expect(runStrategyDesignerBacktest).toHaveBeenLastCalledWith(expect.objectContaining({ costPresetId: null }));
  });

  it("sends the chosen preset with the run", async () => {
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(outcome());
    const hook = mount();
    act(() => { hook.result.current.setCostPresetId("high-friction"); });

    await act(async () => { hook.result.current.runBacktest(); });

    expect(runStrategyDesignerBacktest).toHaveBeenLastCalledWith(expect.objectContaining({ costPresetId: "high-friction" }));
  });

  it("withholds earlier proof once the operator picks a different preset", async () => {
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(outcome());
    const hook = mount();
    await act(async () => { hook.result.current.runBacktest(); });
    expect(hook.result.current.run).not.toBeNull();

    act(() => { hook.result.current.setCostPresetId("high-friction"); });

    expect(hook.result.current.run).toBeNull();
  });

  it("names the host default preset and version in the picker", () => {
    expect(designerHostDefaultPresetLabel(presetCatalog())).toBe("Host default: Default US equities (version 2)");
    expect(designerHostDefaultPresetLabel(null)).toBe("Host default preset");
  });
});

describe("useHostedDesigner submitted proof scope", () => {
  it("keeps the outcome unchanged and does not turn the selected account into retained ownership", async () => {
    const retained = outcome();
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(retained);
    const hook = mount();
    await act(async () => { hook.result.current.runBacktest(); });
    expect(hook.result.current.run).toBe(retained);
    expect(hook.result.current.run).not.toHaveProperty("fundAccountId");
    expect(runStrategyDesignerBacktest).toHaveBeenCalledWith(expect.objectContaining({
      fundAccountId: accountA, from: "2024-01-02", to: "2024-01-05",
      document: expect.objectContaining({ documentId: "saved-equity-design", revision: "revision-1" })
    }));
  });

  it("withholds completed proof and its status on A → B → A without replacing the draft", async () => {
    const document = design();
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(outcome());
    const hook = mount(document);
    await act(async () => { hook.result.current.runBacktest(); });
    expect(hook.result.current.message).toBe("Backtest completed and retained.");
    hook.rerender({ selectedDocument: document, selectedAccount: accountB });
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.message).toBe("");
    expect(hook.result.current.error).toBe("");
    hook.rerender({ selectedDocument: document, selectedAccount: accountA });
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.message).toBe("");
    expect(hook.applyDocument).not.toHaveBeenCalled();
  });

  it.each(["success", "error"] as const)("discards late A %s and explicitly waits before allowing B to run", async (settlement) => {
    const pendingA = deferred<StrategyDesignRunBacktestResponse>();
    const pendingB = deferred<StrategyDesignRunBacktestResponse>();
    vi.mocked(runStrategyDesignerBacktest).mockReturnValueOnce(pendingA.promise).mockReturnValueOnce(pendingB.promise);
    const document = design();
    const hook = mount(document);
    act(() => hook.result.current.runBacktest());
    hook.rerender({ selectedDocument: document, selectedAccount: accountB });
    expect(hook.result.current.busy).toBe("running");
    expect(hook.result.current.blocker).toContain("previous scope is still running");
    act(() => hook.result.current.runBacktest());
    expect(runStrategyDesignerBacktest).toHaveBeenCalledTimes(1);
    await act(async () => {
      if (settlement === "success") pendingA.resolve(outcome("run-A"));
      else pendingA.reject(new Error("Account A failed"));
    });
    expect(hook.result.current.busy).toBeNull();
    expect(hook.result.current.blocker).toBeNull();
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.message).toBe("");
    expect(hook.result.current.error).toBe("");
    act(() => hook.result.current.runBacktest());
    expect(hook.result.current.busy).toBe("running");
    expect(runStrategyDesignerBacktest).toHaveBeenLastCalledWith(expect.objectContaining({ fundAccountId: accountB }));
    const retainedB = outcome("run-B");
    await act(async () => pendingB.resolve(retainedB));
    expect(hook.result.current.run).toBe(retainedB);
    expect(hook.result.current.busy).toBeNull();
  });

  it("rejects a late A result after A → B → A even though the request fields match again", async () => {
    const pending = deferred<StrategyDesignRunBacktestResponse>();
    vi.mocked(runStrategyDesignerBacktest).mockReturnValue(pending.promise);
    const document = design();
    const hook = mount(document);
    act(() => hook.result.current.runBacktest());
    hook.rerender({ selectedDocument: document, selectedAccount: accountB });
    hook.rerender({ selectedDocument: document, selectedAccount: accountA });
    await act(async () => pending.resolve(outcome()));
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.message).toBe("");
    expect(hook.result.current.error).toBe("");
  });

  it("binds the complete serialized graph and keeps the submitted request independent of later mutation", async () => {
    const pending = deferred<StrategyDesignRunBacktestResponse>();
    vi.mocked(runStrategyDesignerBacktest).mockReturnValue(pending.promise);
    const document = design();
    const hook = mount(document);
    act(() => hook.result.current.runBacktest());
    const sent = vi.mocked(runStrategyDesignerBacktest).mock.calls[0][0];
    document.cells[0].source = "PRICE > 999";
    document.metadata = { original: "changed without a revision or dirty flag" };
    hook.rerender({ selectedDocument: document, selectedAccount: accountA });
    expect(sent.document.cells[0].source).toBe("PRICE > 100");
    expect(sent.document.metadata).toEqual({ original: "retained evidence metadata" });
    await act(async () => pending.resolve(outcome()));
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.message).toBe("");
    expect(hook.applyDocument).not.toHaveBeenCalled();
  });

  it("keeps consecutive dirty graph edits intact and does not revive proof when the saved graph returns", async () => {
    const pending = deferred<StrategyDesignRunBacktestResponse>();
    vi.mocked(runStrategyDesignerBacktest).mockReturnValue(pending.promise);
    const saved = design();
    const hook = mount(saved);
    act(() => hook.result.current.runBacktest());
    const firstEdit = { ...saved, dirty: true, cells: saved.cells.map(cell => ({ ...cell, source: "First unsaved edit" })) };
    const secondEdit = { ...firstEdit, cells: firstEdit.cells.map(cell => ({ ...cell, source: "Second unsaved edit" })) };
    hook.rerender({ selectedDocument: firstEdit, selectedAccount: accountA });
    hook.rerender({ selectedDocument: secondEdit, selectedAccount: accountA });
    expect(hook.result.current.priceFilter?.source).toBe("Second unsaved edit");
    act(() => hook.result.current.runBacktest());
    expect(runStrategyDesignerBacktest).toHaveBeenCalledTimes(1);
    hook.rerender({ selectedDocument: saved, selectedAccount: accountA });
    await act(async () => pending.resolve(outcome()));
    expect(hook.result.current.run).toBeNull();
    expect(hook.applyDocument).not.toHaveBeenCalled();
  });

  it.each(["revision", "document", "date", "evidence"] as const)("invalidates an earlier result when its %s input changes", async (field) => {
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(outcome());
    const document = design();
    const hook = mount(document);
    await act(async () => { hook.result.current.runBacktest(); });
    if (field === "revision") hook.rerender({ selectedDocument: { ...document, revision: "revision-2" }, selectedAccount: accountA });
    if (field === "document") hook.rerender({ selectedDocument: { ...document, documentId: "other-design" }, selectedAccount: accountA });
    if (field === "date") act(() => hook.result.current.setTo("2024-02-01"));
    if (field === "evidence") act(() => hook.result.current.setVaultReference("evidence://evidence-vault/ev-fedcba9876543210fedcba98"));
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.message).toBe("");
    expect(hook.applyDocument).not.toHaveBeenCalled();
  });

  it("rejects a stale submit handler after the selected account changes", () => {
    const document = design();
    const hook = mount(document);
    const submitA = hook.result.current.runBacktest;
    hook.rerender({ selectedDocument: document, selectedAccount: accountB });
    act(() => submitA());
    expect(runStrategyDesignerBacktest).not.toHaveBeenCalled();
    expect(hook.result.current.busy).toBeNull();
  });

  it("rejects a response for another design instead of retaining its metrics", async () => {
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue({ ...outcome(), strategyId: "foreign-design" });
    const hook = mount();
    await act(async () => { hook.result.current.runBacktest(); });
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.error).toContain("did not match the submitted design or account scope");
  });

  it.each([accountB, "not-an-account", "", 17])("rejects an explicit invalid or mismatched account claim: %s", async (claim) => {
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(Object.assign(outcome(), { fundAccountId: claim }));
    const hook = mount();
    await act(async () => { hook.result.current.runBacktest(); });
    expect(hook.result.current.run).toBeNull();
    expect(hook.result.current.error).toContain("did not match the submitted design or account scope");
  });

  it.each([accountA, null])("preserves a compatible explicit account claim unchanged: %s", async (claim) => {
    const retained = Object.assign(outcome(), { fundAccountId: claim });
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(retained);
    const hook = mount();
    await act(async () => { hook.result.current.runBacktest(); });
    expect(hook.result.current.run).toBe(retained);
    expect(hook.result.current.run).toHaveProperty("fundAccountId", claim);
  });

  it("does not discard generic save and open results when their own revision or account context changes", async () => {
    const initial = design();
    const saved = { ...toStrategyDesignDocument(initial), revision: "revision-2" };
    const opened = { ...saved, documentId: "another-saved-design", revision: "revision-3" };
    vi.mocked(saveStrategyDesignerDraft).mockResolvedValue({
      document: saved,
      summary: { ...saved, cellCount: saved.cells.length, transitionCount: 0, validationSummary: "Valid" },
      validation, trace: []
    });
    const openReply = deferred<typeof opened>();
    vi.mocked(getStrategyDesignerDraft).mockReturnValue(openReply.promise);
    const hook = renderHook(({ account }) => {
      const [document, setDocument] = useState(initial);
      return { document, hosted: useHostedDesigner(document, setDocument, account) };
    }, { initialProps: { account: accountA } });
    await act(async () => hook.result.current.hosted.save());
    await waitFor(() => expect(hook.result.current.document.revision).toBe("revision-2"));
    expect(hook.result.current.hosted.message).toBe("Draft saved.");
    act(() => hook.result.current.hosted.openDraft(opened.documentId));
    hook.rerender({ account: accountB });
    await act(async () => openReply.resolve(opened));
    expect(hook.result.current.document.documentId).toBe(opened.documentId);
    expect(hook.result.current.document.metadata).toEqual(initial.metadata);
    expect(hook.result.current.hosted.message).toBe("Saved draft opened.");
    expect(hook.result.current.hosted.run).toBeNull();
  });
});

describe("useHostedDesigner authored cost assumptions and risk limits", () => {
  function mountStateful(initial = design()) {
    const hook = renderHook(() => {
      const [document, setDocument] = useState(initial);
      return { document, hosted: useHostedDesigner(document, setDocument, accountA) };
    });
    act(() => {
      hook.result.current.hosted.setFrom("2024-01-02");
      hook.result.current.hosted.setTo("2024-01-05");
      hook.result.current.hosted.setCriteria("Retain the result");
      hook.result.current.hosted.setVaultReference("evidence://evidence-vault/ev-0123456789abcdef01234567");
    });
    return hook;
  }

  it("shows the chosen preset as the default and authors nothing until asked", async () => {
    const hook = mountStateful();
    await waitFor(() => expect(hook.result.current.hosted.costPresets).not.toBeNull());
    act(() => hook.result.current.hosted.setCostPresetId("high-friction"));

    expect(hook.result.current.hosted.authoredCostForm).toBeNull();
    expect(hook.result.current.hosted.defaultCosts.slippageBasisPoints).toBe(25);
    expect(hook.result.current.document.costAssumptions).toBeUndefined();
    expect(hook.result.current.hosted.authoredRiskForm).toEqual({ maxPositionNotional: "", maxGrossExposure: "", maxDailyLoss: "" });
  });

  it("seeds authored costs from the preset, edits them, and runs without a preset", async () => {
    vi.mocked(saveStrategyDesignerDraft).mockImplementation(async ({ document }) => ({
      document: { ...document, revision: "revision-2" },
      summary: { ...document, cellCount: 2, transitionCount: 0, validationSummary: "Valid" },
      validation, trace: []
    }));
    vi.mocked(runStrategyDesignerBacktest).mockResolvedValue(outcome());
    const hook = mountStateful();
    await waitFor(() => expect(hook.result.current.hosted.costPresets).not.toBeNull());
    act(() => hook.result.current.hosted.setCostPresetId("high-friction"));

    act(() => hook.result.current.hosted.setAuthoredCosts(true));
    expect(hook.result.current.document.costAssumptions?.slippageBasisPoints).toBe(25);
    expect(hook.result.current.hosted.costPresetId).toBe("");
    act(() => hook.result.current.hosted.editCost("slippageBasisPoints", "40"));
    act(() => hook.result.current.hosted.editRiskLimit("maxDailyLoss", "500"));
    expect(hook.result.current.document.dirty).toBe(true);
    expect(hook.result.current.hosted.blocker).toBe("Save the current design before running.");

    await act(async () => hook.result.current.hosted.save());
    await waitFor(() => expect(hook.result.current.document.revision).toBe("revision-2"));
    expect(saveStrategyDesignerDraft).toHaveBeenCalledWith(expect.objectContaining({
      document: expect.objectContaining({
        costAssumptions: expect.objectContaining({ slippageBasisPoints: 40, commissionKind: "PerShare" }),
        riskLimits: { maxDailyLoss: 500 }
      })
    }));
    await act(async () => { hook.result.current.hosted.runBacktest(); });

    expect(runStrategyDesignerBacktest).toHaveBeenLastCalledWith(expect.objectContaining({
      costPresetId: null,
      document: expect.objectContaining({ costAssumptions: expect.objectContaining({ slippageBasisPoints: 40 }) })
    }));
  });

  it("keeps half-typed decimals and refuses to save or run invalid values", async () => {
    const hook = mountStateful();
    act(() => hook.result.current.hosted.setAuthoredCosts(true));

    act(() => hook.result.current.hosted.editCost("commissionRate", "0."));
    expect(hook.result.current.hosted.authoredCostForm?.commissionRate).toBe("0.");
    act(() => hook.result.current.hosted.editCost("commissionRate", "0.01"));
    expect(hook.result.current.document.costAssumptions?.commissionRate).toBe(0.01);

    act(() => hook.result.current.hosted.editCost("slippageBasisPoints", "-1"));
    act(() => hook.result.current.hosted.editRiskLimit("maxPositionNotional", "0"));
    expect(hook.result.current.hosted.authoredProblems).toEqual([
      "Slippage cannot be negative.",
      "Max position notional must be greater than zero. Leave it blank for no limit."
    ]);
    expect(hook.result.current.document.costAssumptions?.slippageBasisPoints).toBe(5);
    expect(hook.result.current.document.riskLimits ?? null).toBeNull();
    expect(hook.result.current.hosted.blocker).toBe("Fix the authored cost and risk limit fields.");

    act(() => hook.result.current.hosted.save());
    expect(saveStrategyDesignerDraft).not.toHaveBeenCalled();
    expect(hook.result.current.hosted.error).toContain("Slippage cannot be negative.");
  });

  it("drops authored costs and limits back to the defaults", () => {
    const hook = mountStateful({
      ...design(),
      costAssumptions: { ...presetSettings, slippageBasisPoints: 40 },
      riskLimits: { maxGrossExposure: 10_000 }
    });
    expect(hook.result.current.hosted.authoredCostForm?.slippageBasisPoints).toBe("40");
    expect(hook.result.current.hosted.authoredRiskForm.maxGrossExposure).toBe("10000");

    act(() => hook.result.current.hosted.setAuthoredCosts(false));
    act(() => hook.result.current.hosted.editRiskLimit("maxGrossExposure", ""));

    expect(hook.result.current.document.costAssumptions).toBeNull();
    expect(hook.result.current.document.riskLimits).toBeNull();
    expect(hook.result.current.hosted.authoredProblems).toEqual([]);
  });
});
