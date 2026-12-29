// @vitest-environment node
import fs from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { normalizeLinkedContextSymbol } from "@/app-shell.linked-context";
import { accountA, accountB, integrityTrading, integrityPortfolio } from "@/test/financial-integrity-fixtures";
import type { StrategyWorkspaceResponse } from "@/types";
import {
  appendOperatingScopeToRoute,
  buildOperatingScopeBarSegments,
  buildOperatingScopeFromSearch,
  describeOperatingScopeForRoute,
  OPERATING_SCOPE_ALL_AUTHORIZED,
  OPERATING_SCOPE_ALL_PERIODS,
  OPERATING_SCOPE_EMPTY_SUMMARY,
  operatingScopeDimensionsForRoute,
  operatingScopeApplicabilityForRoute,
  readOperatingScopeFromSearch,
  summarizeOperatingScopeForRoute,
  removeOperatingScopeFromSearch,
  routeNarrowsByFundScope
} from "@/app-shell.operating-scope";

describe("operatingScopeDimensionsForRoute", () => {
  it("carries complete pair and option symbols between the shell and market data", () => {
    for (const symbol of ["SYN/USD", "ABCDEF261218C00025000"]) {
      const encoded = encodeURIComponent(symbol);
      const scope = buildOperatingScopeFromSearch(`?symbol=${encoded}`);
      expect(scope.subjectSymbol).toBe(symbol);
      expect(normalizeLinkedContextSymbol(symbol.toLowerCase())).toBe(symbol);
      expect(appendOperatingScopeToRoute("/data/quotes", scope)).toBe(`/data/quotes?symbol=${encoded}`);
    }
    expect(normalizeLinkedContextSymbol("../SYN")).toBeNull();
  });

  it("distinguishes quote detail, local data controls, ledger book/period and report parameters", () => {
    const search = "?symbol=MSFT&provider=atlas&asOf=2026-04-28&runId=run-a&fundAccountId=" + accountA;
    const scope = readOperatingScopeFromSearch(search);
    expect(operatingScopeDimensionsForRoute("/data/quotes", { search, scope })).toEqual(["symbol"]);
    expect(operatingScopeDimensionsForRoute("/data/quotes", { scope, search: "" })).toEqual([]);
    for (const view of ["alerts", "watchlist", "options"]) {
      expect(operatingScopeDimensionsForRoute("/data/quotes", { scope, search: search + "&view=" + view })).toEqual([]);
    }
    for (const route of ["/data/providers", "/data/assurance", "/data/backfills", "/accounting/ledger",
      "/reporting/run", "/strategy", "/portfolio/attribution", "/settings"]) {
      expect(operatingScopeDimensionsForRoute(route, { search, scope })).toEqual([]);
    }
  });

  it("requires the selected account and independent order and position evidence", () => {
    const scope = { fundAccountId: accountA, symbol: "ZZTEST", asOf: "2026-04-28" };
    const trading = { ...integrityTrading, fundAccountId: accountA, ordersAvailable: true, positionsAvailable: false };
    expect(operatingScopeDimensionsForRoute("/trading/orders", { scope, trading })).toEqual(["fundAccountId"]);
    expect(operatingScopeDimensionsForRoute("/trading/positions", { scope, trading })).toEqual([]);
    expect(operatingScopeDimensionsForRoute("/trading", { scope, trading })).toEqual([]);
    const onlyPositions = { ...trading, ordersAvailable: false, positionsAvailable: true };
    expect(operatingScopeDimensionsForRoute("/trading/positions", { scope, trading: onlyPositions })).toEqual(["fundAccountId"]);
    expect(operatingScopeDimensionsForRoute("/trading/orders", { scope, trading: onlyPositions })).toEqual([]);
    for (const response of [null, { ...trading, fundAccountId: accountB }, { ...trading, fundAccountId: undefined }]) {
      expect(operatingScopeApplicabilityForRoute("/trading/orders", { scope, trading: response }).fundAccountId.status).toBe("unavailable");
    }
  });

  it("applies an exact account to live Portfolio holdings without narrowing household or retained history", () => {
    const scope = { fundAccountId: accountA };
    const portfolio = { ...integrityPortfolio(), fundAccountId: accountA };
    expect(operatingScopeDimensionsForRoute("/portfolio", { scope, portfolio })).toEqual(["fundAccountId"]);
    expect(operatingScopeDimensionsForRoute("/portfolio", { scope, portfolio: { ...portfolio, fundAccountId: accountB } })).toEqual([]);
    expect(operatingScopeDimensionsForRoute("/portfolio/brokerage-sync", { scope, portfolio })).toEqual([]);
    expect(operatingScopeDimensionsForRoute("/portfolio/attribution", { scope, portfolio })).toEqual([]);
  });

  it("distinguishes an accessible ledger run and as-of request from a run inspection link", () => {
    const strategy: StrategyWorkspaceResponse = { metrics: [], runs: [{
      id: "run-a", mode: "paper", strategyName: "Sample", engine: "Simulated", status: "Completed", dataset: "Fixture",
      window: "Session", pnl: "Unavailable", sharpe: "Unavailable", lastUpdated: "2026-04-28", notes: ""
    }] };
    const search = "?runId=run-a&asOf=2026-04-28";
    const ledgerRead = { runId: "run-a", asOf: "2026-04-28" };
    expect(operatingScopeDimensionsForRoute("/strategy/run-ledger", { search, strategy })).toEqual([]);
    expect(operatingScopeDimensionsForRoute("/strategy/run-ledger", { search, ledgerRead })).toEqual(["runId", "window"]);
    expect(operatingScopeDimensionsForRoute("/strategy/run-ledger", { search, ledgerRead: { ...ledgerRead, asOf: "2026-04-27" } })).toEqual([]);
    expect(operatingScopeDimensionsForRoute("/strategy/run-ledger", { search, strategy, ledgerRead })).toEqual(["runId", "window"]);
    expect(operatingScopeDimensionsForRoute("/strategy/run-ledger", { search: search + "&from=2026-01-01", strategy, ledgerRead })).toEqual(["runId"]);
    expect(operatingScopeDimensionsForRoute("/strategy/promotions", { search, strategy })).toEqual([]);
    expect(operatingScopeDimensionsForRoute("/strategy/run-ledger", { search: "?runId=run-a&asOf=2026-02-30", strategy, ledgerRead: { ...ledgerRead, asOf: "2026-02-30" } }))
      .toEqual(["runId"]);
    expect(operatingScopeApplicabilityForRoute("/strategy/run-ledger").runId.status).toBe("required");
    expect(operatingScopeApplicabilityForRoute("/strategy/run-ledger?runId=missing", { strategy }).runId.status).toBe("unavailable");
  });

  it("applies the entity only on the Accounting routes whose screens read it", () => {
    for (const route of ["/accounting", "/accounting/configure", "/accounting/journal-entries", "/accounting/approvals", "/accounting/close"]) {
      expect(operatingScopeDimensionsForRoute(route)).toContain("entityId");
    }
    for (const route of ["/accounting/ledger", "/accounting/trial-balance", "/accounting/close-calendar"]) {
      expect(operatingScopeDimensionsForRoute(route)).not.toContain("entityId");
    }
  });

  it("applies Entity and Fund on fund-narrowing routes only once the organization graph is loaded", () => {
    expect(routeNarrowsByFundScope("/portfolio/brokerage-sync")).toBe(true);
    expect(routeNarrowsByFundScope("/accounting/close-calendar?periodId=2026-10")).toBe(true);
    expect(routeNarrowsByFundScope("/portfolio")).toBe(false);
    expect(routeNarrowsByFundScope("/trading/orders")).toBe(false);

    expect(operatingScopeDimensionsForRoute("/portfolio/brokerage-sync")).not.toContain("fundId");
    expect(operatingScopeDimensionsForRoute("/portfolio/brokerage-sync", { fundStructureReady: false })).not.toContain("entityId");
    expect(operatingScopeDimensionsForRoute("/portfolio/brokerage-sync", { fundStructureReady: true })).toEqual(
      expect.arrayContaining(["entityId", "fundId"])
    );
    expect(operatingScopeDimensionsForRoute("/accounting/close-calendar", { fundStructureReady: true })).toContain("fundId");
    // Routes that do not narrow rows by fund keep it retained even with the graph.
    expect(operatingScopeDimensionsForRoute("/portfolio", { fundStructureReady: true })).not.toContain("fundId");
    expect(operatingScopeDimensionsForRoute("/accounting/ledger", { fundStructureReady: true })).not.toContain("fundId");
  });

  it("narrows the canonical Close hub and Statement import by fund while Close keeps its entity filter", () => {
    expect(routeNarrowsByFundScope("/accounting/close?workflowId=wf-1")).toBe(true);
    expect(routeNarrowsByFundScope("/accounting/operations-continuity")).toBe(false);
    expect(routeNarrowsByFundScope("/accounting/statement-import")).toBe(true);
    // The reporting delivery history has no fund-account key, so Reporting does not narrow.
    expect(routeNarrowsByFundScope("/reporting")).toBe(false);

    // The Close hub applies the entity to its close-readiness read with or without the graph…
    expect(operatingScopeDimensionsForRoute("/accounting/close", { fundStructureReady: false })).toContain("entityId");
    expect(operatingScopeDimensionsForRoute("/accounting/close", { fundStructureReady: false })).not.toContain("fundId");
    // …and adds the fund once the graph can place its workflows' accounts, without duplicating the entity.
    const ready = operatingScopeDimensionsForRoute("/accounting/close", { fundStructureReady: true });
    expect(ready).toEqual(expect.arrayContaining(["entityId", "fundId", "fundAccountId"]));
    expect(ready.filter((key) => key === "entityId")).toHaveLength(1);

    expect(operatingScopeDimensionsForRoute("/accounting/statement-import", { fundStructureReady: false })).not.toContain("entityId");
    expect(operatingScopeDimensionsForRoute("/accounting/statement-import", { fundStructureReady: true })).toEqual(
      expect.arrayContaining(["entityId", "fundId"])
    );
  });

  it("marks the bar's Entity and Fund applied on a fund-narrowing route and retained without the graph", () => {
    const scope = buildOperatingScopeFromSearch("?entityId=E-A&fundId=F-1");
    const ready = buildOperatingScopeBarSegments(
      scope,
      operatingScopeDimensionsForRoute("/portfolio/brokerage-sync", { fundStructureReady: true })
    );
    expect(ready.find((segment) => segment.id === "fundId")).toMatchObject({ isSet: true, applied: true });
    expect(ready.find((segment) => segment.id === "entityId")).toMatchObject({ isSet: true, applied: true });

    const unavailable = buildOperatingScopeBarSegments(
      scope,
      operatingScopeDimensionsForRoute("/portfolio/brokerage-sync", { fundStructureReady: false })
    );
    expect(unavailable.find((segment) => segment.id === "fundId")).toMatchObject({ isSet: true, applied: false });
    expect(unavailable.find((segment) => segment.id === "entityId")).toMatchObject({ isSet: true, applied: false });

    expect(describeOperatingScopeForRoute("/portfolio/brokerage-sync", scope, { fundStructureReady: true })).toBe("Entity E-A · Fund F-1");
    expect(describeOperatingScopeForRoute("/portfolio/brokerage-sync", scope)).toBe(OPERATING_SCOPE_EMPTY_SUMMARY);
  });

  it("still carries Entity and Fund into links to every route", () => {
    const scope = buildOperatingScopeFromSearch("?entityId=E-A&fundId=F-1");
    expect(appendOperatingScopeToRoute("/trading/orders", scope)).toBe("/trading/orders?entityId=E-A&fundId=F-1");
  });

  it("keeps report-run identity in deep-link state without exposing the raw run ID in visible scope", () => {
    const scope = buildOperatingScopeFromSearch(
      "?runId=report-run-board-202605",
      null,
      "/reporting/run-status"
    );

    expect(scope.runId).toBe("report-run-board-202605");
    expect(scope.queryParams).toContainEqual({
      key: "runId",
      value: "report-run-board-202605",
      scopeKey: "runId"
    });
    expect(scope.items).toContainEqual(expect.objectContaining({
      label: "Run",
      value: "Selected report run",
      ariaLabel: "Run: Selected report run"
    }));
    expect(scope.summary).not.toContain("report-run-board-202605");
  });

  it("uses ledger-run copy for Accounting while retaining the raw run query value", () => {
    const scope = buildOperatingScopeFromSearch("?runId=run-42", null, "/accounting/ledger");

    expect(scope.runId).toBe("run-42");
    expect(scope.queryParams).toContainEqual({
      key: "runId",
      value: "run-42",
      scopeKey: "runId"
    });
    expect(scope.items).toContainEqual(expect.objectContaining({
      label: "Run",
      value: "Selected ledger run",
      ariaLabel: "Run: Selected ledger run"
    }));
    expect(scope.summary).toBe("Run: Selected ledger run");
    expect(scope.clearAriaLabel).toBe("Clear operating scope: Run Selected ledger run");
  });

  it("uses neutral run copy when no workspace route is available", () => {
    const scope = buildOperatingScopeFromSearch("?runId=run-42");

    expect(scope.items).toContainEqual(expect.objectContaining({
      value: "Selected run",
      ariaLabel: "Run: Selected run"
    }));
  });
});

