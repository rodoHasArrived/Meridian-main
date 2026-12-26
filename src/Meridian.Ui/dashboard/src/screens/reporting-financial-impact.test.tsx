import { act, fireEvent, screen, waitFor } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { apiGetJson, apiPostJson } from "@/lib/api";
import { buildFinancialWaterfall } from "@/lib/income-movement-waterfall";
import { canonicalAmount, getFinancialSupport, loadCorrection, loadFinancialMovement } from "@/lib/reporting-financial-impact-api";
import { secureReportingArtifactDownloadPath } from "@/lib/reporting-governance-routes";
import { FinancialMovementPanel } from "@/screens/reporting-financial-movement";
import { FinancialImpactRegisterPanel } from "@/screens/reporting-financial-register";
import { JournalCorrectionPanel } from "@/screens/reporting-financial-correction";
import { renderWithRouter } from "@/test/render";
import { baseline, confirmation, current, dependencies, journal, movement, preview, review, support } from "@/test/reporting-financial-impact-fixtures";

vi.mock("@/lib/api", () => ({ apiGetJson: vi.fn(), apiPostJson: vi.fn() }));
const get = vi.mocked(apiGetJson);
const post = vi.mocked(apiPostJson);
const root = "/api/fund-structure/reporting";
const options = expect.objectContaining({ allowDevelopmentFallback: false, signal: expect.any(AbortSignal) });

beforeEach(() => {
  get.mockReset();
  post.mockReset();
});

