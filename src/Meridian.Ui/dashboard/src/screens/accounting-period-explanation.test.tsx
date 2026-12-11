import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import type { ComponentProps } from "react";
import { MemoryRouter } from "react-router-dom";
import { axe } from "jest-axe";
import { AccountingPeriodComparison } from "./accounting-period-comparison";
import type { PostedComparisonQuery, PostedPeriodComparison } from "@/lib/posted-period-comparison-api";
import { postedComparisonOnlyFixture, postedExplanationFixture, POSTED_EXPLANATION_SCOPE as scope } from "@/test/posted-explanation-fixtures";
import { POSTED_EXPLANATION_RETURN_PARAM } from "@/lib/posted-explanation-navigation";

vi.mock("@/lib/table-workbench", async importOriginal => ({
  ...await importOriginal<typeof import("@/lib/table-workbench")>(), loadTableViews: vi.fn().mockResolvedValue([])
}));

const periods = [{ id: scope.periodId, label: "December 2026", statusLabel: "Open" },
  { id: scope.baselinePeriodId, label: "November 2026", statusLabel: "HardClosed" }];
const route = `/accounting/ledger?view=trial-balance&comparison=closing`;
type ComparisonService = NonNullable<ComponentProps<typeof AccountingPeriodComparison>["service"]>;

function renderWorkflow(service: ComparisonService, bookId: string = scope.bookId, initialRoute = route) {
  return render(<MemoryRouter initialEntries={[initialRoute]}><AccountingPeriodComparison bookId={bookId}
    periodId={scope.periodId} periodOptions={periods} service={service} measure="ClosingBalances" /></MemoryRouter>);
}
function syntheticService() {
  return vi.fn().mockImplementation((query: PostedComparisonQuery) => Promise.resolve(query.explainAccountKey ? postedExplanationFixture() : postedComparisonOnlyFixture()));
}
async function openExplanation() {
  const trigger = await screen.findByRole("button", { name: "Explain change for Cash" });
  fireEvent.click(trigger);
  await screen.findByRole("table", { name: "Recorded change drivers" });
  return trigger;
}

it("completes comparison → exact bridge → driver → journal proof and returns keyboard focus", async () => {
  const service = syntheticService();
  const view = renderWorkflow(service);
  const trigger = await openExplanation();
  const heading = screen.getByRole("heading", { name: "Explain change · Cash" });
  expect(heading).toHaveFocus();
  const bridge = screen.getByLabelText("Exact balance bridge");
  expect(bridge).toHaveTextContent("100,000.00 USD");
  expect(bridge).toHaveTextContent("72,700.00 USD");
  expect(bridge).toHaveTextContent("(27,650.00) USD");
  expect(bridge).toHaveTextContent("350.00 USD");
  expect(screen.getByText("Arithmetic reconciled")).toBeInTheDocument();
  expect(screen.getByText("Recorded classification incomplete")).toBeInTheDocument();
  expect(screen.getByText("Independent evidence verification: not performed")).toBeInTheDocument();
  expect(screen.getByText(/5 contributing postings · 1 unclassified · 1 without retained evidence references/)).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Inspect postings for CouponReceived" })).toHaveTextContent("1 posting");
  expect(screen.getByText(/1 identical inherited posting occurs in both closing populations and cancels/)).toBeInTheDocument();
  expect(service).toHaveBeenLastCalledWith(expect.objectContaining({ baselinePeriodId: scope.baselinePeriodId,
    asOf: scope.asOf, expectedPopulationHash: scope.populationHash, explainAccountKey: scope.accountKey, measure: "ClosingBalances" }),
  expect.objectContaining({ allowDevelopmentFallback: false, signal: expect.any(AbortSignal) }));

  await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Inspect postings for CouponReceived" })); });
  const sources = screen.getByRole("table", { name: "Contributing posted entries" });
  expect(within(sources).getAllByRole("row")).toHaveLength(2);
  expect(sources).toHaveTextContent("Synthetic coupon receipts");
  const link = within(sources).getByRole("link", { name: "Open journal and amount proof" });
  const href = new URL(link.getAttribute("href")!, "http://localhost");
  const entry = postedExplanationFixture().explanation!.entries[0];
  expect(href.pathname).toBe("/accounting/journal-entries/detail");
  expect(href.searchParams.get("journalEntryId")).toBe(entry.journalEntryId);
  expect(href.searchParams.get("periodId")).toBe(entry.periodId);
  expect(href.searchParams.get("ledgerBookId")).toBe(scope.bookId);
  expect(href.searchParams.get("fundProfileId")).toBe(scope.fundProfileId);
  fireEvent.click(within(sources).getByText("1 retained reference · posting identity"));
  expect(within(sources).getByText(entry.entryId)).toBeVisible();
  expect(sources).toHaveTextContent("synthetic-evidence-1");
  expect((await axe(view.container)).violations).toEqual([]);
  fireEvent.click(screen.getByRole("button", { name: "Close explanation" }));
  expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  expect(trigger).toHaveFocus();
});