describe("the empty operating scope", () => {
  it("reads All authorized, never None or No scope selected", () => {
    const scope = buildOperatingScopeFromSearch("");

    expect(OPERATING_SCOPE_ALL_AUTHORIZED).toBe("All authorized");
    expect(OPERATING_SCOPE_ALL_PERIODS).toBe("All periods");
    expect(OPERATING_SCOPE_EMPTY_SUMMARY).toBe("All authorized scopes");
    expect(scope.hasScope).toBe(false);
    expect(scope.summary).toBe("All authorized scopes");
    expect(buildOperatingScopeBarSegments(scope)).toEqual([
      { id: "entityId", label: "Entity", value: "All authorized", isSet: false, applied: true },
      { id: "fundId", label: "Fund", value: "All authorized", isSet: false, applied: true },
      { id: "fundAccountId", label: "Account", value: "All authorized", isSet: false, applied: true },
      { id: "window", label: "Period", value: "All periods", isSet: false, applied: true }
    ]);
    expect(describeOperatingScopeForRoute("/trading", scope)).toBe("All authorized scopes");
  });

  it("is never worded as an absent scope anywhere in the dashboard source", () => {
    const root = path.resolve(__dirname);
    const offenders: string[] = [];
    const walk = (directory: string) => {
      for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
        const full = path.join(directory, entry.name);
        if (entry.isDirectory()) {
          walk(full);
        } else if (/\.(ts|tsx)$/.test(entry.name) && !/\.test\.tsx?$/.test(entry.name)) {
          const text = fs.readFileSync(full, "utf8");
          if (/No scope selected|No operating scope selected/.test(text)) offenders.push(path.relative(root, full));
        }
      }
    };
    walk(root);

    expect(offenders).toEqual([]);
  });
});

