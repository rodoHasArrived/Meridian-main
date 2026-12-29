// Account-activity exchange and retained-stage listing routes, split out of workstation-endpoints.ts
// to keep it under the 2,000-line ratchet. Re-exported from there.
import { queryString } from "./endpoint-query-string";
import { pathSegment, routeWithParam } from "./endpoint-route";
import { UI_API_ROUTES } from "./ui-api-routes.generated";

export type ActivityCashDateBasis = "TradeDate" | "SettlementDate";

/** Exactly one activity source: a staged file, or the retained register of a source system. */
export type RollForwardActivitySource = { activityStageId: string } | { activitySourceSystem: string };

/** How two source identifiers are taken to name one instrument. The operator states it; the server never switches on its own. */
export type ExchangeIdentityBasis = "SourceIdentifiers" | "SecurityMasterAsOf" | "SecurityMasterAsOfOrCurrent";

export function holdingsMigrationReconciliationEndpoint(query: {
  sourceStageId: string;
  destinationStageId?: string | null;
  destinationRunId?: string | null;
  identityBasis?: ExchangeIdentityBasis;
}): string {
  pathSegment(query.sourceStageId, "sourceStageId");
  return `${UI_API_ROUTES.PortfolioHoldingsMigrationReconciliations}${queryString({ ...query })}`;
}

export function holdingsMigrationStagesEndpoint(limit?: number): string {
  return `${UI_API_ROUTES.PortfolioHoldingsMigrationStages}${queryString({ limit })}`;
}

export function activityExchangeProfilesEndpoint(): string {
  return UI_API_ROUTES.PortfolioActivityExchangeProfiles;
}

export function activityExchangeProfileEndpoint(profileId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioActivityExchangeProfile, "profileId", profileId);
}

export function activityExchangeStagesEndpoint(limit?: number): string {
  return `${UI_API_ROUTES.PortfolioActivityExchangeStages}${queryString({ limit })}`;
}

export function activityExchangeStageUploadEndpoint(profileId: string, fileName: string): string {
  pathSegment(profileId, "profileId");
  return `${UI_API_ROUTES.PortfolioActivityExchangeStages}${queryString({ profileId, fileName })}`;
}

export function activityExchangeStageEndpoint(stageId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioActivityExchangeStage, "stageId", stageId);
}

export function activityExchangeStageRetentionEndpoint(stageId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioActivityExchangeStageRetention, "stageId", stageId);
}

export function activityExchangeStageRetainEndpoint(stageId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioActivityExchangeStageRetain, "stageId", stageId);
}

export type ActivityStageExport = "rejections" | "csv" | "xlsx";

export function activityExchangeStageExportEndpoint(stageId: string, kind: ActivityStageExport): string {
  const route = kind === "rejections"
    ? UI_API_ROUTES.PortfolioActivityExchangeStageRejectionsCsv
    : kind === "xlsx"
      ? UI_API_ROUTES.PortfolioActivityExchangeStageActivityXlsx
      : UI_API_ROUTES.PortfolioActivityExchangeStageActivityCsv;
  return routeWithParam(route, "stageId", stageId);
}

export function activityExchangeRegisterExportEndpoint(sourceSystem: string, accountId: string, format: "csv" | "xlsx"): string {
  pathSegment(sourceSystem, "sourceSystem");
  pathSegment(accountId, "accountId");
  const route = format === "xlsx" ? UI_API_ROUTES.PortfolioActivityExchangeRegisterXlsx : UI_API_ROUTES.PortfolioActivityExchangeRegisterCsv;
  return `${route}${queryString({ sourceSystem, accountId })}`;
}

export function activityExchangeJournalPreviewEndpoint(
  stageId: string, rowNumber: number, query: { fundProfileId: string; ledgerBookId?: string | null }
): string {
  pathSegment(query.fundProfileId, "fundProfileId");
  const route = routeWithParam(UI_API_ROUTES.PortfolioActivityExchangeStageRowJournalPreview, "stageId", stageId);
  return `${routeWithParam(route, "rowNumber", String(rowNumber))}${queryString({ fundProfileId: query.fundProfileId, ledgerBookId: query.ledgerBookId })}`;
}

export function activityExchangeDraftsPreviewEndpoint(): string {
  return UI_API_ROUTES.PortfolioActivityExchangeJournalsPreview;
}

export function activityExchangeDraftsAcceptEndpoint(): string {
  return UI_API_ROUTES.PortfolioActivityExchangeJournalsAccept;
}

export function activityExchangeRollForwardEndpoint(
  query: { openingStageId: string; closingStageId: string; cashDateBasis: ActivityCashDateBasis; identityBasis?: ExchangeIdentityBasis } & RollForwardActivitySource
): string {
  pathSegment(query.openingStageId, "openingStageId");
  pathSegment(query.closingStageId, "closingStageId");
  return `${UI_API_ROUTES.PortfolioActivityExchangeRollForwards}${queryString({ ...query })}`;
}
