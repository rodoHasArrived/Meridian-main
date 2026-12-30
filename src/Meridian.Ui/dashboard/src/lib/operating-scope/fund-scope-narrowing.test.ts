// @vitest-environment node
import { describe, expect, it } from "vitest";
import {
  accountKnownOutsideFundScope,
  describeAccountListNarrowing,
  describeFundScopeNarrowing,
  fundScopeNarrowingStatus,
  narrowHouseholdPortfolioToFundScope,
  narrowInlineAccountOptions,
  narrowRowsToFundScope
} from "@/lib/operating-scope/fund-scope-narrowing";
import { buildHouseholdCurrencyTotals, householdTotalLabel } from "@/lib/brokerage-household-totals";
import { collectScopeStructureOptions, UNAVAILABLE_SCOPE_STRUCTURE } from "@/lib/operating-scope/structure-options";
import type { BrokerageHouseholdAccount, BrokerageHouseholdPortfolio, BrokerageHouseholdPosition } from "@/types";

// Synthetic organization graph: two funds under entity E-A, one under E-B, and an account the
// graph lists with no fund or entity.
const STRUCTURE = collectScopeStructureOptions({
  entities: [{ entityId: "E-A", name: "Entity A" }, { entityId: "E-B", name: "Entity B" }],
  funds: [
    { fundId: "F-1", name: "Fund One", entityIds: ["E-A"] },
    { fundId: "F-2", name: "Fund Two", entityIds: ["E-A"] },
    { fundId: "F-3", name: "Fund Three", entityIds: ["E-B"] }
  ],
  accounts: [
    { accountId: "A-1", displayName: "One brokerage", fundId: "F-1", entityId: "E-A" },
    { accountId: "A-2", displayName: "Two brokerage", fundId: "F-2", entityId: "E-A" },
    { accountId: "A-3", displayName: "Three custody", fundId: "F-3", entityId: "E-B" },
    { accountId: "A-4", displayName: "Unfiled", fundId: null, entityId: null }
  ]
});

const rows = [
  { id: "r1", fundAccountId: "a-1" },
  { id: "r2", fundAccountId: "A-2" },
  { id: "r3", fundAccountId: "A-3" },
  { id: "r4", fundAccountId: "A-4" },
  { id: "r5", fundAccountId: "H-9" },
  { id: "r6", fundAccountId: null }
];
const accountOf = (row: (typeof rows)[number]) => row.fundAccountId;

describe("narrowRowsToFundScope", () => {
  it("does nothing when no entity or fund is chosen", () => {
    const result = narrowRowsToFundScope(rows, accountOf, STRUCTURE, {});
    expect(result.status).toBe("inactive");
    expect(result.rows).toEqual(rows);
    expect(describeFundScopeNarrowing(result, "accounts")).toBeNull();
  });

  it("keeps the fund's rows and counts rows whose fund the graph does not record", () => {
    const result = narrowRowsToFundScope(rows, accountOf, STRUCTURE, { fundId: "f-1" });
    expect(result.status).toBe("applied");
    expect(result.rows.map((row) => row.id)).toEqual(["r1"]);
    expect(result.outsideCount).toBe(2);
    // A-4 (no fund), H-9 (not in the graph) and the row with no account.
    expect(result.unknownCount).toBe(3);
    expect(describeFundScopeNarrowing(result, "accounts", { fundId: "Fund One" })).toBe(
      "Narrowed to fund Fund One: showing 1 of 6 accounts. 3 with no recorded fund not shown."
    );
  });

  it("keeps an entity's rows through its funds", () => {
    const result = narrowRowsToFundScope(rows, accountOf, STRUCTURE, { entityId: "E-A" });
    expect(result.rows.map((row) => row.id)).toEqual(["r1", "r2"]);
    expect(result.dimension).toBe("entity");
    expect(result.unknownCount).toBe(3);
    expect(describeFundScopeNarrowing(result, "accounts")).toBe(
      "Narrowed to the chosen entity: showing 2 of 6 accounts. 3 with no recorded entity not shown."
    );
  });

  it("never narrows without the organization graph, and says why", () => {
    const unavailable = narrowRowsToFundScope(rows, accountOf, UNAVAILABLE_SCOPE_STRUCTURE, { fundId: "F-1" });
    expect(unavailable.status).toBe("unavailable");
    expect(unavailable.rows).toEqual(rows);
    expect(describeFundScopeNarrowing(unavailable, "close workflows")).toBe(
      "Not narrowed by entity or fund: the organization structure could not be loaded, so all authorized close workflows are shown."
    );

    const loading = narrowRowsToFundScope(rows, accountOf, UNAVAILABLE_SCOPE_STRUCTURE, { fundId: "F-1" }, true);
    expect(loading.status).toBe("loading");
    expect(loading.rows).toEqual(rows);
  });

  it("reports status from the selection and graph state", () => {
    expect(fundScopeNarrowingStatus(STRUCTURE, { entityId: " " })).toBe("inactive");
    expect(fundScopeNarrowingStatus(STRUCTURE, { fundId: "F-1" })).toBe("applied");
    expect(fundScopeNarrowingStatus(UNAVAILABLE_SCOPE_STRUCTURE, { fundId: "F-1" })).toBe("unavailable");
  });
});