describe("buildOperatingScopeBarSegments", () => {
  it("orders Entity, Fund, Account, Subject, Run, Provider, Period and shows the optional ones only when set", () => {
    const scope = buildOperatingScopeFromSearch("?symbol=MSFT&fundAccountId=fund-1&runId=run-9&provider=Alpaca&asOf=2026-05-15&fundId=fund-x&entityId=entity-y");

    expect(buildOperatingScopeBarSegments(scope).map((segment) => [segment.label, segment.value])).toEqual([
      ["Entity", "entity-y"],
      ["Fund", "fund-x"],
      ["Account", "fund-1"],
      ["Subject", "MSFT"],
      ["Run", "Selected run"],
      ["Provider", "Alpaca"],
      ["Period", "as of 2026-05-15"]
    ]);
  });

  it("marks set dimensions the route does not filter by as not applied", () => {
    const scope = buildOperatingScopeFromSearch("?symbol=MSFT&fundAccountId=fund-1");
    const segments = buildOperatingScopeBarSegments(scope, operatingScopeDimensionsForRoute("/data/quotes"));

    expect(segments.find((segment) => segment.id === "fundAccountId")).toMatchObject({ isSet: true, applied: false });
    expect(segments.find((segment) => segment.id === "symbol")).toMatchObject({ isSet: true, applied: true });
    expect(segments.find((segment) => segment.id === "window")).toMatchObject({ isSet: false, applied: true });
  });
});

