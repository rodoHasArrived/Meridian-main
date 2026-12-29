import { UI_API_ROUTES } from "./ui-api-routes.generated";
import { queryString } from "./endpoint-query-string";
import { routeWithParam } from "./endpoint-route";

export interface AssetMarketValuationQuery {
  positionId: string;
  ledgerBookId: string;
  accountId: string;
  valuationDate: string;
  economicStateId: string;
  economicStateVersion: number;
  knownAt?: string;
  settlementDate?: string;
  selectionReceiptId?: string;
}

export function workstationAssetMarketValuationEndpoint(securityId: string, query: AssetMarketValuationQuery): string {
  return `${routeWithParam(UI_API_ROUTES.WorkstationAssetMarketValuation, "securityId", securityId)}${queryString({ ...query })}`;
}

export function workstationRetainedAssetMarketValuationEndpoint(
  securityId: string,
  scope?: Pick<AssetMarketValuationQuery, "positionId" | "ledgerBookId" | "accountId">,
  calculationId?: string
): string {
  const route = calculationId
    ? routeWithParam(UI_API_ROUTES.WorkstationAssetMarketValuationRetained, "calculationId", calculationId)
    : UI_API_ROUTES.WorkstationAssetMarketValuationsRetained;
  const path = routeWithParam(route, "securityId", securityId);
  return `${path}${scope ? queryString({
    positionId: scope.positionId, ledgerBookId: scope.ledgerBookId, accountId: scope.accountId
  }) : ""}`;
}
