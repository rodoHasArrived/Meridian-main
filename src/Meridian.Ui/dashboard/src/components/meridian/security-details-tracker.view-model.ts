import type { EntitySummaryField } from "@/components/meridian/ui-kit-primitives";
import { sumAmounts } from "@/lib/exact-decimal";
import { formatAmountWithCode, formatNumber as formatNumberAmount } from "@/lib/format";
import type { SecurityIdentityDrillIn, SecurityMasterEntry, TradingParameters } from "@/types";

export type SecurityDetailFieldKind = "text" | "number" | "date" | "select" | "boolean";

export interface SecurityDetailFieldDef {
  key: string;
  label: string;
  kind: SecurityDetailFieldKind;
  options?: readonly string[];
  placeholder?: string;
  derive?: (ctx: SecurityDetailContext) => string | null | undefined;
  format?: (value: string) => string;
}

export interface SecurityDetailGroupDef {
  id: string;
  title: string;
  fields: readonly SecurityDetailFieldDef[];
}

export interface SecurityDetailContext {
  entry: SecurityMasterEntry | null;
  identity: SecurityIdentityDrillIn | null;
  tradingParameters: TradingParameters | null;
}

export interface SecurityDetailFieldViewModel {
  def: SecurityDetailFieldDef;
  key: string;
  label: string;
  value: string;
  displayValue: string;
  sourceDisplayValue: string;
  overrideDisplayValue: string;
  inspectionId: string;
  impactDescription: string;
  isOverridden: boolean;
  overrideValue: string | undefined;
  isEditing: boolean;
  editCommand: SecurityDetailCommandViewModel;
  clearCommand: SecurityDetailCommandViewModel | null;
  saveCommand: SecurityDetailCommandViewModel;
  cancelCommand: SecurityDetailCommandViewModel;
  editor: SecurityDetailEditorViewModel;
}

export interface SecurityDetailGroupViewModel {
  id: string;
  title: string;
  fields: SecurityDetailFieldViewModel[];
}

export interface SecurityDetailsViewModel {
  assetClass: string | null;
  assetClassVisibilityKey: string | null;
  groups: SecurityDetailGroupViewModel[];
  overrideCount: number;
  hiddenOverrideCount: number;
  syncStatus: SecurityDetailsSyncStatusViewModel | null;
  hiddenOverridesLabel: string | null;
  hiddenOverridesTitle: string | null;
  updatedLabel: string | null;
  serverError: SecurityDetailsServerErrorViewModel | null;
}

export interface BuildSecurityDetailsViewModelInput {
  entry: SecurityMasterEntry | null;
  identity: SecurityIdentityDrillIn | null;
  tradingParameters: TradingParameters | null;
  overrides: Record<string, string>;
  editingKey?: string | null;
  serverStatus?: SecurityDetailsServerStatus;
  serverErrorText?: string | null;
  updatedBy?: string | null;
  updatedAt?: string | null;
}

export type SecurityDetailsServerStatus = "idle" | "loading" | "synced" | "offline" | "saving" | "error";

export interface SecurityDetailCommandViewModel {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
}

export interface SecurityDetailEditorViewModel {
  id: string;
  label: string;
  ariaLabel: string;
  describedBy: string;
  helperId: string;
  helperText: string;
  disabled: boolean;
  disabledReason: string | null;
}

export interface SecurityDetailsSyncStatusViewModel {
  label: string;
  ariaLabel: string;
  className: "border-success/35 bg-success/10 text-success" | "border-primary/35 bg-primary/10 text-primary" | "border-warning/35 bg-warning/10 text-warning";
}

export interface SecurityDetailsServerErrorViewModel {
  text: string;
  ariaLabel: string;
}

const RATING_OPTIONS = [
  "AAA", "AA+", "AA", "AA-", "A+", "A", "A-",
  "BBB+", "BBB", "BBB-", "BB+", "BB", "BB-",
  "B+", "B", "B-", "CCC+", "CCC", "CCC-", "CC", "C", "D",
  "NR"
] as const;

const MOODYS_RATING_OPTIONS = [
  "Aaa", "Aa1", "Aa2", "Aa3", "A1", "A2", "A3",
  "Baa1", "Baa2", "Baa3", "Ba1", "Ba2", "Ba3",
  "B1", "B2", "B3", "Caa1", "Caa2", "Caa3", "Ca", "C",
  "NR"
] as const;

const COUPON_TYPE_OPTIONS = [
  "Fixed", "Floating", "Variable", "Step-Up", "Zero Coupon", "Inflation-Linked", "PIK"
] as const;

const COUPON_FREQUENCY_OPTIONS = [
  "Annual", "Semi-Annual", "Quarterly", "Monthly", "At Maturity", "Irregular"
] as const;

const DAY_COUNT_OPTIONS = [
  "30/360", "30E/360", "ACT/360", "ACT/365", "ACT/ACT", "NL/365"
] as const;