describe("entity and fund dimensions", () => {
  it("parse from the URL, normalise, and round-trip through the scope state", () => {
    const search = "?entityId=%2022222222-2222-2222-2222-222222222222%20&fundId=fund%2F1&fundAccountId=acct-1";
    expect(readOperatingScopeFromSearch(search)).toMatchObject({
      entityId: "22222222-2222-2222-2222-222222222222",
      fundId: "fund1",
      fundAccountId: "acct-1"
    });

    const scope = buildOperatingScopeFromSearch(search);
    expect(scope).toMatchObject({ entityId: "22222222-2222-2222-2222-222222222222", fundId: "fund1", hasScope: true });
    expect(scope.queryParams.slice(0, 2)).toEqual([
      { key: "entityId", value: "22222222-2222-2222-2222-222222222222", scopeKey: "entityId" },
      { key: "fundId", value: "fund1", scopeKey: "fundId" }
    ]);
    const reparsed = buildOperatingScopeFromSearch(appendOperatingScopeToRoute("/trading", scope).split("?")[1]);
    expect(reparsed.queryParams).toEqual(scope.queryParams);
  });

  it("fall back to the stored scope and treat blank values as unset", () => {
    const scope = buildOperatingScopeFromSearch("?entityId=%20%20", { entityId: "entity-stored", fundId: "" });
    expect(scope.entityId).toBe("entity-stored");
    expect(scope.fundId).toBeNull();
    expect(buildOperatingScopeFromSearch("?fundId=").hasScope).toBe(false);
  });

  it("travel on every route but apply only where a screen reads them", () => {
    const scope = buildOperatingScopeFromSearch("?entityId=entity-1&fundId=fund-1&symbol=MSFT");

    expect(appendOperatingScopeToRoute("/data/quotes", scope)).toBe("/data/quotes?entityId=entity-1&fundId=fund-1&symbol=MSFT");
    expect(appendOperatingScopeToRoute("/settings", scope)).toBe("/settings?entityId=entity-1&fundId=fund-1");
    expect(appendOperatingScopeToRoute("/accounting?entityId=entity-own", scope)).toBe("/accounting?entityId=entity-own&fundId=fund-1&symbol=MSFT");

    const onData = buildOperatingScopeBarSegments(scope, operatingScopeDimensionsForRoute("/data/quotes"));
    expect(onData.find((segment) => segment.id === "entityId")).toMatchObject({ isSet: true, applied: false });
    expect(onData.find((segment) => segment.id === "fundId")).toMatchObject({ isSet: true, applied: false });
    const onLedger = buildOperatingScopeBarSegments(scope, operatingScopeDimensionsForRoute("/accounting/ledger"));
    expect(onLedger.find((segment) => segment.id === "entityId")).toMatchObject({ isSet: true, applied: false });
    const onAccounting = buildOperatingScopeBarSegments(scope, operatingScopeDimensionsForRoute("/accounting"));
    expect(onAccounting.find((segment) => segment.id === "entityId")).toMatchObject({ isSet: true, applied: true });
    expect(onAccounting.find((segment) => segment.id === "fundId")).toMatchObject({ isSet: true, applied: false });

    expect(describeOperatingScopeForRoute("/accounting", scope)).toBe("Entity entity-1");
    expect(describeOperatingScopeForRoute("/accounting/ledger", scope)).toBe(OPERATING_SCOPE_EMPTY_SUMMARY);
    expect(describeOperatingScopeForRoute("/trading", scope)).toBe(OPERATING_SCOPE_EMPTY_SUMMARY);
  });

  it("are removed with the rest of the scope", () => {
    expect(removeOperatingScopeFromSearch("?entityId=e&fundId=f&tab=book")).toBe("?tab=book");
  });

  it("print a display name in the bar when one is known, and the id otherwise", () => {
    const scope = buildOperatingScopeFromSearch("?entityId=entity-1&fundId=fund-1&fundAccountId=acct-1");
    expect(buildOperatingScopeBarSegments(scope, undefined, { entityId: "Meridian Holdings LP", fundId: " " })
      .map((segment) => `${segment.label} ${segment.value}`)).toEqual([
      "Entity Meridian Holdings LP",
      "Fund fund-1",
      "Account acct-1",
      "Period All periods"
    ]);
    expect(buildOperatingScopeBarSegments(buildOperatingScopeFromSearch(""), undefined, { entityId: "Ignored" })[0]?.value)
      .toBe("All authorized");
  });
});

