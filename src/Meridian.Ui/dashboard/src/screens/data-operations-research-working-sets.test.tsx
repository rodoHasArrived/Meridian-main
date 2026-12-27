import { render, screen, waitFor, within } from "@testing-library/react";
import userEvent from "@testing-library/user-event";
import { afterEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import * as workingSetApi from "@/lib/api/research-working-sets.api";
import { ResearchWorkingSetsPanel } from "@/screens/data-operations-research-working-sets";
import type { ResearchWorkingSetListing, ResearchWorkingSetManifest, ResearchWorkingSetSummary } from "@/types/research-working-sets.types";

vi.mock("@/lib/api/research-working-sets.api", () => ({
  getResearchWorkingSets: vi.fn(),
  sealResearchWorkingSet: vi.fn(),
  verifyResearchWorkingSet: vi.fn(),
  retireResearchWorkingSet: vi.fn()
}));

const api = vi.mocked(workingSetApi);
const today = () => "2026-12-13";

const active: ResearchWorkingSetSummary = {
  workingSetId: "ws-0123456789abcdef0123456789abcdef",
  name: "large-cap-h1-2024",
  purpose: "Momentum study baseline",
  symbols: ["AAPL", "MSFT"],
  from: "2024-01-02",
  to: "2024-06-28",
  eventTypes: [],
  datasetIdentity: "b3c1".padEnd(64, "0"),
  partitionCount: 250,
  totalBytes: 2048,
  coveredWeekdays: 248,
  expectedWeekdays: 250,
  sources: ["stooq"],
  usageRights: "NotEstablished",
  sealedBy: "researcher",
  sealedAtUtc: "2026-12-01T09:00:00Z",
  isActive: true,
  retiredAtUtc: null,
  retireReason: null
};

const retired: ResearchWorkingSetSummary = {
  ...active,
  workingSetId: "ws-ffffffffffffffffffffffffffffffff",
  name: "old-study",
  isActive: false,
  retiredAtUtc: "2026-11-01T09:00:00Z",
  retireReason: "Study closed"
};

function listing(sets: ResearchWorkingSetSummary[], problems: ResearchWorkingSetListing["problems"] = []): ResearchWorkingSetListing {
  return { complete: problems.length === 0, problems, workingSets: sets };
}

function manifest(overrides: Partial<ResearchWorkingSetManifest> = {}): ResearchWorkingSetManifest {
  return {
    schemaVersion: 1, workingSetId: active.workingSetId, name: active.name, purpose: null, symbols: active.symbols,
    from: active.from, to: active.to, eventTypes: [], datasetIdentity: active.datasetIdentity, totalBytes: 2048,
    entries: [{ relativePath: "AAPL/a.jsonl", sizeBytes: 1024, sha256: "x", symbol: "AAPL", eventType: "Bar" }],
    coverage: [], completenessBasis: "", unidentifiedFilesExcluded: 0, sources: [], usageRights: "NotEstablished",
    usageRightsExplanation: "", sealedBy: "researcher", sealedAtUtc: "2026-12-13T09:00:00Z", retiredBy: null,
    retiredAtUtc: null, retireReason: null, contentHash: "h", ...overrides
  };
}

afterEach(() => vi.clearAllMocks());

describe("ResearchWorkingSetsPanel", () => {
  it("lists active sets with coverage, identity and unestablished usage rights, and keeps retired ones as evidence", async () => {
    api.getResearchWorkingSets.mockResolvedValue(listing([retired, active]));
    render(<ResearchWorkingSetsPanel today={today} />);

    const item = await screen.findByRole("listitem", { name: "Working set large-cap-h1-2024" });
    expect(within(item).getByText("248 of 250 symbol-weekdays (99.2%); 2 missing")).toBeInTheDocument();
    expect(within(item).getByText("b3c100000000")).toHaveAttribute("title", active.datasetIdentity);
    expect(within(item).getByText(/usage rights Not established/)).toBeInTheDocument();
    expect(screen.getByTestId("working-set-usage-rights")).toHaveTextContent("cannot be exported or shared");
    expect(screen.queryByText("old-study")).not.toBeInTheDocument();

    await userEvent.click(screen.getByRole("button", { name: "Show 1 retired working set" }));
    const retiredList = screen.getByRole("list", { name: "Retired research working sets" });
    expect(within(retiredList).getByText("old-study")).toBeInTheDocument();
    expect(within(retiredList).getByText(/Study closed/)).toBeInTheDocument();
  });

  it("surfaces unreadable manifests instead of hiding them", async () => {
    api.getResearchWorkingSets.mockResolvedValue(listing([active], [{ fileName: "ws-bad.json", problem: "content hash mismatch" }]));
    render(<ResearchWorkingSetsPanel today={today} />);
    expect(await screen.findByText("Some working-set manifests could not be read")).toBeInTheDocument();
    expect(screen.getByText("ws-bad.json: content hash mismatch")).toBeInTheDocument();
  });

  it("checks the seal form locally, then seals and reloads", async () => {
    api.getResearchWorkingSets.mockResolvedValue(listing([]));
    api.sealResearchWorkingSet.mockResolvedValue(manifest());
    render(<ResearchWorkingSetsPanel today={today} />);
    expect(await screen.findByText(/No active working sets/)).toBeInTheDocument();

    const form = screen.getByRole("form", { name: "Seal a research working set" });
    await userEvent.type(within(form).getByLabelText("Name"), "large-cap-h1-2024");
    await userEvent.type(within(form).getByLabelText("Symbols"), "aapl, msft");
    await userEvent.type(within(form).getByLabelText("From"), "2024-01-02");
    await userEvent.type(within(form).getByLabelText("To"), "2026-12-13");
    await userEvent.click(within(form).getByRole("button", { name: /Seal working set/ }));
    expect(within(form).getByRole("alert")).toHaveTextContent("must be before 2026-12-13 (UTC)");
    expect(api.sealResearchWorkingSet).not.toHaveBeenCalled();

    await userEvent.clear(within(form).getByLabelText("To"));
    await userEvent.type(within(form).getByLabelText("To"), "2024-06-28");
    await userEvent.click(within(form).getByRole("button", { name: /Seal working set/ }));
    await waitFor(() => expect(api.sealResearchWorkingSet).toHaveBeenCalledWith({
      name: "large-cap-h1-2024", symbols: ["AAPL", "MSFT"], from: "2024-01-02", to: "2024-06-28"
    }));
    expect(await screen.findByText(/Sealed "large-cap-h1-2024"/)).toBeInTheDocument();
    expect(api.getResearchWorkingSets).toHaveBeenCalledTimes(2);
  });

  it("reports a refused seal without claiming anything was kept", async () => {
    api.getResearchWorkingSets.mockResolvedValue(listing([]));
    api.sealResearchWorkingSet.mockRejectedValue(new ApiError({ path: "/api/storage/working-sets", status: 409, detail: "The working set was not sealed: disk full" }));
    render(<ResearchWorkingSetsPanel today={today} />);
    const form = await screen.findByRole("form", { name: "Seal a research working set" });
    await userEvent.type(within(form).getByLabelText("Name"), "n");
    await userEvent.type(within(form).getByLabelText("Symbols"), "SPY");
    await userEvent.type(within(form).getByLabelText("From"), "2024-01-02");
    await userEvent.type(within(form).getByLabelText("To"), "2024-01-05");
    await userEvent.click(within(form).getByRole("button", { name: /Seal working set/ }));
    expect(await screen.findByText("Working-set action not applied")).toBeInTheDocument();
    expect(screen.getByText(/Nothing was sealed\. .*disk full/)).toBeInTheDocument();
  });

  it("shows a changed verification as unusable for backtests", async () => {
    api.getResearchWorkingSets.mockResolvedValue(listing([active]));
    api.verifyResearchWorkingSet.mockResolvedValue({
      workingSetId: active.workingSetId, datasetIdentity: active.datasetIdentity, verifiedAtUtc: "2026-12-13T10:00:00Z",
      integrity: "Changed", isActive: true, filesChecked: 250, missing: ["AAPL/2024-01-02.jsonl"], modified: [], unsealed: [],
      listsTruncated: false, explanation: "A sealed partition is missing."
    });
    render(<ResearchWorkingSetsPanel today={today} />);
    const item = await screen.findByRole("listitem", { name: "Working set large-cap-h1-2024" });
    await userEvent.click(within(item).getByRole("button", { name: "Verify" }));
    const result = await screen.findByTestId(`working-set-verification-${active.workingSetId}`);
    expect(result).toHaveTextContent("Changed: backtests will refuse this working set");
    expect(result).toHaveTextContent("A sealed partition is missing. (1 missing)");
  });

  it("retires only with a reason and keeps the manifest", async () => {
    api.getResearchWorkingSets.mockResolvedValueOnce(listing([active])).mockResolvedValueOnce(listing([{ ...active, isActive: false, retiredAtUtc: "2026-12-13T11:00:00Z", retireReason: "done" }]));
    api.retireResearchWorkingSet.mockResolvedValue(manifest({ retiredAtUtc: "2026-12-13T11:00:00Z", retireReason: "done" }));
    render(<ResearchWorkingSetsPanel today={today} />);
    const item = await screen.findByRole("listitem", { name: "Working set large-cap-h1-2024" });
    await userEvent.click(within(item).getByRole("button", { name: "Retire…" }));
    expect(within(item).getByRole("button", { name: "Retire working set" })).toBeDisabled();
    await userEvent.type(within(item).getByLabelText("Retire reason"), "done");
    await userEvent.click(within(item).getByRole("button", { name: "Retire working set" }));
    await waitFor(() => expect(api.retireResearchWorkingSet).toHaveBeenCalledWith(active.workingSetId, "done"));
    expect(await screen.findByText(/manifest is kept as evidence/)).toBeInTheDocument();
    expect(await screen.findByRole("button", { name: "Show 1 retired working set" })).toBeInTheDocument();
  });

  it("explains an unregistered store", async () => {
    api.getResearchWorkingSets.mockRejectedValue(new ApiError({ path: "/api/storage/working-sets", status: 503 }));
    render(<ResearchWorkingSetsPanel today={today} />);
    expect(await screen.findByText("Working sets unavailable")).toBeInTheDocument();
  });
});