// A trading-only operator's scope options: its accounts, with funds and entities it may not see
// withheld (null id, flag set), beside one account that genuinely has no fund.
const WITHHELD_STRUCTURE = collectScopeStructureOptions({
  entities: [],
  funds: [],
  accounts: [
    { accountId: "T-1", displayName: "Trading one", fundId: null, entityId: null, fundWithheld: true, entityWithheld: true },
    { accountId: "T-2", displayName: "Trading two", fundId: null, entityId: null, fundWithheld: true, entityWithheld: false },
    { accountId: "T-3", displayName: "Unfiled", fundId: null, entityId: null, fundWithheld: false, entityWithheld: false }
  ]
});
const withheldRows = [
  { id: "w1", fundAccountId: "T-1" },
  { id: "w2", fundAccountId: "t-2" },
  { id: "w3", fundAccountId: "T-3" },
  { id: "w4", fundAccountId: "H-9" }
];

describe("narrowing with withheld relationships", () => {
  it("counts accounts whose fund is withheld apart from ones with no recorded fund", () => {
    const result = narrowRowsToFundScope(withheldRows, (row) => row.fundAccountId, WITHHELD_STRUCTURE, { fundId: "F-typed" });
    expect(result.rows).toEqual([]);
    expect(result.withheldCount).toBe(2);
    // T-3 (no fund) and H-9 (not in the payload).
    expect(result.unknownCount).toBe(2);
    expect(result.outsideCount).toBe(0);
    expect(describeFundScopeNarrowing(result, "accounts")).toBe(
      "Narrowed to the chosen fund: showing 0 of 4 accounts. 2 with no recorded fund not shown. 2 whose fund is not visible to you not shown."
    );
  });

  it("names both the fund and the entity when an entity is chosen", () => {
    const result = narrowRowsToFundScope(withheldRows, (row) => row.fundAccountId, WITHHELD_STRUCTURE, { entityId: "E-typed" });
    expect(result.withheldCount).toBe(2);
    expect(describeFundScopeNarrowing(result, "accounts")).toBe(
      "Narrowed to the chosen entity: showing 0 of 4 accounts. 2 with no recorded entity not shown. 2 whose fund or entity is not visible to you not shown."
    );
  });

  it("words the account-list help the same way and never flags a withheld account as outside", () => {
    const result = narrowInlineAccountOptions([], WITHHELD_STRUCTURE, { fundId: "F-typed" });
    expect(result.constrained.accountsWithWithheldRelationship).toBe(2);
    expect(result.constrained.accountsWithoutKnownRelationship).toBe(1);
    expect(result.help).toBe(
      "Showing 0 accounts under the chosen fund. 1 with no recorded fund not shown. 2 whose fund is not visible to you not shown."
    );
    expect(accountKnownOutsideFundScope("T-1", [], WITHHELD_STRUCTURE, { fundId: "F-typed" })).toBe(false);
  });

  it("does not mention withheld accounts when there are none", () => {
    const result = narrowRowsToFundScope(rows, accountOf, STRUCTURE, { fundId: "F-1" });
    expect(result.withheldCount).toBe(0);
    expect(describeFundScopeNarrowing(result, "accounts")).not.toMatch(/not visible/);
  });
});

