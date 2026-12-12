import { fireEvent, render, screen, within } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BondComparisonRequest, BondScreeningPage, BondWorkflowRequest } from "@/types/bond-workflow.types";
import { BondOpportunityResearch } from "./bond-opportunity-research";

const primary = "b6a60a37-a6a3-4b1c-b31a-cb241386357c";
const peer = "c55bc569-ab5c-4f97-9970-987533cecc03";
const cutoff = "2026-01-06T12:35:02.125Z";
const candidate = (securityId: string) => ({
  reference: { securityId, issuerName: "Same synthetic issuer", currency: securityId === primary ? "USD" : "EUR", lifecycle: { maturityDate: "2030-01-01", isCallable: false } },
  ratings: [], gaps: ["No retained rating"]
});
const page: BondScreeningPage = {
  rows: [candidate(primary), candidate(peer)], gaps: [], nextCursor: null, sourcePagesRead: 1,
  referenceKnowledgeTimeVerified: false, limitations: ["Reference recording cutoff is unverified"]
};

function fill(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

async function selectResearchPopulation() {
  fill("Economic date (UTC)", "2026-01-05");
  fill("Screen knowledge cutoff (UTC)", cutoff.slice(0, -1));
  fill("Maturity from", "2027-01-01");
  fill("Maturity through", "2031-01-01");
  fireEvent.click(screen.getByRole("button", { name: "Screen comparison bonds" }));
  fireEvent.click(await screen.findByRole("checkbox", { name: `Select ${primary}` }));
  fireEvent.click(screen.getByRole("checkbox", { name: `Select ${peer}` }));
  fireEvent.click(screen.getByRole("button", { name: "Open selected bonds in comparison" }));
}

function calculation(request: BondWorkflowRequest) {
  return {
    securityId: request.securityId, context: request.context, currency: request.securityId === primary ? "USD" : "EUR", modelVersion: "bond-workflow-v3",
    originalFace: request.originalFace, totalCash: request.securityId === primary ? "9950" : "9975",
    yield: request.securityId === primary ? "0.045" : "0.04", cashFlows: [], metrics: [], issues: [], inputs: [],
    isBlocked: false, request
  };
}

describe("Bond opportunity research", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    window.localStorage.clear();
  });

  it("preserves selected canonical IDs and screen criteria through an account comparison and reopen after a changed screen", async () => {
    let snapshot: { request: BondComparisonRequest; result: object } | undefined;
    let screens = 0;
    let calculations = 0;
    vi.stubGlobal("fetch", vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/screen")) {
        screens += 1;
        const request = JSON.parse(String(init?.body));
        expect(request).toMatchObject({ asOf: "2026-01-05", knownAtUtc: cutoff, maturityFrom: "2027-01-01", maturityTo: "2031-01-01" });
        return Response.json(screens === 1 ? page : { ...page, rows: [candidate(primary)] });
      }
      if (path.endsWith("/workflow")) {
        calculations += 1;
        const request = JSON.parse(String(init?.body)) as BondWorkflowRequest;
        expect(request).toMatchObject(request.securityId === primary
          ? { fees: "12.50", priceBasis: "NominalClean" }
          : { fees: "3.75", priceBasis: "RealClean" });
        return Response.json(calculation(request));
      }
      if (path.endsWith("/bond-comparisons")) {
        const request = JSON.parse(String(init?.body)) as BondComparisonRequest;
        const result = { runId: request.runId, modelVersion: "bond-comparison-v1", context: request.context,
          isComplete: true, issues: [], bonds: request.bonds.map(calculation) };
        snapshot = { request, result };
        return Response.json(result);
      }
      if (path.endsWith("/bond-comparisons/study-01") && snapshot) return Response.json(snapshot);
      return new Response(null, { status: 404 });
    }));
    const { unmount } = render(<BondOpportunityResearch savedFiltersScope="synthetic operator" />);
    await selectResearchPopulation();
    expect(screen.getByRole("heading", { name: "Selected bond research population" })).toHaveFocus();
    fireEvent.click(screen.getByRole("button", { name: "Screen comparison bonds" }));
    await screen.findByRole("checkbox", { name: `Select ${primary}` });
    expect(screen.queryByRole("checkbox", { name: `Select ${peer}` })).toBeNull();
    fill("Clean quote / 100 current face", "99.5");
    fill(`Clean quote for ${peer}`, "99.75");
    fill("Fees (transaction currency)", "12.50");
    fill(`Quote basis for ${peer}`, "RealClean");
    fill("Comparison settlement", "2026-01-07");
    fill("Original quote settlement", "2026-01-08");
    fill(`Fees for ${peer}`, "-1");
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    expect(screen.getByText("Enter a valid clean quote and nonnegative fees for each selected comparison bond.")).toBeInTheDocument();
    expect(calculations).toBe(0);

    fill(`Fees for ${peer}`, "3.75");
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    const comparison = within(await screen.findByRole("table", { name: /Bond comparison/ }));
    expect(comparison.getByText("9,950")).toBeInTheDocument();
    expect(comparison.getByText("9,975")).toBeInTheDocument();

    fill("Comparison account ID", "synthetic-account");
    fill("Comparison book ID", "synthetic-book");
    fill("Retained comparison ID", "study-01");
    fireEvent.click(screen.getByRole("button", { name: "Retain calculated comparison" }));
    await screen.findByRole("region", { name: "Retained bond comparison" });
    expect(snapshot?.request.bonds.map((bond) => [bond.securityId, bond.cleanPricePer100])).toEqual([[primary, "99.5"], [peer, "99.75"]]);
    expect(snapshot?.request.bonds.map(({ fees, priceBasis }) => [fees, priceBasis]))
      .toEqual([["12.50", "NominalClean"], ["3.75", "RealClean"]]);
    expect(snapshot?.request.screeningCriteria).toMatchObject({ asOf: "2026-01-05", knownAtUtc: cutoff });
    expect(snapshot?.request.context.knownAt).toBe(cutoff);
    expect(snapshot?.request.bonds.map((bond) => bond.quoteSettlementDate)).toEqual(["2026-01-08", "2026-01-07"]);

    unmount();
    render(<BondOpportunityResearch />);
    // Reopen the account-owned study directly; the screen now returns only the primary bond.
    fill("Comparison account ID", "synthetic-account");
    fill("Comparison book ID", "synthetic-book");
    fill("Retained comparison ID", "study-01");
    fireEvent.click(screen.getByRole("button", { name: "Reopen retained comparison" }));
    await screen.findByRole("region", { name: "Retained bond comparison" });
    expect(screen.getByText("Retained selection criteria and membership")).toBeInTheDocument();
    expect(screen.getByText(peer, { exact: true })).toBeInTheDocument();
    expect(screens).toBe(2);
  });

  it("restores saved filters in the same browser scope without issuing a screen request", () => {
    const lookup = vi.fn();
    vi.stubGlobal("fetch", lookup);
    const { unmount } = render(<BondOpportunityResearch savedFiltersScope="researcher-a" />);
    fill("Screen issuer name", "Synthetic");
    fill("Screen currency", "USD");
    fireEvent.click(screen.getByRole("button", { name: "Save filters in this browser" }));
    unmount();
    const other = render(<BondOpportunityResearch savedFiltersScope="researcher-b" />);
    fireEvent.click(screen.getByRole("button", { name: "Restore saved filters" }));
    expect(screen.getByLabelText("Screen issuer name")).toHaveValue("");
    other.unmount();
    render(<BondOpportunityResearch savedFiltersScope="researcher-a" />);
    fireEvent.click(screen.getByRole("button", { name: "Restore saved filters" }));
    expect(screen.getByLabelText("Screen issuer name")).toHaveValue("Synthetic");
    expect(screen.getByLabelText("Screen currency")).toHaveValue("USD");
    expect(lookup).not.toHaveBeenCalled();
  });
});
