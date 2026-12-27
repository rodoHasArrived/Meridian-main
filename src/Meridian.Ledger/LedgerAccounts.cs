using Meridian.Contracts.Text;

namespace Meridian.Ledger;

/// <summary>
/// Well-known chart-of-accounts entries used in double-entry bookkeeping.
/// </summary>
public static class LedgerAccounts
{
    /// <summary>Simulated cash held in the trading account.</summary>
    public static readonly LedgerAccount Cash =
        new("Cash", LedgerAccountType.Asset);

    /// <summary>Initial capital deposited into the account at the start of the run.</summary>
    public static readonly LedgerAccount CapitalAccount =
        new("Capital Account", LedgerAccountType.Equity);

    /// <summary>Realized gain on trades where proceeds exceed cost basis.</summary>
    public static readonly LedgerAccount RealizedGain =
        new("Realized Gain", LedgerAccountType.Revenue);

    /// <summary>Realized loss on trades where cost basis exceeds proceeds.</summary>
    public static readonly LedgerAccount RealizedLoss =
        new("Realized Loss", LedgerAccountType.Expense);

    /// <summary>Brokerage commission expense charged on each order fill.</summary>
    public static readonly LedgerAccount CommissionExpense =
        new("Commission Expense", LedgerAccountType.Expense);

    /// <summary>Margin interest expense charged daily on debit (borrowed) balances.</summary>
    public static readonly LedgerAccount MarginInterestExpense =
        new("Margin Interest Expense", LedgerAccountType.Expense);

    /// <summary>Interest income credited to positive idle cash balances.</summary>
    public static readonly LedgerAccount CashInterestIncome =
        new("Cash Interest Income", LedgerAccountType.Revenue);

    /// <summary>Short-sale rebate income credited daily by the broker on short positions.</summary>
    public static readonly LedgerAccount ShortRebateIncome =
        new("Short Rebate Income", LedgerAccountType.Revenue);

    /// <summary>Dividend income received on long positions.</summary>
    public static readonly LedgerAccount DividendIncome =
        new("Dividend Income", LedgerAccountType.Revenue);

    public static LedgerAccount CashAccount(string financialAccountId) =>
        CreateScoped("Cash", LedgerAccountType.Asset, financialAccountId);

    /// <summary>The cash account that settles activity on <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount CashFor(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? Cash : CashAccount(financialAccountId);

    /// <summary>The realized-gain account for <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount RealizedGainOrDefault(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? RealizedGain : RealizedGainFor(financialAccountId);

    /// <summary>The realized-loss account for <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount RealizedLossOrDefault(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? RealizedLoss : RealizedLossFor(financialAccountId);

    /// <summary>The commission expense account for <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount CommissionExpenseOrDefault(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? CommissionExpense : CommissionExpenseFor(financialAccountId);

    /// <summary>The realized FX gain account for <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount RealizedFxGainOrDefault(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? RealizedFxGain : CreateScoped("Realized FX Gain", LedgerAccountType.Revenue, financialAccountId);

    /// <summary>The realized FX loss account for <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount RealizedFxLossOrDefault(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? RealizedFxLoss : CreateScoped("Realized FX Loss", LedgerAccountType.Expense, financialAccountId);

    /// <summary>The stock borrow fee expense account for <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount StockBorrowFeeExpenseOrDefault(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? StockBorrowFeeExpense : StockBorrowFeeExpenseFor(financialAccountId);

    /// <summary>The dividend expense account (payments in lieu on short positions) for <paramref name="financialAccountId"/>, or the unscoped account when none is given.</summary>
    public static LedgerAccount DividendExpenseOrDefault(string? financialAccountId) =>
        string.IsNullOrWhiteSpace(financialAccountId) ? DividendExpense : DividendExpenseFor(financialAccountId);

    public static LedgerAccount CapitalAccountFor(string financialAccountId) =>
        CreateScoped("Capital Account", LedgerAccountType.Equity, financialAccountId);