const PAY_CONVENTION_OPTIONS = [
  "Following", "Modified Following", "Preceding", "Modified Preceding", "Unadjusted"
] as const;

const ASSET_CLASS_OPTIONS = [
  "Equity", "FixedIncome", "Future", "Option", "Fund", "Currency", "Commodity", "Crypto", "Index"
] as const;

const yesNo = ["Yes", "No"] as const;

function pickIdentifier(identity: SecurityIdentityDrillIn | null, kind: string): string | null {
  if (!identity) return null;
  const exact = identity.identifiers.find((i) => i.kind.toLowerCase() === kind.toLowerCase());
  if (exact) return exact.value;
  const alias = identity.aliases.find((a) => a.aliasKind.toLowerCase() === kind.toLowerCase());
  return alias?.aliasValue ?? null;
}

export const SECURITY_DETAIL_GROUPS: readonly SecurityDetailGroupDef[] = [
  {
    id: "identification",
    title: "Identification",
    fields: [
      { key: "identifier", label: "Identifier", kind: "text", derive: (c) => c.identity?.securityId ?? c.entry?.securityId ?? null },
      { key: "description", label: "Description", kind: "text", derive: (c) => c.identity?.displayName ?? c.entry?.displayName ?? null },
      { key: "ticker", label: "Ticker", kind: "text", derive: (c) => pickIdentifier(c.identity, "Ticker") },
      { key: "isin", label: "ISIN", kind: "text", derive: (c) => pickIdentifier(c.identity, "ISIN") },
      { key: "cusip", label: "CUSIP", kind: "text", derive: (c) => pickIdentifier(c.identity, "CUSIP") },
      { key: "sedol", label: "SEDOL", kind: "text", derive: (c) => pickIdentifier(c.identity, "SEDOL") },
      { key: "figi", label: "FIGI", kind: "text", derive: (c) => pickIdentifier(c.identity, "FIGI") },
      { key: "securityId", label: "Security ID", kind: "text", derive: (c) => c.identity?.securityId ?? c.entry?.securityId ?? null }
    ]
  },
  {
    id: "issuer",
    title: "Issuer & Concentration",
    fields: [
      { key: "issuer", label: "Issuer", kind: "text" },
      { key: "issuerConcentration", label: "Issuer Concentration (%)", kind: "number", placeholder: "0.00" },
      { key: "servicer", label: "Servicer", kind: "text" },
      { key: "series", label: "Series", kind: "text" },
      { key: "shareClass", label: "Share Class", kind: "text" },
      { key: "sharesOutstanding", label: "Shares Outstanding", kind: "number" }
    ]
  },
  {
    id: "classification",
    title: "Classification",
    fields: [
      { key: "assetClass", label: "Asset Class", kind: "select", options: ASSET_CLASS_OPTIONS, derive: (c) => c.identity?.assetClass ?? c.entry?.classification.assetClass ?? null },
      { key: "securityType", label: "Security Type", kind: "text", derive: (c) => c.entry?.classification.subType ?? null },
      { key: "securityTypeCategory", label: "Security Type Category", kind: "text" },
      { key: "marketSector", label: "Market Sector", kind: "text" },
      { key: "industrySector", label: "Industry Sector", kind: "text" },
      { key: "industryGroup", label: "Industry Group", kind: "text" },
      { key: "industrySubgroup", label: "Industry Subgroup", kind: "text" },
      { key: "sicCode", label: "SIC Code", kind: "text" },
      { key: "sicCodeDescription", label: "SIC Code Description", kind: "text" }
    ]
  },
  {
    id: "geography",
    title: "Geography & Currency",
    fields: [
      { key: "countryOfHeadquarters", label: "Country of Headquarters", kind: "text" },
      { key: "countryOfIncorporation", label: "Country of Incorporation", kind: "text" },
      { key: "countryOfIssue", label: "Country of Issue", kind: "text" },
      { key: "countryOfGovGuarantee", label: "Country of Gov Guarantee", kind: "text" },
      { key: "currency", label: "Currency", kind: "text", derive: (c) => c.entry?.economicDefinition.currency ?? null }
    ]
  },
  {
    id: "ratings",
    title: "Ratings",
    fields: [
      { key: "spRating", label: "S&P Rating", kind: "select", options: RATING_OPTIONS },
      { key: "moodysRating", label: "Moody's Rating", kind: "select", options: MOODYS_RATING_OPTIONS },
      { key: "fitchRating", label: "Fitch Rating", kind: "select", options: RATING_OPTIONS },
      { key: "simpleCreditRating", label: "Simple Credit Rating", kind: "select", options: RATING_OPTIONS },
      { key: "impliedRatingsEligible", label: "Implied Ratings Eligible", kind: "select", options: yesNo }
    ]
  },
  {
    id: "coupon",
    title: "Coupon",
    fields: [
      { key: "couponRate", label: "Coupon Rate (%)", kind: "number" },
      { key: "couponType", label: "Coupon Type", kind: "select", options: COUPON_TYPE_OPTIONS },
      { key: "couponFrequency", label: "Coupon Frequency", kind: "select", options: COUPON_FREQUENCY_OPTIONS },
      { key: "couponCurrency", label: "Coupon Currency", kind: "text" },
      { key: "couponCap", label: "Coupon Cap (%)", kind: "number" },
      { key: "couponFloor", label: "Coupon Floor (%)", kind: "number" },
      { key: "couponEffectiveDate", label: "Coupon Effective Date", kind: "date" },
      { key: "couponPayConvention", label: "Coupon Pay Convention", kind: "select", options: PAY_CONVENTION_OPTIONS },
      { key: "couponPayDay", label: "Coupon Pay Day", kind: "text" },
      { key: "couponResetFrequency", label: "Coupon Reset Frequency", kind: "select", options: COUPON_FREQUENCY_OPTIONS },
      { key: "dayCount", label: "Day Count", kind: "select", options: DAY_COUNT_OPTIONS }
    ]
  },
  {
    id: "maturity",
    title: "Maturity & Factor",
    fields: [
      { key: "finalMaturity", label: "Final Maturity", kind: "date" },
      { key: "factor", label: "Factor", kind: "number" },
      { key: "factorEffectiveDate", label: "Factor Effective Date", kind: "date" },
      { key: "sinkable", label: "Sinkable", kind: "select", options: yesNo },
      { key: "sequential", label: "Sequential", kind: "select", options: yesNo },
      { key: "continuouslyCallable", label: "Continuously Callable", kind: "select", options: yesNo },
      { key: "coveredBond", label: "Covered Bond", kind: "select", options: yesNo }
    ]
  },
  {
    id: "pricing",
    title: "Pricing & Risk",
    fields: [
      { key: "marketPrice", label: "Market Price", kind: "number" },
      { key: "yield", label: "Yield (%)", kind: "number" },
      { key: "duration", label: "Duration", kind: "number" },
      { key: "convexity", label: "Convexity", kind: "number" },
      { key: "convexityGroup", label: "Convexity Group", kind: "text" },
      { key: "contractSize", label: "Contract Size", kind: "number" }
    ]
  },
  {
    id: "conversion",
    title: "Conversion (Convertibles)",
    fields: [
      { key: "convertible", label: "Convertible", kind: "select", options: yesNo },
      { key: "conversionOption", label: "Conversion Option", kind: "text" },
      { key: "conversionOptionEndDate", label: "Conversion Option End Date", kind: "date" },
      { key: "conversionPrice", label: "Conversion Price", kind: "number" },
      { key: "conversionRatio", label: "Conversion Ratio", kind: "number" }
    ]
  },
  {
    id: "regulatory",
    title: "Regulatory & Tax",
    fields: [
      { key: "fdicNumber", label: "FDIC Number", kind: "text" },
      { key: "fedTax", label: "Fed Tax", kind: "select", options: ["Taxable", "Tax-Exempt", "AMT"] }
    ]
  }
] as const;