it("exports the full frozen analysis even while a driver filter is selected", async () => {
  const OriginalUrl = URL;
  const create = vi.fn<(blob: Blob) => string>(() => "blob:synthetic-analysis");
  const revoke = vi.fn();
  class DownloadUrl extends OriginalUrl {
    static createObjectURL = create;
    static revokeObjectURL = revoke;
  }
  vi.stubGlobal("URL", DownloadUrl);
  const clicked: HTMLAnchorElement[] = [];
  const click = vi.spyOn(HTMLAnchorElement.prototype, "click").mockImplementation(function (this: HTMLAnchorElement) { clicked.push(this); });
  try {
    renderWorkflow(syntheticService());
    await openExplanation();
    fireEvent.click(screen.getByRole("button", { name: "Inspect postings for CouponReceived" }));
    expect(screen.getByRole("button", { name: "Export selected driver CSV", hidden: true })).toBeEnabled();
    fireEvent.click(screen.getByRole("button", { name: "Export analysis JSON" }));
    await screen.findByText(/Analysis receipt downloaded/);
    expect(clicked[0].download).toBe("posted-balance-explanation-2026-12-09.json");
    const blob = create.mock.calls[0][0] as Blob;
    const contents = await new Promise<string>((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => resolve(String(reader.result));
      reader.onerror = reject;
      reader.readAsText(blob);
    });
    const receipt = JSON.parse(contents);
    expect(receipt.request).toMatchObject({ asOf: scope.asOf, expectedPopulationHash: scope.populationHash, baselinePeriodId: scope.baselinePeriodId });
    expect(receipt.response.explanation.entries).toHaveLength(5);
    expect(receipt.response.explanation.unclassifiedChange).toBe("350");
    expect(receipt.response.explanation.evidenceVerification).toBe("NotPerformed");
    await waitFor(() => expect(revoke).toHaveBeenCalledWith("blob:synthetic-analysis"));
  } finally { click.mockRestore(); vi.unstubAllGlobals(); }
});

it("keeps missing retained metadata explicit without implying independent evidence verification", async () => {
  const response = postedExplanationFixture();
  const entry = response.explanation!.entries[0];
  entry.ruleId = null;
  entry.sourceEventId = null;
  entry.evidenceReferences[0].contentHash = null;
  entry.evidenceReferences[0].reviewStatus = null;
  const service = vi.fn().mockResolvedValueOnce(postedComparisonOnlyFixture()).mockResolvedValue(response);
  renderWorkflow(service);
  await openExplanation();
  await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Inspect postings for CouponReceived" })); });
  const sources = screen.getByRole("table", { name: "Contributing posted entries" });
  fireEvent.click(within(sources).getByText("1 retained reference · posting identity"));
  expect(within(sources).getByText("Rule").nextElementSibling).toHaveTextContent("Not available");
  expect(within(sources).getByText("Source event").nextElementSibling).toHaveTextContent("Not available");
  expect(sources).toHaveTextContent("Content hash: Not available");
  expect(sources).toHaveTextContent("Recorded review: Not available; independent verification not performed here.");
  expect(screen.getByText("Independent evidence verification: not performed")).toBeInTheDocument();
});