describe("narrowHouseholdPortfolioToFundScope", () => {
  const account = (fundAccountId: string, equity: number, cash: number): BrokerageHouseholdAccount => ({
    fundAccountId,
    providerId: "alpaca",
    externalAccountId: `ext-${fundAccountId}`,
    displayName: fundAccountId,
    accountKind: "Brokerage" as BrokerageHouseholdAccount["accountKind"],
    health: "Healthy" as BrokerageHouseholdAccount["health"],
    cash,
    equity,
    buyingPower: cash * 2,
    currency: "USD",
    syncedAt: "2026-11-14T00:00:00Z",
    positionCount: 1,
    hasDuplicateLink: false,
    cashTransactionCount: 0,
    warnings: []
  });
  const position = (fundAccountId: string, symbol: string) =>
    ({ fundAccountId, symbol, quantity: 1 } as unknown as BrokerageHouseholdPosition);
  const household: BrokerageHouseholdPortfolio = {
    providerId: "alpaca",
    asOf: "2026-11-14T00:00:00Z",
    currencyTotals: [{ currency: "USD", cash: 60, equity: 600, accountCount: 3 }],
    accounts: [account("A-1", 100, 10), account("A-3", 200, 20), account("H-9", 300, 30)],
    positions: [position("A-1", "AAPL"), position("A-3", "MSFT"), position("H-9", "TSLA")],
    warnings: []
  };

  it("keeps comparisons visible but excluded when a filter would leave a single comparison account", () => {
    const comparison = { ...account("A-1", 500, 50), providerId: "snaptrade", comparisonAsOf: household.asOf };
    const accounts = [comparison, account("A-3", 200, 20)];
    expect(buildHouseholdCurrencyTotals(accounts)).toEqual([{ currency: "USD", cash: 20, equity: 200, accountCount: 1 }]);
    const { portfolio } = narrowHouseholdPortfolioToFundScope({ ...household, accounts }, STRUCTURE, { fundId: "F-1" });
    expect(portfolio?.accounts).toEqual([comparison]);
    expect(portfolio?.currencyTotals).toEqual([]);
  });

  it("narrows accounts and positions and retains only the selected account balance", () => {
    const { portfolio, accounts } = narrowHouseholdPortfolioToFundScope(household, STRUCTURE, { fundId: "F-1" });
    expect(accounts.status).toBe("applied");
    expect(accounts.unknownCount).toBe(1);
    expect(portfolio?.accounts.map((item) => item.fundAccountId)).toEqual(["A-1"]);
    expect(portfolio?.positions.map((item) => item.symbol)).toEqual(["AAPL"]);
    expect(portfolio?.currencyTotals).toEqual([{ currency: "USD", cash: 10, equity: 100, accountCount: 1 }]);
  });

  it("withholds multi-account totals without a matching scoped calculation", () => {
    expect(buildHouseholdCurrencyTotals([
      { ...account("A-1", 100, 10), currency: "USD" },
      { ...account("A-3", 200, 20), currency: "EUR", equity: null },
      { ...account("H-9", 300, 30), currency: "eur" },
      { ...account("H-10", 400, 40), currency: null }
    ])).toEqual([
      { currency: "EUR", cash: null, equity: null, accountCount: 2 },
      { currency: "USD", cash: 10, equity: 100, accountCount: 1 }
    ]);
  });

  it("preserves a single scoped balance exactly and withholds household evidence after removing accounts", () => {
    const first = { ...account("A-1", 100, 10), cashValue: {
      availability: "Complete" as const, currency: "USD", exactValue: "10.00000000000001"
    } };
    const source = { ...household, accounts: [first, account("A-2", 200, 20), account("A-3", 300, 30)] };
    const fund = narrowHouseholdPortfolioToFundScope(source, STRUCTURE, { fundId: "F-1" });
    expect(householdTotalLabel(fund.portfolio, "cash")).toBe("$10.00000000000001");

    const entity = narrowHouseholdPortfolioToFundScope(source, STRUCTURE, { entityId: "E-A" });
    expect(entity.portfolio?.accounts).toHaveLength(2);
    expect(householdTotalLabel(entity.portfolio, "cash")).toBe("USD Not available");
  });

  it("returns the household unchanged without the graph", () => {
    const result = narrowHouseholdPortfolioToFundScope(household, UNAVAILABLE_SCOPE_STRUCTURE, { fundId: "F-1" });
    expect(result.portfolio).toBe(household);
    expect(result.accounts.status).toBe("unavailable");
  });

  it("cannot turn a possible duplicate into a total by filtering away its other link", () => {
    const flagged = {
      ...account("A-1", 100, 10), hasDuplicateLink: true,
      cashValue: { availability: "Complete" as const, currency: "USD", exactValue: "10.001" }
    };
    const source = {
      ...household,
      accounts: [flagged, { ...flagged, fundAccountId: "A-3" }]
    };
    const { portfolio } = narrowHouseholdPortfolioToFundScope(source, STRUCTURE, { fundId: "F-1" });
    expect(portfolio?.accounts).toEqual([flagged]);
    expect(portfolio?.currencyTotals).toEqual([{ currency: "USD", cash: null, equity: null, accountCount: 1 }]);
    expect(householdTotalLabel(portfolio, "cash")).toBe("USD withheld (possible duplicate link)");
  });
});