const ALWAYS_VISIBLE_GROUPS = new Set(["identification", "classification", "geography"]);
const EQUITY_FUND_VISIBLE_FIELDS = new Set([
  "issuer", "shareClass", "sharesOutstanding", "marketPrice", "fedTax"
]);
const FIXED_INCOME_VISIBLE_FIELDS = new Set([
  "issuer", "issuerConcentration", "servicer", "series",
  "spRating", "moodysRating", "fitchRating", "simpleCreditRating", "impliedRatingsEligible",
  "couponRate", "couponType", "couponFrequency", "couponCurrency", "couponCap", "couponFloor",
  "couponEffectiveDate", "couponPayConvention", "couponPayDay", "couponResetFrequency", "dayCount",
  "finalMaturity", "factor", "factorEffectiveDate", "sinkable", "sequential", "continuouslyCallable", "coveredBond",
  "marketPrice", "yield", "duration", "convexity", "convexityGroup",
  "convertible", "conversionOption", "conversionOptionEndDate", "conversionPrice", "conversionRatio",
  "fdicNumber", "fedTax"
]);
const TRADING_ASSET_VISIBLE_FIELDS = new Set(["marketPrice", "contractSize"]);

export function buildSecurityDetailsViewModel({
  entry,
  identity,
  tradingParameters,
  overrides,
  editingKey = null,
  serverStatus = "idle",
  serverErrorText = null,
  updatedBy = null,
  updatedAt = null
}: BuildSecurityDetailsViewModelInput): SecurityDetailsViewModel {
  const ctx: SecurityDetailContext = { entry, identity, tradingParameters };
  const assetClass = resolveAssetClass(ctx, overrides);
  const assetClassVisibilityKey = normalizeAssetClass(assetClass);
  const visibleKeys = new Set<string>();
  const securityId = identity?.securityId ?? entry?.securityId ?? "selected";
  const groups = SECURITY_DETAIL_GROUPS
    .map((group) => {
      const visibleFields = group.fields
        .filter((field) => isFieldVisible(group, field, assetClassVisibilityKey))
        .map((field) => buildSecurityDetailFieldViewModel({
          field,
          ctx,
          overrides,
          securityId,
          editingKey,
          serverStatus
        }));
      for (const field of visibleFields) {
        visibleKeys.add(field.key);
      }
      return { id: group.id, title: group.title, fields: visibleFields };
    })
    .filter((group) => group.fields.length > 0);
  const overrideCount = Object.keys(overrides).length;
  const hiddenOverrideCount = Object.keys(overrides).filter((key) => !visibleKeys.has(key)).length;

  return {
    assetClass,
    assetClassVisibilityKey,
    groups,
    overrideCount,
    hiddenOverrideCount,
    syncStatus: buildSecurityDetailsSyncStatus(serverStatus),
    hiddenOverridesLabel: hiddenOverrideCount > 0
      ? `${hiddenOverrideCount} hidden override${hiddenOverrideCount === 1 ? "" : "s"}`
      : null,
    hiddenOverridesTitle: hiddenOverrideCount > 0
      ? `${hiddenOverrideCount} override${hiddenOverrideCount === 1 ? "" : "s"} belong to fields hidden for this security type.`
      : null,
    updatedLabel: updatedBy && updatedAt ? `last edit by ${updatedBy} @ ${updatedAt}` : null,
    serverError: serverErrorText ? {
      text: serverErrorText,
      ariaLabel: `Security override sync warning: ${serverErrorText}`
    } : null
  };
}