it("keeps an old host's missing explanation unavailable and leaves a recovery path", async () => {
  const service = vi.fn().mockResolvedValue(postedComparisonOnlyFixture());
  renderWorkflow(service);
  fireEvent.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
  await screen.findByText(/did not return a supported account explanation/);
  expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Retry explanation" })).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Refresh comparison" })).toBeInTheDocument();
});

it("withholds stale-population amounts and refreshes only when the operator requests it", async () => {
  const stale = postedExplanationFixture();
  stale.populationHash = "d".repeat(64);
  stale.explanation = { ...stale.explanation!, status: "StalePopulation", reason: "Posted evidence changed. Refresh the comparison.",
    populationHash: stale.populationHash, explanationHash: null, priorBalance: null, currentBalance: null, change: null,
    classifiedChange: null, unclassifiedChange: null, reconciliationResidual: null, arithmeticReconciled: false,
    drivers: [], entries: [], totalEntryCount: 0, missingEvidenceCount: 0, unclassifiedEntryCount: 0, cancelledInheritedEntryCount: 0 };
  const service = vi.fn().mockResolvedValueOnce(postedComparisonOnlyFixture()).mockResolvedValueOnce(stale).mockResolvedValue(postedComparisonOnlyFixture());
  renderWorkflow(service);
  fireEvent.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
  await screen.findByText("Posted population changed");
  expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
  expect(service).toHaveBeenCalledTimes(2);
  fireEvent.click(screen.getByRole("button", { name: "Refresh comparison" }));
  await waitFor(() => expect(service).toHaveBeenCalledTimes(3));
  expect(screen.queryByRole("heading", { name: "Explain change · Cash" })).not.toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Closing balances vs prior close" })).toHaveFocus();
});

it("aborts pending explanations and discards late results immediately on a book change", async () => {
  let finish!: (response: PostedPeriodComparison) => void;
  let signal: AbortSignal | undefined;
  const service = vi.fn().mockImplementation((query: PostedComparisonQuery, options: { signal?: AbortSignal }) => {
    if (query.explainAccountKey) {
      signal = options.signal;
      return new Promise<PostedPeriodComparison>(resolve => { finish = resolve; });
    }
    return Promise.resolve({ ...postedComparisonOnlyFixture(), ledgerBookId: query.bookId });
  });
  const view = renderWorkflow(service);
  fireEvent.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
  await waitFor(() => expect(signal).toBeDefined());
  view.rerender(<MemoryRouter initialEntries={[route]}><AccountingPeriodComparison bookId="another-book"
    periodId={scope.periodId} periodOptions={periods} service={service} measure="ClosingBalances" /></MemoryRouter>);
  expect(signal!.aborted).toBe(true);
  expect(screen.queryByRole("heading", { name: "Explain change · Cash" })).not.toBeInTheDocument();
  await act(async () => finish(postedExplanationFixture()));
  expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
});

it("does not let a delayed first-account explanation replace a later selection", async () => {
  let finish!: (response: PostedPeriodComparison) => void;
  const otherKey = "e".repeat(64);
  const base = postedComparisonOnlyFixture();
  base.lines.push({ ...base.lines[0], accountKey: otherKey, accountName: "Cash reserve" });
  const service = vi.fn().mockImplementation((query: PostedComparisonQuery) => {
    if (!query.explainAccountKey) return Promise.resolve(base);
    if (query.explainAccountKey === scope.accountKey) return new Promise<PostedPeriodComparison>(resolve => { finish = resolve; });
    const result = postedExplanationFixture();
    result.lines = base.lines;
    result.explanation!.accountKey = otherKey;
    return Promise.resolve(result);
  });
  renderWorkflow(service);
  fireEvent.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
  await waitFor(() => expect(finish).toBeDefined());
  fireEvent.click(screen.getByRole("button", { name: "Explain change for Cash reserve" }));
  await screen.findByRole("table", { name: "Recorded change drivers" });
  await act(async () => finish(postedExplanationFixture()));
  expect(screen.getByRole("heading", { name: "Explain change · Cash reserve" })).toBeInTheDocument();
  expect(screen.queryByRole("heading", { name: "Explain change · Cash" })).not.toBeInTheDocument();
});

