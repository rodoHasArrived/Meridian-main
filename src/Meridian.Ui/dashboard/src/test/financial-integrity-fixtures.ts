import { resolveDevFixture } from "../lib/dev-fixtures";
import { WORKSTATION_API_ENDPOINTS } from "../lib/workstation-endpoints";
import type {
  BrokerageHouseholdAccount,
  BrokerageHouseholdCurrencyTotal,
  PortfolioWorkspaceResponse,
  QualityGapRemediationResponse,
  TradingActionResult,
  TradingPosition,
  TradingWorkspaceResponse
} from "../types";
import { requirePresent } from "./fixtures";

const observedAtUtc = "2026-11-30T21:00:00Z";
const currentMark = {
  observedOn: "2026-11-30", valuationDate: "2026-11-30", ageDays: 0, status: "Current", policyVersion: "Synthetic marks v2"
};
const paperTrading = requirePresent(
  resolveDevFixture<TradingWorkspaceResponse>(WORKSTATION_API_ENDPOINTS.trading),
  "synthetic trading workspace"
);

export const integrityTrading: TradingWorkspaceResponse = {
  ...paperTrading,
  metrics: [],
  fills: [],
  readiness: null,
  openOrders: [{
    orderId: "PO-1", symbol: "MSFT", side: "Buy", type: "Limit", quantity: "20",
    limitPrice: "100.00", status: "Working", submittedAt: "09:42:00 ET"
  }]
};

// Keep the abbreviated legacy amounts beside fixed inputs. Expected totals in
// tests are independent literals, never parsed or calculated from these rows.
export function integrityPortfolio(partial = false): PortfolioWorkspaceResponse {
  const positions: TradingPosition[] = [
    {
      symbol: "AAPL", side: "Long", quantity: "10000", averagePrice: "125.00", markPrice: "125.00",
      exposure: "+$1.25M", unrealizedPnl: "+$0", dayPnl: "—", currency: "USD",
      markFreshness: { ...currentMark, symbol: "AAPL" },
      exposureExact: "1250000.00", marketValue: "1250000.00", weight: "98.04%", weightBasis: "Share of the valued USD holdings"
    },
    {
      symbol: "MSFT", side: "Long", quantity: "250", averagePrice: "100.00", markPrice: "100.00",
      exposure: "+$25K", unrealizedPnl: "+$0", dayPnl: "—", currency: "USD",
      markFreshness: { ...currentMark, symbol: "MSFT" },
      exposureExact: "25000.00", marketValue: "25000.00", weight: "1.96%", weightBasis: "Share of the valued USD holdings"
    }
  ];
  if (partial) {
    positions.push({
      symbol: "NVDA", side: "Long", quantity: "10.125", averagePrice: "2000.00", markPrice: "—",
      exposure: "—", unrealizedPnl: "-$12.5K", dayPnl: "—", currency: "USD",
      unrealizedPnlExact: "-12500.75",
      quantityValue: { exactValue: "10.125", basis: "SignedQuantity", availability: "Complete" }
    });
  }

  return {
    positions,
    metrics: [{
      id: "portfolio-total-exposure", label: "Total exposure", value: "$1.275M", tone: partial ? "warning" : "default",
      delta: "",
      financialValue: {
        exactValue: "1275000.00", currency: "USD", basis: "GrossExposure", observedAtUtc,
        availability: partial ? "Partial" : "Complete", coveredCount: 2, totalCount: partial ? 3 : 2
      }
    }, {
      id: "portfolio-unrealized-pnl", label: "Unrealized P&L", value: partial ? "-$12.5K" : "+$0",
      delta: "", tone: partial ? "warning" : "default",
      // The unpriced holding has retained P&L evidence independent of its missing mark.
      financialValue: {
        exactValue: partial ? "-12500.75" : "0.00", currency: "USD", basis: "UnrealizedPnl", observedAtUtc,
        availability: "Complete", coveredCount: positions.length, totalCount: positions.length
      }
    }, {
      id: "portfolio-cash", label: "Cash", value: "$0.00", delta: "", tone: "default",
      financialValue: { exactValue: "0.00", currency: "USD", basis: "Cash", observedAtUtc, availability: "Complete" }
    }],
    risk: {
      ...paperTrading.risk, grossExposure: "—", netExposure: "—", guardrails: [], activeGuardrails: []
    },
    brokerage: { ...paperTrading.brokerage },
    runs: [],
    cashFlow: null
  };
}

export const optionPosition: TradingPosition = {
  symbol: "SYNTH261218C00100000", side: "Long", quantity: "2", averagePrice: "4.25", markPrice: "4.25",
  exposure: "+$850", unrealizedPnl: "+$0", dayPnl: "—",
  quantityValue: { exactValue: "2", basis: "SignedQuantity", availability: "Complete" },
  contractMultiplierValue: { exactValue: "100", basis: "ContractMultiplier", availability: "Complete" }
};

export const accountA = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
export const accountB = "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb";

// Each currency has exactly one account. The API supplies both the per-account
// balance and the currency total, with no combined balance or implicit FX rate.
function balances(currency: string, equity: number, cash: number, equityExact: string, cashExact: string) {
  return {
    currency, equity, cash,
    equityValue: { exactValue: equityExact, currency, basis: "Equity", observedAtUtc, availability: "Complete" as const },
    cashValue: { exactValue: cashExact, currency, basis: "Cash", observedAtUtc, availability: "Complete" as const }
  };
}

const usd = balances("USD", 25000, 0, "25000.00", "0.00");
const eur = balances("EUR", 10000, -12500.75, "10000.00", "-12500.75");

function account(fundAccountId: string, balance: ReturnType<typeof balances>): BrokerageHouseholdAccount {
  const { currency } = balance;
  return {
    fundAccountId, ...balance, providerId: "synthetic", externalAccountId: `paper-${currency}`,
    displayName: `${currency} paper account`, accountKind: "TaxableBrokerage", health: "Healthy",
    hasDuplicateLink: false,
    buyingPower: 0, syncedAt: observedAtUtc, positionCount: 1, cashTransactionCount: 0, warnings: []
  };
}

export const mixedCurrencyAccounts = [account(accountA, usd), account(accountB, eur)];
export const mixedCurrencyTotals: BrokerageHouseholdCurrencyTotal[] = [
  { ...eur, accountCount: 1 }, { ...usd, accountCount: 1 }
];

export const pendingRemediation: QualityGapRemediationResponse = {
  gapId: "gap-AAPL", symbol: "AAPL", status: "None", provider: "synthetic",
  from: "2026-11-30T20:55:00Z", to: observedAtUtc, idempotencyKey: "gap-AAPL-rev-1",
  message: "Request accepted"
};

export const partialCancellation: TradingActionResult = {
  actionId: "paper-sweep", status: "Partial", brokerViewUnavailable: true, occurredAt: observedAtUtc,
  message: "Recovery required",
  stillWorking: Array.from({ length: 12 }, (_, index) => ({
    orderId: `paper-${index + 1}`, symbol: "MSFT", reason: "No cancellation acknowledgement"
  }))
};