function resolveAssetClass(ctx: SecurityDetailContext, overrides: Record<string, string>): string | null {
  return ctx.identity?.assetClass
    ?? ctx.entry?.classification.assetClass
    ?? normalizeBlank(overrides.assetClass);
}

function normalizeBlank(value: string | null | undefined): string | null {
  const trimmed = value?.trim();
  return trimmed ? trimmed : null;
}

function normalizeAssetClass(value: string | null): string | null {
  const normalized = value?.trim().toLowerCase().replace(/[\s_-]+/g, "");
  if (!normalized) return null;
  if (normalized === "fixedincome" || normalized === "fixedincomes" || normalized === "bond" || normalized === "bonds") return "fixedincome";
  if (normalized === "equity" || normalized === "equities" || normalized === "stock" || normalized === "commonstock") return "equity";
  if (normalized === "fund" || normalized === "funds" || normalized === "etf" || normalized === "mutualfund") return "fund";
  if (normalized === "future" || normalized === "futures") return "future";
  if (normalized === "option" || normalized === "options") return "option";
  if (normalized === "commodity" || normalized === "commodities") return "commodity";
  if (normalized === "currency" || normalized === "currencies" || normalized === "fx") return "currency";
  if (normalized === "crypto" || normalized === "cryptocurrency") return "crypto";
  if (normalized === "index" || normalized === "indices") return "index";
  return "unknown";
}

function isFieldVisible(group: SecurityDetailGroupDef, field: SecurityDetailFieldDef, assetClassKey: string | null): boolean {
  if (assetClassKey === null || assetClassKey === "unknown") return true;
  if (ALWAYS_VISIBLE_GROUPS.has(group.id)) return true;
  if (assetClassKey === "equity" || assetClassKey === "fund") {
    return EQUITY_FUND_VISIBLE_FIELDS.has(field.key);
  }
  if (assetClassKey === "fixedincome") {
    return FIXED_INCOME_VISIBLE_FIELDS.has(field.key);
  }
  return TRADING_ASSET_VISIBLE_FIELDS.has(field.key);
}