    public static LedgerAccount RealizedGainFor(string financialAccountId) =>
        CreateScoped("Realized Gain", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount RealizedLossFor(string financialAccountId) =>
        CreateScoped("Realized Loss", LedgerAccountType.Expense, financialAccountId);

    public static LedgerAccount CommissionExpenseFor(string financialAccountId) =>
        CreateScoped("Commission Expense", LedgerAccountType.Expense, financialAccountId);

    public static LedgerAccount MarginInterestExpenseFor(string financialAccountId) =>
        CreateScoped("Margin Interest Expense", LedgerAccountType.Expense, financialAccountId);

    public static LedgerAccount CashInterestIncomeFor(string financialAccountId) =>
        CreateScoped("Cash Interest Income", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount ShortRebateIncomeFor(string financialAccountId) =>
        CreateScoped("Short Rebate Income", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount DividendIncomeFor(string financialAccountId) =>
        CreateScoped("Dividend Income", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount DividendExpenseFor(string financialAccountId) =>
        CreateScoped("Dividend Expense", LedgerAccountType.Expense, financialAccountId);

    public static LedgerAccount CouponIncomeFor(string financialAccountId) =>
        CreateScoped("Coupon Income", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount CouponExpenseFor(string financialAccountId) =>
        CreateScoped("Coupon Expense", LedgerAccountType.Expense, financialAccountId);

    public static LedgerAccount CorporateActionIncomeFor(string financialAccountId) =>
        CreateScoped("Corporate Action Income", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount CorporateActionExpenseFor(string financialAccountId) =>
        CreateScoped("Corporate Action Expense", LedgerAccountType.Expense, financialAccountId);

    /// <summary>Unrealized gain on open long positions marked to current market value.</summary>
    public static readonly LedgerAccount UnrealizedGain =
        new("Unrealized Gain", LedgerAccountType.Revenue);

    /// <summary>Unrealized loss on open long positions marked to current market value.</summary>
    public static readonly LedgerAccount UnrealizedLoss =
        new("Unrealized Loss", LedgerAccountType.Expense);

    /// <summary>Retained earnings carried forward from prior reporting periods.</summary>
    public static readonly LedgerAccount RetainedEarnings =
        new("Retained Earnings", LedgerAccountType.Equity);

    public static LedgerAccount UnrealizedGainFor(string financialAccountId) =>
        CreateScoped("Unrealized Gain", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount UnrealizedLossFor(string financialAccountId) =>
        CreateScoped("Unrealized Loss", LedgerAccountType.Expense, financialAccountId);

    public static LedgerAccount RetainedEarningsFor(string financialAccountId) =>
        CreateScoped("Retained Earnings", LedgerAccountType.Equity, financialAccountId);

    public static LedgerAccount InvestorCapitalFor(string investorId) =>
        CreateScoped("Investor Capital", LedgerAccountType.Equity, investorId);

    public static LedgerAccount CapitalCallReceivableFor(string investorId) =>
        CreateScoped("Capital Call Receivable", LedgerAccountType.Asset, investorId);

    public static LedgerAccount CapitalCallDefaultInterestReceivableFor(string investorId) =>
        CreateScoped("Capital Call Default Interest Receivable", LedgerAccountType.Asset, investorId);

    public static LedgerAccount CapitalCallDefaultInterestIncomeFor(string fundId) =>
        CreateScoped("Capital Call Default Interest Income", LedgerAccountType.Revenue, fundId);

    public static LedgerAccount CarriedInterestAllocationFor(string investorId) =>
        CreateScoped("Carried Interest Allocation", LedgerAccountType.Equity, investorId);

    public static LedgerAccount GpClawbackReceivableFor(string fundId) =>
        CreateScoped("GP Clawback Receivable", LedgerAccountType.Asset, fundId);

    public static LedgerAccount ManagementFeeExpenseFor(string fundId) =>
        CreateScoped("Management Fee Expense", LedgerAccountType.Expense, fundId);

    public static LedgerAccount ManagementFeePayableFor(string fundId) =>
        CreateScoped("Management Fee Payable", LedgerAccountType.Liability, fundId);

    public static LedgerAccount PerformanceFeeExpenseFor(string fundId) =>
        CreateScoped("Performance Fee Expense", LedgerAccountType.Expense, fundId);

    public static LedgerAccount PerformanceFeePayableFor(string fundId) =>
        CreateScoped("Performance Fee Payable", LedgerAccountType.Liability, fundId);

    public static LedgerAccount FundOperatingExpenseFor(string fundId) =>
        CreateScoped("Fund Operating Expense", LedgerAccountType.Expense, fundId);

    public static LedgerAccount AccruedExpensesPayableFor(string fundId) =>
        CreateScoped("Accrued Expenses Payable", LedgerAccountType.Liability, fundId);

    public static LedgerAccount FundDistributionPayableFor(string investorId) =>
        CreateScoped("Fund Distribution Payable", LedgerAccountType.Liability, investorId);

    /// <summary>Proceeds owed to an investor whose redemption has dealt and is not yet paid.</summary>
    public static LedgerAccount RedemptionPayableFor(string investorId) =>
        CreateScoped("Redemption Payable", LedgerAccountType.Liability, investorId);

    public static LedgerAccount CommissionPayableFor(string financialAccountId) =>
        CreateScoped("Commission Payable", LedgerAccountType.Liability, financialAccountId);

    public static LedgerAccount WithholdingTaxExpenseFor(string financialAccountId) =>
        CreateScoped("Withholding Tax Expense", LedgerAccountType.Expense, financialAccountId);

    public static LedgerAccount WithholdingTaxPayableFor(string financialAccountId) =>
        CreateScoped("Withholding Tax Payable", LedgerAccountType.Liability, financialAccountId);

    public static LedgerAccount UnrealizedFxGainFor(string financialAccountId) =>
        CreateScoped("Unrealized FX Gain", LedgerAccountType.Revenue, financialAccountId);

    public static LedgerAccount UnrealizedFxLossFor(string financialAccountId) =>
        CreateScoped("Unrealized FX Loss", LedgerAccountType.Expense, financialAccountId);

    /// <summary>Dividend expense owed on short positions or other negative dividend adjustments.</summary>
    public static readonly LedgerAccount DividendExpense =
        new("Dividend Expense", LedgerAccountType.Expense);

    /// <summary>Bond or fund coupon income received on held units.</summary>
    public static readonly LedgerAccount CouponIncome =
        new("Coupon Income", LedgerAccountType.Revenue);

    /// <summary>Coupon expense owed on short positions or negative coupon adjustments.</summary>
    public static readonly LedgerAccount CouponExpense =
        new("Coupon Expense", LedgerAccountType.Expense);

    /// <summary>Income from non-dividend corporate actions, merger cash, and miscellaneous asset events.</summary>
    public static readonly LedgerAccount CorporateActionIncome =
        new("Corporate Action Income", LedgerAccountType.Revenue);

    /// <summary>Expense from fees, merger charges, and other negative asset-event cash adjustments.</summary>
    public static readonly LedgerAccount CorporateActionExpense =
        new("Corporate Action Expense", LedgerAccountType.Expense);

    /// <summary>Account name of <see cref="Securities"/> accounts.</summary>
    public const string SecuritiesAccountName = "Securities";

    /// <summary>Account name of <see cref="DividendReceivable"/> accounts.</summary>
    public const string DividendReceivableAccountName = "Dividend Receivable";

    /// <summary>Account name of <see cref="AccruedInterestReceivable"/> accounts.</summary>
    public const string AccruedInterestReceivableAccountName = "Accrued Interest Receivable";

    /// <summary>Account name of <see cref="CorpActionDistribution"/> accounts.</summary>
    public const string CorpActionDistributionAccountName = "Corporate Action Distribution";

    /// <summary>Account name of <see cref="ShortSecuritiesPayable"/> accounts.</summary>
    public const string ShortSecuritiesPayableAccountName = "Short Securities Payable";

    /// <summary>
    /// Per-security account names keyed by <see cref="LedgerSecurityKey"/> (SecurityId, or the
    /// legacy ticker for unresolved and pre-2026-11-25 journals).
    /// </summary>
    public static IReadOnlySet<string> SecurityKeyedAccountNames { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        SecuritiesAccountName,
        DividendReceivableAccountName,
        AccruedInterestReceivableAccountName,
        CorpActionDistributionAccountName,
        ShortSecuritiesPayableAccountName,
    };

    /// <summary>Returns <see langword="true"/> when <paramref name="account"/> is a per-security account.</summary>
    public static bool IsSecurityKeyedAccount(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return (account.Symbol is not null || account.SecurityId is not null)
            && SecurityKeyedAccountNames.Contains(account.Name);
    }

    /// <summary>
    /// Keys a configured-chart account by Security Master identity when it is a per-security account
    /// (by <see cref="SecurityKeyedAccountNames"/>) and <paramref name="securityId"/> is known; any
    /// other account is returned unchanged. Used where posting paths build accounts from chart
    /// nodes rather than the factories in this class.
    /// </summary>
    public static LedgerAccount KeyedBySecurity(LedgerAccount account, Guid? securityId)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (securityId is not { } id || id == Guid.Empty || !SecurityKeyedAccountNames.Contains(account.Name)
            || (account.Symbol is null && account.SecurityId is null))
            return account;
        if (account.SecurityId is { } existing && existing != id)
            throw new ArgumentException($"Account '{account}' is already keyed by a different security.", nameof(securityId));
        return account with { SecurityId = id };
    }

    /// <summary>
    /// Returns the asset account representing holdings in <paramref name="security"/>.
    /// Each security has its own securities account so per-security cost basis is tracked
    /// separately. A resolved key is keyed by SecurityId (ticker kept for display), so a ticker
    /// rename keeps one account history; see <see cref="LedgerSecurityKey"/>.
    /// </summary>
    public static LedgerAccount Securities(LedgerSecurityKey security, string? financialAccountId = null)
        => CreateSecurityScoped(SecuritiesAccountName, LedgerAccountType.Asset, security, financialAccountId);

    /// <summary>
    /// Returns the asset account representing dividends declared but not yet received for
    /// <paramref name="security"/> (ex-date passed; pay-date still pending).
    /// Post: Dr DividendReceivable / Cr DividendIncome on declaration.
    ///        Dr Cash / Cr DividendReceivable when payment arrives.
    /// </summary>
    public static LedgerAccount DividendReceivable(LedgerSecurityKey security, string? financialAccountId = null)
        => CreateSecurityScoped(DividendReceivableAccountName, LedgerAccountType.Asset, security, financialAccountId);

    /// <summary>
    /// Returns the asset account representing bond or fund coupon interest accrued but not yet
    /// received for <paramref name="security"/>.
    /// </summary>
    public static LedgerAccount AccruedInterestReceivable(LedgerSecurityKey security, string? financialAccountId = null)
        => CreateSecurityScoped(AccruedInterestReceivableAccountName, LedgerAccountType.Asset, security, financialAccountId);

    /// <summary>
    /// Returns the revenue account for non-dividend corporate action distributions
    /// (spin-off proceeds, rights issue income, merger cash, etc.) for <paramref name="security"/>.
    /// </summary>
    public static LedgerAccount CorpActionDistribution(LedgerSecurityKey security, string? financialAccountId = null)
        => CreateSecurityScoped(CorpActionDistributionAccountName, LedgerAccountType.Revenue, security, financialAccountId);

    /// <summary>
    /// Returns the liability account representing the obligation to return borrowed shares for
    /// a short position in <paramref name="security"/>.
    /// Each security has its own short payable account.
    /// </summary>
    public static LedgerAccount ShortSecuritiesPayable(LedgerSecurityKey security, string? financialAccountId = null)
        => CreateSecurityScoped(ShortSecuritiesPayableAccountName, LedgerAccountType.Liability, security, financialAccountId);

    // -------------------------------------------------------------------------
    // Multi-currency / FX accounts
    // -------------------------------------------------------------------------

    /// <summary>
    /// Unrealized FX gain on a foreign-currency cash balance or position translated to
    /// the reporting (base) currency.
    /// </summary>
    public static readonly LedgerAccount UnrealizedFxGain =
        new("Unrealized FX Gain", LedgerAccountType.Revenue);

    /// <summary>
    /// Unrealized FX loss on a foreign-currency cash balance or position translated to
    /// the reporting (base) currency.
    /// </summary>
    public static readonly LedgerAccount UnrealizedFxLoss =
        new("Unrealized FX Loss", LedgerAccountType.Expense);

    /// <summary>Realized FX gain crystallized when a foreign-currency cash balance is repatriated.</summary>
    public static readonly LedgerAccount RealizedFxGain =
        new("Realized FX Gain", LedgerAccountType.Revenue);

    /// <summary>Realized FX loss crystallized when a foreign-currency cash balance is repatriated.</summary>
    public static readonly LedgerAccount RealizedFxLoss =
        new("Realized FX Loss", LedgerAccountType.Expense);

    /// <summary>
    /// Cash account for a specific <paramref name="currencyCode"/> balance.
    /// Enables per-currency cash tracking in multi-currency portfolios.
    /// </summary>
    /// <param name="currencyCode">ISO 4217 currency code (e.g., "EUR", "GBP").</param>
    /// <param name="financialAccountId">Optional brokerage account scope.</param>
    public static LedgerAccount CashInCurrency(string currencyCode, string? financialAccountId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(currencyCode);
        var key = currencyCode.Trim().ToUpperInvariant();
        return new($"Cash ({key})", LedgerAccountType.Asset, Symbol: key, TextPrimitives.NormalizeOptional(financialAccountId));
    }

    // -------------------------------------------------------------------------
    // Margin / financing accounts
    // -------------------------------------------------------------------------

    /// <summary>Margin loan payable — the debit balance owed to the broker for leveraged positions.</summary>
    public static readonly LedgerAccount MarginLoanPayable =
        new("Margin Loan Payable", LedgerAccountType.Liability);

    /// <summary>
    /// Collateral the broker holds against open Reg T short sales — the retained short proceeds
    /// plus the additional margin the trader posted. An asset: it returns to cash as the short
    /// is covered. Booking it here keeps ledger cash equal to the account's free cash while the
    /// short is open, instead of showing the retained proceeds as spendable cash.
    /// </summary>
    public static readonly LedgerAccount ShortSaleCollateralReceivable =
        new("Short Sale Collateral Receivable", LedgerAccountType.Asset);

    /// <summary>Borrow fee expense charged daily on short-sold securities.</summary>
    public static readonly LedgerAccount StockBorrowFeeExpense =
        new("Stock Borrow Fee Expense", LedgerAccountType.Expense);

    /// <summary>
    /// Margin loan payable scoped to a specific brokerage account.
    /// </summary>
    public static LedgerAccount MarginLoanPayableFor(string financialAccountId) =>
        CreateScoped("Margin Loan Payable", LedgerAccountType.Liability, financialAccountId);

    /// <summary>
    /// Stock borrow fee expense scoped to a specific brokerage account.
    /// </summary>
    public static LedgerAccount StockBorrowFeeExpenseFor(string financialAccountId) =>
        CreateScoped("Stock Borrow Fee Expense", LedgerAccountType.Expense, financialAccountId);

    // -------------------------------------------------------------------------
    // Derivatives accounts
    // -------------------------------------------------------------------------

    /// <summary>
    /// Option premium asset — the cost paid to acquire a long option position.
    /// Amortized to zero on expiry; relieved on close or exercise.
    /// </summary>
    public static LedgerAccount OptionPremiumAsset(string symbol, string? financialAccountId = null)
    {
        var normalizedSymbol = LedgerSecurityKey.NormalizeSymbol(symbol);
        return new("Option Premium Asset", LedgerAccountType.Asset, normalizedSymbol, TextPrimitives.NormalizeOptional(financialAccountId));
    }

    /// <summary>
    /// Option premium liability — the premium received for writing (selling) an option.
    /// Recognized as revenue on expiry; offset on close or assignment.
    /// </summary>
    public static LedgerAccount OptionPremiumLiability(string symbol, string? financialAccountId = null)
    {
        var normalizedSymbol = LedgerSecurityKey.NormalizeSymbol(symbol);
        return new("Option Premium Liability", LedgerAccountType.Liability, normalizedSymbol, TextPrimitives.NormalizeOptional(financialAccountId));
    }

    /// <summary>
    /// Daily mark-to-market cash settlement account for futures positions.
    /// Debited or credited each day to reflect change in futures price.
    /// </summary>
    public static LedgerAccount FuturesMtmSettlement(string symbol, string? financialAccountId = null)
    {
        var normalizedSymbol = LedgerSecurityKey.NormalizeSymbol(symbol);
        return new("Futures MTM Settlement", LedgerAccountType.Asset, normalizedSymbol, TextPrimitives.NormalizeOptional(financialAccountId));
    }

    // -------------------------------------------------------------------------
    // Allocation accounts
    // -------------------------------------------------------------------------

    /// <summary>
    /// Allocation control account used as a clearing entry when a block trade is split
    /// across multiple sleeves or vehicles before individual sleeve ledgers are posted.
    /// Must net to zero across all posts in the same allocation batch.
    /// </summary>
    public static readonly LedgerAccount AllocationControl =
        new("Allocation Control", LedgerAccountType.Asset);

    // -------------------------------------------------------------------------
    // Fixed-asset / depreciation accounts
    // -------------------------------------------------------------------------

    /// <summary>Gross capitalized cost of a fixed asset, scoped by asset identity.</summary>
    public static LedgerAccount FixedAssetCostFor(string assetId) =>
        CreateScoped("Fixed Asset Cost", LedgerAccountType.Asset, assetId);

    /// <summary>
    /// Accumulated depreciation for a fixed asset — a contra-asset that carries a credit balance and
    /// nets against <see cref="FixedAssetCostFor"/> to yield net book value.
    /// </summary>
    public static LedgerAccount AccumulatedDepreciationFor(string assetId) =>
        CreateScoped("Accumulated Depreciation", LedgerAccountType.Asset, assetId);

    /// <summary>Periodic depreciation expense charged on a fixed asset.</summary>
    public static LedgerAccount DepreciationExpenseFor(string assetId) =>
        CreateScoped("Depreciation Expense", LedgerAccountType.Expense, assetId);

    /// <summary>
    /// Account names produced by the per-symbol factories in this class, where
    /// <see cref="LedgerAccount.Symbol"/> identifies a traded instrument (ticker) rather than a
    /// currency denomination. Keep in sync with those factory methods.
    /// </summary>
    private static readonly HashSet<string> InstrumentSymbolAccountNames = new(StringComparer.Ordinal)
    {
        "Securities",
        "Dividend Receivable",
        "Accrued Interest Receivable",
        "Corporate Action Distribution",
        "Short Securities Payable",
        "Option Premium Asset",
        "Option Premium Liability",
        "Futures MTM Settlement",
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="account"/> is one of the per-symbol
    /// instrument accounts (e.g. <see cref="Securities"/>) whose <see cref="LedgerAccount.Symbol"/>
    /// is a ticker rather than a currency code, so currency inference must not read the symbol as
    /// a denomination.
    /// </summary>
    public static bool UsesInstrumentSymbol(LedgerAccount account)
        => (account.Symbol is not null || account.SecurityId is not null) && InstrumentSymbolAccountNames.Contains(account.Name);

    /// <summary>
    /// Fund-level fee expense account names posted by the automated fee-accrual path
    /// (<c>ManagementFeeExpenseFor</c>, <c>PerformanceFeeExpenseFor</c>). These are the fees a
    /// partners' capital statement reports separately from other operating expenses; keep in sync
    /// with the fee accrual producers. Trading costs such as commissions and borrow fees are
    /// deliberately excluded — they are operating expenses, not fund management/incentive fees.
    /// </summary>
    private static readonly HashSet<string> FundFeeExpenseAccountNames = new(StringComparer.Ordinal)
    {
        "Management Fee Expense",
        "Performance Fee Expense",
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="account"/> is a fund-level management or
    /// performance/incentive fee expense account, so a partners' capital statement can present fee
    /// allocations separately from other operating-expense allocations.
    /// </summary>
    public static bool IsFundFeeExpenseAccount(LedgerAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.AccountType == LedgerAccountType.Expense
            && FundFeeExpenseAccountNames.Contains(account.Name);
    }

    private static LedgerAccount CreateScoped(string name, LedgerAccountType accountType, string financialAccountId)
        => new(name, accountType, FinancialAccountId: NormalizeAccountId(financialAccountId));

    private static LedgerAccount CreateSecurityScoped(
        string name,
        LedgerAccountType accountType,
        LedgerSecurityKey security,
        string? financialAccountId)
    {
        if (security.SecurityId is null && security.Symbol is null)
            throw new ArgumentException("A security key is required.", nameof(security));

        return new(name, accountType, security.Symbol, TextPrimitives.NormalizeOptional(financialAccountId), security.SecurityId);
    }

    private static string NormalizeAccountId(string? financialAccountId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(financialAccountId);
        return financialAccountId.Trim();
    }
}
