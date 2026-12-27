// @vitest-environment node
import { getJson } from "@/lib/api";
import { getPostedPeriodComparison, postedExplanationQuery, serializePostedExplanationReceipt, type PostedPeriodComparison } from "./posted-period-comparison-api";
import { postedComparisonOnlyFixture, postedExplanationFixture, POSTED_EXPLANATION_SCOPE } from "@/test/posted-explanation-fixtures";

vi.mock("@/lib/api", () => ({ getJson: vi.fn() }));

function response(): PostedPeriodComparison {
  return {
    status: "Ready", reason: null, generatedAt: "2026-11-11T00:00:00Z", asOf: "2026-11-11", ledgerBookId: "book-a", fundProfileId: "fund-a", bookName: "Primary", accountingBasis: "Primary", currency: "USD", accountingPolicyId: "policy", accountingPolicyVersion: "1",
    current: { periodId: "current", label: "Current", periodStart: "2026-11-01", periodEnd: "2026-11-30", rangeStart: "2026-11-01", rangeEnd: "2026-11-11", isPartial: true, status: "Open" },
    baseline: { periodId: "prior", label: "Prior", periodStart: "2026-10-01", periodEnd: "2026-10-31", rangeStart: "2026-10-01", rangeEnd: "2026-10-11", isPartial: true, status: "HardClosed" },
    lines: [{ accountKey: "cash", accountName: "Cash", accountType: "Asset", symbol: null, financialAccountId: null, currentDebit: "9007199254740993.123456789", currentCredit: "0", currentBalance: "9007199254740993.123456789", priorDebit: "0", priorCredit: "0", priorBalance: "0", change: "9007199254740993.123456789", percentChange: null, dimensions: null }],
    currentJournalIds: ["journal-a"], baselineJournalIds: [], populationHash: "source-cut-a", dimensions: null
  };
}

it("keeps exact decimal strings and sends the complete requested source scope without development fallback", async () => {
  vi.mocked(getJson).mockResolvedValue({ ...response(), dimensions: { entityId: "entity-a", accountId: "account-a" } });
  const signal = new AbortController().signal;
  const result = await getPostedPeriodComparison({ bookId: "book-a", periodId: "current", baselinePeriodId: "prior", asOf: "2026-11-11", dimensions: { entityId: "entity-a", accountId: "account-a" } }, { signal, allowDevelopmentFallback: true });
  expect(result.lines[0].currentBalance).toBe("9007199254740993.123456789");
  const [path, options] = vi.mocked(getJson).mock.calls.at(-1)!;
  const url = new URL(path, "http://localhost");
  expect(url.pathname).toBe("/api/ledger/books/book-a/periods/current/comparison");
  expect(url.searchParams.get("entityId")).toBe("entity-a");
  expect(url.searchParams.get("accountId")).toBe("account-a");
  expect(url.searchParams.get("baselinePeriodId")).toBe("prior");
  expect(options).toEqual({ signal, allowDevelopmentFallback: false });
});

it("refuses a comparison for another book or selected baseline", async () => {
  vi.mocked(getJson).mockResolvedValue({ ...response(), ledgerBookId: "foreign-book" });
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current" })).rejects.toThrow("does not match");
  vi.mocked(getJson).mockResolvedValue(response());
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current", baselinePeriodId: "other-baseline" })).rejects.toThrow("does not match");
});

it("refuses numeric JSON amounts or a missing source cut rather than rounding or claiming comparison readiness", async () => {
  const numeric = response();
  (numeric.lines[0] as unknown as { currentBalance: number }).currentBalance = 9007199254740992;
  vi.mocked(getJson).mockResolvedValue(numeric);
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current" })).rejects.toThrow("exact amount");
  vi.mocked(getJson).mockResolvedValue({ ...response(), populationHash: "" });
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current" })).rejects.toThrow("retained population");
});

it("does not display an unfiltered population under a selected dimension", async () => {
  vi.mocked(getJson).mockResolvedValue(response());
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current", dimensions: { entityId: "selected-entity" } })).rejects.toThrow("dimension scope");
});

it("validates supported dimension aliases and does not accept an old as-of cutoff", async () => {
  vi.mocked(getJson).mockResolvedValue({ ...response(), dimensions: { fundId: "fund-a", bookId: "dimension-book", externalGlDimensions: { department: "treasury" } } });
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current", asOf: "2026-11-11", dimensions: { fundProfileId: "fund-a", ledgerBookDimensionId: "dimension-book", externalGlDimensionKey: "department", externalGlDimensionValue: "treasury" } })).resolves.toEqual(expect.objectContaining({ status: "Ready" }));
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current", asOf: "2026-11-12" })).rejects.toThrow("as-of cutoff");
});

