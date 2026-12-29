import type { InstrumentCapabilityAvailabilityReport } from "@/types";
import type { AnalyticalClassificationCatalog, AnalyticalClassificationRevision, ClassifiedExposureReport } from "@/types/analytical-classifications";
import type { PortfolioWatchConditionCatalog, PortfolioWatchConditionRevision } from "@/types/portfolio-watch-conditions";
import { UI_API_ROUTES } from "../ui-api-routes.generated";
import type { DynamicFixturePattern } from "./fixture-resolver";
import { apiRoutePattern, readFixtureSearchParams } from "./fixture-resolver";

// Synthetic no-host answers for the Portfolio grouping and watch tools and the instrument
// availability summary. Saving, previewing and evaluating stay unanswered: those are host decisions.

const fixtureOwner = "sample-operator";

const fixtureSleeves: AnalyticalClassificationRevision = {
  revision: 1,
  name: "Sample sleeves",
  description: "Sample grouping for layout review.",
  buckets: ["Core", "Satellite"],
  assignments: [{ symbol: "AAPL", bucket: "Core" }, { symbol: "MSFT", bucket: "Satellite" }],
  changedBy: fixtureOwner,
  changedAtUtc: "2026-04-28T09:00:00Z",
  change: "Created"
};

// Limits, reserved names and the basis text are the ones AnalyticalClassificationStore enforces.
const fixtureClassifications: AnalyticalClassificationCatalog = {
  schemes: [{
    schemeId: "sample-sleeves",
    scope: "personal",
    owner: fixtureOwner,
    canEdit: false,
    current: fixtureSleeves,
    history: [fixtureSleeves],
    compatibilityNotes: []
  }],
  maxBuckets: 50,
  maxAssignments: 5000,
  unclassifiedBucket: "Unclassified",
  reservedNames: [
    "Asset class", "Accounting classification", "Accounting treatment", "Instrument type", "Security type",
    "Issuer", "Collateral eligibility", "Restricted list", "Restrictions"
  ],
  basis: "Groups the cross-strategy exposure you are authorized to read, valued as in portfolio exposure "
    + "(each run's position at its own cost basis and contract multiplier). A classification never "
    + "changes instrument identity, asset class, accounting treatment, valuation, risk limits, "
    + "collateral eligibility or restrictions."
};

// The one sample holding, at its 188.10 average price. MSFT is assigned but not held.
const fixtureSleeveExposure: ClassifiedExposureReport = {
  schemeId: "sample-sleeves",
  schemeName: fixtureSleeves.name,
  scope: "personal",
  schemeRevision: fixtureSleeves.revision,
  asOf: "2026-04-28T09:00:00Z",
  grossExposure: 18810,
  netExposure: 18810,
  buckets: [
    { bucket: "Core", isUnclassified: false, longExposure: 18810, shortExposure: 0, grossExposure: 18810, netExposure: 18810, shareOfGross: 1, symbols: ["AAPL"] },
    { bucket: "Satellite", isUnclassified: false, longExposure: 0, shortExposure: 0, grossExposure: 0, netExposure: 0, shareOfGross: 0, symbols: [] }
  ],
  assignedSymbolsNotHeld: ["MSFT"],
  basis: fixtureClassifications.basis
};

const fixtureWatchRevision: PortfolioWatchConditionRevision = {
  revision: 1,
  definition: {
    name: "Largest holding above 60%",
    metric: "symbol-share-of-gross",
    comparator: "above",
    threshold: 60,
    symbol: null,
    action: "flag-for-investigation",
    note: "Sample condition for layout review."
  },
  changedBy: fixtureOwner,
  changedAtUtc: "2026-04-28T09:00:00Z",
  reason: "Sample condition.",
  restoredFromRevision: null
};

const fixtureWatchConditions: PortfolioWatchConditionCatalog = {
  schemaVersion: 1,
  metrics: [
    { metric: "gross-exposure", label: "Gross exposure", unit: "money", description: "Long plus short exposure across the accounts you can read, at cost basis.", minimumThreshold: 0, maximumThreshold: null, allowsSymbol: false },
    { metric: "symbol-share-of-gross", label: "Share of gross exposure", unit: "percent", description: "One symbol's share of gross exposure, from 0 to 100. Leave the symbol empty to watch the largest holding.", minimumThreshold: 0, maximumThreshold: 100, allowsSymbol: true },
    { metric: "position-count", label: "Open positions", unit: "count", description: "Number of symbols with a non-zero net quantity across the accounts you can read.", minimumThreshold: 0, maximumThreshold: null, allowsSymbol: false }
  ],
  conditions: [{
    conditionId: "sample-largest-holding",
    visibility: "personal",
    owner: fixtureOwner,
    isArchived: false,
    current: fixtureWatchRevision,
    history: [fixtureWatchRevision],
    // No sample result: only a host evaluation can say a condition is flagged or clear.
    lastEvaluation: null,
    compatibilityNotes: []
  }],
  compatibilityNotes: [],
  authority: "Watch conditions flag the portfolio for investigation only. They do not block, size or submit orders, "
    + "do not change governed risk limits, and measure only the accounts the evaluating user can read."
};

/** Sample availability never claims a ready provider; every workflow reads as not configured. */
function fixtureInstrumentAvailability(instrumentType: string | null): InstrumentCapabilityAvailabilityReport {
  const known = ["Equity", "Option"];
  const requested = instrumentType === null ? known : known.filter((type) => type.toLowerCase() === instrumentType.trim().toLowerCase());
  return {
    asOf: "2026-04-28T09:00:00Z",
    readinessAsOf: null,
    instrumentTypes: requested.map((type) => ({
      instrumentType: type,
      summary: "Sample data: no provider is connected.",
      workflows: [{
        workflow: "Backfill",
        state: "NotConfigured",
        syntheticOnly: false,
        detail: "Sample data: one provider implements historical backfill and is not configured.",
        recommendedAction: "Review the provider in Settings > Providers.",
        actionHref: "/settings/providers",
        providers: [{
          providerId: "sample-provider",
          displayName: "Sample provider",
          state: "NotReported",
          readinessStatus: null,
          detail: "Sample data: this provider's readiness was not checked.",
          recommendedAction: "Review the provider in Settings > Providers.",
          actionHref: "/settings/providers"
        }]
      }]
    })),
    knownInstrumentTypes: known,
    limitations: ["Sample data. No provider readiness was checked."]
  };
}

export const portfolioToolFixtureRoutes = {
  [UI_API_ROUTES.PortfolioClassifications]: fixtureClassifications,
  [UI_API_ROUTES.PortfolioWatchConditions]: fixtureWatchConditions
} satisfies Record<string, unknown>;

export const portfolioToolFixturePatterns: DynamicFixturePattern[] = [{
  // Only the sample scheme has an exposure; any other id stays unsupported.
  pattern: apiRoutePattern(UI_API_ROUTES.PortfolioClassifications, "/sample-sleeves/exposure"),
  resolve: () => fixtureSleeveExposure
}, {
  pattern: apiRoutePattern(UI_API_ROUTES.ProviderInstrumentAvailability, ""),
  resolve: (_cleanPath, path) => fixtureInstrumentAvailability(readFixtureSearchParams(path).get("instrumentType"))
}];
