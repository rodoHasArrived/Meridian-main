import { describe, expect, it, vi } from "vitest";
import { VALUE_STATE_LABELS } from "@/lib/format";
import {
  buildLinkedRunEvidenceLabel,
  buildPortfolioRunComparisonSummary,
  buildPortfolioRunDrillInSummary,
  buildPortfolioScreenViewModel,
  buildPortfolioFallbackMetrics,
  resolveRetainedPortfolioRunLabel,
  resolveBrokerageAccountFilterKeyCommand
} from "@/screens/portfolio-screen.view-model";
import type {
  BrokerageConnectionStatus,
  BrokerageHouseholdPortfolio,
  AccountingWorkspaceResponse,
  MultiAssetCoverageSummary,
  PortfolioWorkspaceResponse,
  StrategyWorkspaceResponse,
  StrategyRunContinuityDto,
  TradingWorkspaceResponse
} from "@/types";

const trading: TradingWorkspaceResponse = {
  metrics: [],
  positions: [
    {
      symbol: "AAPL",
      side: "Long",
      quantity: "100",
      averagePrice: "188.10",
      markPrice: "189.00",
      dayPnl: "+$90",
      unrealizedPnl: "+$90",
      exposure: "$18,900"
    }
  ],
  openOrders: [],
  fills: [],
  risk: {
    state: "Healthy",
    summary: "",
    netExposure: "$18,900",
    grossExposure: "$18,900",
    var95: "$900",
    maxDrawdown: "0%",
    buyingPowerUsed: "10%",
    activeGuardrails: []
  },
  brokerage: {
    provider: "Alpaca",
    account: "PA-DEMO",
    environment: "paper",
    connection: "Connected",
    lastHeartbeat: "1s ago",
    orderIngress: "healthy",
    fillFeed: "healthy",
    notes: ""
  }
};

const strategy: StrategyWorkspaceResponse = {
  metrics: [],
  runs: [
    {
      id: "run-1",
      strategyName: "Mean Reversion",
      engine: "Native",
      mode: "paper",
      status: "Running",
      dataset: "US Equities",
      window: "90d",
      pnl: "+4.2%",
      netPnlValue: { exactValue: "10000.00", currency: "USD", basis: "NetPnl", availability: "Complete" },
      totalReturnValue: { exactValue: "0.05", basis: "TotalReturn", availability: "Complete" },
      sharpe: "1.20",
      sharpeMethodology: "Annualized daily excess returns",
      lastUpdated: "2m ago",
      notes: "",
      promotionState: "Promoted"
    }
  ]
};

const accounting: AccountingWorkspaceResponse = {
  metrics: [],
  reconciliationQueue: [],
  breakQueue: [],
  cashFlow: {
    totalCash: 120000,
    totalLedgerCash: 120500,
    netVariance: 500,
    totalFinancing: 0,
    runsWithCashSignals: 2,
    runsWithCashVariance: 1,
    tone: "warning",
    summary: "1 run needs variance review."
  },
  reporting: {
    profileCount: 0,
    recommendedProfiles: [],
    profiles: [],
    reportPackTargets: [],
    summary: ""
  }
};

const multiAssetCoverage: MultiAssetCoverageSummary = {
  fundAccountId: "all",
  entity: "portfolio",
  asOfUtc: "2026-06-02T00:00:00Z",
  metrics: [
    { id: "multi-asset-classes", label: "Asset classes", value: "5", delta: "covered", tone: "default" },
    { id: "multi-asset-review", label: "Review required", value: "4", delta: "evidence gaps", tone: "warning" }
  ],
  assetClasses: [
    {
      assetClass: "Equity",
      displayName: "Equities",
      status: "Ready",
      statusLabel: "Ready",
      summary: "Listed equity coverage.",
      evidenceRequirements: [
        { requirementId: "Equity:security-master-identifiers", label: "Identifiers", category: "SecurityMaster", status: "Ready", evidenceRoute: "/api/workstation/security-master/securities", required: true }
      ],
      blockers: [],
      drillThroughTargets: [
        { targetId: "Equity:security-master-passport", targetType: "SecurityMasterPassport", label: "Security Master passport/profile", route: "/api/workstation/security-master/securities", evidenceLink: null, status: "Ready", source: "SecurityMaster" },
        { targetId: "Equity:provider-evidence", targetType: "ProviderEvidence", label: "Provider evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://equity/aapl", status: "Ready", source: "ProviderLedgerReconciliation" },
        { targetId: "Equity:reconciliation-case", targetType: "ReconciliationCase", label: "Reconciliation break/case", route: "/api/reconciliation/runs", evidenceLink: null, status: "Ready", source: "ProviderLedgerReconciliation" },
        { targetId: "Equity:ledger-mapping", targetType: "LedgerMapping", label: "Ledger mapping/evidence", route: "/api/fund-structure/ledger-mapping-assignments", evidenceLink: null, status: "Ready", source: "LedgerPeriodPostingGuard" },
        { targetId: "Equity:close-readiness", targetType: "CloseReadiness", label: "Close readiness", route: "/api/workstation/portfolio/multi-asset-coverage", evidenceLink: null, status: "Ready", source: "FundAccountCloseReadinessService" }
      ],
      ledgerClassification: { classification: "Security position" },
      reconciliationSignals: { breaks: "quantity, market value, cash" }
    },
    {
      assetClass: "FixedIncome",
      displayName: "Corporate bonds",
      status: "Degraded",
      statusLabel: "Degraded",
      summary: "Bond coverage is usable with stale provider evidence.",
      evidenceRequirements: [
        { requirementId: "FixedIncome:security-master-identifiers", label: "Identifiers", category: "SecurityMaster", status: "Ready", evidenceRoute: "/api/workstation/security-master/securities", required: true },
        { requirementId: "FixedIncome:price-evidence", label: "Price evidence", category: "ProviderEvidence", status: "Degraded", evidenceRoute: "/api/workstation/data-operations", required: true }
      ],
      blockers: [],
      drillThroughTargets: [
        { targetId: "FixedIncome:security-master-passport", targetType: "SecurityMasterPassport", label: "Security Master passport/profile", route: "/api/workstation/security-master/securities", evidenceLink: null, status: "Ready", source: "SecurityMaster" },
        { targetId: "FixedIncome:provider-evidence", targetType: "ProviderEvidence", label: "Provider evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://bond/factor", status: "Degraded", source: "ProviderLedgerReconciliation" },
        { targetId: "FixedIncome:reconciliation-case", targetType: "ReconciliationCase", label: "Reconciliation break/case", route: "/api/reconciliation/runs", evidenceLink: "case://factor-gap", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "FixedIncome:ledger-mapping", targetType: "LedgerMapping", label: "Ledger mapping/evidence", route: "/api/fund-structure/ledger-mapping-assignments", evidenceLink: null, status: "Ready", source: "LedgerPeriodPostingGuard" },
        { targetId: "FixedIncome:close-readiness", targetType: "CloseReadiness", label: "Close readiness", route: "/api/workstation/portfolio/multi-asset-coverage", evidenceLink: null, status: "ReviewRequired", source: "FundAccountCloseReadinessService" }
      ],
      ledgerClassification: { classification: "Amortized-cost security position" },
      reconciliationSignals: { breaks: "principal, accrued interest, market value" }
    },
    {
      assetClass: "DirectLoan",
      displayName: "Private credit / loans",
      status: "ReviewRequired",
      statusLabel: "Review required",
      summary: "Private-credit coverage requires retained borrower, commitment, covenant, paydown, and obligation evidence.",
      evidenceRequirements: [
        { requirementId: "DirectLoan:security-master-identifiers", label: "Identifiers", category: "SecurityMaster", status: "Ready", evidenceRoute: "/api/workstation/security-master/securities", required: true },
        { requirementId: "DirectLoan:provider-evidence", label: "Provider evidence", category: "ProviderEvidence", status: "ReviewRequired", evidenceRoute: "/api/workstation/data-operations", required: true },
        { requirementId: "DirectLoan:ledger-classification", label: "Ledger classification", category: "Ledger", status: "Ready", evidenceRoute: "/api/workstation/accounting", required: true }
      ],
      blockers: [
        { code: "DirectLoan:provider-evidence-review", severity: "Review", message: "Private credit needs loan schedule, unfunded commitment, covenant, paydown, and obligation evidence.", source: "ProviderEvidence", evidenceRoute: "/api/workstation/portfolio/multi-asset-coverage" }
      ],
      drillThroughTargets: [
        { targetId: "DirectLoan:security-master-passport", targetType: "SecurityMasterPassport", label: "Security Master passport/profile", route: "/api/workstation/security-master/securities", evidenceLink: "loan://passport/acme", status: "Ready", source: "SecurityMaster" },
        { targetId: "DirectLoan:provider-evidence", targetType: "ProviderEvidence", label: "Provider evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://loan/acme", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "DirectLoan:reconciliation-case", targetType: "ReconciliationCase", label: "Reconciliation break/case", route: "/api/workstation/reconciliation/runs", evidenceLink: "case://loan-schedule-gap", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "DirectLoan:ledger-mapping", targetType: "LedgerMapping", label: "Ledger mapping/evidence", route: "/api/fund-structure/ledger-mapping-assignments", evidenceLink: "ledger://loan/acme", status: "Ready", source: "LedgerPeriodPostingGuard" },
        { targetId: "DirectLoan:close-readiness", targetType: "CloseReadiness", label: "Close readiness", route: "/api/workstation/portfolio/multi-asset-coverage", evidenceLink: null, status: "ReviewRequired", source: "FundAccountCloseReadinessService" },
        { targetId: "DirectLoan:loan-schedule-evidence", targetType: "LoanScheduleEvidence", label: "Loan schedule and borrower notices", route: "/api/workstation/data-operations", evidenceLink: "provider://loan/acme", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "DirectLoan:commitment-covenant-evidence", targetType: "CommitmentCovenantEvidence", label: "Commitment, unfunded commitment, and covenant evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://loan/acme", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "DirectLoan:paydown-obligation-ledger", targetType: "PaydownObligationLedger", label: "Paydown and obligation ledger support", route: "/api/workstation/accounting", evidenceLink: "ledger://loan/acme", status: "Ready", source: "LoanAccountingProjector" },
        { targetId: "DirectLoan:direct-lending-rule-kernel", targetType: "DirectLendingRuleKernel", label: "Direct-lending F# rule kernel evidence", route: "/api/workstation/accounting", evidenceLink: "ledger://loan/acme", status: "Ready", source: "Meridian.FSharp.DirectLending.Aggregates" }
      ],
      ledgerClassification: { classification: "Loan receivable / unfunded commitment obligation" },
      reconciliationSignals: { breaks: "loan schedule, commitment, paydown, obligation" }
    },
    {
      assetClass: "StructuredCredit",
      displayName: "Structured credit",
      status: "ReviewRequired",
      statusLabel: "Review required",
      summary: "Structured-credit coverage requires trustee, servicer, factor, collateral tape, valuation, and remittance evidence.",
      evidenceRequirements: [
        { requirementId: "StructuredCredit:security-master-identifiers", label: "Identifiers", category: "SecurityMaster", status: "Ready", evidenceRoute: "/api/workstation/security-master/securities", required: true },
        { requirementId: "StructuredCredit:provider-evidence", label: "Provider evidence feeds: Trustee report, Factor schedule, Collateral tape, Dealer pricing, Cash remittance", category: "ProviderEvidence", status: "ReviewRequired", evidenceRoute: "/api/workstation/data-operations", required: true }
      ],
      blockers: [
        { code: "StructuredCredit:provider-evidence-review", severity: "Review", message: "Structured credit needs retained trustee, factor schedule, collateral tape, valuation, and cash remittance evidence.", source: "ProviderEvidence", evidenceRoute: "/api/workstation/portfolio/multi-asset-coverage" }
      ],
      drillThroughTargets: [
        { targetId: "StructuredCredit:security-master-passport", targetType: "SecurityMasterPassport", label: "Security Master passport/profile", route: "/api/workstation/security-master/securities", evidenceLink: "structured://passport/clo", status: "Ready", source: "SecurityMaster" },
        { targetId: "StructuredCredit:provider-evidence", targetType: "ProviderEvidence", label: "Provider evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://structured/clo", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "StructuredCredit:reconciliation-case", targetType: "ReconciliationCase", label: "Reconciliation break/case", route: "/api/reconciliation/runs", evidenceLink: "case://structured-factor-gap", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "StructuredCredit:ledger-mapping", targetType: "LedgerMapping", label: "Ledger mapping/evidence", route: "/api/fund-structure/ledger-mapping-assignments", evidenceLink: null, status: "Ready", source: "LedgerPeriodPostingGuard" },
        { targetId: "StructuredCredit:close-readiness", targetType: "CloseReadiness", label: "Close readiness", route: "/api/workstation/portfolio/multi-asset-coverage", evidenceLink: null, status: "ReviewRequired", source: "FundAccountCloseReadinessService" },
        { targetId: "StructuredCredit:trustee-servicer-remittance", targetType: "StructuredCreditTrusteeEvidence", label: "Trustee, servicer, and cash remittance evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://structured/clo", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "StructuredCredit:factor-schedule", targetType: "FactorScheduleEvidence", label: "Factor schedule evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://structured/clo", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "StructuredCredit:collateral-tape", targetType: "StructuredCollateralTape", label: "Collateral tape evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://structured/clo", status: "ReviewRequired", source: "ProviderLedgerReconciliation" }
      ],
      ledgerClassification: { classification: "Structured credit security / factor amortization" },
      reconciliationSignals: { breaks: "factor schedule, collateral tape, trustee report" }
    },
    {
      assetClass: "CustomAsset",
      displayName: "Profile-backed private / other assets",
      status: "ReviewRequired",
      statusLabel: "Review required",
      summary: "Governed custom asset coverage.",
      evidenceRequirements: [
        { requirementId: "CustomAsset:governed-profile", label: "Profile", category: "Governance", status: "Ready", evidenceRoute: "/api/security-master/asset-profiles", required: true },
        { requirementId: "CustomAsset:provider-evidence", label: "Provider evidence", category: "ProviderEvidence", status: "ReviewRequired", evidenceRoute: "/api/workstation/data-operations", required: true }
      ],
      blockers: [
        { code: "CustomAsset:provider-evidence-review", severity: "Review", message: "Retained provider evidence is required.", source: "ProviderEvidence", evidenceRoute: "/api/workstation/portfolio/multi-asset-coverage" }
      ],
      drillThroughTargets: [
        { targetId: "CustomAsset:security-master-passport", targetType: "SecurityMasterPassport", label: "Security Master passport/profile", route: "/api/security-master/asset-profiles", evidenceLink: "profile://custom/private-credit", status: "Ready", source: "SecurityMaster" },
        { targetId: "CustomAsset:provider-evidence", targetType: "ProviderEvidence", label: "Provider evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://custom/profile-gap", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "CustomAsset:reconciliation-case", targetType: "ReconciliationCase", label: "Reconciliation break/case", route: "/api/reconciliation/runs", evidenceLink: "case://custom-profile-gap", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "CustomAsset:ledger-mapping", targetType: "LedgerMapping", label: "Ledger mapping/evidence", route: "/api/fund-structure/ledger-mapping-assignments", evidenceLink: null, status: "Ready", source: "LedgerPeriodPostingGuard" },
        { targetId: "CustomAsset:close-readiness", targetType: "CloseReadiness", label: "Close readiness", route: "/api/fund-accounts/00000000-0000-0000-0000-000000000001/close-readiness", evidenceLink: "close://custom-profile", status: "ReviewRequired", source: "FundAccountCloseReadinessService" },
        { targetId: "CustomAsset:profile-lineage", targetType: "AssetProfileLineage", label: "Approved profile lineage", route: "/api/security-master/asset-profiles", evidenceLink: "profile://custom/private-credit", status: "Ready", source: "SecurityAssetProfileGovernanceService" },
        { targetId: "CustomAsset:servicer-trustee-evidence", targetType: "ServicerTrusteeEvidence", label: "Servicer, trustee, warehouse, and factor evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://custom/profile-gap", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "CustomAsset:valuation-nav-evidence", targetType: "StructuredValuationEvidence", label: "NAV, dealer pricing, capital call, and distribution evidence", route: "/api/workstation/data-operations", evidenceLink: "provider://custom/profile-gap", status: "ReviewRequired", source: "ProviderLedgerReconciliation" },
        { targetId: "CustomAsset:obligation-close-evidence", targetType: "ObligationCloseEvidence", label: "Obligation schedule and close-readiness evidence", route: "/api/fund-accounts/00000000-0000-0000-0000-000000000001/close-readiness", evidenceLink: "close://custom-profile", status: "ReviewRequired", source: "FundAccountCloseReadinessService" }
      ],
      ledgerClassification: { classification: "Profile-derived classification" },
      reconciliationSignals: { breaks: "custom-profile evidence" }
    }
  ],
  drillThroughRoutes: {
    coverage: "/api/workstation/portfolio/multi-asset-coverage"
  }
};

