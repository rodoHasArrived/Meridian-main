import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { useState } from "react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as workingSetApi from "@/lib/api/research-working-sets.api";
import { BacktestDataBasis, LIVE_DATA_ROOT_NOTICE, WorkingSetBasisField } from "@/screens/strategy-builder-working-set";
import {
  buildBacktestRequest,
  createBacktestForm,
  type BacktestForm
} from "@/screens/strategy-builder-screen.view-model";
import type { StrategyDefinition } from "@/types";
import type { ResearchWorkingSetSummary } from "@/types/research-working-sets.types";

vi.mock("@/lib/api/research-working-sets.api", () => ({ getResearchWorkingSets: vi.fn() }));
const api = vi.mocked(workingSetApi);

const WS_ID = "ws-0123456789abcdef0123456789abcdef";
const set: ResearchWorkingSetSummary = {
  workingSetId: WS_ID, name: "large-cap-h1-2024", purpose: null, symbols: ["AAPL", "MSFT"], from: "2024-01-02", to: "2024-06-28",
  eventTypes: [], datasetIdentity: "d".repeat(64), partitionCount: 250, totalBytes: 1, coveredWeekdays: 250, expectedWeekdays: 250,
  sources: [], usageRights: "NotEstablished", sealedBy: "r", sealedAtUtc: "2026-12-01T00:00:00Z", isActive: true, retiredAtUtc: null, retireReason: null
};
const retiredSet: ResearchWorkingSetSummary = { ...set, workingSetId: "ws-ffffffffffffffffffffffffffffffff", name: "retired", isActive: false, retiredAtUtc: "2026-12-02T00:00:00Z" };

function Harness({ symbols, initial = createBacktestForm(), onChange }: { symbols: string[]; initial?: BacktestForm; onChange?: (form: BacktestForm) => void }) {
  const [form, setForm] = useState(initial);
  return <WorkingSetBasisField form={form} symbols={symbols} onFormChange={(update) => setForm((current) => { const next = update(current); onChange?.(next); return next; })} />;
}

afterEach(() => vi.clearAllMocks());

describe("Strategy Builder data basis", () => {
  it("offers only active working sets, defaults to the live data root and says it can change", async () => {
    api.getResearchWorkingSets.mockResolvedValue({ complete: true, problems: [], workingSets: [retiredSet, set] });
    render(<Harness symbols={["AAPL"]} />);
    const select = screen.getByLabelText("Market data the run reads");
    await waitFor(() => expect(within(select).getAllByRole("option")).toHaveLength(2));
    expect(within(select).queryByText(/retired/)).not.toBeInTheDocument();
    expect(select).toHaveValue("");
    expect(screen.getByText(LIVE_DATA_ROOT_NOTICE)).toBeInTheDocument();
  });

  it("selects a sealed manifest, explains what the host would refuse and fills its dates on request", async () => {
    api.getResearchWorkingSets.mockResolvedValue({ complete: true, problems: [], workingSets: [set] });
    const changes: BacktestForm[] = [];
    render(<Harness symbols={["AAPL", "NVDA"]} initial={{ ...createBacktestForm(), from: "2023-12-01", to: "2024-03-01" }} onChange={(form) => changes.push(form)} />);
    const select = screen.getByLabelText("Market data the run reads");
    await screen.findByRole("option", { name: /Working set: large-cap-h1-2024/ });
    await userEvent.selectOptions(select, WS_ID);

    expect(screen.getByText(/Sealed manifest/)).toBeInTheDocument();
    expect(screen.getByText("dddddddddddd")).toHaveAttribute("title", "d".repeat(64));
    const problems = screen.getByRole("list", { name: "Why the host would refuse this working set" });
    expect(within(problems).getByText("Not in the working set: NVDA.")).toBeInTheDocument();
    expect(within(problems).getByText(/before the working set's first day 2024-01-02/)).toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Use the working set's dates" }));
    expect(changes.at(-1)).toMatchObject({ workingSetId: WS_ID, from: "2024-01-02", to: "2024-06-28" });
    expect(screen.queryByText(/before the working set's first day/)).not.toBeInTheDocument();
  });

  it("flags a chosen working set that is no longer active instead of silently reading live data", async () => {
    api.getResearchWorkingSets.mockResolvedValue({ complete: true, problems: [], workingSets: [] });
    render(<Harness symbols={["AAPL"]} initial={{ ...createBacktestForm(), workingSetId: WS_ID }} />);
    expect(await screen.findByText(/not an active working set/)).toBeInTheDocument();
    expect(screen.getByText(/The host will refuse the run/)).toBeInTheDocument();
    expect(screen.getByLabelText("Market data the run reads")).toHaveValue(WS_ID);
  });

  it("keeps the live data root usable when working sets cannot be listed", async () => {
    api.getResearchWorkingSets.mockRejectedValue(new ApiError({ path: "/api/storage/working-sets", status: 503 }));
    render(<Harness symbols={["AAPL"]} />);
    expect(await screen.findByText(/not available on this host\. Runs read the live data root/)).toBeInTheDocument();
  });

  it("sends the working set id only when one is chosen, and rejects a malformed id", () => {
    const definition = { name: "d", series: [], instruments: [{ alias: "a", symbol: "AAPL", constants: {} }] } as unknown as StrategyDefinition;
    const dated = { ...createBacktestForm(), from: "2024-01-02", to: "2024-06-28" };
    const live = buildBacktestRequest(definition, dated);
    expect(live.ok && "workingSetId" in live.request).toBe(false);
    const frozen = buildBacktestRequest(definition, { ...dated, workingSetId: ` ${WS_ID} ` });
    expect(frozen.ok && frozen.request.workingSetId).toBe(WS_ID);
    expect(buildBacktestRequest(definition, { ...dated, workingSetId: "../etc" })).toEqual({
      ok: false, errors: { workingSetId: "Choose a working set from the list, or the live data root." }
    });
  });

  it("states the data basis of a finished run, including coverage gaps", () => {
    const { rerender } = render(<BacktestDataBasis evidence={null} />);
    expect(screen.getByRole("heading", { name: "Data basis: live data root" })).toBeInTheDocument();
    rerender(<BacktestDataBasis evidence={{
      workingSetId: WS_ID, name: "large-cap-h1-2024", datasetIdentity: "e".repeat(64), sealedAtUtc: "2026-12-01T00:00:00Z",
      verifiedAtUtc: "2026-12-13T00:00:00Z", partitionsVerified: 248, coverageGaps: ["MSFT: 2 of 125 weekdays have no sealed partition"], usageRights: "NotEstablished"
    }} />);
    expect(screen.getByRole("heading", { name: "Data basis: working set large-cap-h1-2024" })).toBeInTheDocument();
    expect(screen.getByText(/248 partitions verified/)).toBeInTheDocument();
    expect(screen.getByText(/usage rights Not established/)).toBeInTheDocument();
    expect(within(screen.getByRole("list", { name: "Coverage gaps" })).getByText(/MSFT: 2 of 125/)).toBeInTheDocument();
  });
});
