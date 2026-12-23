import { fireEvent, render as renderBare, screen, within } from "@testing-library/react";
import type { ReactElement } from "react";
import { MemoryRouter } from "react-router-dom";
import { axe } from "jest-axe";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { shiftDecimalPoint } from "@/lib/bond-decimal-format";
import type { BondOpportunityMonitor, BondOpportunityReading, BondOpportunityRequest, BondOpportunityResult, BondOpportunityRow } from "@/types/bond-opportunity.types";
import type { BondWorkflowRequest } from "@/types/bond-workflow.types";
import { BondOpportunityResearch } from "./bond-opportunity-research";

const render = (ui: ReactElement, at = "/accounting/security-master") => renderBare(<MemoryRouter initialEntries={[at]}>{ui}</MemoryRouter>);

const alpha = "b6a60a37-a6a3-4b1c-b31a-cb241386357c";
const beta = "c55bc569-ab5c-4f97-9970-987533cecc03";
const split = "0c5f3f6e-6d0e-4f34-9b7f-0c1c0f3e9a11";
const cutoff = "2026-01-02T10:00:00.000Z";

const reading = (bond: string, price: string, ytw: string | null, outcome: BondOpportunityReading["outcome"], source = "Synthetic source"): BondOpportunityReading => ({
  quote: { observationId: `quote-${bond}-${price}`, recordedAtUtc: cutoff, contentSha256: "hash", input: {
    observationKey: `key-${price}`, revision: 1, kind: "Quote", providerId: source, seriesKey: "bond-quote", economicDate: "2026-01-01", unit: "PercentOfPar",
    value: price, sourceName: source, securityId: bond, currency: "USD",
    quote: { category: "IndicativeQuote", priceBasis: "Clean", settlementDate: "2026-01-05" } } },
  quotedAtUtc: cutoff, yieldBasis: "AnnualEffective", outcome, criteria: [], inputs: [],
  metrics: [{ metric: "YieldToWorst", value: ytw }, { metric: "Duration", value: null, reason: "A retained discount curve is required" }]
});
const row = (securityId: string, displayName: string, over: Partial<BondOpportunityRow>): BondOpportunityRow => ({
  securityId, displayName, primaryIdentifier: displayName, issuerName: "Issuer", currency: "USD", maturityDate: "2028-01-01", couponKind: "Fixed",
  isCallable: false, termsVersion: 9, ratings: [], status: "Qualifies", statusReason: null, shortlisted: true, restrictions: [],
  rank: { group: "USD · contractual cash flows", position: 1, outOf: 2, value: null, reason: null }, readings: [], ...over
});
const priced = (request: BondOpportunityRequest): BondOpportunityResult => ({
  // The server writes a UTC instant with an explicit zero offset, not the "Z" the form sent.
  modelVersion: "bond-opportunity-screen-v1", request: { ...request, terms: { ...request.terms, knownAtUtc: request.terms.knownAtUtc.replace(/Z$/, "+00:00") } }, economicAsOf: "2026-01-01T23:59:59+00:00", contentSha256: "a".repeat(64), termsGaps: [],
  coverage: [{ status: "Qualifies", cause: "Meets every criterion", bonds: 2 }, { status: "DependsOnQuote", cause: "It meets the criteria on one retained quote and fails on another", bonds: 1 }],
  limitations: ["It is not a recommendation."],
  rows: [
    row(beta, "SYN 5 28", { readings: [reading(beta, "97", "0.066512", "Met")] }),
    row(alpha, "SYN 5 28", { readings: [reading(alpha, "98", "0.060922", "Met")], rank: { group: "USD · contractual cash flows", position: 2, outOf: 2, value: "0.060922", reason: null } }),
    row(split, "SPLIT 5 28", { status: "DependsOnQuote", shortlisted: false, statusReason: "It meets the criteria on one retained quote and fails on another",
      rank: { group: null, position: null, outOf: null, value: null, reason: "Not on the shortlist" },
      readings: [reading(split, "98", "0.060922", "Met", "Source A"), reading(split, "101", "0.044663", "NotMet", "Source B")] })
  ]
});

function fill(label: string, value: string) {
  fireEvent.change(screen.getByLabelText(label), { target: { value } });
}