const selectedRunContinuity: StrategyRunContinuityDto = {
  run: {
    summary: {
      runId: "run-1",
      strategyId: "strategy-1",
      strategyName: "Mean Reversion",
      mode: "Paper",
      engine: "Internal",
      status: "Running",
      startedAt: "2026-05-07T11:00:00Z",
      completedAt: null,
      datasetReference: "US Equities",
      feedReference: "alpaca-paper",
      portfolioId: null,
      ledgerReference: null,
      netPnl: 4200,
      totalReturn: 0.042,
      finalEquity: 104200,
      fillCount: 12,
      lastUpdatedAt: "2026-05-07T12:00:00Z",
      auditReference: "audit-run-1"
    },
    parameters: {},
    portfolio: null,
    ledger: null
  },
  lineage: {
    parentRunId: null,
    parentRun: null,
    childRuns: []
  },
  cashFlow: {
    asOf: "2026-05-07T12:00:00Z",
    currency: "USD",
    totalEntries: 3,
    totalInflows: 1000,
    totalOutflows: 500,
    netCashFlow: 500,
    projectedNetPosition: 120500,
    bucketCount: 1,
    nextBucketStart: null,
    nextBucketEnd: null,
    nextBucketNetFlow: null
  },
  reconciliation: null,
  continuityStatus: {
    hasRun: true,
    runHealth: "Healthy",
    hasFills: true,
    fillsHealth: "Healthy",
    hasPortfolio: false,
    portfolioHealth: "Missing",
    hasLedger: false,
    ledgerHealth: "Missing",
    hasCashFlow: true,
    cashFlowHealth: "Healthy",
    hasReconciliation: true,
    reconciliationHealth: "Healthy",
    asOfDriftMinutes: 0,
    openReconciliationBreaks: 0,
    securityCoverageIssueCount: 0,
    hasWarnings: true,
    warnings: [
      {
        code: "missing-portfolio",
        severity: "Critical",
        message: "Portfolio data is missing for the selected run.",
        sourceSeam: "portfolio"
      },
      {
        code: "missing-ledger",
        severity: "Critical",
        message: "Ledger data is missing for the selected run.",
        sourceSeam: "ledger"
      }
    ]
  }
};

const brokerageConnection: BrokerageConnectionStatus = {
  providerId: "alpaca",
  displayName: "Alpaca paper",
  state: "Connected",
  isConfigured: true,
  isConnected: true,
  authorizationUrl: null,
  connectedAt: "2026-05-07T11:50:00Z",
  expiresAt: null,
  lastError: null,
  warnings: [],
  scopes: ["trading:account", "brokerage-sync:read"],
  environment: "paper",
  externalAccountId: "PA123",
  verifiedAt: "2026-05-07T11:50:00Z",
  maskedKeyId: "********1234"
};

const brokeragePortfolio: BrokerageHouseholdPortfolio = {
  providerId: "alpaca",
  asOf: "2026-05-07T12:00:00Z",
  currencyTotals: [{ currency: "USD", cash: 150000, equity: 375000, accountCount: 2 }],
  warnings: [],
  accounts: [
    {
      fundAccountId: "fund-roth",
      providerId: "alpaca",
      externalAccountId: "alpaca-roth",
      displayName: "Alpaca Roth IRA",
      accountKind: "RothIra",
      health: "Healthy",
      cash: 50000,
      equity: 125000,
      buyingPower: 50000,
      currency: "USD",
      syncedAt: "2026-05-07T12:00:00Z",
      positionCount: 1,
      hasDuplicateLink: false,
      cashTransactionCount: 1,
      warnings: []
    },
    {
      fundAccountId: "fund-taxable",
      providerId: "alpaca",
      externalAccountId: "alpaca-taxable",
      displayName: "Alpaca Brokerage",
      accountKind: "TaxableBrokerage",
      health: "Healthy",
      cash: 100000,
      equity: 250000,
      buyingPower: 100000,
      currency: "USD",
      syncedAt: "2026-05-07T12:00:00Z",
      positionCount: 1,
      hasDuplicateLink: false,
      cashTransactionCount: 1,
      warnings: []
    }
  ],
  positions: [
    {
      fundAccountId: "fund-roth",
      providerId: "alpaca",
      externalAccountId: "alpaca-roth",
      accountKind: "RothIra",
      symbol: "AAPL",
      quantity: 10,
      averageEntryPrice: 150,
      marketPrice: 170,
      marketValue: 1700,
      unrealizedPnl: 200,
      assetClass: "equity",
      security: null,
      description: "Apple Inc.",
      positionId: "pos-aapl",
      currency: "USD"
    },
    {
      fundAccountId: "fund-taxable",
      providerId: "alpaca",
      externalAccountId: "alpaca-taxable",
      accountKind: "TaxableBrokerage",
      symbol: "MSFT",
      quantity: 5,
      averageEntryPrice: 300,
      marketPrice: 350,
      marketValue: 1750,
      unrealizedPnl: 250,
      assetClass: "equity",
      security: null,
      description: "Microsoft Corporation",
      positionId: "pos-msft",
      currency: "USD"
    }
  ]
};

