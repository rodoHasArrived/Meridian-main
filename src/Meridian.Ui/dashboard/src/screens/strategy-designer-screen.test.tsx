import { formatTimestamp } from "@/lib/format";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { Link, MemoryRouter, useLocation } from "react-router-dom";
import {
  getStrategyDesignerDraft,
  getStrategyDesignerDrafts,
  getStrategyDesignerTemplates,
  getStrategyRuns,
  listEvidenceVaultDocuments,
  validateStrategyDesignerDocument,
  runStrategyDesignerBacktest,
  saveStrategyDesignerDraft
} from "@/lib/api";
import { ConfirmationHost } from "@/components/meridian/confirmation-host";
import { ApiError } from "@/lib/api-errors";
import type { StrategyDesignDocument, StrategyDesignRunBacktestResponse, StrategyRunSummaryApiRecord } from "@/types";

vi.mock("@/lib/api", () => ({
  getStrategyDesignerDraft: vi.fn(),
  getStrategyDesignerDrafts: vi.fn(),
  getStrategyDesignerTemplates: vi.fn(),
  getStrategyRuns: vi.fn(),
  listEvidenceVaultDocuments: vi.fn(),
  validateStrategyDesignerDocument: vi.fn(),
  runStrategyDesignerBacktest: vi.fn(),
  saveStrategyDesignerDraft: vi.fn()
}));

const template: StrategyDesignDocument = {
  documentId: "price-template",
  name: "Equity price filter",
  description: "Daily price filter",
  version: "1",
  datasetReference: "provider-bars/equities/daily",
  universe: ["TESTX"],
  cells: [
    { cellId: "price-filter", label: "Filter", kind: "visual", purpose: "filter", source: "PRICE > 100",
      fieldRefs: ["PRICE"] },
    { cellId: "fixed-shares", label: "Buy", kind: "trade", purpose: "trade", source: "Buy",
      fieldRefs: [], parameters: { instrument: "Equity", direction: "Buy", sizingMethod: "FixedShares", sizingValue: "10" } }
  ],
  transitions: [],
  metadata: { proof: "retain this" },
  createdAt: "2024-01-02T00:00:00Z",
  updatedAt: "2024-01-02T00:00:00Z"
};
const validation = { isValid: true, summary: "Valid", messages: [] };

function retainedRun(document: StrategyDesignDocument, runId: string): StrategyDesignRunBacktestResponse {
  return { success: true, runId, strategyId: document.documentId, strategyName: document.name,
    validation, compiled: { source: "", datasetFingerprint: "", fieldRefs: [], disabledFieldRefs: [] },
    trace: [], previewRows: [], metrics: { "Net P&L": "19" }, runtimeError: null,
    promotionCandidatePath: null, reviewPacketPath: null };
}

async function prepareScopedProof(account: string) {
  const user = userEvent.setup();
  vi.mocked(getStrategyDesignerTemplates).mockResolvedValue([{
    templateId: "equity-price-filter", name: template.name, description: template.description,
    category: "Equity", sourcePrototype: "Designer", tags: [], document: template
  }]);
  vi.mocked(saveStrategyDesignerDraft).mockImplementation(async ({ document }) => {
    const saved = { ...document, revision: "revision-1" };
    return { document: saved, summary: { ...saved, retainedStrategyId: "scoped-" + saved.documentId, cellCount: 2, transitionCount: 0, validationSummary: "Valid" }, validation, trace: [] };
  });
  const view = render(<MemoryRouter><StrategyDesignerScreen fundAccountId={account} /></MemoryRouter>);
  await user.click(screen.getByText("Templates and backtest proof"));
  await user.click(await screen.findByRole("button", { name: "New equity price filter draft" }));
  await user.click(screen.getByRole("button", { name: "Save strategy design draft" }));
  await screen.findByText("Draft saved.");
  fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-02" } });
  fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-01-05" } });
  fireEvent.change(screen.getByLabelText("Acceptance criterion"), { target: { value: "Retain account-scoped evidence." } });
  fireEvent.change(screen.getByLabelText("Evidence Vault reference"), { target: { value: "evidence://evidence-vault/ev-0123456789abcdef01234567" } });
  return { ...view, user };
}

