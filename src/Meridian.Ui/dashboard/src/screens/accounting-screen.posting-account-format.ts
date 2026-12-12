import type { PostingLineAccountBinding, PostingRule } from "@/types";
import { parseExactDecimal } from "@/lib/exact-decimal";
import { currencyMinorUnits } from "@/lib/exact-financial-value";
import { formatCurrencyAmount } from "@/lib/format";

function formatBoundPostingAmount(value: string | number, currency: string): string {
  const decimals = Math.max(parseExactDecimal(value)?.scale ?? 0, currencyMinorUnits(currency));
  return formatCurrencyAmount(value, currency, { showCode: true, decimals });
}

export function formatBoundPostingAccount(binding: PostingLineAccountBinding): string {
  return [
    binding.lineId,
    `Debit ${formatBoundPostingAmount(binding.debit, binding.currency)}`,
    `Credit ${formatBoundPostingAmount(binding.credit, binding.currency)}`,
    `${binding.accountPath} → ${binding.accountName} (${binding.accountType})`,
    `Chart node ${binding.chartAccountNodeId}`,
    binding.financialAccountId && `Account ${binding.financialAccountId}`,
    binding.configuredFinancialAccountId && binding.configuredFinancialAccountId !== binding.financialAccountId
      && `Chart account constraint ${binding.configuredFinancialAccountId}`,
    binding.symbol,
    binding.configuredSymbol && binding.configuredSymbol !== binding.symbol && `Chart symbol constraint ${binding.configuredSymbol}`,
    binding.securityId && `Security ${binding.securityId}`,
    ...formatLedgerDimensionSet(binding.dimensions)
  ].filter(Boolean).join(" | ");
}

export function formatLedgerDimensionSet(dimensions?: PostingRule["scope"]): string[] {
  if (!dimensions) {
    return [];
  }

  const rows: string[] = [];
  const scalarEntries: Array<[string, string | null | undefined]> = [
    ["Fund", dimensions.fundId],
    ["Entity", dimensions.entityId],
    ["Sleeve", dimensions.sleeveId],
    ["Strategy", dimensions.strategyId],
    ["Investor", dimensions.investorId],
    ["Capital account", dimensions.capitalAccountId],
    ["Instrument", dimensions.instrumentId],
    ["Tax lot", dimensions.taxLotId],
    ["Cost center", dimensions.costCenterId],
    ["Counterparty", dimensions.counterpartyId],
    ["Agreement", dimensions.intercompanyAgreementId],
    ["Agreement version", dimensions.intercompanyAgreementVersion == null ? null : String(dimensions.intercompanyAgreementVersion)],
    ["Organization", dimensions.organizationId],
    ["Portfolio", dimensions.portfolioId],
    ["Book", dimensions.bookId],
    ["Account", dimensions.accountId],
    ["Customer", dimensions.customerId],
    ["Vendor", dimensions.vendorId],
    ["Project", dimensions.projectId]
  ];
  for (const [label, value] of scalarEntries) {
    if (value) {
      rows.push(`${label}: ${value}`);
    }
  }

  for (const [key, value] of Object.entries(dimensions.externalGlDimensions ?? {})) {
    rows.push(`External ${key}: ${value}`);
  }

  return rows;
}
