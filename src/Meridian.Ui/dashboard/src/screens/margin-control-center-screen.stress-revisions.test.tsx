import { act, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import * as api from "@/lib/api";
import { VALUE_STATE_LABELS } from "@/lib/format";
import { FundAccountScopeSelectionProvider } from "@/lib/operating-scope/scope-picker-context";
import { MarginStressPanel } from "@/screens/margin-control-center-screen.stress";
import { RetainedScenarioComparison } from "@/screens/margin-control-center-screen.stress-comparison";
import { renderWithRouter, TestMemoryRouter } from "@/test/render";
import type { MarginStressRun, MarginStressRunComparison } from "@/types";
import { reference, referenceAccount, candidate, comparison, summary } from "@/test/margin-stress-retained-fixtures";

vi.mock("@/lib/api", async () => ({
  ...await vi.importActual<typeof import("@/lib/api")>("@/lib/api"),
  listMarginStressRuns: vi.fn(), getMarginStressRun: vi.fn(), runMarginStress: vi.fn(),
  verifyMarginStressRun: vi.fn(), compareMarginStressRuns: vi.fn()
}));

const currentAccounts = [{ providerId: "synthetic", accountId: "U1", currency: "USD", symbols: ["NEW"] }];
function deferred<T>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((done) => { resolve = done; });
  return { promise, resolve };
}

beforeEach(() => {
  vi.mocked(api.listMarginStressRuns).mockResolvedValue([summary(reference)]);
  vi.mocked(api.getMarginStressRun).mockResolvedValue(reference);
  vi.mocked(api.runMarginStress).mockResolvedValue(candidate);
  vi.mocked(api.compareMarginStressRuns).mockResolvedValue(comparison);
});