function buildSecurityDetailFieldViewModel({
  field,
  ctx,
  overrides,
  securityId,
  editingKey,
  serverStatus
}: {
  field: SecurityDetailFieldDef;
  ctx: SecurityDetailContext;
  overrides: Record<string, string>;
  securityId: string;
  editingKey: string | null;
  serverStatus: SecurityDetailsServerStatus;
}): SecurityDetailFieldViewModel {
  const derived = field.derive?.(ctx) ?? null;
  const override = overrides[field.key];
  const isOverridden = override !== undefined && override !== "";
  const isEditing = editingKey === field.key;
  const value = isOverridden ? override : (derived ?? "");
  const formatValue = (raw: string) => field.format ? field.format(raw) : raw;
  const syncDisabledReason = buildOverrideSyncDisabledReason(serverStatus);
  return {
    def: field,
    key: field.key,
    label: field.label,
    value,
    displayValue: value === "" ? "—" : formatValue(value),
    sourceDisplayValue: derived == null || derived === "" ? "Not supplied" : formatValue(derived),
    overrideDisplayValue: isOverridden ? formatValue(override) : "No override",
    inspectionId: `security-detail-${stableDomId(securityId)}-${stableDomId(field.key)}-inspection`,
    impactDescription: field.key === "marketPrice"
      ? "This manually entered unit price also values the local lot tracker. Its estimated P/L uses quantity × price and recorded costs."
      : "This operator layer changes the value shown in Security details. Governed Passport terms use the separate draft and approval workflow.",
    isOverridden,
    overrideValue: override,
    isEditing,
    editCommand: {
      label: "Edit",
      ariaLabel: `Edit ${field.label}`,
      disabled: syncDisabledReason !== null,
      disabledReason: syncDisabledReason
    },
    clearCommand: isOverridden ? {
      label: "Clear",
      ariaLabel: `Clear override for ${field.label}`,
      disabled: syncDisabledReason !== null,
      disabledReason: syncDisabledReason
    } : null,
    saveCommand: {
      label: "Save",
      ariaLabel: `Save ${field.label}`,
      disabled: syncDisabledReason !== null,
      disabledReason: syncDisabledReason
    },
    cancelCommand: {
      label: "Cancel",
      ariaLabel: `Cancel editing ${field.label}`,
      disabled: false,
      disabledReason: null
    },
    editor: buildSecurityDetailEditor(field, securityId, syncDisabledReason)
  };
}

function buildSecurityDetailEditor(
  field: SecurityDetailFieldDef,
  securityId: string,
  syncDisabledReason: string | null
): SecurityDetailEditorViewModel {
  const id = `security-detail-${stableDomId(securityId)}-${stableDomId(field.key)}-editor`;
  const helperId = `${id}-help`;
  return {
    id,
    label: field.label,
    ariaLabel: `${field.label} override value`,
    describedBy: helperId,
    helperId,
    helperText: "Enter a value to override the server field, or leave it blank to clear the override.",
    disabled: syncDisabledReason !== null,
    disabledReason: syncDisabledReason
  };
}

function buildSecurityDetailsSyncStatus(status: SecurityDetailsServerStatus): SecurityDetailsSyncStatusViewModel | null {
  if (status === "idle") {
    return null;
  }

  const label =
    status === "loading" ? "Loading from server"
    : status === "saving" ? "Saving"
    : status === "synced" ? "Synced"
    : status === "offline" ? "Offline (local only)"
    : "Error";
  const className =
    status === "synced"
      ? "border-success/35 bg-success/10 text-success"
      : status === "saving" || status === "loading"
        ? "border-primary/35 bg-primary/10 text-primary"
        : "border-warning/35 bg-warning/10 text-warning";

  return {
    label,
    ariaLabel: `Security override sync status: ${label}`,
    className
  };
}

function buildOverrideSyncDisabledReason(status: SecurityDetailsServerStatus): string | null {
  if (status === "loading") {
    return "Security overrides are still loading from the server.";
  }

  if (status === "saving") {
    return "Security overrides are saving; wait for the current edit to finish.";
  }

  return null;
}

export interface SecurityLot {
  lotId: string;
  tradeDate: string;
  quantity: number;
  price: number;
  fees: number;
  note: string;
}

export interface LotDraftInput {
  tradeDate: string;
  quantity: string;
  price: string;
  fees: string;
  note: string;
}

export interface LotsTrackerMetricViewModel {
  id: string;
  label: string;
  value: string;
  tone?: "success" | "danger";
}

export interface LotsTrackerRowViewModel {
  lotId: string;
  tradeDateLabel: string;
  quantityLabel: string;
  priceLabel: string;
  feesLabel: string;
  costLabel: string;
  noteLabel: string;
  removeLabel: string;
  ariaLabel: string;
  selectAriaLabel: string;
  removeAriaLabel: string;
  removeConfirmationPending: boolean;
  detailPanelId: string;
  selected: boolean;
  expanded: boolean;
}

export interface LotsTrackerDetailViewModel {
  panelId: string;
  eyebrow: string;
  title: string;
  subtitle: string;
  description: string;
  statusLabel: string;
  statusBadgeVariant: "success" | "danger";
  fields: EntitySummaryField[];
  ariaLabel: string;
}

export interface LotsTrackerAddCommandViewModel {
  label: string;
  ariaLabel: string;
  disabled: boolean;
  disabledReason: string | null;
}

export type LotsTrackerDraftFieldKey = "tradeDate" | "quantity" | "price" | "fees" | "note";

export interface LotsTrackerDraftFieldViewModel {
  key: LotsTrackerDraftFieldKey;
  id: string;
  label: string;
  type: "date" | "number" | "text";
  step?: string;
  placeholder?: string;
  helperId: string;
  helperText: string;
  errorId: string;
  errorText: string | null;
  invalid: boolean;
  describedBy: string;
}