beforeEach(() => {
  vi.clearAllMocks();
  vi.mocked(getStrategyDesignerDrafts).mockResolvedValue([]);
  vi.mocked(getStrategyDesignerTemplates).mockResolvedValue([]);
  vi.mocked(listEvidenceVaultDocuments).mockResolvedValue([]);
  vi.mocked(getStrategyRuns).mockResolvedValue([]);
});

function retainedSummary(strategyId: string, runId: string, overrides: Partial<StrategyRunSummaryApiRecord> = {}): StrategyRunSummaryApiRecord {
  return {
    parameters: { designerDocumentId: strategyId.replace(/^scoped-/, ""), workstationTenantId: "tenant", workstationCompanyId: "company" },
    runId, strategyId, strategyName: "Equity price filter", mode: "Backtest", engine: "MeridianNative",
    status: "Completed", startedAt: "2024-02-01T14:00:00Z", completedAt: "2024-02-01T14:01:00Z",
    datasetReference: "provider-bars/equities/daily", feedReference: "strategy-designer:v1", portfolioId: null,
    ledgerReference: null, netPnl: 19, totalReturn: 0.0125, finalEquity: 100019, fillCount: 1,
    lastUpdatedAt: "2024-02-01T14:01:00Z", strategyVersionSha256: "abcdef0123456789abcdef", dataProvenanceToken: null,
    fundAccountId: null, ...overrides
  };
}
import { StrategyDesignerScreen } from "@/screens/strategy-designer-screen";

