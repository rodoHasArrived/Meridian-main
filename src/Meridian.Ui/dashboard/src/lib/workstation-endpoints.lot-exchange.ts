// Open-lot exchange routes. Re-exported from workstation-endpoints.ts.
import { queryString } from "./endpoint-query-string";
import { pathSegment, routeWithParam } from "./endpoint-route";
import { UI_API_ROUTES } from "./ui-api-routes.generated";
import type { ExchangeIdentityBasis } from "./workstation-endpoints.activity-exchange";

/** How a lot in one file is paired with a lot in another. The operator states it. */
export type LotMatchBasis = "LotId" | "AcquisitionDate";

export type LotStageExport = "rejections" | "csv" | "xlsx";

/** LotExchangeService and HoldingsMigrationService both require a single lower-case stage ID. */
export function isExchangeStageId(value: unknown): value is string {
  return typeof value === "string" && /^[0-9a-f]{32}$/.test(value);
}

export function lotExchangeProfilesEndpoint(): string {
  return UI_API_ROUTES.PortfolioLotExchangeProfiles;
}

export function lotExchangeProfileEndpoint(profileId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioLotExchangeProfile, "profileId", profileId);
}

export function lotExchangeStagesEndpoint(limit?: number): string {
  return `${UI_API_ROUTES.PortfolioLotExchangeStages}${queryString({ limit })}`;
}

export function lotExchangeStageUploadEndpoint(profileId: string, fileName: string): string {
  pathSegment(profileId, "profileId");
  return `${UI_API_ROUTES.PortfolioLotExchangeStages}${queryString({ profileId, fileName })}`;
}

export function lotExchangeStageEndpoint(stageId: string): string {
  return routeWithParam(UI_API_ROUTES.PortfolioLotExchangeStage, "stageId", stageId);
}

export function lotExchangeStageExportEndpoint(stageId: string, kind: LotStageExport): string {
  const route = kind === "rejections"
    ? UI_API_ROUTES.PortfolioLotExchangeStageRejectionsCsv
    : kind === "xlsx" ? UI_API_ROUTES.PortfolioLotExchangeStageLotsXlsx : UI_API_ROUTES.PortfolioLotExchangeStageLotsCsv;
  return routeWithParam(route, "stageId", stageId);
}

export function lotExchangeTieOutEndpoint(query: { lotStageId: string; holdingsStageId: string; identityBasis: ExchangeIdentityBasis }): string {
  pathSegment(query.lotStageId, "lotStageId");
  pathSegment(query.holdingsStageId, "holdingsStageId");
  return `${UI_API_ROUTES.PortfolioLotExchangeTieOuts}${queryString({ ...query })}`;
}

export function lotExchangeComparisonEndpoint(
  query: { sourceStageId: string; destinationStageId: string; matchBasis: LotMatchBasis; identityBasis: ExchangeIdentityBasis }
): string {
  pathSegment(query.sourceStageId, "sourceStageId");
  pathSegment(query.destinationStageId, "destinationStageId");
  return `${UI_API_ROUTES.PortfolioLotExchangeComparisons}${queryString({ ...query })}`;
}