export type LotsTrackerDraftFieldsViewModel = Record<LotsTrackerDraftFieldKey, LotsTrackerDraftFieldViewModel>;

export interface LotsTrackerDraftStatusViewModel {
  id: string;
  role: "status";
  tone: "neutral" | "success" | "warning";
  text: string;
}

export type LotSideFilter = "all" | "long" | "short";

export interface LotsTrackerViewModel {
  title: string;
  description: string;
  valuationDescription: string;
  formLabel: string;
  draftFields: LotsTrackerDraftFieldsViewModel;
  draftStatus: LotsTrackerDraftStatusViewModel;
  addCommand: LotsTrackerAddCommandViewModel;
  summaries: { side: "long" | "short"; title: string; metrics: LotsTrackerMetricViewModel[] }[];
  netUnits: string;
  rows: LotsTrackerRowViewModel[];
  selectedLotId: string | null;
  selectedDetail: LotsTrackerDetailViewModel | null;
  tableLabel: string;
  tableCaption: string;
  emptyText: string;
}

export interface BuildLotsTrackerViewModelInput {
  securityId: string;
  currency: string | null;
  lots: readonly SecurityLot[];
  marketPriceOverride: number | null;
  draft: LotDraftInput;
  selectedLotId: string | null;
  pendingRemoveLotId?: string | null;
  sideFilter?: LotSideFilter;
}

export function buildLotsTrackerViewModel({
  securityId,
  currency,
  lots,
  marketPriceOverride,
  draft,
  selectedLotId,
  pendingRemoveLotId = null,
  sideFilter = "all"
}: BuildLotsTrackerViewModelInput): LotsTrackerViewModel {
  const visibleLots = sideFilter === "all" ? lots : lots.filter((lot) =>
    sideFilter === "long" ? lot.quantity > 0 : lot.quantity < 0);
  const selectedLot = visibleLots.find((lot) => lot.lotId === selectedLotId) ?? visibleLots[0] ?? null;
  const resolvedSelectedLotId = selectedLot?.lotId ?? null;
  const detailPanelId = `security-lots-detail-${stableDomId(securityId)}`;
  const mark = marketPriceOverride !== null && Number.isFinite(marketPriceOverride) ? marketPriceOverride : null;
  const addCommand = buildAddCommand(draft);
  const rows = visibleLots.map((lot) => buildLotRow(
    lot,
    currency,
    securityId,
    detailPanelId,
    lot.lotId === resolvedSelectedLotId,
    lot.lotId === pendingRemoveLotId
  ));

  return {
    title: "Local lot tracker",
    description: `Lots for ${securityId} are stored in this browser per security, without account or book scope. Each entry is treated as an open lot. Opposite sides are never matched or posted to the ledger.`,
    valuationDescription: [
      mark === null
        ? "Enter a manual Market Price in Security details to estimate P/L."
        : `Manual valuation price: ${formatUnitPrice(mark, currency)} per unit.`,
      "Estimates use unit prices and entered fees. They exclude accrued interest, factors, contract multipliers and borrowing costs.",
      currency?.trim() ? "" : "Currency is unspecified."
    ].filter(Boolean).join(" "),
    formLabel: `Add lot for ${securityId}`,
    draftFields: buildLotsDraftFields(securityId, draft),
    draftStatus: buildLotsDraftStatus(securityId, addCommand.disabledReason),
    addCommand,
    summaries: buildSideSummaries(lots, mark, currency),
    netUnits: formatNumber(sumAmounts(lots.map((lot) => lot.quantity))),
    rows,
    selectedLotId: resolvedSelectedLotId,
    selectedDetail: selectedLot ? buildLotDetail(selectedLot, currency, securityId, detailPanelId) : null,
    tableLabel: `Lots for ${securityId}`,
    tableCaption: `${sideFilter === "all" ? "All" : sideFilter === "long" ? "Long" : "Short"} lots for ${securityId}`,
    emptyText: lots.length === 0 ? "No lots recorded yet. Add a lot above to start tracking cost basis." : `No ${sideFilter} lots for this security.`
  };
}