describe("retained baseline revision workflow", () => {
  it("restores every assumption and proposal explicitly, then executes and compares on the frozen baseline", async () => {
    const user = userEvent.setup();
    const saved: MarginStressRun = { ...reference, proposals: [{
      proposal: { name: "Illustrative changes", providerId: "synthetic", accountId: "U1", adjustments: [
        { kind: "CashDeposit", amount: 10000 }, { kind: "CashWithdrawal", amount: 1000 },
        { kind: "ReducePosition", symbol: "XYZ", reducePercent: 10 }, { kind: "AddPosition", symbol: "NEW", amount: -2000 }
      ] }, sourceFingerprint: reference.baselines[0].fingerprint, adjustedBaseline: reference.baselines[0], appliedAdjustments: [], comparisons: [], warnings: []
    }] };
    vi.mocked(api.getMarginStressRun).mockResolvedValue(saved);
    const { container } = renderWithRouter(<MarginStressPanel accounts={currentAccounts} />);
    await user.click(await screen.findByRole("button", { name: "Open" }));
    await user.click(await screen.findByRole("button", { name: "Revise on this baseline" }));

    const baseline = screen.getByLabelText("Scenario baseline");
    expect(baseline).toHaveTextContent(reference.runId);
    expect(baseline).toHaveTextContent("synthetic · U1 · USD");
    expect(baseline).toHaveTextContent("Current statement evidence is not refreshed");
    expect(screen.getByLabelText("Scenario definitions")).toHaveFocus();
    const scenario = screen.getByRole("group", { name: "Scenario 1" });
    for (const [label, value] of [["Name", "Reference decline"], ["Price change %", "-20"], ["Symbol overrides", "XYZ=-20"], ["Long maintenance %", "25"], ["Short maintenance %", "150"], ["Base financing rate %", "5"], ["Stressed financing rate %", "5"], ["Horizon days", "365"], ["Day count", "365"]]) {
      expect(within(scenario).getByLabelText(label)).toHaveValue(value);
    }
    expect(screen.queryByRole("group", { name: "Scenario 2" })).not.toBeInTheDocument();
    expect(screen.getByLabelText("Run note")).toHaveValue(reference.note);
    expect(screen.getByLabelText("Retain this run")).toBeChecked();
    expect(screen.getByLabelText("Proposal name")).toHaveValue("Illustrative changes");
    expect(screen.getByRole("combobox", { name: "Account" })).toHaveValue("synthetic\u001fU1");
    expect(screen.getByLabelText("Reduce by %")).toHaveValue("10");
    expect(screen.getByLabelText("Market value (USD); negative shorts")).toHaveValue("-2000");

    await user.clear(within(scenario).getByLabelText("Price change %"));
    await user.type(within(scenario).getByLabelText("Price change %"), "-30");
    await user.click(screen.getByRole("button", { name: "Run scenarios" }));
    await waitFor(() => expect(api.runMarginStress).toHaveBeenCalledOnce());
    const payload = vi.mocked(api.runMarginStress).mock.calls[0][0];
    expect(payload.sourceRunId).toBe(reference.runId);
    expect(payload).not.toHaveProperty("accounts");
    expect(payload.scenarios[0]).toEqual({ ...reference.scenarios[0].scenario, equityPriceChangePercent: -30 });
    expect(payload.proposals).toEqual(saved.proposals!.map(({ proposal }) => proposal));
    expect(payload.note).toBe(reference.note);
    const table = await screen.findByRole("table", { name: "Stress results by scenario and account" });
    expect(table).toHaveTextContent("$55,000.00");
    expect(screen.getByLabelText("Stress results")).toHaveTextContent(`Frozen baseline source run: ${reference.runId}`);
    await user.click(screen.getByRole("button", { name: "Compare scenarios" }));
    expect(await screen.findByRole("table", { name: "Retained scenario differences by account" })).toHaveTextContent("-$11,250.00");
    expect(api.compareMarginStressRuns).toHaveBeenCalledWith({ referenceRunId: reference.runId, referenceScenarioName: "Reference decline", candidateRunId: candidate.runId, candidateScenarioName: "Stronger decline" }, expect.objectContaining({ signal: expect.any(AbortSignal) }));
    await act(async () => { expect((await axe(container)).violations).toHaveLength(0); });
  });

  it("requires an explicit switch to latest evidence, preserving drafts while omitting sourceRunId", async () => {
    const user = userEvent.setup();
    renderWithRouter(<MarginStressPanel accounts={currentAccounts} />);
    await user.click(await screen.findByRole("button", { name: "Open" }));
    await user.click(await screen.findByRole("button", { name: "Revise on this baseline" }));
    await user.click(screen.getByRole("button", { name: "Use latest account evidence" }));
    expect(screen.getByLabelText("Scenario baseline")).toHaveTextContent("every authorized account");
    expect(screen.getByLabelText("Run note")).toHaveValue(reference.note);
    await user.click(screen.getByRole("button", { name: "Run scenarios" }));
    await waitFor(() => expect(api.runMarginStress).toHaveBeenCalledOnce());
    expect(vi.mocked(api.runMarginStress).mock.calls[0][0]).not.toHaveProperty("sourceRunId");
  });

  it("keeps absent rates blank and a verified zero rate explicit when restoring", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getMarginStressRun).mockResolvedValue({ ...reference, scenarios: [{ ...reference.scenarios[0], scenario: { name: "Unknown financing", equityPriceChangePercent: -10, horizonDays: 30, dayCountBasis: 360, shortMaintenanceRatePercent: 0 } }] });
    renderWithRouter(<MarginStressPanel />);
    await user.click(await screen.findByRole("button", { name: "Open" }));
    await user.click(await screen.findByRole("button", { name: "Revise on this baseline" }));
    expect(screen.getByLabelText("Long maintenance %")).toHaveValue("");
    expect(screen.getByLabelText("Short maintenance %")).toHaveValue("0");
    expect(screen.getByLabelText("Base financing rate %")).toHaveValue("");
    expect(screen.getByLabelText("Stressed financing rate %")).toHaveValue("");
  });

  it("keeps legacy retained runs readable without enabling unsupported baseline reuse", async () => {
    const user = userEvent.setup();
    vi.mocked(api.getMarginStressRun).mockResolvedValue({ ...reference, modelVersion: "2" });
    renderWithRouter(<MarginStressPanel />);
    await user.click(await screen.findByRole("button", { name: "Open" }));
    expect(await screen.findByRole("table", { name: "Stress results by scenario and account" })).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Revise on this baseline" })).toBeDisabled();
  });

  it("aborts and rejects a late open response after the account population changes", async () => {
    const user = userEvent.setup();
    const pending = deferred<MarginStressRun>();
    vi.mocked(api.getMarginStressRun).mockReturnValue(pending.promise);
    const view = renderWithRouter(<MarginStressPanel accounts={currentAccounts} />);
    await user.click(await screen.findByRole("button", { name: "Open" }));
    const signal = vi.mocked(api.getMarginStressRun).mock.calls[0][1]?.signal;
    view.rerender(<TestMemoryRouter><MarginStressPanel accounts={[{ ...currentAccounts[0], accountId: "U2" }]} /></TestMemoryRouter>);
    expect(signal?.aborted).toBe(true);
    await act(async () => pending.resolve(reference));
    expect(screen.queryByLabelText("Stress results")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Revise on this baseline" })).not.toBeInTheDocument();
  });

  it("aborts a frozen execution and ignores its late response after switching baseline mode", async () => {
    const user = userEvent.setup();
    const pending = deferred<MarginStressRun>();
    vi.mocked(api.runMarginStress).mockReturnValue(pending.promise);
    renderWithRouter(<MarginStressPanel accounts={currentAccounts} />);
    await user.click(await screen.findByRole("button", { name: "Open" }));
    await user.click(await screen.findByRole("button", { name: "Revise on this baseline" }));
    await user.click(screen.getByRole("button", { name: "Run scenarios" }));
    const signal = vi.mocked(api.runMarginStress).mock.calls[0][1]?.signal;
    await user.click(screen.getByRole("button", { name: "Use latest account evidence" }));
    expect(signal?.aborted).toBe(true);
    await act(async () => pending.resolve(candidate));
    expect(screen.getByLabelText("Stress results")).not.toHaveTextContent(candidate.runId);
    expect(screen.getByRole("button", { name: "Run scenarios" })).toBeEnabled();
  });

  it("clears a frozen source when operating context changes even if visible accounts are unchanged", async () => {
    const user = userEvent.setup();
    const content = (fundAccountId: string) => <FundAccountScopeSelectionProvider value={{ options: [], select: vi.fn(), scope: { fundAccountId } }}><MarginStressPanel accounts={currentAccounts} /></FundAccountScopeSelectionProvider>;
    const view = renderWithRouter(content("fund-a"));
    await user.click(await screen.findByRole("button", { name: "Open" }));
    await user.click(await screen.findByRole("button", { name: "Revise on this baseline" }));
    await act(async () => { view.rerender(<TestMemoryRouter>{content("fund-b")}</TestMemoryRouter>); });
    expect(screen.getByLabelText("Scenario baseline")).toHaveTextContent("Latest account evidence");
    expect(screen.getByLabelText("Scenario baseline")).not.toHaveTextContent(reference.runId);
    expect(screen.queryByLabelText("Stress results")).not.toBeInTheDocument();
  });
});