it("shows a 0.001 residual and large decimal operands without calling complete classification reconciled", async () => {
  const response = postedExplanationFixture();
  const explanation = response.explanation!;
  response.currency = "KWD";
  response.lines[0].priorBalance = "9007199254740993.123456789";
  response.lines[0].currentBalance = "9007199254713693.123456789";
  explanation.priorBalance = response.lines[0].priorBalance;
  explanation.currentBalance = response.lines[0].currentBalance;
  explanation.classifiedChange = "-27300.001";
  explanation.unclassifiedChange = "0";
  explanation.reconciliationResidual = "0.001";
  explanation.arithmeticReconciled = false;
  explanation.unclassifiedEntryCount = 0;
  explanation.reason = "The retained activity leaves an explicit reconciliation residual.";
  const formerlyUnknown = explanation.entries.at(-1)!;
  formerlyUnknown.driverKey = "activity:RecordedAdjustment";
  formerlyUnknown.activityType = "RecordedAdjustment";
  formerlyUnknown.currentAmount = "349.999";
  formerlyUnknown.change = "349.999";
  const driver = explanation.drivers.at(-1)!;
  Object.assign(driver, { key: formerlyUnknown.driverKey, label: "RecordedAdjustment", activityType: "RecordedAdjustment",
    isClassified: true, currentAmount: "349.999", change: "349.999" });
  const base = { ...response, explanation: null };
  const service = vi.fn().mockImplementation((query: PostedComparisonQuery) => Promise.resolve(query.explainAccountKey ? response : base));
  renderWorkflow(service);
  await openExplanation();
  const bridge = screen.getByLabelText("Exact balance bridge");
  expect(bridge).toHaveTextContent("9,007,199,254,740,993.123456789 KWD");
  expect(bridge).toHaveTextContent("0.001 KWD");
  expect(screen.getByText("Arithmetic unreconciled")).toBeInTheDocument();
  expect(screen.getByText("Recorded classification complete")).toBeInTheDocument();
  expect(screen.queryByText("Arithmetic reconciled")).not.toBeInTheDocument();
});

it("keeps distinct offsetting unclassified postings visible even when their net change is zero", async () => {
  const response = postedExplanationFixture();
  const explanation = response.explanation!;
  const unknown = explanation.entries.at(-1)!;
  unknown.currentAmount = "500"; unknown.change = "500";
  const offset = { ...unknown, journalEntryId: "00000000-0000-0000-0000-000000000999", entryId: "00000000-0000-0000-0000-000000001999",
    description: "Synthetic offsetting unknown", currentAmount: "-500", change: "-500" };
  explanation.entries.push(offset);
  response.currentJournalIds.push(offset.journalEntryId);
  Object.assign(explanation.drivers.at(-1)!, { currentAmount: "0", change: "0", entryCount: 2, missingEvidenceCount: 2 });
  Object.assign(response.lines[0], { currentDebit: "143000", currentCredit: "70650", currentBalance: "72350", change: "-27650" });
  Object.assign(explanation, { currentBalance: "72350", change: "-27650", unclassifiedChange: "0", totalEntryCount: 6,
    unclassifiedEntryCount: 2, missingEvidenceCount: 2, reason: "Two contributing entries lack retained classification." });
  const service = vi.fn().mockImplementation((query: PostedComparisonQuery) => Promise.resolve(query.explainAccountKey ? response : { ...response, explanation: null }));
  renderWorkflow(service);
  await openExplanation();
  expect(screen.getByText("Recorded classification incomplete")).toBeInTheDocument();
  expect(screen.getByText(/6 contributing postings · 2 unclassified/)).toBeInTheDocument();
  expect(screen.getByRole("button", { name: "Inspect postings for Unclassified posted activity" })).toHaveTextContent("2 postings");
  await act(async () => { fireEvent.click(screen.getByRole("button", { name: "Inspect postings for Unclassified posted activity" })); });
  const entries = screen.getByRole("table", { name: "Contributing posted entries" });
  expect(within(entries).getAllByRole("row")).toHaveLength(3);
  expect(entries).toHaveTextContent("500.00");
  expect(entries).toHaveTextContent("(500.00)");
});