function buildLotsDraftFields(securityId: string, draft: LotDraftInput): LotsTrackerDraftFieldsViewModel {
  const prefix = `security-lots-${stableDomId(securityId)}-draft`;
  const tradeDateError = draft.tradeDate.trim() === "" ? "Trade date is required." : null;
  const quantity = parseDraftNumber(draft.quantity);
  const quantityError =
    draft.quantity.trim() === ""
      ? "Quantity is required."
      : quantity === null || quantity === 0
        ? "Quantity must be a non-zero number."
        : null;
  const price = parseDraftNumber(draft.price);
  const priceError =
    draft.price.trim() === ""
      ? "Price is required."
      : price === null || price <= 0
        ? "Price must be greater than zero."
        : null;
  const fees = draft.fees.trim() === "" ? 0 : parseDraftNumber(draft.fees);
  const feesError = fees === null ? "Fees must be a number." : null;

  return {
    tradeDate: buildDraftField({
      key: "tradeDate",
      prefix,
      label: "Trade date",
      type: "date",
      helperText: "Required for lot chronology and selected-lot evidence.",
      errorText: tradeDateError
    }),
    quantity: buildDraftField({
      key: "quantity",
      prefix,
      label: "Quantity",
      type: "number",
      step: "any",
      placeholder: "100",
      helperText: "Use positive quantity for long lots and negative quantity for short lots.",
      errorText: quantityError
    }),
    price: buildDraftField({
      key: "price",
      prefix,
      label: "Price",
      type: "number",
      step: "any",
      placeholder: "0.00",
      helperText: "Execution price per unit; must be greater than zero.",
      errorText: priceError
    }),
    fees: buildDraftField({
      key: "fees",
      prefix,
      label: "Fees",
      type: "number",
      step: "any",
      placeholder: "0.00",
      helperText: "Positive fees increase long cost and reduce short proceeds. A negative fee records a rebate.",
      errorText: feesError
    }),
    note: buildDraftField({
      key: "note",
      prefix,
      label: "Note",
      type: "text",
      placeholder: "Broker, strategy, etc.",
      helperText: "Optional desk context shown in the selected-lot detail panel.",
      errorText: null
    })
  };
}

function buildDraftField({
  key,
  prefix,
  label,
  type,
  step,
  placeholder,
  helperText,
  errorText
}: {
  key: LotsTrackerDraftFieldKey;
  prefix: string;
  label: string;
  type: LotsTrackerDraftFieldViewModel["type"];
  step?: string;
  placeholder?: string;
  helperText: string;
  errorText: string | null;
}): LotsTrackerDraftFieldViewModel {
  const id = `${prefix}-${kebabCase(key)}`;
  const helperId = `${id}-help`;
  const errorId = `${id}-error`;
  return {
    key,
    id,
    label,
    type,
    step,
    placeholder,
    helperId,
    helperText,
    errorId,
    errorText,
    invalid: errorText !== null,
    describedBy: [helperId, errorText ? errorId : null].filter(Boolean).join(" ")
  };
}

function buildLotsDraftStatus(securityId: string, disabledReason: string | null): LotsTrackerDraftStatusViewModel {
  const id = `security-lots-${stableDomId(securityId)}-draft-status`;
  if (!disabledReason) {
    return {
      id,
      role: "status",
      tone: "success",
      text: "Lot draft is ready to add."
    };
  }

  return {
    id,
    role: "status",
    tone: "warning",
    text: `Add lot unavailable: ${disabledReason}`
  };
}

function buildAddCommand(draft: LotDraftInput): LotsTrackerAddCommandViewModel {
  const quantity = parseDraftNumber(draft.quantity);
  const price = parseDraftNumber(draft.price);
  const fees = draft.fees.trim() === "" ? 0 : parseDraftNumber(draft.fees);
  const disabledReason =
    draft.tradeDate.trim() === ""
      ? "Trade date is required."
      : draft.quantity.trim() === ""
        ? "Quantity is required."
        : quantity === null || quantity === 0
          ? "Quantity must be a non-zero number."
          : draft.price.trim() === ""
            ? "Price is required."
            : price === null || price <= 0
              ? "Price must be greater than zero."
              : fees === null
                ? "Fees must be a number."
                : null;

  return {
    label: "Add lot",
    ariaLabel: disabledReason ? `Add lot unavailable: ${disabledReason}` : "Add lot",
    disabled: disabledReason !== null,
    disabledReason
  };
}

function buildLotRow(
  lot: SecurityLot,
  currency: string | null,
  securityId: string,
  detailPanelId: string,
  selected: boolean,
  removeConfirmationPending: boolean
): LotsTrackerRowViewModel {
  const amount = lotEntryAmount(lot);
  const noteLabel = lot.note.trim() || "-";
  const removeLabel = removeConfirmationPending ? "Confirm remove" : "Remove";
  return {
    lotId: lot.lotId,
    tradeDateLabel: lot.tradeDate,
    quantityLabel: formatNumber(lot.quantity),
    priceLabel: formatUnitPrice(lot.price, currency),
    feesLabel: formatCurrency(lot.fees, currency),
    costLabel: formatCurrency(amount, currency),
    noteLabel,
    removeLabel,
    ariaLabel: `${securityId} lot from ${lot.tradeDate}, quantity ${formatNumber(lot.quantity)}, ${lot.quantity < 0 ? "net proceeds" : "entry cost"} ${formatCurrency(amount, currency)}${removeConfirmationPending ? ". Remove confirmation pending." : ""}`,
    selectAriaLabel: `Inspect ${securityId} lot from ${lot.tradeDate}${removeConfirmationPending ? ". Remove confirmation pending." : ""}`,
    removeAriaLabel: removeConfirmationPending
      ? `Confirm remove ${securityId} lot from ${lot.tradeDate}. This deletes the local cost-basis lot.`
      : `Remove ${securityId} lot from ${lot.tradeDate}`,
    removeConfirmationPending,
    detailPanelId,
    selected,
    expanded: selected
  };
}