const portfolio: PortfolioWorkspaceResponse = {
  metrics: [
    {
      id: "portfolio-equity",
      label: "Portfolio equity",
      value: "$625,000",
      delta: "+1.4%",
      tone: "success"
    }
  ],
  positions: [
    {
      symbol: "NVDA",
      side: "Long",
      quantity: "12",
      averagePrice: "840.00",
      markPrice: "850.00",
      dayPnl: "+$120",
      unrealizedPnl: "+$120",
      exposure: "$10,200"
    }
  ],
  risk: {
    ...trading.risk,
    summary: "Portfolio endpoint risk posture.",
    buyingPowerUsed: "22%"
  },
  brokerage: {
    ...trading.brokerage,
    account: "PF-ENDPOINT"
  },
  runs: [
    {
      runId: "portfolio-run-1",
      strategyName: "Portfolio Endpoint Run",
      engine: "Native",
      mode: "paper",
      status: "Completed",
      pnl: "+2.1%",
      sharpe: "1.10",
      dataset: "Live portfolio",
      window: "30d",
      lastUpdated: "1m ago",
      notes: "Sourced from portfolio workspace.",
      promotionState: "Promoted"
    }
  ],
  cashFlow: {
    ...accounting.cashFlow,
    netVariance: -125,
    summary: "Portfolio endpoint cash posture."
  }
};

describe("retained run display names", () => {
  it("uses only an exact retained run identity match", () => {
    expect(resolveRetainedPortfolioRunLabel(portfolio.runs[0].runId, portfolio, strategy)).toBe(portfolio.runs[0].strategyName);
    expect(resolveRetainedPortfolioRunLabel(strategy.runs[0].id, portfolio, strategy)).toBe(strategy.runs[0].strategyName);
    expect(resolveRetainedPortfolioRunLabel("unknown-retained-run", portfolio, strategy)).toBe("Retained run");
    expect(resolveRetainedPortfolioRunLabel("42", portfolio, strategy)).toBe("Run 42");
  });
});