it("refuses a response whose policy or hidden dimension scope differs from the displayed comparison", async () => {
  const response = postedExplanationFixture();
  response.dimensions = { entityId: "an-unrequested-subset" };
  const service = vi.fn().mockResolvedValueOnce(postedComparisonOnlyFixture()).mockResolvedValue(response);
  renderWorkflow(service);
  fireEvent.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
  await screen.findByText(/does not match the displayed account, denomination, or accounting policy/);
  expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
});

it.each(["name", "type", "security", "legacy-symbol", "financial-account", "row-dimensions"])(
  "refuses a returned %s identity substitution despite matching key, population and balances", async field => {
    const response = postedExplanationFixture();
    const row = response.lines[0];
    if (field === "name") row.accountName = "Other cash";
    if (field === "type") row.accountType = "Liability";
    if (field === "security") {
      row.securityId = "a1111111-aaaa-bbbb-cccc-111111111111";
      response.explanation!.entries.forEach(entry => { entry.securityId = row.securityId!; });
    }
    if (field === "legacy-symbol") {
      row.symbol = "OTHER";
      response.explanation!.entries.forEach(entry => { entry.symbol = row.symbol; });
    }
    if (field === "financial-account") {
      row.financialAccountId = "another-cash-account";
      response.explanation!.entries.forEach(entry => { entry.financialAccountId = row.financialAccountId; });
    }
    if (field === "row-dimensions") row.dimensions = { entityId: "another-entity" };
    const service = vi.fn().mockResolvedValueOnce(postedComparisonOnlyFixture()).mockResolvedValue(response);
    renderWorkflow(service);
    fireEvent.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
    await screen.findByText(/does not match the displayed account, denomination, or accounting policy/);
    expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
  }
);

it("retains one canonical security across displayed and returned ticker changes", async () => {
  const baseline = postedComparisonOnlyFixture();
  const response = postedExplanationFixture();
  const securityId = "a1111111-aaaa-bbbb-cccc-111111111111";
  baseline.lines[0].securityId = securityId;
  baseline.lines[0].symbol = "OLD";
  response.lines[0].securityId = securityId.toUpperCase();
  response.lines[0].symbol = "NEW";
  response.lines[0].financialAccountId = "SYNTHETIC-USD-CASH";
  response.explanation!.entries.forEach(entry => { entry.securityId = securityId; entry.symbol = "OLD"; });
  const service = vi.fn().mockResolvedValueOnce(baseline).mockResolvedValue(response);
  renderWorkflow(service);
  await openExplanation();
  expect(screen.getByLabelText("Exact balance bridge")).toBeInTheDocument();
});

it("does not render or export an internally inconsistent bridge even when the server declares it reconciled", async () => {
  const malformed = postedExplanationFixture();
  malformed.explanation!.classifiedChange = "999";
  const service = vi.fn().mockResolvedValueOnce(postedComparisonOnlyFixture()).mockResolvedValue(malformed);
  renderWorkflow(service);
  fireEvent.click(await screen.findByRole("button", { name: "Explain change for Cash" }));
  await screen.findByText(/inconsistent exact bridge arithmetic/);
  expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
  expect(screen.queryByText("Arithmetic reconciled")).not.toBeInTheDocument();
});

