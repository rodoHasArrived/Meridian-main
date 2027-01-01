import { ACCOUNTING_NAVIGATION_ITEMS } from "@/lib/accounting-navigation";
import { WORKSTATION_ROUTE_CATALOG, marketDataDeskPath, workspacePath, type WorkstationRouteKey } from "@/lib/workspace";
import type { WorkspaceKey } from "@/types";
import type { FixedIncomeCapabilityId } from "@/lib/fixed-income-capabilities";
export { FIXED_INCOME_CAPABILITIES as WORKSTATION_CAPABILITY_TRACES } from "@/lib/fixed-income-capabilities";

export interface WorkstationFeatureDefinition {
  id: string;
  label: string;
  description: string;
  route: string;
  /** Search aliases stay separate from the purpose shown to the operator. */
  keywords: readonly string[];
  paletteLabel?: string;
  match?: "exact" | "prefix";
  /** Trace to service/API/client/action/permission and acceptance evidence. */
  capabilityIds?: readonly FixedIncomeCapabilityId[];
}

function feature(
  routeKey: WorkstationRouteKey,
  label: string,
  description: string,
  keywords: readonly string[] = [],
  options: Partial<Pick<WorkstationFeatureDefinition, "id" | "paletteLabel" | "match">> = {}
): WorkstationFeatureDefinition {
  const route = WORKSTATION_ROUTE_CATALOG[routeKey];
  return { id: route.slice(1).replaceAll("/", "-"), label, description, keywords, route, ...options };
}

type FeaturePurpose = Pick<WorkstationFeatureDefinition, "description" | "keywords" | "paletteLabel"> & { id?: string };

// Accounting keeps its lifecycle groups and active detail-route ownership in its
// existing browse model. Both navigation and search consume those same routes.
const ACCOUNTING_FEATURE_PURPOSES: Record<string, FeaturePurpose> = {
  today: { description: "Review today's accounting work, close blockers, and next actions.", keywords: ["close cockpit", "daily close", "accounting overview"] },
  "operations-continuity": { description: "Follow the close checklist, next steps, decisions, and retained evidence.", keywords: ["close workflow", "close the books", "handoff", "month end"] },
  "close-calendar": { description: "Review accounting periods, close dates, and upcoming deadlines.", keywords: ["period close", "month end", "deadlines"] },
  ledger: { description: "Explore posted ledger balances, trial balance and retained disposal tax results.", keywords: ["general ledger", "trial balance", "account balances", "disposal tax", "tax character", "recognized gain or loss", "deferred loss"] },
  "factor-paydown": { description: "Preview factor paydown and prepare an evidence-bound review draft.", keywords: ["principal paydown", "factor", "basis relief", "bond paydown", "MBS paydown"] },
  consolidation: { description: "Preview group consolidation and prepare intercompany elimination drafts for review.", keywords: ["intercompany balances", "intercompany eliminations", "elimination journals", "consolidate entities"] },
  "fund-fees": { description: "Schedule management fees, performance fees and expenses, and follow each run to its journal.", keywords: ["management fee", "performance fee", "incentive fee", "high-water mark", "hurdle", "crystallize", "expense accrual", "audit fee"] },
  "fixed-assets": { description: "Register fixed assets, schedule month-end depreciation and follow each run to its journal.", keywords: ["depreciation", "asset register", "net book value", "useful life", "salvage value", "retire asset", "accumulated depreciation", "equipment"] },
  adjustments: { description: "Review and prepare journal entries and accounting adjustments.", keywords: ["journal entries", "debits credits", "adjustment"] },
  "capital-accounts": { description: "Review investor capital balances and retained capital-account activity.", keywords: ["investor balances", "capital statements"] },
  "capital-calls": { description: "Review capital calls, contributions, and funding obligations.", keywords: ["investor funding", "contributions", "commitments"] },
  "security-master": { description: "Review reference-data coverage, identifier conflicts, and trusted instruments.", keywords: ["instrument reference data", "security identifiers", "assets", "fixed income", "bond analytics", "bond yield", "bond ladder", "bond conventions", "floating coupons", "observed fixings", "rates ingestion"] },
  "statement-import": { description: "Upload a statement, preview its records, and validate it before import.", keywords: ["import statement", "upload statement", "bank statement", "broker statement"] },
  casework: { id: "accounting-reconciliation", description: "Match source activity, investigate differences, and review reconciliation sign-off.", keywords: ["casework", "reconciliation breaks", "match transactions", "account differences", "reconcile accounts", "account oversight", "account cash forecast", "close prices"] },
  "external-gl": { id: "accounting-external-gl-reconciliation", description: "Compare Meridian balances with connected accounting systems and review bounded onboarding evidence.", keywords: ["external general ledger", "accounting system balances", "quickbooks", "accounting onboarding", "onboard accounting", "external gl reconciliation"] },
  "trial-balance-file": { description: "Compare a trial-balance file from any general ledger with posted Meridian balances, and export Meridian's trial balance.", keywords: ["import trial balance", "upload trial balance", "external trial balance", "gl trial balance", "export trial balance", "account mapping", "administrator trial balance", "reconcile general ledger"] },
  "margin-control": { description: "Compare the margin each broker reports with Meridian's estimate, review financing charges, and test a hypothetical price move.", keywords: ["margin", "margin call", "prime broker", "buying power", "stock borrow", "financing costs", "margin stress", "maintenance requirement"] },
  exceptions: { description: "Investigate accounting exceptions and the blockers that need attention.", keywords: ["errors", "issues", "breaks", "blockers"] },
  "price-changes": { description: "Find posted prices whose source later changed, what each one posted, and the research that used it.", keywords: ["price correction", "restated price", "re-mark", "valuation correction", "stale mark"] },
  approvals: { description: "Review controlled decisions awaiting approval and their supporting evidence.", keywords: ["approval inbox", "pending review", "sign off"] },
  "entity-setup": { description: "Set up entities and the fund structure used by accounting workflows.", keywords: ["fund setup", "entity structure", "new entity"] },
  configure: { description: "Configure ledger books, accounts, mappings, and posting rules.", keywords: ["accounting setup", "chart of accounts", "posting rules", "ledger books", "bond calculation cutover", "bond readiness"] }
};