describe("StrategyDesignerScreen", () => {
  it("reserves the primary desktop width for the cell authoring canvas", () => {
    render(<MemoryRouter><StrategyDesignerScreen /></MemoryRouter>);

    expect(screen.getByTestId("strategy-designer-primary-workbench"))
      .toHaveClass("xl:grid-cols-[280px_minmax(0,1fr)]");
  });

  it("keeps proof and analysis secondary until requested", async () => {
    const user = userEvent.setup();
    render(<MemoryRouter><StrategyDesignerScreen /></MemoryRouter>);

    const proofDisclosure = screen.getByText("Templates and backtest proof").closest("details");
    const analysisDisclosure = screen.getByText("Transition and payoff analysis").closest("details");
    expect(proofDisclosure).not.toHaveAttribute("open");
    expect(analysisDisclosure).not.toHaveAttribute("open");

    await user.click(screen.getByText("Templates and backtest proof"));
    expect(proofDisclosure).toHaveAttribute("open");

    const panel = screen.getByTestId("strategy-builder-backtest-proof");

    expect(
      within(panel).getByRole("link", {
        name: "GET /api/workstation/strategy/designer/templates for Templates"
      })
    ).toHaveAttribute("href", "/api/workstation/strategy/designer/templates");

    expect(
      within(panel).getByRole("link", {
        name: "GET /api/workstation/strategy/designer/field-catalog for Field catalog"
      })
    ).toHaveAttribute("href", "/api/workstation/strategy/designer/field-catalog");

    expect(
      within(panel).queryByRole("link", {
        name: "POST /api/workstation/strategy/designer/run-backtest for Run backtest"
      })
    ).toBeNull();

    expect(
      within(panel).getByRole("group", {
        name: "Reference-only POST /api/workstation/strategy/designer/run-backtest for Run backtest"
      })
    ).toHaveTextContent("Reference");
  });

  it("makes draft saving available and explains the backtest prerequisite", () => {
    render(<MemoryRouter><StrategyDesignerScreen /></MemoryRouter>);

    expect(screen.getByRole("button", { name: "Save strategy design draft" })).toBeEnabled();
    const run = screen.getByRole("button", { name: "Run backtest proof" });
    expect(run).toBeDisabled();
    expect(run).toHaveAccessibleDescription("Load the equity price filter template for this backtest.");
    expect(within(screen.getByTestId("strategy-builder-backtest-proof")).getByText(/Promotion refuses simulated results/)).toBeInTheDocument();
  });

  it("saves and reopens the exact revision, blocks stale saves, and opens evidence from a retained run", async () => {
    const user = userEvent.setup();
    const account = "da6b82e6-2dd9-4733-8e77-a079e25be637";
    const evidence = "evidence://evidence-vault/ev-0123456789abcdef01234567";
    vi.mocked(getStrategyDesignerTemplates).mockResolvedValue([{
      templateId: "equity-price-filter", name: template.name, description: template.description,
      category: "Equity", sourcePrototype: "Designer", tags: [], document: template
    }]);
    vi.mocked(saveStrategyDesignerDraft).mockImplementationOnce(async ({ document }) => {
      const saved = { ...document, revision: "revision-1" };
      vi.mocked(getStrategyDesignerDraft).mockResolvedValue(saved);
      return {
        document: saved,
        summary: { ...saved, retainedStrategyId: "scoped-" + saved.documentId, cellCount: 2, transitionCount: 0, validationSummary: "Valid" },
        validation, trace: []
      };
    }).mockRejectedValueOnce(new ApiError({
      path: "/api/workstation/strategy/designer/drafts", status: 409,
      detail: "The saved draft changed. Reopen the latest revision before saving."
    }));
    vi.mocked(runStrategyDesignerBacktest).mockImplementation(async ({ document }) => ({
      success: true, runId: "retained-designer-run", strategyId: document.documentId, strategyName: document.name,
      validation, compiled: { source: "", datasetFingerprint: "", fieldRefs: [], disabledFieldRefs: [] },
      trace: [], previewRows: [], metrics: { "Net P&L": "19" }, runtimeError: null,
      promotionCandidatePath: null, reviewPacketPath: null, dataProvenanceToken: "simulated",
      strategyVersionSha256: "version-1", dataSnapshotSha256: "dataset-1"
    }));

    render(<MemoryRouter><StrategyDesignerScreen fundAccountId={account} /></MemoryRouter>);
    await user.click(screen.getByText("Templates and backtest proof"));
    await user.click(await screen.findByRole("button", { name: "New equity price filter draft" }));
    await user.click(screen.getByRole("button", { name: "Save strategy design draft" }));
    expect(await screen.findByText("Draft saved.")).toBeInTheDocument();
    const savedId = vi.mocked(saveStrategyDesignerDraft).mock.calls[0][0].document.documentId;

    await user.click(screen.getByRole("button", { name: "New equity price filter draft" }));
    await user.selectOptions(screen.getByLabelText("Open saved draft"), savedId);
    expect(await screen.findByText("Saved draft opened.")).toBeInTheDocument();
    const run = screen.getByRole("button", { name: "Run backtest proof" });
    expect(run).toBeDisabled();

    await user.type(screen.getByLabelText("From date"), "2024-01-02");
    await user.type(screen.getByLabelText("To date"), "2024-01-05");
    await user.type(screen.getByLabelText("Acceptance criterion"), "One fill with an independently verified cost.");
    await user.type(screen.getByLabelText("Evidence Vault reference"), evidence);
    await user.click(run);
    const link = await screen.findByRole("link", { name: "Open run evidence" });
    expect(link).toHaveAttribute("href", expect.stringContaining("subjectId=retained-designer-run"));
    expect(screen.getByText("Simulated")).toBeInTheDocument();
    expect(runStrategyDesignerBacktest).toHaveBeenCalledWith(expect.objectContaining({
      document: expect.objectContaining({ revision: "revision-1", metadata: { proof: "retain this" } }),
      fundAccountId: account, retainedEvidenceReferences: [evidence]
    }));

    await user.click(screen.getByRole("button", { name: "Save strategy design draft" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Reopen the latest revision");
    expect(saveStrategyDesignerDraft).toHaveBeenLastCalledWith(expect.objectContaining({ expectedRevision: "revision-1" }));
  });

  it("removes the prior account's proof on a scope change without discarding an unsaved draft", async () => {
    const accountA = "da6b82e6-2dd9-4733-8e77-a079e25be637";
    const accountB = "8b5a0f81-ce89-46fa-b67d-33a50f7a6e92";
    vi.mocked(runStrategyDesignerBacktest).mockImplementation(async ({ document }) => retainedRun(document, "account-a-run"));
    const view = await prepareScopedProof(accountA);
    await view.user.click(screen.getByRole("button", { name: "Run backtest proof" }));
    expect(await screen.findByRole("link", { name: "Open run evidence" })).toHaveAttribute("href", expect.stringContaining("subjectId=account-a-run"));

    view.rerender(<MemoryRouter><StrategyDesignerScreen fundAccountId={accountB} /></MemoryRouter>);
    expect(screen.getByText(accountB)).toBeInTheDocument();
    expect(screen.queryByRole("region", { name: "Retained Designer run" })).not.toBeInTheDocument();
    expect(screen.queryByText("Backtest completed and retained.")).not.toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Equity ticker"), { target: { value: "UNSAVED-B" } });
    view.rerender(<MemoryRouter><StrategyDesignerScreen fundAccountId={accountA} /></MemoryRouter>);
    expect(screen.getByLabelText("Equity ticker")).toHaveValue("UNSAVED-B");
    expect(screen.queryByRole("region", { name: "Retained Designer run" })).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Run backtest proof" })).toBeDisabled();
    expect(saveStrategyDesignerDraft).toHaveBeenCalledTimes(1);
  });

  it("ignores a late account-A response after the same saved design moves to account B", async () => {
    const accountA = "da6b82e6-2dd9-4733-8e77-a079e25be637";
    const accountB = "8b5a0f81-ce89-46fa-b67d-33a50f7a6e92";
    let resolveA!: (value: StrategyDesignRunBacktestResponse) => void;
    const delayedA = new Promise<StrategyDesignRunBacktestResponse>((resolve) => { resolveA = resolve; });
    vi.mocked(runStrategyDesignerBacktest).mockImplementationOnce(() => delayedA);
    const view = await prepareScopedProof(accountA);
    await view.user.click(screen.getByRole("button", { name: "Run backtest proof" }));
    const submitted = vi.mocked(runStrategyDesignerBacktest).mock.calls[0][0];
    expect(submitted.fundAccountId).toBe(accountA);
    view.rerender(<MemoryRouter><StrategyDesignerScreen fundAccountId={accountB} /></MemoryRouter>);
    expect(screen.getByText(accountB)).toBeInTheDocument();
    await act(async () => { resolveA(retainedRun(submitted.document, "late-account-a-run")); await delayedA; });
    expect(screen.queryByRole("region", { name: "Retained Designer run" })).not.toBeInTheDocument();
    expect(screen.queryByText("Backtest completed and retained.")).not.toBeInTheDocument();
    expect(screen.getByLabelText("Equity ticker")).toHaveValue("TESTX");
    expect(saveStrategyDesignerDraft).toHaveBeenCalledTimes(1);

    vi.mocked(runStrategyDesignerBacktest).mockImplementationOnce(async ({ document }) => retainedRun(document, "account-b-run"));
    await view.user.click(screen.getByRole("button", { name: "Run backtest proof" }));
    expect(await screen.findByRole("link", { name: "Open run evidence" })).toHaveAttribute("href", expect.stringContaining("subjectId=account-b-run"));
    expect(runStrategyDesignerBacktest).toHaveBeenLastCalledWith(expect.objectContaining({
      fundAccountId: accountB, document: expect.objectContaining({ documentId: submitted.document.documentId, revision: submitted.document.revision })
    }));
  });

  it("states what a valid design still needs instead of claiming backtests are unavailable", () => {
    render(<MemoryRouter><StrategyDesignerScreen /></MemoryRouter>);

    expect(screen.queryByText(/backtest execution not yet available/i)).not.toBeInTheDocument();
    const retained = screen.getByTestId("strategy-designer-retained-runs");
    expect(retained).toHaveTextContent("Save or open a draft to list the backtests retained for it.");
    expect(getStrategyRuns).not.toHaveBeenCalled();
  });

  it("lists the backtests retained for an opened draft and refreshes after a new run", async () => {
    const account = "da6b82e6-2dd9-4733-8e77-a079e25be637";
    const otherAccount = "8b5a0f81-ce89-46fa-b67d-33a50f7a6e92";
    vi.mocked(getStrategyRuns).mockImplementation(async (strategyId) => [
      retainedSummary(strategyId, "older-run", { startedAt: "2024-01-15T14:00:00Z", fundAccountId: otherAccount }),
      retainedSummary(strategyId, "newer-run", { dataProvenanceToken: "simulated", fundAccountId: account }),
      retainedSummary("another-design", "foreign-run")
    ]);
    vi.mocked(runStrategyDesignerBacktest).mockImplementation(async ({ document }) => retainedRun(document, "session-run"));
    const view = await prepareScopedProof(account);
    const savedId = vi.mocked(saveStrategyDesignerDraft).mock.calls[0][0].document.documentId;

    const panel = screen.getByTestId("strategy-designer-retained-runs");
    const list = await within(panel).findByRole("list", { name: "Retained runs for this design" });
    expect(getStrategyRuns).toHaveBeenLastCalledWith("scoped-" + savedId, "backtest", expect.objectContaining({ signal: expect.any(AbortSignal) }));
    const rows = within(list).getAllByRole("listitem");
    expect(rows).toHaveLength(2);
    expect(rows[0]).toHaveTextContent("Simulated");
    expect(rows[0]).toHaveTextContent("+1.25%");
    expect(rows[0]).toHaveTextContent("abcdef012345");
    expect(rows[0]).not.toHaveTextContent("Other execution account");
    expect(rows[1]).toHaveTextContent("Other execution account");
    expect(within(rows[0]).getByRole("link", { name: /Open run evidence for the run started/ }))
      .toHaveAttribute("href", expect.stringContaining("subjectId=newer-run"));
    expect(panel).not.toHaveTextContent("foreign-run");

    const callsBeforeRun = vi.mocked(getStrategyRuns).mock.calls.length;
    await view.user.click(screen.getByRole("button", { name: "Run backtest proof" }));
    await screen.findByText("Backtest completed and retained.");
    expect(vi.mocked(getStrategyRuns).mock.calls.length).toBeGreaterThan(callsBeforeRun);
  });

  it("explains a refused run-history read without hiding the design", async () => {
    vi.mocked(getStrategyRuns).mockRejectedValue(new ApiError({ path: "/api/strategies/x/runs", status: 403 }));
    await prepareScopedProof("da6b82e6-2dd9-4733-8e77-a079e25be637");

    const panel = screen.getByTestId("strategy-designer-retained-runs");
    expect(await within(panel).findByRole("alert")).toHaveTextContent("You do not have permission to read retained strategy runs.");
    expect(screen.getByLabelText("Equity ticker")).toHaveValue("TESTX");
  });

  it("reopens a saved draft from the URL without running a backtest", async () => {
    const saved = { ...template, documentId: "linked-design", revision: "revision-3" };
    vi.mocked(getStrategyDesignerDraft).mockResolvedValue(saved);
    vi.mocked(getStrategyDesignerDrafts).mockResolvedValue([{ ...saved, retainedStrategyId: "scoped-linked-design", cellCount: 2, transitionCount: 0, validationSummary: "Valid" }]);
    vi.mocked(getStrategyRuns).mockResolvedValue([retainedSummary("scoped-linked-design", "linked-run")]);

    render(
      <MemoryRouter initialEntries={["/strategy/designer?draft=linked-design"]}>
        <StrategyDesignerScreen fundAccountId="da6b82e6-2dd9-4733-8e77-a079e25be637" />
      </MemoryRouter>
    );

    expect(await screen.findByText("Saved draft opened.")).toBeInTheDocument();
    expect(getStrategyDesignerDraft).toHaveBeenCalledWith("linked-design");
    const panel = screen.getByTestId("strategy-designer-retained-runs");
    expect(await within(panel).findByRole("link", { name: /Open run evidence for the run started/ }))
      .toHaveAttribute("href", expect.stringContaining("subjectId=linked-run"));
    expect(runStrategyDesignerBacktest).not.toHaveBeenCalled();
  });

  it("responds to another draft link while the same Designer stays mounted", async () => {
    vi.mocked(getStrategyDesignerDraft).mockImplementation(async (documentId) => ({ ...template, documentId, revision: "saved" }));
    render(
      <MemoryRouter initialEntries={["/strategy/designer?draft=first"]}>
        <Link to="/strategy/designer?draft=second">Open another design</Link>
        <StrategyDesignerScreen />
      </MemoryRouter>
    );
    await screen.findByText("Saved draft opened.");
    await userEvent.click(screen.getByRole("link", { name: "Open another design" }));
    await screen.findByText("Saved draft opened.");
    expect(getStrategyDesignerDraft).toHaveBeenLastCalledWith("second");
    expect(runStrategyDesignerBacktest).not.toHaveBeenCalled();
  });

  it("keeps edits when a replacement equity draft is cancelled", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyDesignerTemplates).mockResolvedValue([{
      templateId: "equity-price-filter", name: template.name, description: template.description,
      category: "Equity", sourcePrototype: "Designer", tags: [], document: template
    }]);
    render(<MemoryRouter><StrategyDesignerScreen /><ConfirmationHost /></MemoryRouter>);
    await user.click(screen.getByText("Templates and backtest proof"));
    const create = await screen.findByRole("button", { name: "New equity price filter draft" });
    await user.click(create);
    fireEvent.change(screen.getByLabelText("Share quantity"), { target: { value: "77" } });
    await user.click(create);
    const dialog = await screen.findByRole("dialog", { name: "Discard unsaved changes to this draft?" });
    await user.click(within(dialog).getByRole("button", { name: "Cancel" }));
    expect(screen.getByLabelText("Share quantity")).toHaveValue("77");
    await user.click(create);
    await user.click(await screen.findByRole("button", { name: "Discard changes" }));
    await waitFor(() => expect(screen.getByLabelText("Share quantity")).not.toHaveValue("77"));
  });

  it("asks before another draft link replaces unsaved edits, and keeps the open draft on Cancel", async () => {
    const user = userEvent.setup();
    vi.mocked(getStrategyDesignerDraft).mockImplementation(async (documentId) => ({ ...template, documentId, revision: "revision-1" }));
    function Address() { return <output data-testid="address">{useLocation().search}</output>; }
    render(
      <MemoryRouter initialEntries={["/strategy/designer?draft=first"]}>
        <Link to="/strategy/designer?draft=second">Open another design</Link>
        <StrategyDesignerScreen /><Address /><ConfirmationHost />
      </MemoryRouter>
    );
    await user.click(screen.getByText("Templates and backtest proof"));
    await screen.findByText("Saved draft opened.");
    fireEvent.change(screen.getByLabelText("Share quantity"), { target: { value: "77" } });

    await user.click(screen.getByRole("link", { name: "Open another design" }));
    await screen.findByRole("dialog", { name: "Discard unsaved changes to this draft?" });
    expect(getStrategyDesignerDraft).toHaveBeenCalledTimes(1);
    await user.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.getByTestId("address")).toHaveTextContent("?draft=first"));
    expect(screen.getByLabelText("Share quantity")).toHaveValue("77");

    await user.click(screen.getByRole("link", { name: "Open another design" }));
    await user.click(await screen.findByRole("button", { name: "Discard changes" }));
    await waitFor(() => expect(getStrategyDesignerDraft).toHaveBeenLastCalledWith("second"));
    await waitFor(() => expect(screen.getByTestId("address")).toHaveTextContent("?draft=second"));
    expect(screen.getByLabelText("Share quantity")).not.toHaveValue("77");
  });

  it("keeps the requested draft id when the linked draft cannot be opened", async () => {
    vi.mocked(getStrategyDesignerDraft).mockRejectedValue(new ApiError({
      path: "/api/workstation/strategy/designer/drafts/missing-design", status: 404, detail: "Draft not found."
    }));

    render(
      <MemoryRouter initialEntries={["/strategy/designer?draft=missing-design"]}>
        <StrategyDesignerScreen />
      </MemoryRouter>
    );

    expect(await screen.findByRole("alert")).toHaveTextContent("Draft not found.");
    expect(getStrategyRuns).not.toHaveBeenCalled();
    expect(runStrategyDesignerBacktest).not.toHaveBeenCalled();
  });

  it("selects two retained runs and opens them in the Strategy comparison view", async () => {
    const saved = { ...template, documentId: "linked-design", revision: "revision-3" };
    vi.mocked(getStrategyDesignerDraft).mockResolvedValue(saved);
    vi.mocked(getStrategyDesignerDrafts).mockResolvedValue([{ ...saved, retainedStrategyId: "scoped-linked-design", cellCount: 2, transitionCount: 0, validationSummary: "Valid" }]);
    vi.mocked(getStrategyRuns).mockResolvedValue([
      retainedSummary("scoped-linked-design", "newer-run", { startedAt: "2024-02-01T14:00:00Z" }),
      retainedSummary("scoped-linked-design", "older-run", { startedAt: "2024-01-15T14:00:00Z", strategyVersionSha256: "fedcba9876543210" })
    ]);
    const user = userEvent.setup();

    render(
      <MemoryRouter initialEntries={["/strategy/designer?draft=linked-design"]}>
        <StrategyDesignerScreen />
      </MemoryRouter>
    );

    const panel = screen.getByTestId("strategy-designer-retained-runs");
    await within(panel).findByRole("list", { name: "Retained runs for this design" });
    const compare = within(panel).getByRole("group", { name: "Compare retained runs" });
    expect(within(compare).getByRole("button", { name: "Compare runs" })).toBeDisabled();

    const boxes = within(panel).getAllByRole("checkbox", { name: /for comparison/ });
    await user.click(boxes[0]);
    expect(compare).toHaveTextContent("Select at least one more run to compare.");
    await user.click(boxes[1]);

    expect(compare).toHaveTextContent("They ran 2 different strategy versions.");
    expect(within(compare).getByRole("link", { name: "Compare 2 runs" }))
      .toHaveAttribute("href", "/strategy/promotions?compare=newer-run%2Colder-run");
    expect(runStrategyDesignerBacktest).not.toHaveBeenCalled();
  });
});