describe("the period window", () => {
  it("reads a same-day range as that day and an open range honestly", () => {
    const value = (search: string) => buildOperatingScopeBarSegments(buildOperatingScopeFromSearch(search)).at(-1)?.value;
    expect(value("?from=2026-11-14&to=2026-11-14")).toBe("2026-11-14");
    expect(value("?from=2026-11-01&to=2026-11-14")).toBe("2026-11-01 to 2026-11-14");
    expect(value("?from=2026-11-01")).toBe("2026-11-01 to Now");
    expect(value("?asOf=2026-11-14")).toBe("as of 2026-11-14");
    expect(value("")).toBe("All periods");
  });
});

describe("describeOperatingScopeForRoute", () => {
  it("names only the dimensions the route applies", () => {
    const scope = buildOperatingScopeFromSearch("?symbol=MSFT&fundAccountId=fund-1");

    expect(describeOperatingScopeForRoute("/trading/orders", scope, { scope: { fundAccountId: "fund-1" } })).toBe("Account scope unavailable");
    const scoped = buildOperatingScopeFromSearch("?symbol=MSFT&fundAccountId=" + accountA);
    expect(describeOperatingScopeForRoute("/trading/orders", scoped, {
      scope: { fundAccountId: accountA }, trading: { ...integrityTrading, fundAccountId: accountA, ordersAvailable: true }
    })).toBe(`Account ${accountA}`);
    expect(describeOperatingScopeForRoute("/data/quotes", scope)).toBe("Subject MSFT");
    expect(describeOperatingScopeForRoute("/settings", buildOperatingScopeFromSearch("?symbol=MSFT"))).toBe("All authorized scopes");
  });
});