/** Primary destinations shared by the sidebar and local feature search. */
export const WORKSPACE_NAVIGATION_FEATURES: Readonly<Record<WorkspaceKey, readonly WorkstationFeatureDefinition[]>> = {
  trading: [
    feature("trading", "Overview", "Review trading activity and the next controlled action.", [], { match: "exact" }),
    feature("tradingOrders", "Orders", "Review trading orders and their execution status.", ["order status", "executions", "fills"]),
    feature("tradingPositions", "Positions", "Inspect trading positions and current exposure.", ["holdings", "open positions"]),
    feature("tradingRisk", "Risk", "Review trading risk and the limits affecting execution.", ["risk limits", "exposure", "buying power"]),
  ],
  portfolio: [
    feature("portfolio", "Overview", "Review portfolio holdings, exposure, and performance.", [], { match: "exact" }),
    feature("portfolioAttribution", "Attribution", "Explore what contributed to portfolio performance.", ["performance attribution", "returns", "profit and loss"]),
    feature("portfolioAssetDetail", "Asset detail", "Inspect an asset's positions, activity, and supporting records.", ["asset positions", "holding details", "cash-flow scenarios", "contractual cash flows", "prepayment scenarios", "call put scenarios", "retained cash-flow runs"]),
    feature("portfolioBrokerageSync", "Brokerage sync", "Review household brokerage account sync status and recovery actions.", ["sync broker", "brokerage account", "account synchronization"]),
    feature("portfolioCashLadder", "Cash ladder", "Review projected cash flows and upcoming funding needs.", ["cash forecast", "cash flow", "liquidity", "funding schedule", "coupon income", "bond maturities", "bond cash flows"]),
    feature("portfolioFamilyOffice", "Family office", "Review family net worth, entity ownership, asset-class exposure, commitments, breaks, and stale valuations.", ["net worth", "household", "family assets"]),
    feature("portfolioHoldingsMigration", "Holdings migration", "Stage a holdings file from another system, review it, and accept it into an account.", ["import holdings", "opening positions", "migrate holdings", "holdings file", "opening balances"]),
    feature("portfolioAccountActivity", "Account activity", "Bring in a broker or custodian transaction file, keep what is new or corrected, and check it against holdings snapshots.", ["import transactions", "transaction history", "activity file", "broker statement activity", "trade history", "roll-forward", "holdings roll forward", "activity register"]),
    feature("portfolioTaxLots", "Tax lots", "Bring in open lots with their acquisition dates and costs, tie them to holdings, and compare them with another system.", ["import tax lots", "open lots", "cost basis", "acquisition dates", "holding period", "lot file", "lot reconciliation"]),
    feature("portfolioLoanBook", "Loan book", "Review lending exposure, loan balances, and servicing activity.", ["loans", "loan portfolio", "lending", "debt"]),
    feature("portfolioObligations", "Obligations", "See what is due, overdue or soon due across loans, bond income, dividends and intercompany deadlines.", ["obligation agenda", "debt service", "coupon income", "dividend dates", "overdue receipts", "intercompany deadlines", "financial calendar"]),
    feature("portfolioNav", "NAV", "Compare net asset value with a prior date, in total and by asset class.", ["net asset value", "nav change", "prior period", "month over month"])
  ],
  accounting: ACCOUNTING_NAVIGATION_ITEMS.map((item) => {
    const purpose = ACCOUNTING_FEATURE_PURPOSES[item.id];
    return { ...item, ...purpose, id: purpose.id ?? `accounting-${item.id}` };
  }),
  reporting: [
    feature("reporting", "Overview", "Review reporting work and the outputs needing attention.", [], { match: "exact" }),
    feature("reportingLibrary", "Report Library", "Find a report template and choose the report you need.", ["available reports", "report templates", "find report"]),
    feature("reportingScheduled", "Scheduled Reports", "Review recurring reports and their delivery schedules.", ["automated reports", "recurring reports", "report schedule"]),
    feature("reportingRunParameters", "Run Report", "Choose a report, set its parameters, and review it before running.", ["run a report", "generate report", "create report"]),
    feature("reportingOperationsRecord", "Operations record", "Trace source records through accounting evidence and report-pack publication.", ["source to report", "audit trail", "operations workflow"]),
    feature("reportingReportPacks", "Report packs", "Open approval-ready report packet review and outputs.", ["report packet", "review reports", "delivery evidence"]),
    feature("reportingEvidence", "Evidence", "Inspect packet completeness, stale evidence, and lineage.", ["audit evidence", "provenance", "report lineage", "evidence workbench"]),
    feature("reportingExports", "Report exports", "Run on-demand reports and review generated export run status.", ["download reports", "export report", "report files"])
  ],
  strategy: [
    feature("strategy", "Overview", "Review strategy runs, comparisons, and research progress.", [], { match: "exact" }),
    feature("strategyLibrary", "Strategy library", "Find a strategy, select a revision and resume its research or deployment review.", ["open strategy", "strategy workspace", "research projects", "experiments", "strategy history", "compatibility"]),
    feature("strategyWorkspaces", "Panel workspaces", "Arrange linked panels for instrument research, strategy formulation, portfolio analysis, trading supervision and accounting investigations.", ["panel workspace", "linked panels", "dock panels", "split layout", "instrument research", "research workspace"]),
    feature("strategyDesigner", "Designer", "Draft a strategy from templates and editable cells, then backtest it for a selected brokerage account.", ["design strategy", "create strategy", "strategy builder"]),
    feature("strategyBuilder", "Builder", "Write a strategy as rules in a form, with checks as you type, and run a research backtest.", ["strategy definition", "strategy rules", "research backtest", "rule builder", "strategy builder"]),
    feature("strategyCoveredCall", "Covered call", "Configure covered-call chain preview, run backtests, and review payoff evidence.", ["covered call backtest", "options strategy", "payoff"]),
    feature("strategyPromotions", "Promotions", "Compare retained runs, and review the evidence a tested strategy needs before paper trading.", ["compare runs", "strategy promotion", "paper trading approval", "promote strategy"]),
    feature("strategyLab", "Strategy Lab", "Check which studies have the data they need, and inspect study results. It does not start a backtest.", ["backtest", "test strategy", "research strategies"]),
    feature("strategyQuantLab", "Quant Lab", "Write and run your own research scripts, with templates, plots, and metrics.", ["research scripts", "quantitative research", "python"]),
    feature("strategyRunLedger", "Run Ledger Explorer", "Inspect a strategy run's simulated ledger, trial balance, and journal evidence.", ["backtest ledger", "simulation journals", "strategy accounting"])
  ],
  data: [
    feature("data", "Overview", "Review data collection, provider health, and data quality.", [], { match: "exact" }),
    feature("dataImport", "Import data", "Load a file, preview its records, and validate the import before committing it to a data workflow.", ["upload data", "import file", "csv import", "import", "data import"]),
    feature("dataProviders", "Provider health", "Check whether each data provider is working. Credentials are entered in Provider Connections.", ["providers", "provider catalog", "provider routing", "data provider health", "data connections", "connection status"]),
    feature("dataQuotes", "Market data", "Inspect quotes, trades, depth, charts, and staged tickets.", ["live quotes", "prices", "market charts", "ticker"]),
    { ...feature("dataQuotes", "Options screening", "Inspect provider option chains with greeks, screen calls and puts, construct a strategy basket, and inspect dated broker assessments.", ["options", "delta", "option chain", "greeks", "expirations", "broker assessment", "strategy basket"], { id: "data-options", paletteLabel: "Options screening" }), route: marketDataDeskPath("options") },
    feature("dataOperations", "Ingestion operations", "Preview, trigger, and review historical data backfill jobs.", ["historical prices", "price history", "historical data", "backfill", "backfill queues", "operations"], { id: "data-backfills" }),
    // The Backfill queue view used to be reachable only from the Data in-page tab strip; with the
    // sidebar as the single sub-route navigation it needs its own entry. Its own id: the
    // ingestion-operations entry above already owns "data-backfills".
    feature("dataBackfills", "Backfill queue", "Review historical repair jobs with their status, ranges, and result evidence.", ["backfill queue", "historical repair", "repair jobs"], { id: "data-backfill-queue" }),
    feature("dataAssurance", "Storage assurance", "Review stored-data integrity, coverage, and assurance checks.", ["assurance", "data quality", "storage checks", "data integrity", "retention", "preservation hold", "legal hold", "disposal receipts"]),
    feature("dataExports", "Data exports", "Review and export retained market data for downstream use.", ["download data", "export market data", "data files"]),
    feature("dataQuery", "SQL query", "Query retained data with SQL and inspect the returned records.", ["sql", "query data", "database query"])
  ],
  settings: [
    feature("settings", "Overview", "Review workstation preferences, access, and connection setup.", [], { match: "exact" }),
    feature("settingsPreferences", "Preferences", "Adjust workstation preferences and display behavior.", ["appearance", "display settings", "personal preferences"]),
    feature("settingsAccess", "Access", "Review the controls governing operator access.", ["permissions", "roles", "users", "operator access"]),
    feature("settingsProviders", "Provider Connections", "Enter and verify the credentials for data and brokerage providers.", ["connect provider", "connect broker", "provider setup", "credentials"]),
    feature("settingsAccountingSystems", "Accounting Systems", "Configure the connected accounting system and review its integration setup.", ["connect accounting", "accounting integration", "external gl setup"]),
    feature("settingsBacktestCosts", "Backtest Costs", "Set the commission, slippage, and fill presets simulated runs use.", ["cost preset", "fill preset", "slippage", "commission", "transaction costs"]),
    feature("settingsDiagnostics", "Diagnostics", "Inspect workstation health and find recovery information.", ["troubleshoot", "system health", "recovery", "errors"])
  ]
};

