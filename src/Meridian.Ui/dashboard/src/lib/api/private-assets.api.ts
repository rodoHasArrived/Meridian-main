import { apiGetBlob, apiGetJson, apiPostJson } from "@/lib/api/http-client";
import { routeWithParam } from "@/lib/endpoint-route";
import { isTaxDecimalText as isExactDecimal } from "@/lib/ledger-tax-results-format";
import { UI_API_ROUTES } from "@/lib/ui-api-routes.generated";
import type { PrivateAssetRegister, PrivateAssetValuation, RecordPrivateAssetValuationRequest } from "@/types/private-assets.types";

const isValuation = (row: PrivateAssetValuation, assetId: string) => Boolean(row?.valuationId && row.privateAssetId === assetId &&
  row.valuationDate && row.currency && row.method && row.documentName && isExactDecimal(row.value));

const householdPath = (route: string, familyOfficeId: string) => routeWithParam(route, "familyOfficeId", familyOfficeId);
const assetPath = (route: string, familyOfficeId: string, assetId: string) =>
  routeWithParam(householdPath(route, familyOfficeId), "privateAssetId", assetId);

export async function loadPrivateAssets(familyOfficeId: string, signal: AbortSignal): Promise<PrivateAssetRegister> {
  const result = await apiGetJson<PrivateAssetRegister>(householdPath(UI_API_ROUTES.WorkstationFamilyOfficePrivateAssets, familyOfficeId),
    { signal, allowDevelopmentFallback: false });
  if (result?.familyOfficeId !== familyOfficeId || !result.baseCurrency || !Array.isArray(result.assets) || !Array.isArray(result.owners) ||
      !result.assets.every(asset => asset.privateAssetId && asset.state && Array.isArray(asset.history) &&
        asset.history.every(row => isValuation(row, asset.privateAssetId)) &&
        (asset.current == null ? asset.state === "NoValuation" : isValuation(asset.current, asset.privateAssetId)))) {
    throw new Error("Meridian returned an incomplete or mismatched private asset list.");
  }
  return result;
}

export async function addPrivateAsset(familyOfficeId: string, request: { privateAssetId: string; ownerId: string; displayName: string }, signal: AbortSignal) {
  await apiPostJson<unknown>(householdPath(UI_API_ROUTES.WorkstationFamilyOfficePrivateAssets, familyOfficeId), request,
    { signal, allowDevelopmentFallback: false });
}

export async function recordPrivateAssetValuation(familyOfficeId: string, assetId: string, request: RecordPrivateAssetValuationRequest, signal: AbortSignal) {
  const result = await apiPostJson<PrivateAssetValuation>(assetPath(UI_API_ROUTES.WorkstationFamilyOfficePrivateAssetValuations, familyOfficeId, assetId),
    request, { signal, allowDevelopmentFallback: false });
  if (!isValuation(result, assetId) || result.valuationId !== request.valuationId) throw new Error("The service did not confirm the valuation.");
  return result;
}

/** The server proves the retained bytes are unchanged before it sends them. */
export function loadPrivateAssetDocument(familyOfficeId: string, assetId: string, valuationId: string, signal: AbortSignal): Promise<Blob> {
  return apiGetBlob(routeWithParam(assetPath(UI_API_ROUTES.WorkstationFamilyOfficePrivateAssetDocument, familyOfficeId, assetId),
    "valuationId", valuationId), { signal });
}