it("reopens the same account and resolved source cut after following a journal, including dimensions", async () => {
  const scopedResponse = () => ({ ...postedExplanationFixture(), dimensions: { entityId: "entity-a" } });
  const service = vi.fn().mockImplementation((query: PostedComparisonQuery) => Promise.resolve(query.explainAccountKey
    ? scopedResponse() : { ...scopedResponse(), explanation: null }));
  const view = renderWorkflow(service, scope.bookId, `${route}&dimensionEntityId=entity-a`);
  await openExplanation();
  const journal = new URL(screen.getAllByRole("link", { name: "Open journal and amount proof" })[0].getAttribute("href")!, "http://localhost");
  const returnPath = journal.searchParams.get(POSTED_EXPLANATION_RETURN_PARAM)!;
  const pinned = new URL(returnPath, "http://localhost");
  expect(pinned.pathname).toBe("/accounting/ledger");
  expect(Object.fromEntries(pinned.searchParams)).toMatchObject({ ledgerBookId: scope.bookId,
    periodId: scope.periodId, baselinePeriodId: scope.baselinePeriodId, asOf: scope.asOf,
    comparison: "closing", view: "trial-balance", accountingBasis: "Primary", dimensionEntityId: "entity-a",
    explainAccountKey: scope.accountKey, expectedPopulationHash: scope.populationHash });
  view.unmount();
  service.mockClear();
  renderWorkflow(service, scope.bookId, returnPath);
  await screen.findByRole("table", { name: "Recorded change drivers" });
  expect(screen.getByRole("heading", { name: "Explain change · Cash" })).toBeInTheDocument();
  expect(service).toHaveBeenCalledTimes(2);
  for (const [query] of service.mock.calls) expect(query).toMatchObject({ asOf: scope.asOf,
    baselinePeriodId: scope.baselinePeriodId, dimensions: { dimensionEntityId: "entity-a" } });
  expect(service.mock.calls[1][0]).toMatchObject({ explainAccountKey: scope.accountKey, expectedPopulationHash: scope.populationHash });
  fireEvent.click(screen.getByRole("button", { name: "Close explanation" }));
  await waitFor(() => expect(screen.queryByRole("heading", { name: "Explain change · Cash" })).not.toBeInTheDocument());
});

it("requires explicit refresh when retained source content changes while the operator inspects a journal", async () => {
  const service = syntheticService();
  const view = renderWorkflow(service);
  await openExplanation();
  const journal = new URL(screen.getAllByRole("link", { name: "Open journal and amount proof" })[0].getAttribute("href")!, "http://localhost");
  const returnPath = journal.searchParams.get(POSTED_EXPLANATION_RETURN_PARAM)!;
  view.unmount();
  service.mockClear();
  service.mockImplementation(() => Promise.resolve({ ...postedComparisonOnlyFixture(), populationHash: "d".repeat(64) }));
  renderWorkflow(service, scope.bookId, returnPath);
  await screen.findByText("Posted population changed");
  expect(screen.queryByRole("table", { name: "Posted closing balance comparison" })).not.toBeInTheDocument();
  expect(screen.queryByLabelText("Exact balance bridge")).not.toBeInTheDocument();
  expect(screen.queryByRole("button", { name: "Export analysis JSON" })).not.toBeInTheDocument();
  expect(service).toHaveBeenCalledTimes(1);
  fireEvent.click(screen.getByRole("button", { name: "Refresh comparison" }));
  await screen.findByRole("button", { name: "Explain change for Cash" });
  expect(service).toHaveBeenCalledTimes(2);
  expect(service.mock.calls[1][0]).toMatchObject({ asOf: scope.asOf, baselinePeriodId: scope.baselinePeriodId });
  expect(screen.queryByRole("heading", { name: "Explain change · Cash" })).not.toBeInTheDocument();
});