it("requests closing balances by name and refuses a host that answers with movements", async () => {
  vi.mocked(getJson).mockResolvedValue({ ...response(), measure: "ClosingBalances" });
  await getPostedPeriodComparison({ bookId: "book-a", periodId: "current", measure: "ClosingBalances" });
  expect(new URL(vi.mocked(getJson).mock.calls.at(-1)![0], "http://localhost").searchParams.get("measure")).toBe("ClosingBalances");

  // An older host ignores the parameter and answers with movements (no measure field).
  vi.mocked(getJson).mockResolvedValue(response());
  await expect(getPostedPeriodComparison({ bookId: "book-a", periodId: "current", measure: "ClosingBalances" }))
    .rejects.toThrow("does not match the requested measure");

  // A plain movements request sends no measure and accepts a response without one.
  vi.mocked(getJson).mockResolvedValue(response());
  await getPostedPeriodComparison({ bookId: "book-a", periodId: "current" });
  expect(new URL(vi.mocked(getJson).mock.calls.at(-1)![0], "http://localhost").searchParams.has("measure")).toBe(false);
});

describe("population-bound posted explanations", () => {
  const query = () => postedExplanationQuery(postedComparisonOnlyFixture(), POSTED_EXPLANATION_SCOPE.accountKey);

  it("pins the resolved baseline, exact cutoff, measure and population without a development fallback", async () => {
    const response = postedExplanationFixture();
    response.dimensions = { entityId: "entity-a" };
    vi.mocked(getJson).mockResolvedValue(response);
    const request = postedExplanationQuery(response, POSTED_EXPLANATION_SCOPE.accountKey, { entityId: "entity-a" });
    const result = await getPostedPeriodComparison(request, { allowDevelopmentFallback: true });
    const [path, options] = vi.mocked(getJson).mock.calls.at(-1)!;
    const params = new URL(path, "http://localhost").searchParams;
    expect(params.get("explainAccountKey")).toBe(POSTED_EXPLANATION_SCOPE.accountKey);
    expect(params.get("expectedPopulationHash")).toBe(POSTED_EXPLANATION_SCOPE.populationHash);
    expect(params.get("baselinePeriodId")).toBe(POSTED_EXPLANATION_SCOPE.baselinePeriodId);
    expect(params.get("asOf")).toBe(POSTED_EXPLANATION_SCOPE.asOf);
    expect(params.get("entityId")).toBe("entity-a");
    expect(params.get("measure")).toBe("ClosingBalances");
    expect(options).toMatchObject({ allowDevelopmentFallback: false });
    expect(result.explanation).toMatchObject({ arithmeticReconciled: true, status: "Incomplete", unclassifiedChange: "350", evidenceVerification: "NotPerformed" });
  });

  it("refuses unpaired or noncanonical explanation identity before requesting data", async () => {
    vi.mocked(getJson).mockClear();
    await expect(getPostedPeriodComparison({ ...query(), expectedPopulationHash: undefined })).rejects.toThrow("both");
    await expect(getPostedPeriodComparison({ ...query(), explainAccountKey: undefined })).rejects.toThrow("both");
    await expect(getPostedPeriodComparison({ ...query(), explainAccountKey: "display-name-is-not-identity" })).rejects.toThrow("canonical");
    await expect(getPostedPeriodComparison({ ...query(), explainAccountKey: "", expectedPopulationHash: "" })).rejects.toThrow("canonical");
    expect(getJson).not.toHaveBeenCalled();
  });

  it("reports an older host's absent explanation instead of treating its comparison as proof", async () => {
    vi.mocked(getJson).mockResolvedValue(postedComparisonOnlyFixture());
    await expect(getPostedPeriodComparison(query())).rejects.toThrow("did not return a supported account explanation");
  });

  it.each([
    ["account", (response: PostedPeriodComparison) => { response.explanation!.accountKey = "d".repeat(64); }],
    ["measure", (response: PostedPeriodComparison) => { response.explanation!.measure = "Movements"; }],
    ["population", (response: PostedPeriodComparison) => { response.populationHash = "d".repeat(64); }],
    ["explanation population", (response: PostedPeriodComparison) => { response.explanation!.populationHash = "d".repeat(64); }],
    ["amount", (response: PostedPeriodComparison) => { response.explanation!.currentBalance = "72701"; }],
    ["source coverage", (response: PostedPeriodComparison) => { response.explanation!.entries.pop(); }],
    ["foreign journal", (response: PostedPeriodComparison) => { response.explanation!.entries[0].journalEntryId = "foreign-journal"; }],
    ["foreign instrument", (response: PostedPeriodComparison) => { response.explanation!.entries[0].securityId = "foreign-security"; }],
    ["foreign financial account", (response: PostedPeriodComparison) => { response.explanation!.entries[0].financialAccountId = "foreign-account"; }],
    ["foreign legacy symbol", (response: PostedPeriodComparison) => { response.explanation!.entries[0].symbol = "OTHER"; }],
    ["wrong contribution side", (response: PostedPeriodComparison) => {
      response.currentJournalIds = response.currentJournalIds.filter(id => id !== response.explanation!.entries[0].journalEntryId);
      response.baselineJournalIds.push(response.explanation!.entries[0].journalEntryId);
    }],
    ["future source", (response: PostedPeriodComparison) => { response.explanation!.entries[0].recordedAtUtc = "2027-01-01T00:00:00Z"; }],
    ["driver identity", (response: PostedPeriodComparison) => { response.explanation!.entries[0].driverKey = "unknown-driver"; }],
    ["duplicate drivers", (response: PostedPeriodComparison) => { response.explanation!.drivers.push(response.explanation!.drivers[0]); }],
    ["false reconciliation", (response: PostedPeriodComparison) => { response.explanation!.reconciliationResidual = "0.001"; }],
    ["posting arithmetic", (response: PostedPeriodComparison) => { response.explanation!.entries[0].change = "999"; }],
    ["driver arithmetic", (response: PostedPeriodComparison) => { response.explanation!.drivers[0].currentAmount = "999"; response.explanation!.drivers[0].change = "999"; }],
    ["classified bridge total", (response: PostedPeriodComparison) => { response.explanation!.classifiedChange = "999"; }],
    ["unclassified bridge total", (response: PostedPeriodComparison) => { response.explanation!.unclassifiedChange = "999"; }],
    ["false classification", (response: PostedPeriodComparison) => { response.explanation!.drivers.at(-1)!.isClassified = true; response.explanation!.unclassifiedEntryCount = 0; }],
    ["group activity metadata", (response: PostedPeriodComparison) => { response.explanation!.entries[0].activityType = "SecuritySold"; }],
    ["driver grouping key", (response: PostedPeriodComparison) => {
      response.explanation!.drivers[0].key = "activity:UnsupportedSubstitution";
      response.explanation!.entries[0].driverKey = "activity:UnsupportedSubstitution";
    }],
    ["classification count", (response: PostedPeriodComparison) => { response.explanation!.unclassifiedEntryCount = 0; }],
    ["missing evidence count", (response: PostedPeriodComparison) => { response.explanation!.missingEvidenceCount = 0; }]
  ])("rejects mismatched %s rather than presenting a supported result", async (_name, mutate) => {
    const response = postedExplanationFixture();
    mutate(response);
    vi.mocked(getJson).mockResolvedValue(response);
    await expect(getPostedPeriodComparison(query())).rejects.toThrow();
  });

  it("uses exact legacy ticker identity while allowing canonical ticker changes and financial-account casing", async () => {
    const legacy = postedExplanationFixture();
    legacy.lines[0].symbol = "LEGACY.A";
    legacy.explanation!.entries.forEach(entry => { entry.symbol = "LEGACY.A"; entry.financialAccountId = "SYNTHETIC-USD-CASH"; });
    vi.mocked(getJson).mockResolvedValue(legacy);
    await expect(getPostedPeriodComparison(query())).resolves.toBe(legacy);
    legacy.explanation!.entries[0].symbol = "legacy.a";
    await expect(getPostedPeriodComparison(query())).rejects.toThrow("posting evidence");

    const canonical = postedExplanationFixture();
    canonical.lines[0].securityId = "a1111111-aaaa-bbbb-cccc-111111111111";
    canonical.lines[0].symbol = "NEW";
    canonical.explanation!.entries.forEach(entry => {
      entry.securityId = canonical.lines[0].securityId!.toUpperCase(); entry.symbol = "OLD";
    });
    vi.mocked(getJson).mockResolvedValue(canonical);
    await expect(getPostedPeriodComparison(query())).resolves.toBe(canonical);
  });

  it.each(["different-period-and-casing", "different-journal"])("rejects duplicate immutable lines with %s even when split totals still reconcile", async variant => {
    const response = postedExplanationFixture();
    const explanation = response.explanation!;
    const first = explanation.entries[0];
    first.journalEntryId = "a1111111-aaaa-bbbb-cccc-111111111111";
    first.entryId = "b1111111-aaaa-bbbb-cccc-111111111111";
    first.currentAmount = "1250"; first.change = "1250";
    const duplicate = { ...first,
      periodId: variant === "different-period-and-casing" ? response.baseline!.periodId : first.periodId,
      journalEntryId: variant === "different-period-and-casing" ? first.journalEntryId.toUpperCase() : "c1111111-aaaa-bbbb-cccc-111111111111",
      entryId: first.entryId.toUpperCase() };
    response.currentJournalIds.push(first.journalEntryId, duplicate.journalEntryId);
    explanation.entries.push(duplicate);
    explanation.totalEntryCount++;
    explanation.drivers[0].entryCount++;
    vi.mocked(getJson).mockResolvedValue(response);
    await expect(getPostedPeriodComparison(query())).rejects.toThrow("duplicate");
    expect(() => serializePostedExplanationReceipt(query(), response)).toThrow("duplicate");
  });

  it("binds movement contributions to their actual periods without rejecting earlier closing populations", async () => {
    const response = postedExplanationFixture();
    response.explanation!.entries[0].periodId = response.baseline!.periodId;
    vi.mocked(getJson).mockResolvedValue(response);
    await expect(getPostedPeriodComparison(query())).resolves.toBe(response);
    response.measure = "Movements";
    response.explanation!.measure = "Movements";
    await expect(getPostedPeriodComparison({ ...query(), measure: "Movements" })).rejects.toThrow("posting evidence");
  });

  it("rejects numeric financial JSON, absent amounts and an unsupported verification claim", async () => {
    const numeric = postedExplanationFixture();
    (numeric.explanation as unknown as { change: number }).change = -27300;
    vi.mocked(getJson).mockResolvedValue(numeric);
    await expect(getPostedPeriodComparison(query())).rejects.toThrow("exact amounts");
    const missing = postedExplanationFixture();
    missing.explanation!.unclassifiedChange = null;
    vi.mocked(getJson).mockResolvedValue(missing);
    await expect(getPostedPeriodComparison(query())).rejects.toThrow("exact amounts");
    const claimed = postedExplanationFixture();
    (claimed.explanation as unknown as { evidenceVerification: string }).evidenceVerification = "Verified";
    vi.mocked(getJson).mockResolvedValue(claimed);
    await expect(getPostedPeriodComparison(query())).rejects.toThrow("evidence status");
  });

  it("retains an explicit stale-population outcome with no replacement financial figures", async () => {
    const stale = postedExplanationFixture();
    stale.populationHash = "d".repeat(64);
    stale.explanation = { ...stale.explanation!, status: "StalePopulation", reason: "The journal population changed; refresh the comparison.",
      populationHash: stale.populationHash, explanationHash: null, priorBalance: null, currentBalance: null, change: null,
      classifiedChange: null, unclassifiedChange: null, reconciliationResidual: null, arithmeticReconciled: false,
      drivers: [], entries: [], totalEntryCount: 0, missingEvidenceCount: 0, unclassifiedEntryCount: 0, cancelledInheritedEntryCount: 0 };
    vi.mocked(getJson).mockResolvedValue(stale);
    await expect(getPostedPeriodComparison(query())).resolves.toMatchObject({ explanation: { status: "StalePopulation", change: null } });
    expect(() => serializePostedExplanationReceipt(query(), stale)).toThrow("required before exporting");
    stale.explanation.change = "0";
    await expect(getPostedPeriodComparison(query())).rejects.toThrow("unsupported financial figures");
  });

  it("exports the frozen request and exact server receipt reproducibly, without converting decimals", () => {
    const response = postedExplanationFixture();
    response.lines[0].priorBalance = "9007199254740993.123456789";
    response.lines[0].currentBalance = "9007199254713693.123456789";
    response.explanation!.priorBalance = response.lines[0].priorBalance;
    response.explanation!.currentBalance = response.lines[0].currentBalance;
    const text = serializePostedExplanationReceipt(query(), response);
    const receipt = JSON.parse(text);
    expect(receipt.schema).toBe("meridian.posted-balance-explanation-receipt");
    expect(receipt.request).toEqual(query());
    expect(receipt.response.explanation.priorBalance).toBe("9007199254740993.123456789");
    expect(receipt.response.explanation.evidenceVerification).toBe("NotPerformed");
    expect(receipt.response.explanation.entries).toEqual(response.explanation!.entries);
    expect(serializePostedExplanationReceipt(query(), response)).toBe(text);
  });
});
