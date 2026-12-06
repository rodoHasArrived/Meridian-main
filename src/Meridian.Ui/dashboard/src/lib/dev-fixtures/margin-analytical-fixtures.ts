import type { FinancingCostCenter, MarginControlAccount, MarginControlCenter } from "@/types";

const accounts: MarginControlAccount[] = [
  account("DEMO-USD", "USD", 64_000, 58_000, 36_000, 42_000),
  account("DEMO-EUR", "EUR", 45_000, 39_000, -5_000, 1_000),
  account("DEMO-UNAVAILABLE", "USD", null, 12_000, null, null)
];

export const analyticalMarginControl: MarginControlCenter = {
  generatedAtUtc: "2026-05-29T12:00:00Z",
  accounts,
  // No mixed-currency prime totals are implied by this demonstration.
  primeSummaries: [],
  alerts: [{ severity: "Critical", providerId: "synthetic-statement", accountId: "DEMO-EUR",
    code: "DISPLAYED_EXCESS_DEFICIT", message: "Synthetic provider excess is below zero.",
    suggestedAction: "Inspect the retained snapshot and its scope." }],
  providerCount: 1,
  accountCount: accounts.length,
  provisionalAccountCount: accounts.length,
  endOfDayCertificationCandidateCount: 0,
  authorityNote: "Provider-reported figures are authoritative for the supplied snapshot. These demonstration records are synthetic.",
  nextAction: "Compare the supplied provider evidence with Meridian diagnostic estimates."
};

function account(accountId: string, currency: string, providerMaintenanceMargin: number | null,
  shadowMaintenanceMargin: number | null, providerExcessLiquidity: number | null,
  shadowExcessLiquidity: number | null): MarginControlAccount {
  return {
    providerId: "synthetic-statement",
    accountId,
    currency,
    asOf: "2026-05-29T11:45:00Z",
    snapshotPhase: "Provisional",
    certificationState: "NotCertified",
    marginRegime: "RegT",
    cash: 20_000,
    equity: 100_000,
    buyingPower: 0,
    providerInitialMargin: null,
    providerMaintenanceMargin,
    providerExcessLiquidity,
    providerMarginLoan: null,
    shadowModelName: "Meridian simplified diagnostic estimate",
    shadowInitialMargin: null,
    shadowMaintenanceMargin,
    shadowExcessLiquidity,
    maintenanceVariance: providerMaintenanceMargin == null || shadowMaintenanceMargin == null
      ? null : providerMaintenanceMargin - shadowMaintenanceMargin,
    riskLevel: providerExcessLiquidity != null && providerExcessLiquidity < 0 ? "Critical" : "Warning",
    activityComplete: false,
    restrictions: ["Synthetic evidence — certification unavailable"],
    positionContributions: [],
    optionLifecycleEventCount: 0,
    borrowPositionCount: 0,
    taxLotCount: 0,
    evidencePath: `synthetic/statements/${accountId}/snapshot.json`
  };
}

/** Synthetic provider-reported financing events for the two demonstration accounts. */
export const analyticalFinancingCosts: FinancingCostCenter = {
  "generatedAtUtc": "2026-06-30T21:10:00Z",
  "fromDate": null,
  "toDate": null,
  "accountCount": 2,
  "evidenceFileCount": 2,
  "duplicateEventsSuppressed": 3,
  "unattributedEventCount": 0,
  "authorityNote": "Amounts are provider-reported financing events from retained statements, signed as reported (negative is cash out) and kept in the reported currency. They are not ledger balances and Meridian infers no interest rate from them.",
  "nextAction": "Compare charged financing by account, then reconcile each account's charges to the financing expense posted in the ledger.",
  "currencyTotals": [
    {
      "currency": "USD",
      "accountCount": 2,
      "marginInterest": -1790.25,
      "borrowFees": -84.0,
      "creditInterest": 15.0,
      "borrowRebates": 4.5,
      "chargedNet": -1854.75
    }
  ],
  "accounts": [
    {
      "providerId": "synthetic-statement",
      "accountId": "DEMO-USD",
      "fundAccountId": null,
      "principalAsOf": "2026-06-30T20:00:00Z",
      "principalCurrency": "USD",
      "reportedMarginLoan": 100000.0,
      "activityComplete": true,
      "currencies": [
        {
          "currency": "USD",
          "marginInterest": -610.0,
          "borrowFees": null,
          "creditInterest": null,
          "borrowRebates": 4.5,
          "chargedNet": -605.5,
          "chargedEventCount": 2,
          "accruedNotCharged": null,
          "accruedEventCount": 0,
          "unclassifiedBasis": null,
          "unclassifiedEventCount": 0,
          "firstEventDate": "2026-06-30",
          "lastEventDate": "2026-06-30"
        }
      ],
      "borrowPositions": [],
      "evidencePaths": [
        "synthetic/statements/DEMO-USD/snapshot.json"
      ],
      "notes": []
    },
    {
      "providerId": "synthetic-statement",
      "accountId": "DEMO-UNAVAILABLE",
      "fundAccountId": null,
      "principalAsOf": "2026-06-30T20:00:00Z",
      "principalCurrency": "USD",
      "reportedMarginLoan": 250000.0,
      "activityComplete": true,
      "currencies": [
        {
          "currency": "USD",
          "marginInterest": -1180.25,
          "borrowFees": -84.0,
          "creditInterest": 15.0,
          "borrowRebates": null,
          "chargedNet": -1249.25,
          "chargedEventCount": 4,
          "accruedNotCharged": -76.5,
          "accruedEventCount": 2,
          "unclassifiedBasis": null,
          "unclassifiedEventCount": 0,
          "firstEventDate": "2026-06-03",
          "lastEventDate": "2026-06-30"
        }
      ],
      "borrowPositions": [
        {
          "symbol": "GME",
          "quantity": -500.0,
          "status": "HardToBorrow",
          "currency": "USD",
          "borrowRate": 18.5,
          "dailyCost": 4.21,
          "collateral": 12500.0,
          "recallDate": null
        }
      ],
      "evidencePaths": [
        "synthetic/statements/DEMO-UNAVAILABLE/snapshot.json"
      ],
      "notes": [
        "Accrued interest is shown separately and is not part of the charged totals."
      ]
    }
  ]
};