describe("Priced bond screen", () => {
  const posted: Array<{ path: string; body: unknown }> = [];
  let failSave = false;
  let monitor: BondOpportunityMonitor | undefined;

  beforeEach(() => {
    posted.length = 0;
    failSave = false;
    monitor = undefined;
    let saved: { studyId: string; name: string; savedAtUtc: string; savedBy: string; result: BondOpportunityResult } | undefined;
    vi.stubGlobal("fetch", vi.fn(async (url: RequestInfo | URL, init?: RequestInit) => {
      const path = String(url);
      const body = init?.body ? JSON.parse(String(init.body)) : null;
      if (body) posted.push({ path, body });
      if (path.endsWith("/bonds/screen")) return Response.json({ rows: [], nextCursor: null, gaps: [], sourcePagesRead: 1, referenceKnowledgeTimeVerified: false, limitations: [] });
      if (path.endsWith("/opportunities/screen")) return Response.json(priced(body));
      if (path.endsWith("/studies") && body) {
        if (failSave) return Response.json({ error: "The retained evidence changed since you reviewed this result. Run the screen again before saving it." }, { status: 409 });
        saved = { studyId: "study-1", name: body.name, savedAtUtc: cutoff, savedBy: "operator", result: priced(body.request) };
        return Response.json(saved);
      }
      if (path.endsWith("/recheck")) return Response.json({ study: null, result: priced(saved!.result.request), joined: [], unresolved: [{ securityId: alpha, displayName: "SYN 5 28", reasons: ["It has no usable quote now."] }],
        left: [{ securityId: beta, displayName: "SYN 5 28", reasons: ["Yield to worst: met at 6.651% → not met at 3.944%."] }] });
      if (path.endsWith("/monitor") || path.endsWith("/monitor/review")) {
        if (body?.enabled) monitor = { studyId: "study-1", studyName: "S", enabled: true, enabledBy: "operator", enabledAtUtc: cutoff, runsAwaitingReview: 0, runs: [] };
        if (body?.throughUtc) monitor = { ...monitor!, runsAwaitingReview: 0, reviewedThroughUtc: body.throughUtc, reviewedBy: "operator" };
        return monitor ? Response.json(monitor) : new Response(null, { status: 404 });
      }
      if (path.endsWith("/bond-holdings/overlap")) return Response.json({ accountId: "acct", holdingsAsOf: "2025-12-31", holdingsBatchId: "b", holdingsContentHash: "h",
        notes: ["Issuers are matched on the exact recorded name."], rows: [
          { securityId: beta, currency: "USD", issuerName: "Issuer", held: { securityId: beta, displayName: "SYN", currency: "USD", currentFace: "100000" },
            sameIssuer: [{ securityId: "s", displayName: "SYN 6 30", currency: "USD", currentFace: "-50000" }], issuerShare: "0.75", issuerShareReason: null, reachesIssuerLimit: true },
          { securityId: alpha, currency: "USD", issuerName: null, held: null, sameIssuer: [], issuerShare: null, issuerShareReason: "The candidate's issuer is not recorded", reachesIssuerLimit: false }] });
      if (path.endsWith("/studies/study-1")) return Response.json(saved);
      if (path.endsWith("/studies")) return Response.json({ unreadableStudies: 1, studies: saved ? [{ monitored: monitor?.enabled ?? false, runsAwaitingReview: monitor?.runsAwaitingReview ?? 0, studyId: saved.studyId, name: saved.name, savedAtUtc: cutoff, savedBy: "operator", asOf: "2026-01-01", bonds: 3, shortlisted: 2 }] : [] });
      if (path.endsWith("/workflow")) return Response.json({ securityId: body.securityId, context: body.context, currency: "USD", modelVersion: "bond-workflow-v3", originalFace: body.originalFace,
        totalCash: "9700", yield: "0.06", cashFlows: [], metrics: [], issues: [], inputs: [], isBlocked: false, request: body });
      return new Response(null, { status: 404 });
    }));
  });
  afterEach(() => { vi.unstubAllGlobals(); });

  async function screenTerms() {
    fill("Economic date (UTC)", "2026-01-01");
    fill("Screen knowledge cutoff (UTC)", cutoff.slice(0, -1));
    fireEvent.click(screen.getByRole("button", { name: "Screen comparison bonds" }));
    await screen.findByRole("region", { name: "Price and order matching bonds" });
  }
  async function price() {
    fireEvent.click(screen.getByRole("button", { name: "Price and order bonds" }));
    return within(await screen.findByRole("region", { name: "Priced bond screen" }));
  }

  it("sends typed percentages as exact fractions and shows every source without choosing one", async () => {
    const { container } = render(<BondOpportunityResearch />);
    await screenTerms();
    fill("Minimum yield to worst (%)", "5.1");
    fill("Maximum duration (years)", "3");
    fill("Your funding rate (%, optional)", "4.05");
    fill("Funding currency", "usd");
    fill("Issuers to exclude (one per line)", "Acme, Inc.\n\nOther plc");
    const result = await price();
    expect(posted.at(-1)!.body).toMatchObject({
      terms: { asOf: "2026-01-01", knownAtUtc: cutoff }, settlementDate: "2026-01-01",
      criteria: [{ metric: "YieldToWorst", minimum: "0.051", maximum: null }, { metric: "Duration", minimum: null, maximum: "3" }],
      funding: { annualEffectiveRate: "0.0405", currency: "USD" }, excludedIssuers: ["Acme, Inc.", "Other plc"], missingData: "Exclude"
    });
    expect(result.getByText("2 of 3 matching bonds shortlisted, ordered by yield to worst within each currency and cash-flow basis.")).toBeInTheDocument();
    expect(result.getAllByText("6.092%")).toHaveLength(2);
    expect(result.getByText("4.466%")).toBeInTheDocument();
    expect(result.getByText("Depends on the quote")).toBeInTheDocument();
    expect(result.getAllByText("Not available").length).toBeGreaterThan(0);
    expect((await axe(container)).violations).toEqual([]);
  });

  it("drops results that no longer match the form or the terms behind them", async () => {
    render(<BondOpportunityResearch />);
    await screenTerms();
    await price();
    fill("Oldest quote to accept (days)", "3");
    expect(screen.queryByRole("region", { name: "Priced bond screen" })).toBeNull();
    fill("Screen issuer name", "Changed");
    expect(screen.queryByRole("region", { name: "Price and order matching bonds" })).toBeNull();
  });

  it("refuses an ambiguous form before asking the server", async () => {
    render(<BondOpportunityResearch />);
    await screenTerms();
    const before = posted.length;
    fill("Minimum yield over funding (%)", "1");
    fireEvent.click(screen.getByRole("button", { name: "Price and order bonds" }));
    expect(screen.getByRole("alert")).toHaveTextContent("Yield over funding needs your funding rate.");
    expect(posted).toHaveLength(before);
  });

  it("carries the reviewed dates and quotes into the comparison and leaves a disputed quote to the researcher", async () => {
    render(<BondOpportunityResearch />);
    await screenTerms();
    fill("Settlement for every bond", "2026-01-05");
    const result = await price();
    fireEvent.click(result.getByRole("checkbox", { name: new RegExp(beta) }));
    fireEvent.click(result.getByRole("checkbox", { name: new RegExp(alpha) }));
    fireEvent.click(result.getByRole("button", { name: "Compare selected bonds on these quotes" }));
    fireEvent.click(screen.getByRole("button", { name: "Calculate purchase and comparison" }));
    await screen.findByRole("table", { name: /Bond comparison/ });
    const requests = posted.filter((call) => call.path.endsWith("/workflow")).map((call) => call.body as BondWorkflowRequest);
    expect(requests.map((request) => [request.securityId, request.quoteObservationId, request.cleanPricePer100])).toEqual([
      [beta, `quote-${beta}-97`, null], [alpha, `quote-${alpha}-98`, null]]);
    expect(requests[0].context).toEqual({ asOf: "2026-01-01T23:59:59Z", settlementDate: "2026-01-05", knownAt: cutoff });

    fireEvent.click(result.getByRole("checkbox", { name: new RegExp(split) }));
    fireEvent.click(result.getByRole("button", { name: "Compare selected bonds on these quotes" }));
    expect(screen.getByText("Quote input for SPLIT 5 28: Missing")).toBeInTheDocument();
  });

  it("saves the reviewed result, reopens it and explains what a recheck changed", async () => {
    render(<BondOpportunityResearch />);
    fireEvent.click(screen.getByRole("button", { name: "Show saved studies" }));
    expect(await screen.findByText("No study is saved yet. Price a screen above, then save it.")).toBeInTheDocument();
    expect(screen.getByText("1 saved study failed verification and cannot be opened.")).toBeInTheDocument();
    await screenTerms();
    await price();
    fill("Study name", "Two-year carry");
    fireEvent.click(screen.getByRole("button", { name: "Save study" }));
    expect(await screen.findByText(/Saved “Two-year carry”/)).toBeInTheDocument();
    expect(posted.at(-1)!.body).toMatchObject({ name: "Two-year carry", expectedContentSha256: "a".repeat(64) });

    fireEvent.click(await screen.findByRole("button", { name: /Open study Two-year carry/ }));
    expect(await screen.findByRole("region", { name: "Retained study" })).toBeInTheDocument();
    fill("Recheck as of", "2026-01-10");
    fill("Recheck settlement", "2026-01-12");
    fireEvent.click(screen.getByRole("button", { name: "Recheck the same criteria" }));
    const changes = within(await screen.findByRole("region", { name: "Changes since the study" }));
    expect(posted.at(-1)!.body).toMatchObject({ asOf: "2026-01-10", settlementDate: "2026-01-12" });
    expect(changes.getByText("Yield to worst: met at 6.651% → not met at 3.944%.")).toBeInTheDocument();
    expect(changes.getByText("Can no longer be judged (1)")).toBeInTheDocument();
    expect(changes.getByText("No bond newly qualifies.")).toBeInTheDocument();
  });

  it("shows what an account already holds, and an unknown share as unknown", async () => {
    render(<BondOpportunityResearch />);
    await screenTerms();
    const result = await price();
    fireEvent.click(result.getByRole("button", { name: "Compare with holdings", hidden: true }));
    expect(screen.getByText("Enter the account and its ledger book.")).toBeInTheDocument();
    fill("Holdings account ID", "acct");
    fill("Holdings ledger book ID", "book");
    fill("Flag issuers at or above (%, optional)", "7.5");
    fireEvent.click(result.getByRole("button", { name: "Compare with holdings", hidden: true }));
    expect(await result.findByText("Holds 100,000 USD face")).toBeInTheDocument();
    expect(posted.at(-1)).toMatchObject({ path: "/api/ledger/books/book/accounts/acct/bond-holdings/overlap",
      body: { asOf: "2026-01-01", securityIds: [beta, alpha, split], issuerLimit: "0.075" } });
    expect(result.getByText("At issuer limit")).toBeInTheDocument();
    expect(result.getByText("Same issuer: SYN 6 30, -50,000 USD")).toBeInTheDocument();
    expect(result.getByText("Issuer is 75% of USD bond face")).toBeInTheDocument();
    expect(result.getByText("Issuer share not available: The candidate's issuer is not recorded")).toBeInTheDocument();
    fill("Holdings account ID", "another");
    expect(result.queryByText("Holds 100,000 USD face")).toBeNull();
  });

  it("schedules a study, opens from the inbox link and clears what was reviewed", async () => {
    const first = render(<BondOpportunityResearch />);
    await screenTerms();
    await price();
    fill("Study name", "Two-year carry");
    fireEvent.click(screen.getByRole("button", { name: "Save study" }));
    await screen.findByText(/Saved “/);
    // Saving loads the list by itself, which also renames "Show saved studies", so there is nothing to click first.
    fireEvent.click(await screen.findByRole("button", { name: /Open study/ }));
    fireEvent.click(await screen.findByRole("button", { name: "Recheck every weekday" }));
    expect(await screen.findByText("No recheck has run yet.")).toBeInTheDocument();
    expect(await screen.findByText("Rechecked weekdays")).toBeInTheDocument();
    first.unmount();

    monitor = { ...monitor!, runsAwaitingReview: 1, runs: [
      { ranAtUtc: "2026-01-06T12:00:00+00:00", asOf: "2026-01-05", settlementDate: "2026-01-06", shortlisted: 1, joined: [], unresolved: [], needsReview: true,
        left: [{ securityId: beta, displayName: "SYN 5 28", reasons: ["Yield to worst: met at 6.651% → not met at 3.944%."] }] },
      { ranAtUtc: "2026-01-03T12:00:00+00:00", asOf: "2026-01-02", settlementDate: "2026-01-05", shortlisted: 2, joined: [], left: [], unresolved: [], needsReview: false }] };
    const { container } = render(<BondOpportunityResearch />, "/accounting/security-master#saved-bond-studies");
    expect(await screen.findByText("1 recheck to review")).toBeInTheDocument();
    expect(screen.getByRole("region", { name: "Saved bond studies" })).toHaveFocus();
    fireEvent.click(screen.getByRole("button", { name: /Open study/ }));
    const schedule = within(await screen.findByRole("region", { name: "Scheduled recheck" }));
    expect(await schedule.findByText("Yield to worst: met at 6.651% → not met at 3.944%.")).toBeInTheDocument();
    expect((await axe(container)).violations).toEqual([]);
    fireEvent.click(schedule.getByRole("button", { name: "Mark reviewed" }));
    await vi.waitFor(() => expect(screen.queryByText("1 recheck to review")).toBeNull());
    expect(posted.at(-1)).toMatchObject({ path: expect.stringMatching(/monitor\/review$/), body: { throughUtc: "2026-01-06T12:00:00+00:00" } });
    expect(schedule.queryByRole("button", { name: "Mark reviewed" })).toBeNull();
  });

  it("says why a study was not saved when its evidence changed", async () => {
    failSave = true;
    render(<BondOpportunityResearch />);
    await screenTerms();
    await price();
    fill("Study name", "Late");
    fireEvent.click(screen.getByRole("button", { name: "Save study" }));
    expect(await screen.findByRole("alert")).toHaveTextContent(/changed since you reviewed/);
    expect(screen.queryByText(/Saved “/)).toBeNull();
  });

  it.each([["5.1", -2, "0.051"], ["-0.25", -2, "-0.0025"], ["100", -2, "1"], [".5", -2, "0.005"], ["0", -2, "0"], ["0.0405", 2, "4.05"], ["12345678901234567.89", -2, "123456789012345.6789"]])(
    "moves the point of %s by %i exactly", (value, places, expected) => { expect(shiftDecimalPoint(value, places)).toBe(expected); });
});