describe("buildPortfolioScreenViewModel", () => {
  it("returns position rows from trading data", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting });
    expect(vm.hasPositions).toBe(true);
    expect(vm.positionRows).toHaveLength(1);
    expect(vm.positionRows[0].symbol).toBe("AAPL");
    expect(vm.positionRows[0].pnlTone).toBe("success");
    expect(vm.positionRows[0].isSelected).toBe(true);
    expect(vm.positionRows[0].expanded).toBe(true);
    expect(vm.positionRows[0].detailPanelId).toBe(vm.positionDetailId);
    expect(vm.selectedPosition?.title).toBe("AAPL");
  });

  it("returns run rows from strategy data", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting });
    expect(vm.hasRuns).toBe(true);
    expect(vm.runRows).toHaveLength(1);
    expect(vm.runRows[0].strategyName).toBe("Mean Reversion");
    expect(vm.runRows[0].promotionState).toBe("Promoted");
    expect(vm.runRows[0].modeBadgeVariant).toBe("paper");
    expect(vm.runRows[0].pnlTone).toBe("success");
    expect(vm.runRows[0].isSelected).toBe(true);
    expect(vm.runRows[0].expanded).toBe(true);
    expect(vm.runRows[0].detailPanelId).toBe(vm.runDetailId);
    const performance = "P&L $10,000.00, total return +5.00%, Sharpe 1.20";
    expect(vm.runRows[0].selectAriaLabel).toBe(`Inspect Mean Reversion run evidence, paper, Running, ${performance}`);
    expect(vm.runRows[0].ariaLabel).toContain(performance);
    expect(vm.selectedRun?.fields).toEqual(expect.arrayContaining([
      expect.objectContaining({ label: "P&L", value: "$10,000.00", tone: "success" }),
      expect.objectContaining({ label: "Total return", value: "+5.00%" }),
      expect.objectContaining({ label: "Sharpe", value: "1.20" }),
      expect.objectContaining({ label: "Sharpe methodology", value: "Annualized daily excess returns" })
    ]));
    expect(vm.selectedRun?.title).toBe("Mean Reversion");
    expect(vm.selectedRun?.statusDetail).toContain(`Running paper run. ${performance}`);
    expect(vm.runEvidenceChip).toEqual({ label: "Run evidence", value: "1 linked run" });
    expect(vm.selectedRunChip).toEqual({ label: "Selected run", value: "Mean Reversion" });
  });

  it("keeps return-only runs unranked and ignores legacy Sharpe values without a methodology", () => {
    const run = { ...portfolio.runs[0], totalReturnValue: { exactValue: "0.05", basis: "TotalReturn", availability: "Complete" as const } };
    const vm = buildPortfolioScreenViewModel({ portfolio: { ...portfolio, runs: [run] }, trading, strategy, accounting });
    expect(vm.runRows[0]).toMatchObject({
      pnl: "Not available", pnlTone: "default", totalReturn: "+5.00%", sharpe: "Not available"
    });
    expect(vm.selectedRun?.statusDetail).toContain("P&L Not available, total return +5.00%, Sharpe Not available");
    expect(vm.runComparisonSummary.statusTone).toBe("warning");
    expect(vm.runComparisonSummary.cards.find(card => card.id === "selected-rank")?.value).toBe("Not available");
  });

  it("preserves loss precision and verified zero when Strategy supplies linked runs directly", () => {
    const runs: StrategyWorkspaceResponse["runs"] = [
      { ...strategy.runs[0], netPnlValue: { exactValue: "-9007199254740993.01", currency: "EUR", basis: "NetPnl", availability: "Complete" } },
      { ...strategy.runs[0], id: "flat", netPnlValue: { exactValue: "0.00", currency: "USD", basis: "NetPnl", availability: "Complete" } }
    ];
    const vm = buildPortfolioScreenViewModel({ strategy: { ...strategy, runs }, trading, accounting });
    expect(vm.runRows[0]).toMatchObject({ pnl: "-9,007,199,254,740,993.01 EUR", pnlTone: "danger" });
    expect(vm.runRows[1]).toMatchObject({ pnl: "$0.00", pnlTone: "default" });
    expect(vm.runComparisonSummary.cards.find(card => card.id === "best-pnl")?.value).toBe("Not available");
  });

  it("projects multi-asset coverage without recalculating readiness client-side", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting, multiAssetCoverage });
    const customAssetRow = vm.multiAssetCoveragePanel?.rows.find((row) => row.assetClass === "CustomAsset");
    const fixedIncomeRow = vm.multiAssetCoveragePanel?.rows.find((row) => row.assetClass === "FixedIncome");
    const directLoanRow = vm.multiAssetCoveragePanel?.rows.find((row) => row.assetClass === "DirectLoan");
    const structuredCreditRow = vm.multiAssetCoveragePanel?.rows.find((row) => row.assetClass === "StructuredCredit");

    expect(vm.multiAssetCoveragePanel?.statusLabel).toBe("4 review");
    expect(vm.multiAssetCoveragePanel?.rows).toHaveLength(5);
    expect(vm.multiAssetCoveragePanel?.groups.map((group) => ({
      id: group.id,
      label: group.label,
      summary: group.summary
    }))).toEqual([
      { id: "review", label: "Review required", summary: "4 asset classes" },
      { id: "ready", label: "Ready", summary: "1 asset class" }
    ]);
    expect(fixedIncomeRow).toMatchObject({
      displayName: "Corporate bonds",
      statusLabel: "Degraded",
      statusTone: "warning",
      readinessGroupId: "review",
      readinessDetail: "Degraded: 1/2 evidence targets ready with no blockers.",
      primaryEvidenceRoute: "/api/workstation/data-operations"
    });
    expect(directLoanRow).toMatchObject({
      displayName: "Private credit / loans",
      statusLabel: "Review required",
      evidenceLabel: "2/3 ready",
      ledgerLabel: "Loan receivable / unfunded commitment obligation",
      readinessGroupId: "review",
      readinessDetail: "Review required: 2/3 evidence targets ready with 1 blocker.",
      primaryEvidenceRoute: "/api/workstation/data-operations"
    });
    expect(directLoanRow?.drillThroughTargets.map((target) => ({
      type: target.type,
      href: target.href,
      statusLabel: target.statusLabel,
      source: target.source
    }))).toEqual([
      { type: "SecurityMasterPassport", href: "/api/workstation/security-master/securities", statusLabel: "Ready", source: "SecurityMaster" },
      { type: "ProviderEvidence", href: "/api/workstation/data-operations", statusLabel: "Review required", source: "ProviderLedgerReconciliation" },
      { type: "ReconciliationCase", href: "/api/workstation/reconciliation/runs", statusLabel: "Review required", source: "ProviderLedgerReconciliation" },
      { type: "LedgerMapping", href: "/api/fund-structure/ledger-mapping-assignments", statusLabel: "Ready", source: "LedgerPeriodPostingGuard" },
      { type: "CloseReadiness", href: "/api/workstation/portfolio/multi-asset-coverage", statusLabel: "Review required", source: "FundAccountCloseReadinessService" },
      { type: "LoanScheduleEvidence", href: "/api/workstation/data-operations", statusLabel: "Review required", source: "ProviderLedgerReconciliation" },
      { type: "CommitmentCovenantEvidence", href: "/api/workstation/data-operations", statusLabel: "Review required", source: "ProviderLedgerReconciliation" },
      { type: "PaydownObligationLedger", href: "/api/workstation/accounting", statusLabel: "Ready", source: "LoanAccountingProjector" },
      { type: "DirectLendingRuleKernel", href: "/api/workstation/accounting", statusLabel: "Ready", source: "Meridian.FSharp.DirectLending.Aggregates" }
    ]);
    expect(structuredCreditRow).toMatchObject({
      displayName: "Structured credit",
      statusLabel: "Review required",
      evidenceLabel: "1/2 ready",
      ledgerLabel: "Structured credit security / factor amortization",
      readinessGroupId: "review",
      readinessDetail: "Review required: 1/2 evidence targets ready with 1 blocker.",
      primaryEvidenceRoute: "/api/workstation/data-operations"
    });
    expect(structuredCreditRow?.drillThroughTargets.map((target) => target.type)).toContain("StructuredCreditTrusteeEvidence");
    expect(structuredCreditRow?.drillThroughTargets.map((target) => target.type)).toContain("FactorScheduleEvidence");
    expect(structuredCreditRow?.drillThroughTargets.map((target) => target.type)).toContain("StructuredCollateralTape");
    expect(customAssetRow).toMatchObject({
      displayName: "Profile-backed private / other assets",
      statusLabel: "Review required",
      evidenceLabel: "1/2 ready",
      ledgerLabel: "Profile-derived classification",
      readinessGroupId: "review",
      readinessDetail: "Review required: 1/2 evidence targets ready with 1 blocker.",
      primaryEvidenceRoute: "/api/workstation/data-operations"
    });
    expect(customAssetRow?.evidenceTargets).toEqual([
      expect.objectContaining({
        id: "CustomAsset:governed-profile",
        statusLabel: "Ready",
        statusTone: "success",
        href: "/api/security-master/asset-profiles",
        requiredLabel: "Required"
      }),
      expect.objectContaining({
        id: "CustomAsset:provider-evidence",
        statusLabel: "Review required",
        statusTone: "warning",
        href: "/api/workstation/data-operations",
        ariaLabel: "Open Profile-backed private / other assets Provider evidence target"
      })
    ]);
    expect(customAssetRow?.blockerTargets).toEqual([
      expect.objectContaining({
        id: "CustomAsset:provider-evidence-review",
        label: "Review",
        source: "ProviderEvidence",
        href: "/api/workstation/portfolio/multi-asset-coverage"
      })
    ]);
    expect(customAssetRow?.drillThroughTargets.map((target) => ({
      type: target.type,
      href: target.href,
      statusLabel: target.statusLabel
    }))).toEqual([
      { type: "SecurityMasterPassport", href: "/api/security-master/asset-profiles", statusLabel: "Ready" },
      { type: "ProviderEvidence", href: "/api/workstation/data-operations", statusLabel: "Review required" },
      { type: "ReconciliationCase", href: "/api/reconciliation/runs", statusLabel: "Review required" },
      { type: "LedgerMapping", href: "/api/fund-structure/ledger-mapping-assignments", statusLabel: "Ready" },
      { type: "CloseReadiness", href: "/api/fund-accounts/00000000-0000-0000-0000-000000000001/close-readiness", statusLabel: "Review required" },
      { type: "AssetProfileLineage", href: "/api/security-master/asset-profiles", statusLabel: "Ready" },
      { type: "ServicerTrusteeEvidence", href: "/api/workstation/data-operations", statusLabel: "Review required" },
      { type: "StructuredValuationEvidence", href: "/api/workstation/data-operations", statusLabel: "Review required" },
      { type: "ObligationCloseEvidence", href: "/api/fund-accounts/00000000-0000-0000-0000-000000000001/close-readiness", statusLabel: "Review required" }
    ]);
    expect(vm.multiAssetCoveragePanel?.evidenceRouteLabel).toBe("GET /api/workstation/portfolio/multi-asset-coverage");
    expect(vm.multiAssetCoveragePanel?.asOfLabel).toBe("As of 2026-06-02T00:00:00Z");
    expect(vm.multiAssetCoveragePanel?.blockerMessages).toContainEqual(expect.stringContaining("Retained provider evidence is required."));
  });

  it("surfaces selected-run portfolio and ledger continuity blockers", () => {
    const balancedGovernance: AccountingWorkspaceResponse = {
      ...accounting,
      cashFlow: {
        ...accounting.cashFlow,
        netVariance: 0,
        tone: "success",
        summary: "Cash flow is balanced."
      }
    };
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting: balancedGovernance,
      selectedRunContinuity
    });

    expect(vm.selectedRun?.statusTitle).toBe("Mean Reversion continuity review");
    expect(vm.selectedRun?.statusTone).toBe("danger");
    expect(vm.selectedRun?.statusBadgeLabel).toBe("2 blockers");
    expect(vm.selectedRun?.statusDetail).toContain("Portfolio data is missing for the selected run.");
    expect(vm.selectedRun?.statusDetail).toContain("Ledger data is missing for the selected run.");
    expect(vm.selectedRun?.fields.find((field) => field.label === "Continuity")).toEqual({
      label: "Continuity",
      value: "2 blockers",
      tone: "danger"
    });
    expect(vm.workflowTaskPanel).toMatchObject({
      statusLabel: "Continuity blocked",
      statusTone: "danger",
      selectedSummary: expect.stringContaining("Resolve 2 selected-run continuity blockers before accepting the portfolio into the ledger.")
    });
    expect(vm.workflowTaskPanel?.statusRows.find((row) => row.label === "Run continuity")).toEqual({
      label: "Run continuity",
      value: "2 blockers",
      tone: "danger"
    });
  });

  it("keeps run-evidence chip pluralization in the view model", () => {
    expect(buildLinkedRunEvidenceLabel(0)).toBe("No linked runs");
    expect(buildLinkedRunEvidenceLabel(1)).toBe("1 linked run");
    expect(buildLinkedRunEvidenceLabel(2)).toBe("2 linked runs");
  });

  it("builds portfolio run comparison summary across strategy runs", () => {
    const multiRunResearch: StrategyWorkspaceResponse = {
      ...strategy,
      runs: [
        strategy.runs[0],
        {
          id: "run-2",
          strategyName: "Volatility Carry",
          engine: "Lean",
          mode: "backtest",
          status: "Completed",
          dataset: "US Options",
          window: "180d",
          pnl: "-1.5%",
          sharpe: "0.82",
          lastUpdated: "7m ago",
          notes: "Drawdown review required.",
          promotionState: null
        },
        {
          id: "run-3",
          strategyName: "Cash Bridge",
          engine: "Native",
          mode: "live",
          status: "Completed",
          dataset: "Broker",
          window: "30d",
          pnl: "+2.1%",
          sharpe: "1.74",
          lastUpdated: "1m ago",
          notes: "Live-adjacent comparison.",
          promotionState: "LiveManaged"
        }
      ]
    };

    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, multiRunResearch),
      trading,
      strategy: multiRunResearch,
      accounting,
      selectedRunId: "run-3"
    });

    expect(vm.runComparisonSummary).toMatchObject({
      ariaLabel: "Portfolio run comparison summary",
      title: "Run comparison evidence",
      description: "3 strategy runs compared across 3 modes and 2 engines.",
      statusTone: "warning"
    });
    expect(vm.runComparisonSummary.cards).toEqual([
      expect.objectContaining({ id: "selected-rank", value: "Not available", detail: "Ranking requires a shared currency and performance period." }),
      expect.objectContaining({ id: "best-pnl", value: "Not available", detail: "No comparable P&L values." }),
      expect.objectContaining({ id: "weakest-pnl", value: "Not available", tone: "warning" }),
      expect.objectContaining({ id: "best-sharpe", value: "Not available", detail: "No comparable Sharpe values." }),
      expect.objectContaining({ id: "coverage", value: "3/2", detail: "backtest, live, paper; Lean, Native." })
    ]);
  });

  it("returns empty portfolio run comparison guidance when no runs exist", () => {
    const summary = buildPortfolioRunComparisonSummary([], null);

    expect(summary.description).toBe("No strategy runs are available for portfolio comparison.");
    expect(summary.statusTone).toBe("warning");
    expect(summary.cards[0]).toMatchObject({
      id: "selected-rank",
      value: "Not available",
      tone: "warning"
    });
  });

  it("summarizes selected-run drill-in evidence across attribution drawdown cash-flow and trades", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting });
    const summary = buildPortfolioRunDrillInSummary(vm.runRows[0], {
      runId: "run-1",
      attribution: {
        runId: "run-1",
        mode: "Paper",
        totalRealizedPnl: 120,
        totalUnrealizedPnl: 80,
        totalCommissions: 5,
        bySymbol: [
          {
            symbol: "AAPL",
            realizedPnl: 120,
            unrealizedPnl: 80,
            totalPnl: 200,
            tradeCount: 2,
            commissions: 5,
            marginInterestAllocated: 0
          }
        ]
      },
      drawdownProfile: {
        runId: "run-1",
        initialEquity: 100000,
        finalEquity: 101250,
        maxDrawdown: 1250,
        maxDrawdownPercent: 0.0125,
        maxDrawdownRecoveryDays: 3,
        sharpeRatio: 1.41,
        sortinoRatio: 1.8,
        points: [
          { date: "2026-05-01", totalEquity: 100000, cash: 50000, dailyReturn: 0, drawdownFromPeak: 0, drawdownFromPeakPercent: 0 }
        ]
      },
      cashFlow: {
        runId: "run-1",
        asOf: "2026-05-07T12:00:00Z",
        currency: "USD",
        totalEntries: 2,
        totalInflows: 1500,
        totalOutflows: 300,
        netCashFlow: 1200,
        entries: [],
        ladder: {
          asOf: "2026-05-07T12:00:00Z",
          currency: "USD",
          bucketDays: 7,
          totalProjectedInflows: 1500,
          totalProjectedOutflows: 300,
          netPosition: 1200,
          buckets: []
        }
      },
      trades: {
        runId: "run-1",
        mode: "Paper",
        totalFills: 2,
        totalCommissions: 5,
        fillRowsRetained: true,
        retainedFillCount: 2,
        fills: [
          {
            fillId: "fill-older",
            orderId: "order-older",
            symbol: "AAPL",
            filledQuantity: 40,
            fillPrice: 187.25,
            commission: 2,
            filledAt: "2026-05-07T11:45:00Z",
            accountId: "paper-account"
          },
          {
            fillId: "fill-latest",
            orderId: "order-latest",
            symbol: "AAPL",
            filledQuantity: 60,
            fillPrice: 188.5,
            commission: 3,
            filledAt: "2026-05-07T11:50:00Z",
            accountId: "paper-account"
          }
        ]
      },
      isLoading: false,
      error: null
    });

    expect(summary).toMatchObject({
      description: "4/4 drill-in evidence slices loaded for Mean Reversion.",
      statusTone: "success"
    });
    expect(summary.cards).toEqual([
      expect.objectContaining({ id: "attribution", value: "+200", detail: "Realized +120; unrealized +80; 1 symbol." }),
      expect.objectContaining({ id: "drawdown", value: "1.25%", detail: "1 equity point; recovery 3 days; final equity 101,250." }),
      expect.objectContaining({ id: "cash-flow", value: "+1,200", detail: "2 cash-flow entries; inflows 1,500; outflows 300." }),
      expect.objectContaining({ id: "trades", value: "2", detail: "2 fills with 5 commissions." })
    ]);
    expect(summary.bridgeRows).toEqual([
      expect.objectContaining({ id: "realized-pnl", value: "+120", detail: "AAPL contributes +120 realized P&L across 2 trades." }),
      expect.objectContaining({ id: "unrealized-pnl", value: "+80", detail: "AAPL carries +80 unrealized P&L into the selected portfolio view." }),
      expect.objectContaining({ id: "commission-drag", value: "5", tone: "warning" }),
      expect.objectContaining({ id: "cash-flow-bridge", value: "+1,200" }),
      expect.objectContaining({ id: "trade-evidence", value: "2 fills", detail: "2 retained fills available for order, account, fill-price, and commission review." })
    ]);
    expect(summary.tradeEvidenceRows).toEqual([
      expect.objectContaining({
        id: "fill-latest",
        symbol: "AAPL",
        quantity: "60",
        price: "188.50",
        commission: "3.00",
        filledAt: "May 7, 2026, 11:50 UTC",
        accountId: "paper-account"
      }),
      expect.objectContaining({
        id: "fill-older",
        filledAt: "May 7, 2026, 11:45 UTC"
      })
    ]);
    expect(summary.tradeEvidenceNotice).toBeNull();
  });

  it("says the fill rows were not retained for a trimmed research run instead of reporting zero", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting });
    const summary = buildPortfolioRunDrillInSummary(vm.runRows[0], {
      runId: "run-1",
      attribution: null,
      drawdownProfile: null,
      cashFlow: null,
      trades: {
        runId: "run-1",
        mode: "Backtest",
        totalFills: 1200,
        totalCommissions: 480,
        fills: [],
        fillRowsRetained: false,
        retainedFillCount: 1200
      },
      isLoading: false,
      error: null
    });

    expect(summary.cards).toContainEqual(expect.objectContaining({
      id: "trades",
      value: "1,200",
      detail: "Fill rows not retained for this research run (1200 fills). Run-level commissions 480.",
      tone: "warning"
    }));
    expect(summary.bridgeRows).toContainEqual(expect.objectContaining({
      id: "trade-evidence",
      value: "1200 fills",
      detail: "Fill rows not retained for this research run (1200 fills). Order, account, and fill-price review is unavailable.",
      tone: "warning"
    }));
    expect(summary.tradeEvidenceRows).toEqual([]);
    expect(summary.tradeEvidenceNotice).toBe("Fill rows not retained for this research run (1200 fills).");
  });

  it("surfaces cash-flow summary from accounting data", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting });
    expect(vm.cashFlowSummary).toBe("1 run needs variance review.");
    expect(vm.cashFlowTone).toBe("warning");
    expect(vm.cashVarianceLabel).toBe("500");
  });

  it("returns empty state text when trading data is null", () => {
    const vm = buildPortfolioScreenViewModel({ trading: null, strategy, accounting });
    expect(vm.hasPositions).toBe(false);
    expect(vm.positionEmptyText).toContain("unavailable");
    expect(vm.metricsFromTrading).toBe(false);
    expect(vm.selectedPosition).toBeNull();
  });

  it("offers no next step when the workspace failed to load", () => {
    // "Unavailable" is a load failure, not an empty desk. Sending the operator to import would
    // hide the problem rather than solve it.
    const vm = buildPortfolioScreenViewModel({ trading: null, strategy, accounting });

    expect(vm.positionEmptyAction).toBeNull();
  });

  it("points a loaded but empty portfolio workspace at statement import", () => {
    const emptyPortfolio = { ...portfolio, positions: [] };
    const vm = buildPortfolioScreenViewModel({ trading: null, portfolio: emptyPortfolio, strategy, accounting });

    expect(vm.hasPositions).toBe(false);
    expect(vm.positionEmptyAction).toEqual({
      label: "Import a statement",
      route: "/accounting/statement-import"
    });
    expect(vm.positionEmptyText).toContain("Import a statement");
  });

  it("does not use Trading as a replacement for unavailable Portfolio holdings", () => {
    const emptyTrading = { ...trading, positions: [] };
    const vm = buildPortfolioScreenViewModel({ trading: emptyTrading, strategy, accounting });

    expect(vm.hasPositions).toBe(false);
    expect(vm.positionEmptyAction).toBeNull();
    expect(vm.positionEmptyText).toContain("unavailable");
  });

  it("keeps the offered step consistent with the sentence beside it", () => {
    // The button must never contradict the adjacent text, so both read the same branch.
    const emptyTrading = { ...trading, positions: [] };
    const paper = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(emptyTrading, strategy), trading: emptyTrading, strategy, accounting });
    expect(paper.positionEmptyText).toContain("No holdings yet");
    expect(paper.positionEmptyAction?.route).toBe("/accounting/statement-import");

    const emptyPortfolio = { ...portfolio, positions: [] };
    const workspace = buildPortfolioScreenViewModel({
      trading: null,
      portfolio: emptyPortfolio,
      strategy,
      accounting
    });
    expect(workspace.positionEmptyText).toContain("No holdings yet");
    expect(workspace.positionEmptyAction?.route).toBe("/accounting/statement-import");
  });

  it("returns empty run text when strategy data is null", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, null), trading, strategy: null, accounting });
    expect(vm.hasRuns).toBe(false);
    expect(vm.runEmptyText).toContain("No runs available");
    expect(vm.selectedRun).toBeNull();
  });

  it("feeds the table, the headline and the holding detail from one holdings model", () => {
    const seeded = portfolioFromTrading({ ...trading, positions: [
      { symbol: "AAPL", side: "Long", quantity: "38", averagePrice: "142.20", markPrice: "188.40", dayPnl: "+$190", unrealizedPnl: "+$1,756", exposure: "$7,159",
        currency: "USD", marketValue: "7159.20", exposureExact: "7159.20", weight: "19.0%", weightBasis: "Gross exposure" },
      { symbol: "VTI", side: "Long", quantity: "120", averagePrice: "205.00", markPrice: "254.50", dayPnl: "+$495", unrealizedPnl: "+$5,940", exposure: "$30,540",
        currency: "USD", marketValue: "30540.00", exposureExact: "30540.00", weight: "81.0%", weightBasis: "Gross exposure" }
    ] }, strategy);
    seeded.metrics = [{
      id: "portfolio-total-exposure", label: "Total exposure", value: "$37.7K", delta: "", tone: "default",
      financialValue: { exactValue: "37699.20", currency: "USD", availability: "Complete", basis: "GrossExposure", coveredCount: 2, totalCount: 2 }
    }];
    const vm = buildPortfolioScreenViewModel({ portfolio: seeded, trading, strategy, accounting, pathname: "/portfolio" });
    const headline = vm.fallbackStats.find((metric) => metric.id === "portfolio-total-exposure")?.value;
    expect(headline).toBe("$37,699.20");
    expect(vm.holdingsTotal).toMatchObject({ exposure: headline, exposureAmount: "37699.20", currency: "USD" });
    expect(vm.positionRows.map((row) => row.exposureAmount)).toEqual(["7159.20", "30540.00"]);
    expect(vm.positionRows.map((row) => [row.currency, row.marketValue, row.marketValueFigure.staleLabel, row.weight])).toEqual([
      ["USD", "$7,159.20", "Freshness unknown", "19.0%"],
      ["USD", "$30,540.00", "Freshness unknown", "81.0%"]
    ]);
    const detail = Object.fromEntries(vm.selectedPosition!.fields.map((field) => [field.label, field.value]));
    expect(detail).toMatchObject({ Currency: "USD", "Market value": "$7,159.20 (Freshness unknown)", Weight: "19.0%", Exposure: "$7,159" });
    expect(vm.positionRows.flatMap((row) => [row.marketValue, row.weight])).not.toContain("Not available");
  });

  it.each(["/portfolio", "/portfolio/brokerage-sync"])("keeps repeated totals on %s consistent for shorts and mixed currencies", (pathname) => {
    const shortPortfolio = portfolioFromTrading({ ...trading, positions: [
      { ...trading.positions[0], exposure: "$100", unrealizedPnl: "+$10" },
      { ...trading.positions[0], side: "Short", exposure: "-$40", unrealizedPnl: "-$5" }
    ] }, strategy);
    shortPortfolio.metrics = portfolioMetrics("140", "5");
    const short = buildPortfolioScreenViewModel({ portfolio: shortPortfolio, trading, strategy, accounting, pathname });
    expect(short.workflowTaskPanel?.chips.find((chip) => chip.label === "Exposure")?.value).toBe("$140.00");
    expect(short.headerChips.find((chip) => chip.label === "Exposure")?.value).toBe("$140.00");
    expect(short.workflowTaskPanel?.chips.find((chip) => chip.label === "Unrealized P&L")?.value).toBe("+$5.00");
    const mixedPortfolio = { ...shortPortfolio, metrics: [], positions: [shortPortfolio.positions[0], { ...shortPortfolio.positions[1], exposure: "€40", unrealizedPnl: "€5" }] };
    const mixed = buildPortfolioScreenViewModel({ portfolio: mixedPortfolio, trading, strategy, accounting, pathname });
    expect(mixed.workflowTaskPanel?.chips.find((chip) => chip.label === "Exposure")?.value).toBe("Unavailable");
    expect(mixed.workflowTaskPanel?.chips.find((chip) => chip.label === "Unrealized P&L")?.value).toBe("Unavailable");
    expect(mixed.fallbackStats.find((metric) => metric.id === "portfolio-total-exposure")?.value).toBe("Unavailable");
  });

  it("computes danger pnl tone for negative values", () => {
    const tradingWithLoss: TradingWorkspaceResponse = {
      ...trading,
      positions: [{ ...trading.positions[0], unrealizedPnl: "-$200" }]
    };
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(tradingWithLoss, strategy), trading: tradingWithLoss, strategy, accounting });
    expect(vm.positionRows[0].pnlTone).toBe("danger");
    expect(vm.selectedPosition?.fields.find((field) => field.label === "Unrealized P&L")?.tone).toBe("danger");
  });

  it("provides fallback stats when trading is available", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting });
    expect(vm.fallbackStats).toHaveLength(4);
    expect(vm.fallbackStats.find((s) => s.id === "portfolio-open-positions")).toMatchObject({
      label: "Open positions",
      value: "1",
      delta: "Live holdings · all accounts",
      tone: "success"
    });
    expect(vm.fallbackStats.find((s) => s.id === "portfolio-unrealized-pnl")).toMatchObject({
      value: "+$90.00",
      tone: "success"
    });
  });

  it("retains server cash and the exact loss irrespective of how a row was formatted", () => {
    const loaded = portfolioFromTrading(trading, strategy);
    loaded.metrics = [...portfolioMetrics("1000", "-25"), {
      id: "portfolio-cash", label: "Cash", value: "—", delta: "", tone: "default",
      financialValue: { exactValue: "-12500.75", availability: "Complete", basis: "Cash", currency: "EUR" }
    }];
    expect(buildPortfolioFallbackMetrics(loaded).map(m => m.value)).toEqual(["$1,000.00", "-$25.00", "-12,500.75 EUR", "1"]);
    expect(buildPortfolioFallbackMetrics(null).map(m => m.value)).toEqual(Array(4).fill("Unavailable"));
  });

  it("derives named header chips without relying on fallback stat positions", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting });

    expect(vm.headerChips).toEqual([
      { label: "Alpaca paper equity", value: "Not available" },
      { label: "Alpaca paper cash", value: "Not available" },
      { label: "Open positions", value: "1" },
      { label: "Exposure", value: "$18,900.00" },
      { label: "Unrealized P&L", value: "+$90.00" },
      { label: "Cash variance", value: "500" }
    ]);
  });

  it("adds a Portfolio readiness handoff on the broad portfolio route", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy), trading, strategy, accounting, pathname: "/portfolio" });

    expect(vm.workflowTaskPanel).toMatchObject({
      regionLabel: "Portfolio readiness review",
      title: "Portfolio acceptance review",
      statusLabel: "Review blockers",
      statusTone: "warning",
      actionListLabel: "Portfolio readiness next actions",
      selectedSummary: expect.stringContaining("Review brokerage sync, trading readiness, cash variance, and linked run evidence")
    });
    expect(vm.workflowTaskPanel?.actions).toEqual([
      {
        id: "brokerage-sync",
        label: "Review brokerage sync",
        href: "/portfolio/brokerage-sync",
        ariaLabel: "Open brokerage sync review from Portfolio readiness",
        detail: "Inspect account sync, execution feed health, exposure, and brokerage evidence.",
        detailId: "portfolio-readiness-brokerage-sync-detail",
        variant: "default"
      },
      {
        id: "trading-readiness",
        label: "Inspect readiness",
        href: "/trading/readiness",
        ariaLabel: "Open Trading readiness from Portfolio readiness",
        detail: "Check paper-session, replay, execution-control, and readiness evidence.",
        detailId: "portfolio-readiness-trading-readiness-detail",
        variant: "outline"
      },
      {
        id: "evidence",
        label: "Open evidence",
        href: "/reporting/evidence?subjectKind=strategy-run&subjectId=run-1",
        ariaLabel: "Open Mean Reversion evidence from Portfolio readiness",
        detail: "Review the linked strategy-run evidence packet before accepting portfolio state.",
        detailId: "portfolio-readiness-evidence-detail",
        variant: "outline"
      }
    ]);
    expect(vm.workflowTaskPanel?.backendLinks.map((link) => link.href)).toEqual([
      "/api/workstation/portfolio",
      "/api/workstation/trading",
      "/api/workstation/trading/readiness",
      "/api/portfolio/exposure"
    ]);
  });

  it("builds a dedicated brokerage-sync task panel from trading posture", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting,
      pathname: "/portfolio/brokerage-sync"
    });

    expect(vm.workflowTaskPanel).toMatchObject({
      regionLabel: "Brokerage sync task",
      title: "Brokerage sync review",
      statusLabel: "Brokerage synced",
      statusTone: "success",
      actionListLabel: "Brokerage sync next actions",
      selectedSummary: expect.stringContaining("Alpaca / paper account PA-DEMO")
    });
    expect(vm.workflowTaskPanel?.actions).toEqual([
      {
        id: "trading-readiness",
        label: "Inspect readiness",
        href: "/trading/readiness",
        ariaLabel: "Open Trading readiness from brokerage sync review",
        detail: "Check paper-session, replay, execution-control, and readiness evidence.",
        detailId: "portfolio-brokerage-sync-trading-readiness-detail",
        variant: "default"
      },
      {
        id: "trading-cockpit",
        label: "Open Trading cockpit",
        href: "/trading",
        ariaLabel: "Open Trading cockpit from brokerage sync review",
        detail: "Review active positions, orders, and paper execution controls.",
        detailId: "portfolio-brokerage-sync-trading-cockpit-detail",
        variant: "outline"
      }
    ]);
    expect(vm.workflowTaskPanel?.statusRows.find((row) => row.label === "Order ingress")).toMatchObject({
      value: "healthy",
      tone: "success"
    });
    expect(vm.workflowTaskPanel?.backendLinks.map((link) => link.href)).toEqual([
      "/api/workstation/trading",
      "/api/workstation/trading/readiness",
      "/api/portfolio/aggregate",
      "/api/portfolio/exposure"
    ]);
    expect(vm.workflowTaskPanel?.backendLinks.map((link) => link.ariaLabel)).toEqual(
      vm.workflowTaskPanel?.backendLinks.map((link) => `Open GET ${link.href} backend payload`)
    );
  });

  it("uses the Portfolio workspace payload as the primary portfolio read model", () => {
    const vm = buildPortfolioScreenViewModel({
      portfolio,
      trading,
      strategy,
      accounting,
      pathname: "/portfolio/brokerage-sync"
    });

    expect(vm.metricCards).toEqual(portfolio.metrics);
    expect(vm.positionSourceLabel).toBe("Portfolio workspace");
    expect(vm.positionRows).toHaveLength(1);
    expect(vm.positionRows[0].symbol).toBe("NVDA");
    expect(vm.selectedPosition?.statusDetail).toContain("Portfolio endpoint risk posture.");
    expect(vm.selectedPosition?.fields.find((field) => field.label === "Buying power")?.value).toBe("22%");
    expect(vm.runRows).toHaveLength(1);
    expect(vm.runRows[0].id).toBe("portfolio-run-1");
    expect(vm.selectedRun?.title).toBe("Portfolio Endpoint Run");
    expect(vm.cashFlowSummary).toBe("Portfolio endpoint cash posture.");
    expect(vm.cashVarianceLabel).toBe("-125");
    expect(vm.workflowTaskPanel?.selectedSummary).toContain("Alpaca / paper account PF-ENDPOINT");
  });

  it("marks the brokerage-sync panel as blocked when portfolio posture is unavailable", () => {
    const vm = buildPortfolioScreenViewModel({
      trading: null,
      strategy,
      accounting,
      pathname: "/portfolio/brokerage-sync"
    });

    expect(vm.workflowTaskPanel?.statusLabel).toBe("Portfolio unavailable");
    expect(vm.workflowTaskPanel?.statusTone).toBe("danger");
    expect(vm.workflowTaskPanel?.selectedSummary).toContain("Portfolio workspace data is unavailable");
    expect(vm.workflowTaskPanel?.actions[0]).toEqual({
      id: "provider-setup",
      label: "Repair provider setup",
      href: "/settings#alpaca-provider-setup",
      ariaLabel: "Repair provider setup from brokerage sync review",
      detail: "Verify credentials and connection status before accepting brokerage-sync state.",
      detailId: "portfolio-brokerage-sync-provider-setup-detail",
      variant: "default"
    });
  });

  it("uses stable placeholder header chips when trading data is unavailable", () => {
    const vm = buildPortfolioScreenViewModel({ trading: null, strategy, accounting });

    expect(vm.headerChips).toEqual([
      { label: "Alpaca paper equity", value: "Not available" },
      { label: "Alpaca paper cash", value: "Not available" },
      { label: "Open positions", value: "Unavailable" },
      { label: "Exposure", value: "Unavailable" },
      { label: "Unrealized P&L", value: "Unavailable" },
      { label: "Cash variance", value: "500" }
    ]);
  });

  it("keeps selected holding state in the view model", () => {
    const tradingWithTwoPositions: TradingWorkspaceResponse = {
      ...trading,
      positions: [
        trading.positions[0],
        {
          symbol: "MSFT",
          side: "Short",
          quantity: "25",
          averagePrice: "412.10",
          markPrice: "410.00",
          dayPnl: "+$52.50",
          unrealizedPnl: "+$52.50",
          exposure: "$10,250"
        }
      ]
    };

    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(tradingWithTwoPositions, strategy),
      trading: tradingWithTwoPositions,
      strategy,
      accounting,
      selectedPositionId: "msft-short-1"
    });

    expect(vm.positionRows.map((row) => row.isSelected)).toEqual([false, true]);
    expect(vm.positionRows.map((row) => row.expanded)).toEqual([false, true]);
    expect(vm.positionRows.map((row) => row.detailPanelId)).toEqual([
      "portfolio-position-detail",
      "portfolio-position-detail"
    ]);
    expect(vm.positionRows[1].selectAriaLabel).toBe("Inspect MSFT Short holding");
    expect(vm.selectedPosition?.title).toBe("MSFT");
    expect(vm.selectedPosition?.subtitle).toBe("Short · Quantity 25");
    expect(vm.selectedPositionChip).toEqual({ label: "Selected detail", value: "MSFT" });
    expect(vm.selectedPosition?.statusDetail).toContain("$10,250 exposure");
    expect(vm.selectedPosition?.fields.find((field) => field.label === "Guardrails")?.value).toBe("No active guardrails");
  });

  it("keeps selected run evidence state in the view model", () => {
    const researchWithTwoRuns: StrategyWorkspaceResponse = {
      ...strategy,
      runs: [
        strategy.runs[0],
        {
          id: "run-2",
          strategyName: "Volatility Carry",
          engine: "QuantConnect",
          mode: "backtest",
          status: "Needs Review",
          dataset: "US Options",
          window: "180d",
          pnl: "-1.2%",
          sharpe: "0.82",
          lastUpdated: "5m ago",
          notes: "Drawdown review required.",
          promotionState: null
        }
      ]
    };

    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, researchWithTwoRuns),
      trading,
      strategy: researchWithTwoRuns,
      accounting,
      selectedRunId: "run-2"
    });

    expect(vm.runRows.map((row) => row.isSelected)).toEqual([false, true]);
    expect(vm.runRows.map((row) => row.expanded)).toEqual([false, true]);
    expect(vm.runRows.map((row) => row.detailPanelId)).toEqual([
      "portfolio-run-detail",
      "portfolio-run-detail"
    ]);
    expect(vm.selectedRun?.title).toBe("Volatility Carry");
    expect(vm.selectedRun?.statusTone).toBe("warning");
    expect(vm.selectedRun?.statusBadgeLabel).toBe("Needs Review");
    expect(vm.selectedRun?.statusBadgeVariant).toBe("warning");
    expect(vm.selectedRun?.statusDetail).toContain("Drawdown review required.");
    expect(vm.selectedRun?.fields.find((field) => field.label === "Promotion")?.value).toBe("Not promoted");
    expect(vm.selectedRun?.evidenceAction).toEqual({
      label: "Open evidence packet",
      href: "/reporting/evidence?subjectKind=strategy-run&subjectId=run-2",
      ariaLabel: "Open Volatility Carry evidence packet"
    });
  });

  it("owns portfolio detail empty-state labels", () => {
    const vm = buildPortfolioScreenViewModel({ trading: null, strategy: null, accounting });

    expect(vm.selectedPositionChip).toEqual({ label: "Selected detail", value: "None" });
    expect(vm.runEvidenceChip).toEqual({ label: "Run evidence", value: "No linked runs" });
    expect(vm.selectedRunChip).toEqual({ label: "Selected run", value: "None" });
    expect(vm.positionDetailEmptyTitle).toBe("No holding selected");
    expect(vm.runDetailEmptyTitle).toBe("No run selected");
  });

  it("labels the comparison date and unavailable activity without treating the snapshot as household cash", () => {
    const comparison = { ...brokeragePortfolio.accounts[0], providerId: "snaptrade", comparisonAsOf: "2026-06-02T14:00:00Z" };
    const vm = buildPortfolioScreenViewModel({
      trading: null, strategy: null, accounting: null, selectedBrokerageAccountKey: comparison.fundAccountId,
      brokeragePortfolio: { ...brokeragePortfolio, providerId: "snaptrade", accounts: [comparison], currencyTotals: [], positions: [
        { ...brokeragePortfolio.positions[0], fundAccountId: comparison.fundAccountId, providerId: comparison.providerId, comparisonAsOf: comparison.comparisonAsOf }
      ] }
    });
    expect(vm.brokerageAccountRows[0].label).toContain("Comparison only");
    expect(vm.brokeragePositionRows[0].accountLabel).toContain("Comparison · SnapTrade");
    expect(vm.brokeragePositionsTableLabel).toContain("read-only comparisons");
    expect(vm.selectedBrokerageAccount.statusDetail).toMatch(/Comparison as of .*Excluded from household totals/);
    expect(vm.selectedBrokerageAccount.fields.find(field => field.label === "Cash activity")?.value).toBe(VALUE_STATE_LABELS.unavailable);
  });

  it("derives provider-aware account selector and filtered brokerage positions", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting,
      brokerageConnection,
      brokeragePortfolio,
      selectedBrokerageAccountKey: "fund-roth"
    });

    expect(vm.brokerageConnectionLabel).toBe("Connected");
    expect(vm.brokerageConnectionTone).toBe("success");
    expect(vm.brokerageProviderLabel).toBe("Alpaca paper");
    expect(vm.brokerageAccountFilterLabel).toBe("Alpaca paper account filter");
    expect(vm.brokerageAccountOptions.map((option) => option.label)).toEqual(["All", "Roth IRA", "Brokerage"]);
    expect(vm.brokerageAccountOptions.find((option) => option.key === "fund-roth")?.isSelected).toBe(true);
    expect(vm.brokerageAccountOptions.map((option) => option.tabIndex)).toEqual([-1, 0, -1]);
    expect(vm.brokerageAccountRows).toHaveLength(2);
    expect(vm.brokerageAccountsTableLabel).toBe("Alpaca paper brokerage accounts");
    expect(vm.brokerageAccountDetailId).toBe("portfolio-brokerage-account-detail");
    expect(vm.brokerageAccountRows[0]).toMatchObject({
      id: "fund-roth",
      healthBadgeVariant: "success",
      positionCount: "1 position",
      warningCount: "0 warnings",
      isSelected: true,
      expanded: true,
      detailPanelId: vm.brokerageAccountDetailId,
      selectAriaLabel: "Filter brokerage positions to Roth IRA account"
    });
    expect(vm.selectedBrokerageAccount).toMatchObject({
      id: "fund-roth",
      title: "Roth IRA",
      ariaLabel: "Roth IRA brokerage account detail",
      statusBadgeLabel: "Healthy",
      statusBadgeVariant: "success"
    });
    expect(vm.selectedBrokerageAccount.fields.find((field) => field.label === "Buying power")?.value).toBe("$50,000");
    expect(vm.brokeragePositionRows).toHaveLength(1);
    expect(vm.brokeragePositionRows[0].symbol).toBe("AAPL");
    expect(vm.brokeragePositionRows[0].accountKind).toBe("Roth IRA");
    expect(vm.brokeragePositionRows[0].isSelected).toBe(true);
    expect(vm.brokeragePositionRows[0].expanded).toBe(true);
    expect(vm.brokeragePositionRows[0].detailPanelId).toBe(vm.brokeragePositionDetailId);
    expect(vm.selectedBrokeragePositionId).toBe("fund-roth-AAPL-pos-aapl");
    expect(vm.selectedBrokeragePosition?.title).toBe("AAPL");
    expect(vm.selectedBrokeragePosition?.fields.find((field) => field.label === "Security coverage")?.value).toBe("Security master missing");
    expect(vm.headerChips[0]).toEqual({ label: "Alpaca paper equity", value: "$375,000" });
    expect(vm.brokerageSetupAction).toBeNull();
  });

  it.each([
    ["EUR", "€18,750.125", "€188.10"],
    [null, "18,750.125 · Currency unavailable", "188.10 · Currency unavailable"]
  ] as const)("displays the retained denomination for older brokerage positions (%s)", (currency, marketValue, averagePrice) => {
    const snapshot = {
      ...brokeragePortfolio,
      positions: [{ ...brokeragePortfolio.positions[0], currency, marketValue: 18_750.125, averageEntryPrice: 188.1 }]
    };
    const vm = buildPortfolioScreenViewModel({
      trading, strategy, accounting, brokeragePortfolio: snapshot
    });

    expect(vm.brokeragePositionRows).toMatchObject([{ currency, marketValue, averagePrice }]);
  });

  it("keeps brokerage evidence separate from zero-filled numeric fields, including coverage", () => {
    const vm = buildPortfolioScreenViewModel({
      trading: null, strategy: null, accounting: null,
      brokeragePortfolio: {
        ...brokeragePortfolio,
        accounts: [
          {
            ...brokeragePortfolio.accounts[0],
            equityValue: { availability: "Complete", exactValue: "9007199254740993.01", currency: "USD" },
            cashValue: { availability: "Unavailable", unavailableReason: "Missing balance" }, cash: 0,
            buyingPowerValue: { availability: "Complete", exactValue: "0.00", currency: "USD" }
          },
          brokeragePortfolio.accounts[1]
        ],
        currencyTotals: [{
          ...brokeragePortfolio.currencyTotals[0],
          equityValue: { availability: "Complete", exactValue: "9007199254990993.01", currency: "USD" },
          cashValue: { availability: "Unavailable", currency: "USD", coveredCount: 1, totalCount: 2 }
        }]
      }
    });

    const row = vm.brokerageAccountRows[0];
    expect(row).toMatchObject({
      equity: "$9,007,199,254,740,993.01", cash: "Unavailable · Missing balance", buyingPower: "$0.00"
    });
    expect(row.ariaLabel).toContain(row.cash);
    expect(vm.headerChips[0].value).toBe("$9,007,199,254,990,993.01");
    expect(vm.headerChips[1].value).toBe("USD Unavailable · 1 of 2 accounts covered");
    expect(vm.brokerageTrustSnapshot.summary).toContain(vm.headerChips[1].value);
    expect(vm.selectedBrokerageAccount.fields).toContainEqual(expect.objectContaining({ label: "Cash", value: vm.headerChips[1].value }));
  });

  it("withholds brokerage totals for an absent calculation or a currency group from a different scope", () => {
    const scoped = { ...brokeragePortfolio, accounts: brokeragePortfolio.accounts.slice(0, 1) };
    const mixed = { ...brokeragePortfolio, accounts: [
      brokeragePortfolio.accounts[0], { ...brokeragePortfolio.accounts[1], currency: "EUR" }
    ] };
    for (const snapshot of [scoped, mixed, { ...brokeragePortfolio, currencyTotals: [] }]) {
      const vm = buildPortfolioScreenViewModel({
        trading: null, strategy: null, accounting: null, brokeragePortfolio: snapshot
      });
      expect(vm.headerChips[0].value).toBe("Not available");
      expect(vm.selectedBrokerageAccount.fields.find(field => field.label === "Equity")?.value).toBe("Not available");
    }
  });

  it("identifies accounts that cannot contribute to a brokerage currency total", () => {
    const vm = buildPortfolioScreenViewModel({
      trading: null, strategy: null, accounting: null,
      brokeragePortfolio: {
        ...brokeragePortfolio,
        accounts: [brokeragePortfolio.accounts[0], { ...brokeragePortfolio.accounts[1], currency: null }],
        currencyTotals: [{
          currency: "USD", accountCount: 1, cash: null, equity: 125_000,
          equityValue: { availability: "Complete", exactValue: "125000.00", currency: "USD" }
        }]
      }
    });
    expect(vm.headerChips[0].value).toBe("$125,000.00 · Currency unavailable for 1 account");
    expect(vm.brokerageTrustSnapshot.chips).toContainEqual({ label: "Currency", value: "USD, Currency unavailable for 1 account" });
    expect(vm.brokerageAccountRows[1].equity).toContain("Currency unavailable");
  });

  it("retains exact brokerage passports for legacy positions and respects explicit unavailability", () => {
    const position = brokeragePortfolio.positions[0];
    const identity = {
      subjectKind: "position-valuation" as const, subjectId: "snapshot-1", asOf: brokeragePortfolio.asOf, revision: "rev-1",
      scope: { tenantId: "tenant", companyId: "company", accountId: position.fundAccountId, basis: "Brokerage observation" }
    };
    for (const [origin, freshness] of [["sourced", "blocked"], ["estimated", "current"], ["sourced", "unknown"]] as const) {
      const guarded = buildPortfolioScreenViewModel({
        trading: null, strategy: null, accounting: null,
        brokeragePortfolio: {
          ...brokeragePortfolio, positions: [{ ...position, amountPassports: {
            "market-value": { identity, currency: "USD", unit: "currency", origin, freshness, exactValue: "1234.5678", isZero: false }
          } }]
        }
      });
      expect(guarded.brokeragePositionRows[0].marketValue).toBe("Unavailable");
    }
    const vm = buildPortfolioScreenViewModel({
      trading: null, strategy: null, accounting: null,
      brokeragePortfolio: {
        ...brokeragePortfolio, positions: [{
          ...position, amountPassports: {
            quantity: { identity, currency: null, unit: "position units", origin: "sourced", exactValue: "10.12500000001", isZero: false },
            "market-value": { identity, currency: "USD", unit: "currency", origin: "sourced", exactValue: "1234.5678", isZero: false },
            "unrealized-pnl": { identity, currency: "USD", unit: "currency", origin: "unavailable", isZero: false }
          }
        }]
      }
    });
    expect(vm.brokeragePositionRows[0]).toMatchObject({
      quantity: "10.12500000001 shares", marketValue: "$1,234.5678", unrealizedPnl: "Unavailable", pnlTone: "default"
    });
  });

  it("does not substitute a mark, currency or zero for missing brokerage evidence", () => {
    const vm = buildPortfolioScreenViewModel({
      trading: null, strategy: null, accounting: null,
      brokeragePortfolio: {
        ...brokeragePortfolio, positions: [{
          ...brokeragePortfolio.positions[0], currency: null, assetClass: "unknown", quantityUnit: null,
          quantityValue: { availability: "Complete", exactValue: "10.125000000001" },
          averageEntryPriceValue: { availability: "Complete", exactValue: "1.0003" },
          marketPriceValue: { availability: "Unavailable", unavailableReason: "No quote" },
          marketValueAmount: { availability: "Unavailable" },
          unrealizedPnlValue: { availability: "Unavailable" }
        }]
      }
    });

    const row = vm.brokeragePositionRows[0];
    expect(row).toMatchObject({
      quantity: "10.125000000001 units", averagePrice: "1.0003 · Currency unavailable",
      markPrice: "Unavailable · No quote", marketValue: "Unavailable", unrealizedPnl: "Unavailable", pnlTone: "default"
    });
    expect(row.ariaLabel).not.toMatch(/shares|contracts|\$/);
    expect(vm.selectedBrokeragePosition?.fields.find(field => field.label === "Mark price")?.value).toBe(row.markPrice);
  });

  it("keeps all-account brokerage detail as aggregate view state", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting,
      brokerageConnection,
      brokeragePortfolio
    });

    expect(vm.brokerageAccountRows.map((row) => row.isSelected)).toEqual([false, false]);
    expect(vm.brokerageAccountRows.map((row) => row.expanded)).toEqual([false, false]);
    expect(vm.selectedBrokerageAccount).toMatchObject({
      id: "all",
      title: "All brokerage accounts",
      statusTitle: "Household account scope",
      statusBadgeLabel: "Synced",
      statusBadgeVariant: "success"
    });
    expect(vm.selectedBrokerageAccount.fields).toEqual([
      { label: "Accounts", value: "2 accounts", tone: "default" },
      { label: "Equity", value: "$375,000", tone: "default" },
      { label: "Cash", value: "$150,000", tone: "default" },
      { label: "Warnings", value: "0 warnings", tone: "success" },
      { label: "Latest sync", value: "May 7, 2026, 12:00 UTC", tone: "muted" }
    ]);
    expect(vm.selectedBrokerageAccount.fields.some((field) => field.label === "Buying power"))
      .toBe(false);
  });

  it("keeps selected brokerage position state in the view model", () => {
    const selectBrokeragePosition = vi.fn();
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting,
      brokerageConnection,
      brokeragePortfolio,
      selectedBrokeragePositionId: "fund-taxable-MSFT-pos-msft",
      selectBrokeragePosition
    });

    expect(vm.brokeragePositionRows.map((row) => row.isSelected)).toEqual([false, true]);
    expect(vm.brokeragePositionRows.map((row) => row.expanded)).toEqual([false, true]);
    expect(vm.brokeragePositionRows[1].selectAriaLabel).toBe("Inspect MSFT Brokerage live position");
    expect(vm.brokeragePositionRows[1].detailPanelId).toBe("portfolio-brokerage-position-detail");
    expect(vm.brokeragePositionRows[1].rowClassName).toBe("bg-warning/5");
    expect(vm.selectedBrokeragePositionId).toBe("fund-taxable-MSFT-pos-msft");
    expect(vm.selectedBrokeragePosition?.title).toBe("MSFT");
    expect(vm.selectedBrokeragePosition?.statusDetail).toContain("$1,750 market value");
    expect(vm.selectedBrokeragePosition?.fields.find((field) => field.label === "Position ID")).toBeUndefined();
    expect(vm.selectedBrokeragePosition?.technicalFields.find((field) => field.label === "Position ID")?.value).toBe("pos-msft");

    vm.selectBrokeragePosition("fund-roth-AAPL-pos-aapl");
    expect(selectBrokeragePosition).toHaveBeenCalledWith("fund-roth-AAPL-pos-aapl");
  });

  it("distinguishes absent brokerage snapshots from a verified empty household", () => {
    const args = { trading: null, strategy: null, accounting: null };
    const absent = buildPortfolioScreenViewModel(args);
    const empty = buildPortfolioScreenViewModel({
      ...args, brokeragePortfolio: { ...brokeragePortfolio, accounts: [], positions: [], currencyTotals: [] }
    });

    expect(absent.selectedBrokerageAccount.fields).toContainEqual(expect.objectContaining({ label: "Accounts", value: "Not available" }));
    expect(absent.brokerageTrustSnapshot.fields).toContainEqual(expect.objectContaining({ label: "Positions", value: "Not available" }));
    expect(empty.selectedBrokerageAccount.fields).toContainEqual(expect.objectContaining({ label: "Accounts", value: "0 accounts" }));
    expect(empty.brokerageTrustSnapshot.chips).toContainEqual({ label: "Positions", value: "0 positions" });
  });

  it("routes missing brokerage portfolio state to Settings provider setup", () => {
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting
    });

    expect(vm.brokerageConnectionLabel).toBe("Not configured");
    expect(vm.brokerageEmptyText).toBe("Alpaca paper portfolio sync has not produced a household view yet.");
    expect(vm.brokerageSetupAction).toEqual({
      label: "Open provider setup",
      href: "/settings#alpaca-provider-setup",
      ariaLabel: "Open Alpaca paper provider setup from Portfolio brokerage panel",
      detail: "Verify Alpaca paper credentials before accepting brokerage portfolio state."
    });
  });

  it("keeps connected brokerage portfolios in warning posture when sync warnings exist", () => {
    const warningPortfolio: BrokerageHouseholdPortfolio = {
      ...brokeragePortfolio,
      warnings: ["Portfolio sync is stale."],
      accounts: [
        { ...brokeragePortfolio.accounts[0], warnings: ["Roth IRA account sync stale."] },
        brokeragePortfolio.accounts[1]
      ]
    };

    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting,
      brokerageConnection,
      brokeragePortfolio: warningPortfolio
    });

    expect(vm.brokerageConnectionLabel).toBe("Connected");
    expect(vm.brokerageConnectionTone).toBe("warning");
    expect(vm.brokerageWarningCountLabel).toBe("2 brokerage warnings");
    expect(vm.brokerageWarningRows).toEqual([
      expect.objectContaining({
        label: "Alpaca paper portfolio",
        detail: "Portfolio sync is stale."
      }),
      expect.objectContaining({
        label: "Roth IRA account",
        detail: "Roth IRA account sync stale."
      })
    ]);
    expect(vm.brokerageAccountRows[0]).toMatchObject({
      hasWarning: true,
      warningText: "Roth IRA account sync stale.",
      warningCount: "1 warning",
      rowClassName: "bg-warning/5",
      healthBadgeVariant: "success"
    });
    expect(vm.brokerageAccountRows[1].rowClassName).toBe("bg-background/50");
    expect(vm.selectedBrokerageAccount).toMatchObject({
      id: "all",
      statusBadgeLabel: "Review",
      statusBadgeVariant: "warning"
    });
    expect(vm.selectedBrokerageAccount.fields.find((field) => field.label === "Warnings")).toEqual({
      label: "Warnings",
      value: "2 warnings",
      tone: "warning"
    });
  });

  it("keeps adjacent brokerage account selector transitions in the view model", () => {
    const selectBrokerageAccount = vi.fn();
    const vm = buildPortfolioScreenViewModel({ portfolio: portfolioFromTrading(trading, strategy),
      trading,
      strategy,
      accounting,
      brokerageConnection,
      brokeragePortfolio,
      selectedBrokerageAccountKey: "fund-roth",
      selectBrokerageAccount
    });

    vm.selectAdjacentBrokerageAccount("next");
    expect(selectBrokerageAccount).toHaveBeenLastCalledWith("fund-taxable");

    vm.selectAdjacentBrokerageAccount("previous");
    expect(selectBrokerageAccount).toHaveBeenLastCalledWith("all");

    vm.selectAdjacentBrokerageAccount("first");
    expect(selectBrokerageAccount).toHaveBeenLastCalledWith("all");

    vm.selectAdjacentBrokerageAccount("last");
    expect(selectBrokerageAccount).toHaveBeenLastCalledWith("fund-taxable");
  });

  it("keeps brokerage account selector keyboard commands in the view model", () => {
    expect(resolveBrokerageAccountFilterKeyCommand("ArrowRight")).toBe("next");
    expect(resolveBrokerageAccountFilterKeyCommand("ArrowDown")).toBe("next");
    expect(resolveBrokerageAccountFilterKeyCommand("ArrowLeft")).toBe("previous");
    expect(resolveBrokerageAccountFilterKeyCommand("ArrowUp")).toBe("previous");
    expect(resolveBrokerageAccountFilterKeyCommand("Home")).toBe("first");
    expect(resolveBrokerageAccountFilterKeyCommand("End")).toBe("last");
    expect(resolveBrokerageAccountFilterKeyCommand("Tab")).toBeNull();
  });
});

