import { getJson, postJson, type ApiRequestOptions } from "@/lib/api";
import { isTaxDecimalText } from "@/lib/ledger-tax-results-format";
import { workstationAssetMarketValuationEndpoint, workstationRetainedAssetMarketValuationEndpoint, type AssetMarketValuationQuery } from "@/lib/workstation-endpoints";
import type { AssetPositionMarketValuation, RetainedAssetPositionValuation } from "@/types/asset-market-valuation";

function object(value: unknown): value is Record<string, unknown> {
  return Boolean(value && typeof value === "object" && !Array.isArray(value));
}
function fail(message: string): never {
  throw new Error(message);
}
const validDay = (value: unknown): value is string => typeof value === "string" && /^\d{4}-\d{2}-\d{2}$/.test(value)
  && Number.isFinite(Date.parse(value)) && new Date(value).toISOString().slice(0, 10) === value;
const hash = (value: unknown): value is string => typeof value === "string" && /^[a-f0-9]{64}$/i.test(value);
type Scope = Pick<AssetMarketValuationQuery, "positionId" | "ledgerBookId" | "accountId">;

/** Refuse foreign or precision-losing evidence before an amount reaches the UI. */
export async function getAssetMarketValuation(
  securityId: string,
  query: AssetMarketValuationQuery,
  currency: string,
  options: ApiRequestOptions = {}
): Promise<AssetPositionMarketValuation> {
  if (
    ![securityId, query.positionId, query.ledgerBookId, query.accountId, query.economicStateId].every(
      (id) => typeof id === "string" && id.trim()
    ) ||
    !Number.isSafeInteger(query.economicStateVersion) ||
    query.economicStateVersion < 1
  )
    fail("Retained position, book, account and state/version are required for valuation.");
  if (!validDay(query.valuationDate) || (query.settlementDate !== undefined && !validDay(query.settlementDate)))
    fail("A valid valuation date is required.");
  const value: unknown = await getJson(workstationAssetMarketValuationEndpoint(securityId, query), {
    ...options,
    allowDevelopmentFallback: false
  });
  return validateValuation(value, securityId, query, currency);
}

function validateValuation(value: unknown, securityId: string, query: Scope & Partial<AssetMarketValuationQuery>, currency?: string): AssetPositionMarketValuation {
  if (!object(value)) fail("Market valuation response is unavailable.");
  for (const [key, expected] of Object.entries({
    securityId,
    positionId: query.positionId,
    ledgerBookId: query.ledgerBookId,
    accountId: query.accountId,
    ...(query.economicStateId ? { economicStateId: query.economicStateId } : {}),
    ...(query.economicStateVersion !== undefined ? { economicStateVersion: query.economicStateVersion } : {}),
    ...(query.valuationDate ? { valuationDate: query.valuationDate } : {})
  })) {
    if (value[key] !== expected)
      fail("Market valuation does not match the selected asset, book, account, date and retained state.");
  }
  if (!["Ready", "Partial", "Blocked"].includes(value.status as string)) fail("Unknown market valuation status.");
  if (!["Unspecified", "CurrencyPerUnit", "PercentOfPar"].includes(value.priceUnit as string))
    fail("Unknown market price unit.");
  for (const key of ["quantity", "carryingAmount", "price", "marketValue", "unrealizedPnl"]) {
    if (value[key] !== null && !isTaxDecimalText(value[key]))
      fail("Market valuation amounts must be exact decimal strings.");
  }
  if (
    !Array.isArray(value.blockers) ||
    value.blockers.some(
      (item) =>
        !object(item) ||
        typeof item.code !== "string" ||
        typeof item.reason !== "string" ||
        !["All", "UnrealizedPnl", "MarketValue"].includes(item.metric as string)
    )
  )
    fail("Market valuation blockers are malformed.");
  if (
    value.status === "Ready" &&
    (value.marketValue === null || value.unrealizedPnl === null || value.blockers.length > 0)
  )
    fail("Ready market valuation is missing completed metrics.");
  const hasAmounts = value.marketValue !== null || value.unrealizedPnl !== null;
  if (hasAmounts && currency !== undefined && value.currency !== currency)
    fail("Market valuation currency does not match the retained economic state.");
  if (
    hasAmounts &&
    (value.status === "Blocked" ||
      value.isStaleFallback === true ||
      /stale/i.test(String(value.freshnessStatus)) ||
      value.blockers.some((item) => item.metric === "All"))
  )
    fail("Blocked or stale market valuation cannot supply amounts.");
  if (value.unrealizedPnl !== null && value.blockers.some((item) => item.metric === "UnrealizedPnl"))
    fail("Unavailable P/L cannot supply an amount.");
  if (value.marketValue !== null && value.blockers.some((item) => item.metric === "MarketValue"))
    fail("Unavailable market value cannot supply an amount.");
  for (const key of ["calculationBasis", "unrealizedPnlBasis", "modelKey", "modelVersion", "freshnessStatus"])
    if (typeof value[key] !== "string") fail("Market valuation explanation is missing.");
  if (
    !Array.isArray(value.diagnostics) ||
    value.diagnostics.some((item) => typeof item !== "string") ||
    !Array.isArray(value.inputs) ||
    value.inputs.some((item) => !object(item) || typeof item.kind !== "string" || typeof item.reference !== "string")
  )
    fail("Market valuation source evidence is malformed.");
  for (const field of ["fundProfileId", "accountingBasis", "positionSide", "selectedSource", "selectionReceiptId"]) {
    if (value[field] !== null && typeof value[field] !== "string") fail("Market valuation source metadata is malformed.");
  }
  for (const field of ["observedAsOf", "knowledgeAsOf"]) {
    if (value[field] !== null && (typeof value[field] !== "string" || !Number.isFinite(Date.parse(value[field] as string)))) fail("Market valuation timestamps are malformed.");
  }
  if (typeof value.currency !== "string" || (value.isStaleFallback !== null && typeof value.isStaleFallback !== "boolean")
    || (value.daysStale !== null && (!Number.isSafeInteger(value.daysStale) || (value.daysStale as number) < 0))
    || (value.positionVersion !== null && (!Number.isSafeInteger(value.positionVersion) || (value.positionVersion as number) < 0))) fail("Market valuation metadata is malformed.");
  if (hasAmounts && (!value.observedAsOf || !value.knowledgeAsOf || value.inputs.length === 0 || !value.modelKey || !value.modelVersion)) fail("Market valuation evidence is incomplete.");
  if (value.calculationId != null && !hash(value.calculationId)) fail("Market valuation calculation identity is malformed.");
  if (value.bondExplanation != null) {
    const bond = value.bondExplanation;
    if (!object(bond)) fail("Bond explanation is malformed.");
    for (const field of ["originalFace", "annualCouponRate", "accruedInterestPer100", "cleanMarketValue", "settlementAccruedInterest", "dirtyMarketValue", "principalCarryingAmount", "accruedInterestCarryingAmount", "comparableCarryingValue", "marketOverBookDifference"]) {
      if (bond[field] !== null && !isTaxDecimalText(bond[field])) fail("Bond explanation amounts must be exact decimal strings.");
    }
    if (!validDay(bond.settlementDate) || !validDay(bond.carryingAsOfDate)
      || (query.settlementDate !== undefined && bond.settlementDate !== query.settlementDate)) fail("Bond settlement does not match the selected settlement date.");
    for (const field of ["accrualStart", "accrualEnd", "nextPaymentDate"])
      if (bond[field] !== null && !validDay(bond[field])) fail("Bond accrual dates are malformed.");
    if (typeof bond.rounding !== "string" || typeof bond.completeness !== "string") fail("Bond explanation conventions are unavailable.");
    if (bond.dirtyMarketValue !== value.marketValue || bond.marketOverBookDifference !== value.unrealizedPnl)
      fail("Bond comparison does not match its explained market and carrying basis.");
    if (!Array.isArray(bond.accountingContributions) || bond.accountingContributions.some(line => !object(line)
      || !isTaxDecimalText(line.debit) || !isTaxDecimalText(line.credit) || typeof line.currency !== "string"
      || typeof line.component !== "string" || typeof line.journalEntryId !== "string" || typeof line.entryId !== "string"
      || typeof line.ledgerAccountName !== "string" || !validDay(line.effectiveDate))) fail("Bond accounting evidence is malformed.");
    if (bond.quotation != null) {
      const quote = bond.quotation;
      if (!object(quote) || !["Unspecified", "Clean", "Dirty"].includes(quote.basis as string)
        || !["Unspecified", "Per100Face", "CurrencyPerUnit"].includes(quote.convention as string)
        || !validDay(quote.settlementDate) || typeof quote.settlementBasis !== "string") fail("Bond quotation evidence is malformed.");
    }
  }
  return value as unknown as AssetPositionMarketValuation;
}

