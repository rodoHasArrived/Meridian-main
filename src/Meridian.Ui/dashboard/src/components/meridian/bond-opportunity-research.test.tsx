import { fireEvent, render as renderBare, screen, within } from "@testing-library/react";
import type { ReactElement } from "react";
import { MemoryRouter } from "react-router-dom";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { BondComparisonRequest, BondScreeningPage, BondWorkflowRequest } from "@/types/bond-workflow.types";
import { BondOpportunityResearch } from "./bond-opportunity-research";

const render = (ui: ReactElement, at = "/accounting/security-master") => renderBare(<MemoryRouter initialEntries={[at]}>{ui}</MemoryRouter>);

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

  it("uses only the explicitly selected peer observation and preserves cutoffs and original settlement", async () => {
    const requests: BondWorkflowRequest[] = [];
    let saved: BondComparisonRequest | undefined;
    const quote = { observationId: "peer-quote", recordedAtUtc: "2026-01-06T10:00:00Z", contentSha256: "hash",
      input: { observationKey: "peer-price", revision: 2, kind: "Quote", providerId: "synthetic", seriesKey: peer,
        economicDate: "2026-01-05", unit: "PercentOfPar", value: "97.25", sourceName: "Peer source", securityId: peer, currency: "EUR",
        quote: { category: "IndicativeQuote", priceBasis: "Dirty", settlementDate: "2026-01-09", observedAtUtc: "2026-01-05T10:00:00Z" } } };
    vi.stubGlobal("fetch", vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
      const path = String(url);
      if (path.endsWith("/screen")) return Response.json(page);
      if (path.includes("market-observations")) {
        expect(path).toContain(`securityId=${peer}`);
        return Response.json([quote]);
      }
      if (path.endsWith("/workflow")) {
        const request = JSON.parse(String(init?.body)) as BondWorkflowRequest;
        requests.push(request);
        return Response.json(request.securityId === peer && requests.filter((item) => item.securityId === peer).length === 1
          ? { ...calculation(request), isBlocked: true, issues: [{ operation: "Quote", code: "RetainedQuoteUnavailable", reason: "Quote outside cutoff", blocksCalculation: true }] }
          : calculation(request));
      }
      if (path.endsWith("/bond-comparisons")) {
        saved = JSON.parse(String(init?.body)) as BondComparisonRequest;
        return Response.json({ runId: saved.runId, modelVersion: "bond-comparison-v1", context: saved.context,
          isComplete: true, issues: [], bonds: saved.bonds.map(calculation) });
      }
      return new Response(null, { status: 404 });
    }));
    render(<BondOpportunityResearch />);
    await selectResearchPopulation();
    expect(screen.getByText(`Quote input for ${peer}: Missing`)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    expect(requests).toHaveLength(0);
    const peerEvidence = within(screen.getByRole("region", { name: `Market evidence for ${peer}` }));
    fireEvent.click(peerEvidence.getByRole("button", { name: "Load retained market inputs" }));
    expect(await peerEvidence.findByText(/Peer source · revision 2/)).toBeInTheDocument();
    expect(peerEvidence.getByText(/Observed/).querySelector("time")).toHaveAttribute("datetime", "2026-01-05T10:00:00Z");
    fireEvent.click(peerEvidence.getByRole("button", { name: "Use retained quote" }));
    expect(screen.getByText(/Retained observation peer-quote · Peer source · economic date 2026-01-05 · original settlement 2026-01-09/)).toBeInTheDocument();
    fill("Comparison settlement", "2026-01-07");
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    expect(screen.getByText("Choose the nominal or real price basis for each selected comparison bond.")).toBeInTheDocument();
    expect(requests).toHaveLength(0);
    fill(`Quote basis for ${peer}`, "RealClean");
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    await screen.findByText("Comparison coverage is incomplete");
    fireEvent.click(screen.getByRole("button", { name: `Inspect calculation for ${peer}` }));
    expect(screen.getByText(/Quote outside cutoff/)).toBeInTheDocument();
    expect(requests.find((request) => request.securityId === peer)).toMatchObject({
      securityId: peer, cleanPricePer100: null, quoteObservationId: "peer-quote", quoteSettlementDate: "2026-01-09", priceBasis: "RealClean",
      context: { asOf: "2026-01-05T23:59:59Z", knownAt: cutoff, settlementDate: "2026-01-07" }
    });
    expect(screen.getByRole("button", { name: "Retain calculated comparison" })).toBeDisabled();
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    await screen.findByRole("table", { name: /Bond comparison/ });
    await screen.findByRole("button", { name: "Retain calculated comparison" });
    fill("Comparison account ID", "synthetic-account");
    fill("Comparison book ID", "synthetic-book");
    fill("Retained comparison ID", "peer-study");
    fireEvent.click(screen.getByRole("button", { name: "Retain calculated comparison" }));
    await screen.findByRole("region", { name: "Retained bond comparison" });
    expect(saved?.bonds.find((bond) => bond.securityId === peer)).toMatchObject({
      quoteObservationId: "peer-quote", cleanPricePer100: null, quoteSettlementDate: "2026-01-09"
    });
    fill(`Clean quote for ${peer}`, "98.125");
    expect(screen.getByText(`Quote input for ${peer}: Manual assumption (not verified)`)).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    await screen.findByRole("table", { name: /Bond comparison/ });
    expect(requests.filter((request) => request.securityId === peer)[2]).toMatchObject({
      cleanPricePer100: "98.125", quoteObservationId: null, quoteSettlementDate: "2026-01-07"
    });
  });

  it("requires a fresh basis for each observation and clears peer selections on pricing scope changes", async () => {
    const quote = { observationId: "peer-quote", recordedAtUtc: "2026-01-06T10:00:00Z", contentSha256: "hash",
      input: { observationKey: "peer-price", revision: 1, kind: "Quote", providerId: "synthetic", seriesKey: peer,
        economicDate: "2026-01-05", unit: "PercentOfPar", value: "97", sourceName: "Peer source", securityId: peer, currency: "EUR",
        quote: { category: "IndicativeQuote", priceBasis: "Clean", settlementDate: "2026-01-09", observedAtUtc: "2026-01-05T10:00:00Z" } } };
    vi.stubGlobal("fetch", vi.fn(async (url: RequestInfo | URL) =>
      String(url).endsWith("/screen") ? Response.json(page) : Response.json([quote])));
    render(<BondOpportunityResearch />);
    await selectResearchPopulation();
    expect(screen.getByLabelText("Economic date and time (UTC)")).toHaveAttribute("readonly");
    expect(screen.getByLabelText("Knowledge cutoff (UTC, optional)")).toHaveAttribute("readonly");
    let evidence = within(screen.getByRole("region", { name: `Market evidence for ${peer}` }));
    fireEvent.click(evidence.getByRole("button", { name: "Load retained market inputs" }));
    fireEvent.click(await evidence.findByRole("button", { name: "Use retained quote" }));
    fill(`Quote basis for ${peer}`, "NominalClean");
    fireEvent.click(evidence.getByRole("button", { name: "Use retained quote" }));
    expect(screen.getByLabelText(`Quote basis for ${peer}`)).toHaveValue("");
    fill(`Quote basis for ${peer}`, "RealClean");
    fill("Pricing account ID (optional)", "account-a");
    expect(screen.getByText(`Quote input for ${peer}: Missing`)).toBeInTheDocument();
    expect(screen.getByLabelText(`Quote basis for ${peer}`)).toHaveValue("");
    evidence = within(screen.getByRole("region", { name: `Market evidence for ${peer}` }));
    fireEvent.click(evidence.getByRole("button", { name: "Load retained market inputs" }));
    fireEvent.click(await evidence.findByRole("button", { name: "Use retained quote" }));
    fill(`Quote basis for ${peer}`, "NominalClean");
    fill("Pricing ledger book ID (required with account)", "book-a");
    expect(screen.getByText(`Quote input for ${peer}: Missing`)).toBeInTheDocument();
    expect(screen.getByLabelText(`Quote basis for ${peer}`)).toHaveValue("");
  });
});