/** Existing deep-link views and useful wired routes outside the primary rail. */
const FEATURE_SHORTCUTS: readonly WorkstationFeatureDefinition[] = [
  { id: "today", label: "Today", description: "Review the ranked operator queue across workspaces.", keywords: ["daily control tower", "home", "queue"], route: "/today" },
  { id: "operational-readiness", label: "Operational readiness", description: "Review cross-workspace blockers and next actions in Today.", keywords: ["readiness console", "trading readiness", "ready to trade", "trading blockers", "paper trading checks"], route: "/today?view=readiness" },
  { id: "accounting-bond-analytics", label: "Bond analytics", description: "Select a bond to calculate price, yield, accrued interest, duration, convexity and DV01.", keywords: ["fixed income", "bond yield", "duration", "convexity", "dv01"], route: `${WORKSTATION_ROUTE_CATALOG.accountingSecurityMaster}?tab=evidence&bondAction=analytics`, capabilityIds: ["bond-analytics-migration"] },
  { id: "accounting-bond-conventions", label: "Bond convention migration", description: "Select a bond, preview convention differences and stage a draft for independent review.", keywords: ["coupon units", "bond migration", "day count", "conventions"], route: `${WORKSTATION_ROUTE_CATALOG.accountingSecurityMaster}?tab=evidence&bondAction=migration`, capabilityIds: ["bond-analytics-migration"] },
  { id: "accounting-bond-ladders", label: "Issuer and maturity ladders", description: "Browse retained bonds by issuer or maturity window, then open instrument details.", keywords: ["bond ladder", "issuer ladder", "maturity ladder", "fixed income"], route: `${WORKSTATION_ROUTE_CATALOG.accountingSecurityMaster}#bond-ladders`, capabilityIds: ["issuer-maturity-ladders"] },
  { id: "accounting-account-forecasts", label: "Account cash forecasts", description: "Select an account-owned ledger book and prepare a cash forecast with retained evidence and dated FX.", keywords: ["account forecast", "dated fx", "account cash", "forecast history"], route: `${WORKSTATION_ROUTE_CATALOG.accountingReconciliation}?oversight=forecast#account-oversight`, capabilityIds: ["account-forecasts-close-prices"] },
  { id: "accounting-reviewed-close-prices", label: "Reviewed close prices", description: "Select an account-owned ledger book to prepare and review retained close prices.", keywords: ["close price", "account prices", "reviewed prices"], route: `${WORKSTATION_ROUTE_CATALOG.accountingReconciliation}?oversight=prices#account-oversight`, capabilityIds: ["account-forecasts-close-prices"] },
  { id: "data-watchlist", label: "Watchlist", description: "Add symbols and starter packs from the Market Data desk watchlist view.", keywords: ["watch list", "follow symbols", "add ticker"], route: `${WORKSTATION_ROUTE_CATALOG.dataQuotes}?view=watchlist` },
  { id: "data-alerts", label: "Price alerts", description: "Create local quote-threshold alerts from the Market Data desk alerts view.", keywords: ["price notification", "quote alert", "price threshold"], route: `${WORKSTATION_ROUTE_CATALOG.dataQuotes}?view=alerts` },
  { id: "portfolio-loss-study", label: "Losses on past days", description: "See what your current holdings would have lost on each past market day.", keywords: ["loss study", "value at risk", "var", "worst day"], route: `${WORKSTATION_ROUTE_CATALOG.portfolio}?riskStudy=portfolio-loss-study#portfolio-loss-study` },
  { id: "portfolio-scenario", label: "What-if market move", description: "See how a price fall or volatility change would affect your current holdings.", keywords: ["scenario", "stress test", "market fall", "what if"], route: `${WORKSTATION_ROUTE_CATALOG.portfolio}?riskStudy=portfolio-scenario#portfolio-scenario` },
  { id: "strategy-formula-workbench", label: "Formula Workbench", description: "Author cell-based strategy formulas from the Quant Lab formulas tab.", keywords: ["strategy formulas"], route: `${WORKSTATION_ROUTE_CATALOG.strategyQuantLab}?view=formulas` },
  feature("settingsAlpacaProviderGuidedSetup", "Alpaca guided setup", "Configure and verify paper credentials before reviewing advanced runtime evidence.", ["connect alpaca", "alpaca credentials", "paper account setup"], { id: "settings-provider-setup" }),
  feature("accountingApprovalInbox", "Close plan approvals", "List the approvals attached to close plans that await a reviewer.", ["approvals inbox", "close sign-off"]),
  feature("reportingReportBuilder", "Report Builder", "Design a report and review its output configuration.", ["build report", "custom report", "report design"]),
  feature("reportingRunStatus", "Report Run Status", "Review report jobs, completed runs, and failures needing attention.", ["report queue", "report progress", "report history"]),
  feature("reportingGovernance", "Reporting Governance", "Review report access, approval, lifecycle, and audit controls.", ["report permissions", "report approvals", "report audit"])
];

export const WORKSTATION_SEARCH_FEATURES: readonly WorkstationFeatureDefinition[] = [
  ...Object.entries(WORKSPACE_NAVIGATION_FEATURES).flatMap(([workspaceKey, features]) =>
    features.filter((entry) => entry.route !== workspacePath(workspaceKey as WorkspaceKey))
  ),
  ...FEATURE_SHORTCUTS
];