function portfolioFromTrading(value: TradingWorkspaceResponse, strategyWorkspace: StrategyWorkspaceResponse | null): PortfolioWorkspaceResponse;
function portfolioFromTrading(value: null, strategyWorkspace: StrategyWorkspaceResponse | null): null;
function portfolioFromTrading(value: TradingWorkspaceResponse | null, strategyWorkspace: StrategyWorkspaceResponse | null): PortfolioWorkspaceResponse | null {
  return value ? { metrics: value === trading ? portfolioMetrics("18900", "90") : [], positions: value.positions, risk: value.risk, brokerage: value.brokerage, runs: (strategyWorkspace?.runs ?? []).map(({ id, ...run }) => ({ ...run, runId: id, promotionState: run.promotionState ?? null })), cashFlow: null } : null;
}

function portfolioMetrics(exposure: string, pnl: string): PortfolioWorkspaceResponse["metrics"] {
  return [
    { id: "portfolio-total-exposure", label: "Exposure", value: "—", delta: "", tone: "default",
      financialValue: { exactValue: exposure, currency: "USD", basis: "GrossMarketValue", availability: "Complete" } },
    { id: "portfolio-unrealized-pnl", label: "Unrealized P&L", value: "—", delta: "", tone: "default",
      financialValue: { exactValue: pnl, currency: "USD", basis: "MarkedPnl", availability: "Complete" } }
  ];
}
