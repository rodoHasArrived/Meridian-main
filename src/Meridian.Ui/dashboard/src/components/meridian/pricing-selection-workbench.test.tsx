import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { axe } from "jest-axe";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { ApiError } from "@/lib/api-errors";
import { PricingSelectionWorkbench } from "./pricing-selection-workbench";
import { PricingSourceHierarchyPanel } from "./pricing-source-hierarchy-panel";
import type { PriceSelection, PricingSourceHierarchy, SourcePriceObservation } from "@/lib/api/pricing-hierarchy.api";

const api = vi.hoisted(() => ({ load: vi.fn(), save: vi.fn(), record: vi.fn(), latest: vi.fn(), evaluate: vi.fn(), replay: vi.fn() }));
vi.mock("@/lib/api/pricing-hierarchy.api", () => ({
  getPricingHierarchy: api.load, savePricingHierarchy: api.save, recordSourcePrice: api.record,
  getLatestSourcePrices: api.latest, evaluatePriceSelection: api.evaluate, replayPriceSelection: api.replay
}));

const securityId = "11111111-1111-1111-1111-111111111111";
const receipt = "22222222-2222-2222-2222-222222222222";
const entries = [
  { sourceId: "dealer", sourceDisplayName: "Dealer quote", priority: 1, maxDaysStale: 2 },
  { sourceId: "evaluated", sourceDisplayName: "Evaluated", priority: 2, maxDaysStale: 5 }
];
const hierarchy: PricingSourceHierarchy = { securityId, accountId: "account-a", asOf: "2026-11-01T00:00:00Z", updatedBy: "maintainer", entries };
const latest: SourcePriceObservation[] = [
  { sourceId: "dealer", price: "101.25", priceAsOf: "2026-11-30T00:00:00Z", pctDiffFromGoldenCopy: null, unit: "CurrencyPerUnit" },
  { sourceId: "evaluated", price: "100", priceAsOf: "2026-11-29T00:00:00Z", pctDiffFromGoldenCopy: null, unit: "CurrencyPerUnit" },
  { sourceId: "outside", price: "99", priceAsOf: "2026-11-30T00:00:00Z", pctDiffFromGoldenCopy: null, unit: "CurrencyPerUnit" }
];
const selection: PriceSelection = {
  securityId, goldenCopyPrice: "101.25", priceKind: "MarketGoldenCopy", selectedSource: "dealer", priceAsOf: "2026-11-30T00:00:00Z",
  isStaleFallback: false, daysStale: 1, unit: "CurrencyPerUnit", evaluatedAsOf: "2026-12-01T00:00:00Z", hierarchyAsOf: "2026-11-01T00:00:00Z",
  knowledgeAsOf: "2026-12-02T00:00:00Z", selectionReceiptId: receipt, hierarchySnapshot: hierarchy,
  comparisonPrices: [
    { sourceId: "evaluated", price: "100", priceAsOf: "2026-11-29T00:00:00Z", pctDiffFromGoldenCopy: "-1.2346", unit: "CurrencyPerUnit" },
    { sourceId: "par-quote", price: "99.5", priceAsOf: "2026-11-29T00:00:00Z", pctDiffFromGoldenCopy: null, unit: "PercentOfPar" }
  ]
};
const props = { securityId, accountId: "account-a", hierarchyEntries: entries, canModify: true };
const change = (label: string, value: string) => fireEvent.change(screen.getByLabelText(label), { target: { value } });

beforeEach(() => {
  vi.clearAllMocks();
  api.load.mockResolvedValue(hierarchy); api.record.mockResolvedValue(undefined); api.latest.mockResolvedValue(latest);
  api.evaluate.mockResolvedValue(selection); api.replay.mockResolvedValue(selection);
});

