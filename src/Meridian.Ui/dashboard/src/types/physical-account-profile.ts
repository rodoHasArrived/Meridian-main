import type { TreasuryCash } from "./treasury-review";

interface MarginFigures {
  currency?: string;
  initialMargin?: string;
  maintenanceMargin?: string;
  excessLiquidity?: string;
  buyingPower?: string;
}

export interface ProfileBrokerReport extends MarginFigures {
  reportedAt: string;
  syncedAt: string;
  freshness: string;
  isComplete: boolean;
  marginRegime?: string;
  tradingBlocked?: boolean;
  transfersBlocked?: boolean;
  accountBlocked?: boolean;
  shortingEnabled?: boolean;
  optionsApprovedLevel?: number;
  optionsTradingLevel?: number;
  restrictionCount?: number;
  settledCash?: string;
  unsettledCash?: string;
  marginDebit?: string;
}

/** Nullable fields are omitted by the profile's source-generated JSON context. */
export interface PhysicalAccountProfile {
  fundProfileId: string;
  fundId: string;
  accountId: string;
  accountCode: string;
  displayName: string;
  accountType: string;
  operationalStatus: string;
  isActive: boolean;
  effectiveFrom: string;
  effectiveTo?: string;
  baseCurrency: string;
  institution?: string;
  entityId?: string;
  vehicleId?: string;
  sleeveId?: string;
  portfolioId?: string;
  ledgerReference?: string;
  strategyId?: string;
  runId?: string;
  maskedBankAccount?: string;
  maskedCustodyAccount?: string;
  reviewedAt: string;
  balance?: { read: TreasuryCash; securitiesMarketValue?: string; accruedInterest?: string; freshness: string };
  readiness?: {
    evaluatedAt: string;
    isReady: boolean;
    lastSuccessfulSyncAt?: string;
    issues: { code: string; severity: string; title: string }[];
  };
  openBreaks?: number;
  latestSync?: {
    syncHistoryId: string;
    status: string;
    providerLinkStatus: string;
    attemptedAt: string;
    completedAt?: string;
    freshUntil?: string;
  };
  margin?: MarginFigures & {
    marginSnapshotId: string;
    effectiveAt: string;
    recordedAt: string;
    freshUntil?: string;
    marginType: string;
    marginCallStatus: string;
    loanBalance?: string;
    collateralValue?: string;
  };
  broker?: {
    linkId: string;
    providerId: string;
    environment?: string;
    linkedAt: string;
    accountKind: string;
    balanceMatchesLink?: boolean;
    report?: ProfileBrokerReport;
  };
  bankLink?: { environment: string; status: string; linkedAt: string; balanceMatchesLink?: boolean };
  notices: string[];
}