it("checks edited rotation rules before saving and scopes the next-bar proof to the starting cash", async () => {
  const user = userEvent.setup();
  const account = "da6b82e6-2dd9-4733-8e77-a079e25be637";
  const rules = { ...template, version: "rules-v1", name: "Trend rotation", universe: ["AAA", "BBB"] };
  vi.mocked(getStrategyDesignerTemplates).mockResolvedValue([{
    templateId: "trend-rotation", name: rules.name, description: rules.description,
    category: "Equity", sourcePrototype: "Designer", tags: [], document: rules
  }]);
  vi.mocked(validateStrategyDesignerDocument).mockResolvedValue(validation);
  vi.mocked(saveStrategyDesignerDraft).mockImplementation(async ({ document }) => {
    const saved = { ...document, revision: "rules-revision" };
    return { document: saved, summary: { ...saved, cellCount: 2, transitionCount: 0, validationSummary: "Valid" }, validation, trace: [] };
  });
  const occurredAt = "2024-01-03T14:03:21.456Z";
  vi.mocked(runStrategyDesignerBacktest).mockImplementation(async ({ document }) => ({
    ...retainedRun(document, "rules-run"),
    trace: [
      { stepId: "a", status: "submitted", label: "Submit AAA", detail: "First", occurredAt },
      { stepId: "b", status: "submitted", label: "Submit BBB", detail: "Second", occurredAt: null }
    ]
  }));
  render(<MemoryRouter><StrategyDesignerScreen fundAccountId={account} /></MemoryRouter>);
  await user.click(screen.getByText("Templates and backtest proof"));
  await user.click(await screen.findByRole("button", { name: "New trend rotation draft" }));
  fireEvent.change(screen.getByLabelText("Filter"), { target: { value: "PRICE > SMA_5D" } });
  await user.click(screen.getByRole("button", { name: "Save strategy design draft" }));
  await screen.findByText("Draft saved.");
  expect(validateStrategyDesignerDocument).toHaveBeenCalledWith(expect.objectContaining({
    cells: expect.arrayContaining([expect.objectContaining({ source: "PRICE > SMA_5D", fieldRefs: [] })])
  }));
  fireEvent.change(screen.getByLabelText("From date"), { target: { value: "2024-01-02" } });
  fireEvent.change(screen.getByLabelText("To date"), { target: { value: "2024-01-16" } });
  fireEvent.change(screen.getByLabelText("Acceptance criterion"), { target: { value: "Verify the breakout." } });
  fireEvent.change(screen.getByLabelText("Evidence Vault reference"), { target: { value: "evidence://evidence-vault/ev-0123456789abcdef01234567" } });
  await user.click(screen.getByRole("button", { name: "Run backtest proof" }));
  await screen.findByText("Retained native replay");
  expect(runStrategyDesignerBacktest).toHaveBeenLastCalledWith(expect.objectContaining({
    fundAccountId: account, parameters: { initialCash: "10000" },
    document: expect.objectContaining({ version: "rules-v1", revision: "rules-revision", universe: ["AAA", "BBB"] })
  }));
  await user.click(screen.getByText("Recent order submissions and executable JSON"));
  const time = screen.getByText(formatTimestamp(occurredAt, { precision: "millisecond" }));
  expect(time.getAttribute("datetime")).toBe(occurredAt);
  expect(screen.getByText(/Submission time unavailable · Submit BBB/)).toBeTruthy();
  fireEvent.change(screen.getByLabelText("Initial cash (USD)"), { target: { value: "20000" } });
  expect(screen.queryByText("Retained native replay")).toBeNull();
});