function buildLotDetail(
  lot: SecurityLot,
  currency: string | null,
  securityId: string,
  panelId: string
): LotsTrackerDetailViewModel {
  const amount = lotEntryAmount(lot);
  const side = lot.quantity < 0 ? "Short lot" : "Long lot";
  return {
    panelId,
    eyebrow: "Selected lot",
    title: `${securityId} · ${lot.tradeDate}`,
    subtitle: side,
    description: lot.note.trim() || "No operator note recorded for this lot.",
    statusLabel: lot.quantity < 0 ? "Short" : "Long",
    statusBadgeVariant: lot.quantity < 0 ? "danger" : "success",
    fields: [
      { label: "Lot ID", value: lot.lotId },
      { label: "Quantity", value: formatNumber(lot.quantity) },
      { label: "Price", value: formatUnitPrice(lot.price, currency) },
      { label: "Fees", value: formatCurrency(lot.fees, currency) },
      { label: lot.quantity < 0 ? "Net proceeds" : "Entry cost", value: formatCurrency(amount, currency) },
      { label: "Trade date", value: lot.tradeDate }
    ],
    ariaLabel: `Selected lot detail for ${securityId}`
  };
}

function lotEntryAmount(lot: SecurityLot): number {
  const gross = Math.abs(lot.quantity) * lot.price;
  return lot.quantity < 0 ? gross - lot.fees : gross + lot.fees;
}

function buildSideSummaries(lots: readonly SecurityLot[], mark: number | null, currency: string | null) {
  const summaries: LotsTrackerViewModel["summaries"] = [];
  for (const side of ["long", "short"] as const) {
    const isLong = side === "long";
    const members = lots.filter((lot) => isLong ? lot.quantity > 0 : lot.quantity < 0);
    if (members.length === 0) continue;

    const units = sumAmounts(members.map((lot) => Math.abs(lot.quantity)));
    const amount = members.reduce((sum, lot) => sum + lotEntryAmount(lot), 0);
    const markedValue = mark === null ? null : units * mark;
    const estimate = markedValue === null ? null : isLong ? markedValue - amount : amount - markedValue;
    summaries.push({
      side,
      title: isLong ? "Long lots" : "Short lots",
      metrics: [
        { id: "quantity", label: "Units", value: formatNumber(units) },
        { id: "amount", label: isLong ? "Entry cost incl. fees" : "Net entry proceeds", value: formatCurrency(amount, currency) },
        { id: "average", label: isLong ? "Cost per unit" : "Proceeds per unit", value: formatUnitPrice(amount / units, currency) },
        {
          id: "estimate",
          label: "Estimated unrealised P/L",
          value: estimate === null ? "Mark unavailable" : formatCurrency(estimate, currency),
          tone: estimate === null ? undefined : estimate >= 0 ? "success" : "danger"
        }
      ]
    });
  }
  return summaries;
}

export function parseLotNumber(value: string): number {
  const n = Number(value);
  return Number.isFinite(n) ? n : 0;
}

function parseDraftNumber(value: string): number | null {
  const n = Number(value);
  return Number.isFinite(n) ? n : null;
}

export function formatNumber(value: number, fractionDigits = 8): string {
  const tiny = value !== 0 && Math.abs(value) < 10 ** -fractionDigits;
  return formatNumberAmount(value, { maximumFractionDigits: fractionDigits, notation: tiny ? "scientific" : "standard", fallback: "-" });
}

function formatUnitPrice(value: number, currency: string | null): string {
  if (value !== 0 && Math.abs(value) < 0.000001) {
    return [formatNumber(value, 6), currency?.trim()].filter(Boolean).join(" ");
  }
  return formatAmountWithCode(value, currency, { minimumFractionDigits: 2, maximumFractionDigits: 6, fallback: "-" });
}

export function formatCurrency(value: number, currency: string | null): string {
  return formatAmountWithCode(value, currency, { fallback: "-" });
}

function stableDomId(value: string): string {
  return value.toLowerCase().replace(/[^a-z0-9_-]+/g, "-").replace(/^-+|-+$/g, "") || "selected";
}

function kebabCase(value: string): string {
  return value.replace(/[A-Z]/g, (match) => `-${match.toLowerCase()}`);
}
