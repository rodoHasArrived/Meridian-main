using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

public sealed partial class ProviderLedgerReconciliationService
{
    /// <summary>
    /// Compares the internal ledger snapshot's cash, securities market value and total equity with
    /// the provider's balance and positions. Amounts are only comparable in one currency: a USD
    /// ledger cash balance of 100,000 against a broker balance of 136,500 reported in CAD is not a
    /// 36,500 break, and equal numbers in different currencies are not a match, so a declared
    /// currency conflict blocks the comparison instead of producing a cross-currency variance.
    /// </summary>
    private static void AddBalanceAmountChecks(
        Guid runId,
        BreakLifecycleContext lifecycle,
        List<ProviderLedgerReconciliationCheckDto> checks,
        List<ProviderLedgerReconciliationBreakDto> breaks,
        AccountBalanceSnapshotDto internalSnapshot,
        FundAccountBrokerageBalanceSnapshotDto balance,
        IReadOnlyList<FundAccountBrokeragePositionDto> positions,
        decimal tolerance)
    {
        var balanceCurrencyConflict = DescribeCurrencyConflict(internalSnapshot.Currency, balance.Currency);
        var positionCurrencyConflict = DescribePositionCurrencyConflict(internalSnapshot.Currency, positions);

        if (balanceCurrencyConflict is not null)
        {
            AddBreak(
                runId,
                lifecycle,
                checks,
                breaks,
                "cash-balance",
                "Cash balance",
                ProviderLedgerReconciliationCheckStatusDto.Blocked,
                "CASH_BALANCE_CURRENCY_MISMATCH",
                ReconciliationBreakCategory.CashMismatch,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync",
                internalSnapshot.CashBalance,
                null,
                $"Cash balances are not compared across currencies: {balanceCurrencyConflict}");
        }
        else if (balance.Cash is not { } cash)
        {
            AddBreak(runId, lifecycle, checks, breaks, "cash-balance", "Cash balance",
                ProviderLedgerReconciliationCheckStatusDto.Blocked, "PROVIDER_CASH_BALANCE_MISSING",
                ReconciliationBreakCategory.MissingPortfolioCoverage, ReconciliationBreakSeverity.High,
                "internal-ledger", "provider-sync", internalSnapshot.CashBalance, null,
                "The provider did not report a usable cash balance.");
        }
        else
        {
            AddAmountCheck(
                runId,
                lifecycle,
                checks,
                breaks,
                "cash-balance",
                "Cash balance",
                ReconciliationBreakCategory.CashMismatch,
                "CASH_BALANCE_MISMATCH",
                internalSnapshot.CashBalance,
                cash,
                tolerance,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync");
        }

        if (positionCurrencyConflict is not null)
        {
            AddBreak(
                runId,
                lifecycle,
                checks,
                breaks,
                "securities-market-value",
                "Securities market value",
                ProviderLedgerReconciliationCheckStatusDto.Blocked,
                "SECURITIES_MARKET_VALUE_CURRENCY_MISMATCH",
                ReconciliationBreakCategory.AmountMismatch,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync",
                internalSnapshot.SecuritiesMarketValue,
                null,
                $"Provider position market values are not summed across currencies: {positionCurrencyConflict}");
        }
        else if (internalSnapshot.SecuritiesMarketValue is null)
        {
            AddBreak(
                runId,
                lifecycle,
                checks,
                breaks,
                "securities-market-value",
                "Securities market value",
                ProviderLedgerReconciliationCheckStatusDto.Blocked,
                "INTERNAL_SECURITIES_VALUE_MISSING",
                ReconciliationBreakCategory.MissingLedgerCoverage,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync",
                null,
                positions.Sum(static position => position.MarketValue),
                "Internal account snapshot does not include securities market value.");
        }
        else
        {
            AddAmountCheck(
                runId,
                lifecycle,
                checks,
                breaks,
                "securities-market-value",
                "Securities market value",
                ReconciliationBreakCategory.AmountMismatch,
                "SECURITIES_MARKET_VALUE_MISMATCH",
                internalSnapshot.SecuritiesMarketValue.Value,
                positions.Sum(static position => position.MarketValue),
                tolerance,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync");
        }

        var internalEquity = internalSnapshot.CashBalance
            + (internalSnapshot.SecuritiesMarketValue ?? 0m)
            + (internalSnapshot.AccruedInterest ?? 0m)
            + (internalSnapshot.PendingSettlement ?? 0m);
        if (balanceCurrencyConflict is not null)
        {
            AddBreak(
                runId,
                lifecycle,
                checks,
                breaks,
                "total-equity",
                "Total equity",
                ProviderLedgerReconciliationCheckStatusDto.Blocked,
                "TOTAL_EQUITY_CURRENCY_MISMATCH",
                ReconciliationBreakCategory.AmountMismatch,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync",
                internalEquity,
                null,
                $"Total equity is not compared across currencies: {balanceCurrencyConflict}");
        }
        else if (balance.Equity is not { } equity)
        {
            AddBreak(runId, lifecycle, checks, breaks, "total-equity", "Total equity",
                ProviderLedgerReconciliationCheckStatusDto.Blocked, "PROVIDER_TOTAL_EQUITY_MISSING",
                ReconciliationBreakCategory.MissingPortfolioCoverage, ReconciliationBreakSeverity.High,
                "internal-ledger", "provider-sync", internalEquity, null,
                "The provider did not report usable total equity.");
        }
        else
        {
            AddAmountCheck(
                runId,
                lifecycle,
                checks,
                breaks,
                "total-equity",
                "Total equity",
                ReconciliationBreakCategory.AmountMismatch,
                "TOTAL_EQUITY_MISMATCH",
                internalEquity,
                equity,
                tolerance,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync");
        }
    }

    /// <summary>
    /// Describes a conflict between two declared currency codes, or returns <c>null</c> when they
    /// agree or either side does not declare one (an undeclared currency keeps the historical
    /// comparison; it is not evidence of a conflict).
    /// </summary>
    internal static string? DescribeCurrencyConflict(string? internalCurrency, string? providerCurrency)
    {
        if (string.IsNullOrWhiteSpace(internalCurrency) || string.IsNullOrWhiteSpace(providerCurrency))
            return null;

        var ledger = internalCurrency.Trim().ToUpperInvariant();
        var provider = providerCurrency.Trim().ToUpperInvariant();
        return string.Equals(ledger, provider, StringComparison.Ordinal)
            ? null
            : $"the internal ledger snapshot is in {ledger} and the provider reports {provider}; supply an FX-translated snapshot in one currency.";
    }

    /// <summary>
    /// Describes provider positions whose declared currency differs from the ledger snapshot's
    /// currency, or returns <c>null</c> when every declared position currency agrees.
    /// </summary>
    internal static string? DescribePositionCurrencyConflict(
        string? internalCurrency,
        IEnumerable<FundAccountBrokeragePositionDto> positions)
    {
        if (string.IsNullOrWhiteSpace(internalCurrency))
            return null;

        var ledger = internalCurrency.Trim().ToUpperInvariant();
        var foreign = positions
            .Where(position => !string.IsNullOrWhiteSpace(position.Currency)
                && !string.Equals(position.Currency.Trim(), ledger, StringComparison.OrdinalIgnoreCase))
            .Select(static position => position.Currency!.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return foreign.Length == 0
            ? null
            : $"the internal ledger snapshot is in {ledger} and the provider reports positions in {string.Join(", ", foreign)}.";
    }
}