describe("appendOperatingScopeToRoute", () => {
  it("carries the applied scope on links, so a copied or followed link keeps it", () => {
    const scope = buildOperatingScopeFromSearch("?fundAccountId=fund-1&symbol=MSFT&provider=Alpaca");

    expect(appendOperatingScopeToRoute("/trading/orders", scope)).toBe("/trading/orders?symbol=MSFT&fundAccountId=fund-1&provider=Alpaca");
    expect(appendOperatingScopeToRoute("/data/quotes?tab=book", scope)).toBe("/data/quotes?tab=book&symbol=MSFT&provider=Alpaca");
    expect(appendOperatingScopeToRoute("/trading", buildOperatingScopeFromSearch(""))).toBe("/trading");
  });
});

describe("carryOperatingScopeIntoSearch (Phase 1)", () => {
  it("preserves the explicit account in a record link independently of remembered filters", async () => {
    const { carryOperatingScopeIntoSearch } = await import("./app-shell.operating-scope");
    const search = "?recordScope=1&fundAccountId=account-b&workflowId=workflow-b";
    expect(carryOperatingScopeIntoSearch("/accounting/operations-continuity", search, {
      entityId: "entity-a", fundId: "fund-a", fundAccountId: "account-a"
    })).toBe(search);
  });

  it("adds the stored fund hierarchy to a route that lacks it", async () => {
    const { carryOperatingScopeIntoSearch } = await import("./app-shell.operating-scope");
    const next = carryOperatingScopeIntoSearch("/portfolio/accounts", "?view=household", { entityId: "entity-1", fundId: "fund-1", fundAccountId: "acct-1", symbol: "MSFT" });
    const params = new URLSearchParams(next);
    expect(params.get("view")).toBe("household");
    expect(params.get("entityId")).toBe("entity-1");
    expect(params.get("fundId")).toBe("fund-1");
    expect(params.get("fundAccountId")).toBe("acct-1");
    // Symbol, run, provider and windows travel only through the view-model link builders.
    expect(params.has("symbol")).toBe(false);
  });

  it("keeps explicit values, honours accountId, and returns the same string when nothing changes", async () => {
    const { carryOperatingScopeIntoSearch } = await import("./app-shell.operating-scope");
    const scope = { fundId: "fund-1", fundAccountId: "acct-1" };
    expect(new URLSearchParams(carryOperatingScopeIntoSearch("/portfolio", "?fundId=fund-2", scope)).get("fundId")).toBe("fund-2");
    expect(new URLSearchParams(carryOperatingScopeIntoSearch("/portfolio", "?accountId=acct-9", scope)).has("fundAccountId")).toBe(false);
    const search = "?fundId=fund-1&fundAccountId=acct-1";
    expect(carryOperatingScopeIntoSearch("/portfolio", search, scope)).toBe(search);
    expect(carryOperatingScopeIntoSearch("/portfolio", "", {})).toBe("");
  });

  it("does not add a fund account where the workspace does not carry one", async () => {
    const { carryOperatingScopeIntoSearch } = await import("./app-shell.operating-scope");
    const params = new URLSearchParams(carryOperatingScopeIntoSearch("/data/providers", "", { fundId: "fund-1", fundAccountId: "acct-1" }));
    expect(params.get("fundId")).toBe("fund-1");
    expect(params.has("fundAccountId")).toBe(false);
  });
});