describe("inline account narrowing", () => {
  const loaded = [{ id: "a-1", label: "Household one" }, { id: "H-9", label: "Household only" }];

  it("narrows suggestions as the scope picker does and counts accounts with no recorded fund", () => {
    const result = narrowInlineAccountOptions(loaded, STRUCTURE, { fundId: "F-1" });
    expect(result.options.map((option) => option.id)).toEqual(["A-1"]);
    expect(result.help).toBe("Showing 1 account under the chosen fund. 2 with no recorded fund not shown.");
  });

  it("offers every loaded account when nothing is chosen or the graph is unavailable", () => {
    expect(narrowInlineAccountOptions(loaded, UNAVAILABLE_SCOPE_STRUCTURE, { fundId: "F-1" })).toMatchObject({
      options: loaded,
      help: null
    });
    expect(narrowInlineAccountOptions(loaded, STRUCTURE, {}).help).toBeNull();
  });

  it("flags only accounts the graph places outside the chosen scope", () => {
    expect(accountKnownOutsideFundScope("A-3", loaded, STRUCTURE, { fundId: "F-1" })).toBe(true);
    expect(accountKnownOutsideFundScope("A-1", loaded, STRUCTURE, { fundId: "F-1" })).toBe(false);
    expect(accountKnownOutsideFundScope("H-9", loaded, STRUCTURE, { fundId: "F-1" })).toBe(false);
    expect(accountKnownOutsideFundScope("A-3", loaded, UNAVAILABLE_SCOPE_STRUCTURE, { fundId: "F-1" })).toBe(false);
    expect(accountKnownOutsideFundScope("A-3", loaded, STRUCTURE, {})).toBe(false);
  });

  it("words the account-list help like the scope picker", () => {
    expect(describeAccountListNarrowing(
      { accounts: [], accountsConstrained: true, accountsWithoutKnownRelationship: 0 },
      { entityId: "E-B" }
    )).toBe("Showing 0 accounts under the chosen entity.");
  });
});
