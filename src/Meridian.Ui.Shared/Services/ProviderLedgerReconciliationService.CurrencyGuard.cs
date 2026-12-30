using Meridian.Contracts.FundStructure;
using Meridian.Contracts.SecurityMaster;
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
        else if (positions.Any(static position => position.MarketValue is null))
        {
            AddBreak(
                runId, lifecycle, checks, breaks,
                "securities-market-value", "Securities market value",
                ProviderLedgerReconciliationCheckStatusDto.Blocked,
                "PROVIDER_POSITION_VALUE_MISSING",
                ReconciliationBreakCategory.MissingPortfolioCoverage,
                ReconciliationBreakSeverity.High, "internal-ledger", "provider-sync",
                internalSnapshot.SecuritiesMarketValue, null,
                "At least one broker position has no market value. A partial sum cannot be reconciled.");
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
                positions.Sum(static position => position.MarketValue!.Value),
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
                positions.Sum(static position => position.MarketValue!.Value),
                tolerance,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync");
        }

        // Without a securities value the ledger side is cash only, not equity. Comparing it would
        // report the whole portfolio as a break. An empty provider portfolio establishes the zero.
        var internalEquity = InternalEquity(internalSnapshot, positions.Count == 0);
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
        else if (internalEquity is not { } ledgerEquity)
        {
            AddBreak(runId, lifecycle, checks, breaks, "total-equity", "Total equity",
                ProviderLedgerReconciliationCheckStatusDto.Blocked, "INTERNAL_TOTAL_EQUITY_INCOMPLETE",
                ReconciliationBreakCategory.MissingLedgerCoverage, ReconciliationBreakSeverity.High,
                "internal-ledger", "provider-sync", null, balance.Equity,
                "Internal total equity is unavailable because the account snapshot does not include securities market value.");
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
                ledgerEquity,
                equity,
                tolerance,
                ReconciliationBreakSeverity.High,
                "internal-ledger",
                "provider-sync");
        }
    }

    /// <summary>
    /// Ledger-side equity, or <see langword="null"/> when the snapshot reports no securities value
    /// and nothing establishes that the account holds none.
    /// </summary>
    private static decimal? InternalEquity(AccountBalanceSnapshotDto snapshot, bool holdsNoPositions)
        => snapshot.SecuritiesMarketValue is null && !holdsNoPositions
            ? null
            : snapshot.CashBalance
                + (snapshot.SecuritiesMarketValue ?? 0m)
                + (snapshot.AccruedInterest ?? 0m)
                + (snapshot.PendingSettlement ?? 0m);

    /// <summary>
    /// Describes a conflict between two declared currency codes, or returns <c>null</c> when they
    /// agree or either side does not declare one (an undeclared currency keeps the historical
    /// comparison; it is not evidence of a conflict).
    /// </summary>
    internal static string? DescribeCurrencyConflict(string? internalCurrency, string? providerCurrency)
    {
        if (string.IsNullOrWhiteSpace(internalCurrency) || string.IsNullOrWhiteSpace(providerCurrency))
            return null;

        var ledger = ProviderCurrencyCodes.Canonicalize(internalCurrency);
        var provider = ProviderCurrencyCodes.Canonicalize(providerCurrency);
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

        var ledger = ProviderCurrencyCodes.Canonicalize(internalCurrency);
        var foreign = positions
            .Select(static position => ProviderCurrencyCodes.Canonicalize(position.Currency))
            .Where(currency => currency is not null && !string.Equals(currency, ledger, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return foreign.Length == 0
            ? null
            : $"the internal ledger snapshot is in {ledger} and the provider reports positions in {string.Join(", ", foreign)}.";
    }

    /// <summary>
    /// Describes provider income movements declared in a currency other than the ledger snapshot's,
    /// or returns <c>null</c> when every declared currency agrees.
    /// </summary>
    private static string? DescribeIncomeCurrencyConflict(
        string? internalCurrency,
        FundAccountBrokerageSyncActivityDto? projection)
        => projection?.CashTransactions
            .Where(static transaction => IsIncomeTransaction(transaction.TransactionType))
            .Select(transaction => DescribeCurrencyConflict(internalCurrency, transaction.Currency))
            .FirstOrDefault(static conflict => conflict is not null);

    /// <summary>
    /// Describes a conflict between the currencies the custodian and the provider declare for one
    /// instrument, or returns <c>null</c> when all declared currencies agree.
    /// </summary>
    private static string? DescribeCustodianCurrencyConflict(
        string positionKey,
        IReadOnlyList<CustodianPositionLineDto> custodianPositions,
        FundAccountBrokerageSyncActivityDto? projection)
    {
        var currencies = custodianPositions
            .Where(position => string.Equals(NormalizePositionKey(position.Identifier), positionKey, StringComparison.OrdinalIgnoreCase))
            .Select(static position => (string?)position.Currency)
            .Concat((projection?.Positions ?? [])
                .Where(position => string.Equals(NormalizePositionKey(position.Symbol), positionKey, StringComparison.OrdinalIgnoreCase))
                .Select(static position => position.Currency))
            .Where(static currency => !string.IsNullOrWhiteSpace(currency))
            .Select(static currency => ProviderCurrencyCodes.Canonicalize(currency))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return currencies.Length < 2
            ? null
            : $"the custodian statement and the provider report this position in {string.Join(" and ", currencies)}.";
    }
}