describe("Pricing source observations and selection preview", () => {
  it("is reachable from close-price source maintenance once the security's hierarchy is loaded", async () => {
    render(<PricingSourceHierarchyPanel accountId="account-a" canRead canModify initialSecurityId={securityId} />);
    expect(screen.queryByRole("form", { name: "Record a source price observation" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Load source hierarchy" }));
    expect(await screen.findByRole("form", { name: "Record a source price observation" })).toBeInTheDocument();
    expect(screen.getByRole("form", { name: "Preview price selection" })).toBeInTheDocument();
  });

  it("retains an exact observation with explicit units, then shows which sources the hierarchy consults", async () => {
    const dirty = vi.fn();
    render(<PricingSelectionWorkbench {...props} onDirtyChange={dirty} />);
    const submit = screen.getByRole("button", { name: "Retain source observation" });
    expect(submit).toBeDisabled();
    change("Observation source ID", " dealer ");
    change("Observed price", "101.2500");
    change("Quote unit", "PercentOfPar");
    change("Observed at (UTC)", "2026-11-30T00:00:00");
    expect(dirty).toHaveBeenLastCalledWith(true);
    fireEvent.click(screen.getByLabelText(/Declare quotation evidence/));
    expect(submit).toBeDisabled();
    expect(screen.getByText("Quotation evidence needs a settlement date.")).toBeInTheDocument();
    change("Settlement date", "2026-12-02");
    change("Settlement basis", "T+1");
    change("Quote status", "Bid");
    fireEvent.click(submit);

    await waitFor(() => expect(api.record).toHaveBeenCalledOnce());
    expect(api.record.mock.calls[0][0]).toEqual({
      securityId, sourceId: "dealer", price: "101.2500", priceAsOf: "2026-11-30T00:00:00.000Z", unit: "PercentOfPar",
      quotation: { basis: "Clean", convention: "Per100Face", status: "Bid", settlementDate: "2026-12-02", settlementBasis: "T+1" }
    });
    expect(api.record.mock.calls[0][0]).not.toHaveProperty("recordedBy");
    expect(await screen.findByRole("status")).toHaveTextContent("Retained dealer at 101.2500 (Percent of par)");
    const table = await screen.findByRole("table", { name: "Latest source observations" });
    expect(within(table).getByText("Priority 1 · stale after 2 day(s)")).toBeInTheDocument();
    expect(within(table).getByText("Not consulted by this hierarchy")).toBeInTheDocument();
    expect(dirty).toHaveBeenLastCalledWith(false);
  });

  it("records the stated quote currency and shows it, and sends none when it is left empty", async () => {
    api.latest.mockResolvedValue([{ ...latest[0], quoteCurrency: "GBX" }]);
    render(<PricingSelectionWorkbench {...props} />);
    const submit = screen.getByRole("button", { name: "Retain source observation" });
    change("Observation source ID", "dealer"); change("Observed price", "250"); change("Observed at (UTC)", "2026-11-30T00:00:00");
    change("Quote currency (optional)", "p");
    expect(submit).toBeDisabled();
    change("Quote currency (optional)", "GBX");
    fireEvent.click(submit);
    await waitFor(() => expect(api.record).toHaveBeenCalledOnce());
    expect(api.record.mock.calls[0][0]).toMatchObject({ price: "250", quoteCurrency: "GBX" });
    expect(within(await screen.findByRole("table", { name: "Latest source observations" })).getByText(/Currency per unit · GBX/)).toBeInTheDocument();

    change("Observation source ID", "dealer"); change("Observed price", "251"); change("Observed at (UTC)", "2026-11-30T00:01:00");
    fireEvent.click(submit);
    await waitFor(() => expect(api.record).toHaveBeenCalledTimes(2));
    expect(api.record.mock.calls[1][0]).not.toHaveProperty("quoteCurrency");
  });

  it("explains a refused replacement and locks an uncertain write to an unchanged retry", async () => {
    api.record.mockRejectedValueOnce(new ApiError({ path: "/raw-price", status: 409, detail: "replace" }));
    render(<PricingSelectionWorkbench {...props} />);
    change("Observation source ID", "dealer"); change("Observed price", "101"); change("Observed at (UTC)", "2026-11-30T00:00:00");
    fireEvent.click(screen.getByRole("button", { name: "Retain source observation" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Retained observations are never replaced");
    expect(screen.getByLabelText("Observed price")).toHaveValue("101");

    api.record.mockRejectedValueOnce(new ApiError({ path: "/raw-price", status: 503 }));
    change("Observed at (UTC)", "2026-11-30T00:00:01");
    fireEvent.click(screen.getByRole("button", { name: "Retain source observation" }));
    const retry = await screen.findByRole("button", { name: "Retry unchanged observation" });
    expect(screen.getByLabelText("Observed price")).toBeDisabled();
    api.record.mockRejectedValueOnce(new ApiError({ path: "/raw-price", status: 409 }));
    fireEvent.click(retry);
    await waitFor(() => expect(screen.getByLabelText("Observed price")).toBeEnabled());
    await waitFor(() => expect(api.record).toHaveBeenCalledTimes(3));
    expect(api.record.mock.calls[2][0]).toEqual(api.record.mock.calls[1][0]);
  });

  it("unlocks editing when the retry of an uncertain write is definitively refused", async () => {
    api.record.mockRejectedValueOnce(new ApiError({ path: "/raw-price", status: 503 }))
      .mockRejectedValueOnce(new ApiError({ path: "/raw-price", status: 409, detail: "replace" }));
    render(<PricingSelectionWorkbench {...props} />);
    change("Observation source ID", "dealer"); change("Observed price", "101"); change("Observed at (UTC)", "2026-11-30T00:00:00");
    fireEvent.click(screen.getByRole("button", { name: "Retain source observation" }));
    fireEvent.click(await screen.findByRole("button", { name: "Retry unchanged observation" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Retained observations are never replaced");
    expect(screen.getByLabelText("Observed at (UTC)")).not.toBeDisabled();
    change("Observed at (UTC)", "2026-11-30T00:00:05");
    fireEvent.click(screen.getByRole("button", { name: "Retain source observation" }));
    await waitFor(() => expect(api.record).toHaveBeenCalledTimes(3));
    expect(api.record.mock.calls[2][0].priceAsOf).toBe("2026-11-30T00:00:05.000Z");
  });

  it("refuses observation entry for a read-only operator but still previews the selection", async () => {
    render(<PricingSelectionWorkbench {...props} canModify={false} />);
    expect(screen.getByRole("button", { name: "Retain source observation" })).toBeDisabled();
    expect(screen.getByText(/requires Modify Security Master permission/)).toBeInTheDocument();
    change("Pricing cutoff (UTC)", "2026-12-01T00:00:00");
    fireEvent.click(screen.getByRole("button", { name: "Evaluate and retain selection receipt" }));
    expect(await screen.findByRole("region", { name: "Evaluated price selection" })).toBeInTheDocument();
  });

  it("evaluates at explicit cutoffs, shows the selection evidence, and replays its receipt without evaluating again", async () => {
    const { container } = render(<PricingSelectionWorkbench {...props} />);
    const evaluate = screen.getByRole("button", { name: "Evaluate and retain selection receipt" });
    expect(evaluate).toBeDisabled();
    expect(api.evaluate).not.toHaveBeenCalled();
    change("Pricing cutoff (UTC)", "2026-12-01T00:00:00");
    change("Knowledge cutoff (UTC, optional)", "2026-12-02T00:00:00");
    fireEvent.click(evaluate);
    await waitFor(() => expect(api.evaluate).toHaveBeenCalledWith(securityId, "account-a", { asOf: "2026-12-01T00:00:00.000Z", knownAt: "2026-12-02T00:00:00.000Z" }, expect.anything()));
    const result = await screen.findByRole("region", { name: "Evaluated price selection" });
    expect(result).toHaveTextContent("Selected price: 101.25 · Currency per unit from dealer");
    expect(result).toHaveTextContent("Within the source's staleness limit · 1 day(s) old");
    expect(result).toHaveTextContent("Effective 2026-11-01T00:00:00Z · 1. dealer, 2. evaluated");
    expect(result).toHaveTextContent(receipt);
    expect(within(result).getByText("-1.2346%")).toBeInTheDocument();
    expect(within(result).getByText("Not comparable · check the selected price, unit and quotation basis")).toBeInTheDocument();
    expect(result).toHaveTextContent("does not prepare or approve a close price");
    expect(screen.getByLabelText("Selection receipt ID")).toHaveValue(receipt);

    fireEvent.click(screen.getByRole("button", { name: "Replay retained selection" }));
    await waitFor(() => expect(api.replay).toHaveBeenCalledWith(securityId, "account-a", receipt, expect.anything()));
    expect(await screen.findByRole("region", { name: "Replayed price selection" })).toHaveTextContent("Retained selection replayed exactly as evaluated");
    expect(api.evaluate).toHaveBeenCalledOnce();
    expect((await axe(container)).violations).toEqual([]);
  });

  it("shows the server's reason when nothing qualifies and distinguishes a host without a pricing store", async () => {
    api.evaluate.mockRejectedValueOnce(new ApiError({ path: "/golden-copy", status: 404, detail: "No price could be selected at these cutoffs. A selection needs a pricing hierarchy…", responseBody: "{\"error\":\"x\"}" }));
    render(<PricingSelectionWorkbench {...props} />);
    change("Pricing cutoff (UTC)", "2026-12-01T00:00:00");
    fireEvent.click(screen.getByRole("button", { name: "Evaluate and retain selection receipt" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("A selection needs a pricing hierarchy");

    api.evaluate.mockRejectedValueOnce(new ApiError({ path: "/golden-copy", status: 404 }));
    fireEvent.click(screen.getByRole("button", { name: "Evaluate and retain selection receipt" }));
    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent("no Security Master pricing store is configured"));
  });
});