describe("unambiguous operating scope links", () => {
  it("never strips or combines account selectors into a valid account, all, or a stored fallback", () => {
    for (const query of ["fundAccountId=", "fundAccountId=%20", "fundAccountId=all!",
      `fundAccountId=${accountA}!`, `fundAccountId=${accountA}&fundAccountId=${accountB}`,
      `fundAccountId=${accountA}&accountId=${accountB}`]) {
      const scope = buildOperatingScopeFromSearch(`?${query}`, { fundAccountId: accountA }, "/trading/orders");
      expect(scope.fundAccountId).toBe("invalid-account");
      expect(appendOperatingScopeToRoute("/portfolio", scope)).toBe("/portfolio?fundAccountId=invalid-account");
    }
  });

  it("keeps the explicit account alias and local controls but removes that alias when scope is cleared", () => {
    const search = `?accountId=${accountB}&tab=details`;
    const scope = buildOperatingScopeFromSearch(search, { fundAccountId: accountA }, "/portfolio");
    expect(scope.fundAccountId).toBe(accountB);
    expect(appendOperatingScopeToRoute(`/portfolio${search}`, buildOperatingScopeFromSearch("", { fundAccountId: accountA })))
      .toBe(`/portfolio${search}`);
    expect(removeOperatingScopeFromSearch(search, "/portfolio")).toBe("?tab=details");
    expect(removeOperatingScopeFromSearch(search, "/accounting/accounts/detail")).toBe(search);
  });

  it("replaces a stale date range as a unit while preserving the destination's book and tab", () => {
    const previous = { from: "2026-03-01", to: "2026-03-31" };
    const fresh = buildOperatingScopeFromSearch("?asOf=2026-04-01", previous);
    expect(fresh.queryParams.map((item) => item.key)).toEqual(["asOf"]);
    const target = "/accounting/ledger?ledgerBookId=B&tab=balance&asOf=2026-04-01#proof";
    expect(appendOperatingScopeToRoute(target, buildOperatingScopeFromSearch("", previous))).toBe(target);
    expect(summarizeOperatingScopeForRoute(target, buildOperatingScopeFromSearch("", previous))).toBeNull();
  });
});

describe("complete shared scope navigation", () => {
  it("retains the account through Data and the subject and period through Settings", () => {
    const search = "?scopeMode=complete&symbol=AAPL&fundAccountId=A&runId=R&asOf=2026-11-30";
    let scope = buildOperatingScopeFromSearch(search);
    for (const path of ["/data", "/settings", "/trading"]) {
      const link = appendOperatingScopeToRoute(path, scope);
      expect(link).toBe(path + search);
      scope = buildOperatingScopeFromSearch(new URL(link, "https://example.test").search, null, path);
    }
    expect(appendOperatingScopeToRoute("/portfolio?accountId=B&from=2026-01-01", scope))
      .toBe("/portfolio?accountId=B&from=2026-01-01&scopeMode=complete&symbol=AAPL&runId=R");
  });


  it.each(["", "&symbol=AAPL"])("preserves isolation through shell links %s", selection => {
    const search = "?scopeMode=complete" + selection;
    const scope = buildOperatingScopeFromSearch(search, { fundAccountId: "recipient", symbol: "IBM" });
    expect(appendOperatingScopeToRoute("/trading#orders", scope)).toBe("/trading" + search + "#orders");
    expect(appendOperatingScopeToRoute("/trading?recordScope=1", scope)).toBe("/trading?recordScope=1");
    expect(removeOperatingScopeFromSearch(search + "&tab=history")).toBe("?tab=history");
  });
});