describe("retained scenario comparison", () => {
  const renderComparison = (alternative = candidate) => renderWithRouter(<RetainedScenarioComparison runs={[summary(reference), summary(alternative)]} referenceRun={reference} candidateRun={alternative} />);

  it("shows paired server values, candidate-minus-reference changes and native-currency totals", async () => {
    const user = userEvent.setup();
    renderComparison();
    await user.click(screen.getByRole("button", { name: "Compare scenarios" }));
    const table = await screen.findByRole("table", { name: "Retained scenario differences by account" });
    for (const amount of ["$70,000.00", "$55,000.00", "-$15,000.00", "-$11,250.00", "-$12,500.00", "$1,250.00"]) expect(table).toHaveTextContent(amount);
    expect(screen.getByRole("table", { name: "Retained scenario native-currency totals" })).toHaveTextContent("USD");
    await user.click(screen.getByText("Comparison assumptions and scope"));
    expect(screen.getByLabelText("Candidate comparison assumptions")).toHaveTextContent("stressed 7.5%");
    expect(screen.getByLabelText("Candidate comparison assumptions")).toHaveTextContent("Actual/365");
  });

  it("displays the incompatibility reason and suppresses every financial row", async () => {
    const user = userEvent.setup();
    // Suppress rows defensively even if an incompatible response includes unexpected amounts.
    vi.mocked(api.compareMarginStressRuns).mockResolvedValue({ ...comparison, status: "NotComparable", reasons: ["Baseline evidence differs for synthetic/U1."] });
    renderComparison();
    await user.click(screen.getByRole("button", { name: "Compare scenarios" }));
    expect(await screen.findByText("Baseline evidence differs for synthetic/U1.")).toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Retained scenario differences by account" })).not.toBeInTheDocument();
    expect(screen.queryByRole("table", { name: "Retained scenario native-currency totals" })).not.toBeInTheDocument();
    expect(screen.getByLabelText("Retained scenario comparison result")).not.toHaveTextContent("-$15,000.00");
  });

  it("preserves partial coverage, warnings and unavailable deltas without zero substitution", async () => {
    const user = userEvent.setup();
    vi.mocked(api.compareMarginStressRuns).mockResolvedValue({ ...comparison, accounts: [{ ...comparison.accounts[0], reference: { ...referenceAccount, coverage: "Partial", stressedModeledHeadroom: null, warnings: ["Foreign-currency option not modeled."], notModeledPositionCount: 1 }, candidate: { ...candidate.scenarios[0].accounts[0], coverage: "Partial", stressedModeledHeadroom: null }, stressedHeadroomChange: null, headroomAfterFinancingChange: null, stressedFinancingCostChange: null }] });
    renderComparison();
    await user.click(screen.getByRole("button", { name: "Compare scenarios" }));
    const table = await screen.findByRole("table", { name: "Retained scenario differences by account" });
    expect(within(table).getAllByText("Partial")).toHaveLength(2);
    expect(within(table).getAllByText(VALUE_STATE_LABELS.unavailable).length).toBeGreaterThanOrEqual(5);
    expect(table).not.toHaveTextContent("$0.00");
    await user.click(screen.getByText("Account evidence: synthetic · U1"));
    expect(screen.getByText("Foreign-currency option not modeled.")).toBeVisible();
  });

  it("aborts and drops a delayed comparison after a different scenario is selected", async () => {
    const user = userEvent.setup();
    const pending = deferred<MarginStressRunComparison>();
    vi.mocked(api.compareMarginStressRuns).mockReturnValue(pending.promise);
    renderComparison({ ...candidate, scenarios: [...candidate.scenarios, { ...candidate.scenarios[0], scenario: { ...candidate.scenarios[0].scenario, name: "Alternative horizon", horizonDays: 30 } }] });
    await user.click(screen.getByRole("button", { name: "Compare scenarios" }));
    const signal = vi.mocked(api.compareMarginStressRuns).mock.calls[0][1]?.signal;
    await user.selectOptions(screen.getByLabelText("Candidate scenario"), "Alternative horizon");
    expect(signal?.aborted).toBe(true);
    await act(async () => pending.resolve(comparison));
    expect(screen.queryByLabelText("Retained scenario comparison result")).not.toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Compare scenarios" })).toBeEnabled();
  });

  it("aborts an in-flight comparison when its workspace unmounts", async () => {
    const user = userEvent.setup();
    const pending = deferred<MarginStressRunComparison>();
    vi.mocked(api.compareMarginStressRuns).mockReturnValue(pending.promise);
    const view = renderComparison();
    await user.click(screen.getByRole("button", { name: "Compare scenarios" }));
    const signal = vi.mocked(api.compareMarginStressRuns).mock.calls[0][1]?.signal;
    view.unmount();
    expect(signal?.aborted).toBe(true);
    await act(async () => pending.resolve(comparison));
  });
});