function enter(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

async function openMovement() {
  fireEvent.click(screen.getByText("Explain financial statement movements"));
  await screen.findByLabelText("Baseline publication");
  enter("Baseline publication", baseline.runId);
  await screen.findByLabelText("Financial statement");
  enter("Financial statement", "NAV");
  enter("Supported measure", JSON.stringify(["net-assets", "Total"]));
  fireEvent.click(screen.getByRole("button", { name: "Explain movement" }));
}

describe("Retained financial workflows", () => {
  it("selects an explicit revision, preserves exact amounts and opens journal, valuation and dependency evidence", async () => {
    get.mockResolvedValueOnce([baseline, current]).mockResolvedValueOnce([movement.measure]).mockResolvedValueOnce(support);
    post.mockResolvedValueOnce(movement).mockResolvedValueOnce(dependencies);
    const { container } = renderWithRouter(<FinancialMovementPanel runId={current.runId} />);
    expect(get).not.toHaveBeenCalled();
    await openMovement();
    expect(await screen.findByText("Movement reconciled")).toBeInTheDocument();
    expect(post).toHaveBeenCalledWith(`${root}/movements`, {
      baselineRunId: baseline.runId, currentRunId: current.runId, statement: "NAV", rowKey: "net-assets", measure: "Total"
    }, options);
    expect(screen.getAllByText("9,007,199,254,740,993.001 USD").length).toBeGreaterThan(0);
    expect(screen.getByRole("img", { name: /NAV bridge/ })).toBeInTheDocument();
    expect(screen.getByRole("link", { name: "Reopen this retained bridge" })).toHaveAttribute("href", expect.stringContaining(movement.comparisonId));
    expect((await axe(container)).violations).toEqual([]);
    fireEvent.click(screen.getByRole("button", { name: /Inspect retained journal/ }));
    expect(await screen.findByText("valuation-evidence-2")).toBeInTheDocument();
    expect(screen.getByText("1.002")).toBeInTheDocument();
    expect(screen.getByRole("link", { name: /Open posted journal/ })).toHaveAttribute("href", expect.stringContaining(journal.journalEntryId));
    fireEvent.click(screen.getByText("Trace downstream dependencies"));
    expect(await screen.findByText("Prior period evidence is incomplete.")).toBeInTheDocument();
    expect(post).toHaveBeenLastCalledWith(`${root}/impact/dependencies`,
      { runId: current.runId, source: { kind: "Journal", id: journal.journalEntryId } }, options);
  });

  it("refuses incompatible totals, surfaces their scope and never shows a chart", async () => {
    get.mockResolvedValueOnce({ ...movement, status: "Incompatible", movement: null, residualAmount: null, contributions: [],
      differences: [{ ...movement.differences[0], compatible: false, detail: "Currency mismatch." }] });
    renderWithRouter(<FinancialMovementPanel runId={current.runId} />, {
      initialEntries: [`/reporting/runs/detail?runId=revised&financialMovement=${movement.comparisonId}`]
    });
    expect(await screen.findByText("Incompatible reports")).toBeInTheDocument();
    expect(screen.getByText(/Currency mismatch/)).toBeInTheDocument();
    expect(screen.queryByRole("img", { name: /NAV bridge/ })).not.toBeInTheDocument();
    expect(post).not.toHaveBeenCalled();
  });

  it("discards the response when the operator changes the selected measure in flight", async () => {
    let finish!: (result: typeof movement) => void;
    const pending = new Promise<typeof movement>(resolve => { finish = resolve; });
    get.mockResolvedValueOnce([baseline, current]).mockResolvedValueOnce([movement.measure]);
    post.mockReturnValueOnce(pending);
    renderWithRouter(<FinancialMovementPanel runId={current.runId} />);
    await openMovement();
    enter("Financial statement", "");
    await act(async () => { finish(movement); await pending; });
    expect(post.mock.calls[0][2]?.signal?.aborted).toBe(true);
    expect(screen.queryByText("Movement reconciled")).toBeNull();
  });

  it("previews exact adjustments without posting and registers only the server-derived publications", async () => {
    get.mockResolvedValueOnce({ reports: [current], canPreview: true, canRegister: true });
    post.mockResolvedValueOnce(preview).mockResolvedValueOnce({ history: [review], actions: [] });
    renderWithRouter(<JournalCorrectionPanel identity={journal} sourceRunId={current.runId} />);
    await screen.findByLabelText("Proposed correction");
    expect(get).toHaveBeenCalledWith(`${root}/movements/journal-candidates?${new URLSearchParams(journal)}`, options);
    enter("Proposed correction", "ReplaceAmount");
    enter("Replacement amount (USD)", "4.7500");
    enter("Reason for correction", " Withholding ");
    fireEvent.click(screen.getByRole("button", { name: "Preview correction" }));
    expect(await screen.findByText(/Current preview · HardClosed/)).toBeInTheDocument();
    expect(screen.getByText(/Recompute the allocation/)).toBeInTheDocument();
    expect(screen.getByText("-0.25 USD")).toBeInTheDocument();
    expect(post).toHaveBeenCalledTimes(1);
    expect(post).toHaveBeenCalledWith(`${root}/impact/simulations`, preview.proposal, options);
    fireEvent.click(screen.getByText("Register affected publications for review"));
    enter("Correction reference", review.correctionReference);
    enter("Review owner", review.owner);
    enter("Required action", review.requiredAction);
    fireEvent.click(screen.getByRole("button", { name: "Open impact reviews" }));
    expect(await screen.findByText("Impact reviews registered")).toBeInTheDocument();
    expect(post).toHaveBeenLastCalledWith(`${root}/impact/register`, {
      simulationId: preview.simulationId, correctionReference: review.correctionReference, owner: review.owner, requiredAction: review.requiredAction
    }, options);
    enter("Reason for correction", "Different facts");
    expect(screen.queryByText("Impact reviews registered")).toBeNull();
  });

  it("hides ungranted commands and posts a version-bound decision with original evidence", async () => {
    get.mockResolvedValueOnce({ history: [review], actions: [{ impactId: review.impactId, expectedVersion: 1, decisions: ["Confirm"] }] })
      .mockResolvedValueOnce({ history: [review, confirmation], actions: [] });
    post.mockResolvedValueOnce(confirmation);
    renderWithRouter(<FinancialImpactRegisterPanel run={current} />);
    fireEvent.click(screen.getByText("Correction and restatement register"));
    await screen.findByLabelText("Review action");
    expect(screen.queryByText("Complete independent replacement review")).toBeNull();
    fireEvent.click(screen.getByText("Original publication and governed evidence"));
    expect(await screen.findByRole("link", { name: /Download governed evidence/ }))
      .toHaveAttribute("href", secureReportingArtifactDownloadPath(current.runId, "verified.pdf"));
    enter("Review action", "Confirm");
    enter("Review note", confirmation.note);
    fireEvent.click(screen.getByRole("button", { name: "Record decision" }));
    await waitFor(() => expect(screen.getByText(/Confirmed · AJ-27/)).toBeInTheDocument());
    expect(post).toHaveBeenCalledWith(`${root}/impact/register/decisions`, {
      runId: current.runId, impactId: review.impactId, expectedVersion: 1, decision: "Confirm", note: confirmation.note
    }, options);
    expect(screen.queryByLabelText("Review action")).toBeNull();
  });

  it("keeps incompatible, missing and offsetting unsupported contributions out of supported totals", () => {
    const contributions = ["5", "-5"].map((amount, index) => ({ ...movement.contributions[0], contributionId: String(index), amount, kind: "Unexplained" }));
    const unsupported = { ...movement, contributions, currentAmount: movement.baselineAmount, movement: "0", explainedAmount: "0" };
    const model = buildFinancialWaterfall(unsupported);
    expect(model.stages.find(item => item.label === "Unexplained difference")?.contributions).toHaveLength(2);
    expect(buildFinancialWaterfall({ ...movement, explainedAmount: "0" }).reason).toMatch(/consistent/);
    expect(buildFinancialWaterfall({ ...movement, contributions: [{ ...movement.contributions[0], kind: "Unknown" }] }).reason).toMatch(/unsupported/);
  });

  it("refuses mismatched run, monetary tokens and unrelated journal lines at the API boundary", async () => {
    const signal = new AbortController().signal;
    get.mockResolvedValueOnce(movement).mockResolvedValueOnce({ ...preview, result: { ...preview.result,
      effects: [{ ...preview.result.effects[0], before: 123 }] } })
      .mockResolvedValueOnce({ ...support, records: [{ ...support.records[0], entryId: "different-line" }] });
    await expect(loadFinancialMovement("different", movement.comparisonId, signal)).rejects.toThrow();
    await expect(loadCorrection(preview.simulationId, signal)).rejects.toThrow();
    await expect(getFinancialSupport(movement.comparisonId, movement.contributions[0], signal)).rejects.toThrow();
    expect(canonicalAmount("9007199254740993.0000100")).toBe("9007199254740993.00001");
    for (const input of ["0", "-1", "1e6", "1.2.3", "79228162514264337593543950336", "0.00000000000000000000000000001"]) {
      expect(canonicalAmount(input)).toBeNull();
    }
  });
});