function retained(value: unknown, securityId: string, scope: Scope, calculationId?: string): RetainedAssetPositionValuation {
  if (!object(value) || !hash(value.calculationId) || !hash(value.contentHashSha256)
    || typeof value.vaultId !== "string" || !value.vaultId || typeof value.documentId !== "string" || !value.documentId
    || typeof value.retainedAt !== "string" || !Number.isFinite(Date.parse(value.retainedAt))
    || (calculationId !== undefined && value.calculationId !== calculationId)) fail("Retained valuation identity is unavailable or does not match.");
  const result = validateValuation(value.result, securityId, {
    positionId: scope.positionId, ledgerBookId: scope.ledgerBookId, accountId: scope.accountId
  });
  if (result.calculationId !== value.calculationId || !result.bondExplanation) fail("Retained calculation does not match its result.");
  return { ...value, result } as unknown as RetainedAssetPositionValuation;
}

export async function retainAssetMarketValuation(securityId: string, query: AssetMarketValuationQuery,
  expectedCalculationId: string, options: ApiRequestOptions = {}): Promise<RetainedAssetPositionValuation> {
  if (!hash(expectedCalculationId)) fail("A completed calculation identity is required before retaining evidence.");
  const value: unknown = await postJson(workstationRetainedAssetMarketValuationEndpoint(securityId),
    { valuation: { securityId, ...query }, expectedCalculationId }, { ...options, allowDevelopmentFallback: false });
  return retained(value, securityId, query, expectedCalculationId);
}

export async function listRetainedAssetMarketValuations(securityId: string, scope: Scope,
  options: ApiRequestOptions = {}): Promise<RetainedAssetPositionValuation[]> {
  const value: unknown = await getJson(workstationRetainedAssetMarketValuationEndpoint(securityId, scope),
    { ...options, allowDevelopmentFallback: false });
  if (!Array.isArray(value)) fail("Retained valuation history is unavailable.");
  return value.map(item => retained(item, securityId, scope));
}

export async function getRetainedAssetMarketValuation(securityId: string, scope: Scope, calculationId: string,
  options: ApiRequestOptions = {}): Promise<RetainedAssetPositionValuation> {
  if (!hash(calculationId)) fail("A valid retained calculation identity is required.");
  const value: unknown = await getJson(workstationRetainedAssetMarketValuationEndpoint(securityId, scope, calculationId),
    { ...options, allowDevelopmentFallback: false });
  return retained(value, securityId, scope, calculationId);
}
