import { TableWorkbench, type TableWorkbenchColumn } from "@/components/meridian/table-workbench";
import { formatAmountWithCode, formatPercent, formatQuantity, VALUE_STATE_LABELS } from "@/lib/format";
import type { FamilyAccountCoverage, FamilyAssetSummary } from "@/types/family-office.types";

const UNMATCHED_VALUE = "UnmatchedValue";

const ASSET_CLASS_LABELS: Record<string, string> = {
  [UNMATCHED_VALUE]: "Not matched to a position",
  MarketableSecurities: "Securities, positions not listed",
  TreasuryBill: "Treasury bill",
  PublicSecurity: "Security, type not recorded"
};

const assetClassLabel = (row: FamilyAssetSummary) => ASSET_CLASS_LABELS[row.assetClass] ?? row.assetClass;
/** A summary line stands for money, not units, so it has no quantity. */
const quantityOf = (row: FamilyAssetSummary) =>
  row.assetClass === UNMATCHED_VALUE || row.assetClass === "MarketableSecurities" ? null : row.quantity;
const amount = (value: number | null | undefined, row: FamilyAssetSummary) =>
  formatAmountWithCode(value, row.currency, { fallback: VALUE_STATE_LABELS.unavailable });

/** Every position behind the household total, with whatever an account's positions leave unexplained. */
export function FamilyOfficeHoldings({ holdings, accounts, scopeKey }: { holdings: FamilyAssetSummary[]; accounts: FamilyAccountCoverage[]; scopeKey: string }) {
  const accountById = new Map(accounts.map(account => [account.accountId, account]));
  const accountName = (row: FamilyAssetSummary) => accountById.get(row.accountId ?? "")?.displayName ?? "";
  const ownerName = (row: FamilyAssetSummary) => accountById.get(row.accountId ?? "")?.ownerName ?? "";
  const unmatched = holdings.filter(row => row.assetClass === UNMATCHED_VALUE).length;
  const columns: TableWorkbenchColumn<FamilyAssetSummary>[] = [
    { id: "holding", label: "Holding", wrap: true, render: row => row.displayName, exportValue: row => row.displayName, sortValue: row => row.displayName },
    { id: "symbol", label: "Symbol", render: row => row.symbol ?? "None", exportValue: row => row.symbol ?? "", sortValue: row => row.symbol ?? "" },
    { id: "account", label: "Account", wrap: true, render: row => accountName(row) || VALUE_STATE_LABELS.unavailable, exportValue: accountName, sortValue: accountName },
    { id: "owner", label: "Owner", wrap: true, priority: "medium", render: row => ownerName(row) || "No owner recorded", exportValue: ownerName, sortValue: ownerName },
    { id: "quantity", label: "Quantity", align: "right", render: row => formatQuantity(quantityOf(row), { maxDecimals: 8, fallback: "None" }), exportValue: quantityOf, sortValue: quantityOf },
    { id: "value", label: "Value", align: "right", render: row => amount(row.marketValue, row), exportValue: row => row.marketValue ?? null, sortValue: row => row.marketValue ?? null },
    ...(holdings.some(row => row.accruedInterest != null) ? [{ id: "accrued", label: "Accrued interest", align: "right", priority: "medium",
      render: row => formatAmountWithCode(row.accruedInterest, row.currency, { fallback: "None listed" }),
      exportValue: row => row.accruedInterest ?? null, sortValue: row => row.accruedInterest ?? null } satisfies TableWorkbenchColumn<FamilyAssetSummary>] : []),
    { id: "gain", label: "Unrealized gain", align: "right", priority: "medium", render: row => amount(row.unrealizedGainLoss, row), exportValue: row => row.unrealizedGainLoss ?? null, sortValue: row => row.unrealizedGainLoss ?? null },
    { id: "share", label: "Share of net worth", align: "right", render: row => row.percentOfNetWorth == null ? "Not counted" : formatPercent(row.percentOfNetWorth), exportValue: row => row.percentOfNetWorth ?? null, sortValue: row => row.percentOfNetWorth ?? null },
    { id: "class", label: "Asset class", priority: "medium", render: assetClassLabel, exportValue: assetClassLabel, sortValue: assetClassLabel },
    { id: "as-of", label: "As of", render: row => row.asOfDate, exportValue: row => row.asOfDate, sortValue: row => row.asOfDate },
    { id: "source", label: "Source", priority: "low", render: row => row.sourceSystem, exportValue: row => row.sourceSystem },
    { id: "currency", label: "Currency", priority: "low", render: row => row.currency, exportValue: row => row.currency }
  ];

  return <section className="flex flex-col gap-2" aria-labelledby="family-office-holdings-heading">
    <h2 id="family-office-holdings-heading" className="text-base font-semibold text-foreground">Holdings</h2>
    <p className="text-sm text-muted-foreground">
      Positions as each institution reported them with the account balance. Cash is not listed here.
      {unmatched > 0 ? " Where an account's positions do not add up to its securities value, the difference has its own line." : ""}
      {holdings.some(row => row.accruedInterest != null) ? " Accrued interest is counted in net worth and is not part of the value." : ""}
    </p>
    <TableWorkbench workbenchId="family-office-holdings" sourceKey={scopeKey}
      columns={columns} rows={holdings} getRowId={row => row.assetId}
      getSearchText={row => `${row.displayName} ${row.symbol ?? ""} ${accountName(row)} ${ownerName(row)} ${assetClassLabel(row)}`}
      ariaLabel="Household holdings" tableId="household-holdings"
      sourceDescription="Positions in the household accounts"
      exportLabel="Export holdings CSV"
      emptyText="No securities are held in the linked accounts." />
  </section>;
}
