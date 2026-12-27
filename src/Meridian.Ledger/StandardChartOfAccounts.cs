using System.Collections.Frozen;

namespace Meridian.Ledger;

/// <summary>
/// Explicit posting-account registry. Retains existing account identities so historical journals,
/// balances and durable fill retries remain compatible. The hierarchical <see cref="ChartOfAccounts"/>
/// remains a reporting rollup, rather than a source of inferred posting accounts.
/// </summary>
public sealed class StandardChartOfAccounts : IChartOfAccounts
{
    public static StandardChartOfAccounts Instance { get; } = new();
    public const string Revision = "meridian-standard-chart-v1";

    private static readonly FrozenDictionary<LedgerAccountRole, AccountDefinition> Definitions =
        new Dictionary<LedgerAccountRole, AccountDefinition>
        {
            [LedgerAccountRole.Cash] = new("1000", "Assets:Cash", LedgerNormalBalance.Debit, LedgerAccounts.Cash),
            [LedgerAccountRole.Capital] = new("3000", "Equity:Capital", LedgerNormalBalance.Credit, LedgerAccounts.CapitalAccount),
            [LedgerAccountRole.Securities] = new("1100", "Assets:Investments", LedgerNormalBalance.Debit, new LedgerAccount(LedgerAccounts.SecuritiesAccountName, LedgerAccountType.Asset), SymbolScope.SecurityKey),
            [LedgerAccountRole.ShortSecuritiesPayable] = new("2100", "Liabilities:Investments Sold Short", LedgerNormalBalance.Credit, new LedgerAccount(LedgerAccounts.ShortSecuritiesPayableAccountName, LedgerAccountType.Liability), SymbolScope.SecurityKey),
            [LedgerAccountRole.RealizedGain] = new("4000", "Revenue:Investment Gains", LedgerNormalBalance.Credit, LedgerAccounts.RealizedGain),
            [LedgerAccountRole.RealizedLoss] = new("5000", "Expenses:Investment Losses", LedgerNormalBalance.Debit, LedgerAccounts.RealizedLoss),
            [LedgerAccountRole.CommissionExpense] = new("5010", "Expenses:Trading and Financing", LedgerNormalBalance.Debit, LedgerAccounts.CommissionExpense),
            [LedgerAccountRole.MarginInterestExpense] = new("5020", "Expenses:Trading and Financing", LedgerNormalBalance.Debit, LedgerAccounts.MarginInterestExpense),
            [LedgerAccountRole.CashInterestIncome] = new("4010", "Revenue:Investment Income", LedgerNormalBalance.Credit, LedgerAccounts.CashInterestIncome),
            [LedgerAccountRole.ShortRebateIncome] = new("4020", "Revenue:Investment Income", LedgerNormalBalance.Credit, LedgerAccounts.ShortRebateIncome),
            [LedgerAccountRole.DividendIncome] = new("4030", "Revenue:Investment Income", LedgerNormalBalance.Credit, LedgerAccounts.DividendIncome),
            [LedgerAccountRole.DividendExpense] = new("5030", "Expenses:Trading and Financing", LedgerNormalBalance.Debit, LedgerAccounts.DividendExpense),
            [LedgerAccountRole.DividendReceivable] = new("1110", "Assets:Receivables", LedgerNormalBalance.Debit, new LedgerAccount(LedgerAccounts.DividendReceivableAccountName, LedgerAccountType.Asset), SymbolScope.SecurityKey),
            [LedgerAccountRole.AccruedInterestReceivable] = new("1120", "Assets:Receivables", LedgerNormalBalance.Debit, new LedgerAccount(LedgerAccounts.AccruedInterestReceivableAccountName, LedgerAccountType.Asset), SymbolScope.SecurityKey),
            [LedgerAccountRole.CouponIncome] = new("4040", "Revenue:Investment Income", LedgerNormalBalance.Credit, LedgerAccounts.CouponIncome),
            [LedgerAccountRole.CouponExpense] = new("5040", "Expenses:Trading and Financing", LedgerNormalBalance.Debit, LedgerAccounts.CouponExpense),
            [LedgerAccountRole.CorporateActionIncome] = new("4050", "Revenue:Investment Income", LedgerNormalBalance.Credit, LedgerAccounts.CorporateActionIncome),
            [LedgerAccountRole.CorporateActionExpense] = new("5050", "Expenses:Trading and Financing", LedgerNormalBalance.Debit, LedgerAccounts.CorporateActionExpense),
            [LedgerAccountRole.FuturesMtmSettlement] = new("4060", "Assets:Investments", LedgerNormalBalance.Debit, LedgerAccounts.FuturesMtmSettlement("_"), SymbolScope.Required),
            [LedgerAccountRole.LoanPrincipal] = Loan("1200", "Assets:Loans", LedgerNormalBalance.Debit, "LoanPrincipal", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanAccruedInterestReceivable] = Loan("1210", "Assets:Loans", LedgerNormalBalance.Debit, "AccruedInterestReceivable", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanInterestIncome] = Loan("4100", "Revenue:Lending", LedgerNormalBalance.Credit, "InterestIncome", LedgerAccountType.Revenue),
            [LedgerAccountRole.LoanPikInterestReceivable] = Loan("1220", "Assets:Loans", LedgerNormalBalance.Debit, "PikInterestReceivable", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanPikInterestIncome] = Loan("4110", "Revenue:Lending", LedgerNormalBalance.Credit, "PikInterestIncome", LedgerAccountType.Revenue),
            [LedgerAccountRole.LoanCommitmentFeeReceivable] = Loan("1230", "Assets:Loans", LedgerNormalBalance.Debit, "CommitmentFeeReceivable", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanCommitmentFeeIncome] = Loan("4120", "Revenue:Lending", LedgerNormalBalance.Credit, "CommitmentFeeIncome", LedgerAccountType.Revenue),
            [LedgerAccountRole.LoanFeeReceivable] = Loan("1240", "Assets:Loans", LedgerNormalBalance.Debit, "FeeReceivable", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanFeeIncome] = Loan("4130", "Revenue:Lending", LedgerNormalBalance.Credit, "FeeIncome", LedgerAccountType.Revenue),
            [LedgerAccountRole.LoanPenaltyReceivable] = Loan("1250", "Assets:Loans", LedgerNormalBalance.Debit, "PenaltyReceivable", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanPenaltyIncome] = Loan("4140", "Revenue:Lending", LedgerNormalBalance.Credit, "PenaltyIncome", LedgerAccountType.Revenue),
            [LedgerAccountRole.LoanAndAccrualsClearing] = Loan("1260", "Assets:Loans", LedgerNormalBalance.Debit, "LoanAndAccrualsClearing", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanPrepaidInterestLiability] = Loan("2200", "Liabilities:Loan Servicing", LedgerNormalBalance.Credit, "PrepaidInterestLiability", LedgerAccountType.Liability),
            [LedgerAccountRole.LoanUnappliedCashLiability] = Loan("2210", "Liabilities:Loan Servicing", LedgerNormalBalance.Credit, "UnappliedCashLiability", LedgerAccountType.Liability),
            [LedgerAccountRole.LoanWriteOffExpense] = Loan("5100", "Expenses:Lending", LedgerNormalBalance.Debit, "WriteOffExpense", LedgerAccountType.Expense),
            [LedgerAccountRole.LoanDiscountAmortizationExpense] = Loan("5110", "Expenses:Lending", LedgerNormalBalance.Debit, "DiscountAmortizationExpense", LedgerAccountType.Expense),
            [LedgerAccountRole.LoanDiscount] = Loan("1270", "Assets:Loans", LedgerNormalBalance.Credit, "LoanDiscount", LedgerAccountType.Asset),
            // Preserve the historical loan-premium liability identity; policy changes require a governed rebook.
            [LedgerAccountRole.LoanPremium] = Loan("2220", "Liabilities:Loan Servicing", LedgerNormalBalance.Credit, "LoanPremium", LedgerAccountType.Liability),
            [LedgerAccountRole.LoanPremiumAmortizationIncome] = Loan("4150", "Revenue:Lending", LedgerNormalBalance.Credit, "PremiumAmortizationIncome", LedgerAccountType.Revenue),
            // A lender's premium is part of the loan's carrying value, so it is an asset. The expense/liability/income
            // identities above (5110, 2220, 4150) are borrower-side and remain only so earlier journals stay readable.
            [LedgerAccountRole.LoanUnamortizedPremium] = Loan("1280", "Assets:Loans", LedgerNormalBalance.Debit, "UnamortizedLoanPremium", LedgerAccountType.Asset),
            [LedgerAccountRole.LoanDiscountAccretionIncome] = Loan("4160", "Revenue:Lending", LedgerNormalBalance.Credit, "DiscountAccretionIncome", LedgerAccountType.Revenue),
            [LedgerAccountRole.LoanPremiumAmortizationExpense] = Loan("5130", "Expenses:Lending", LedgerNormalBalance.Debit, "PremiumAmortizationExpense", LedgerAccountType.Expense),
            [LedgerAccountRole.LoanRestructuringLoss] = Loan("5120", "Expenses:Lending", LedgerNormalBalance.Debit, "RestructuringLoss", LedgerAccountType.Expense),
            [LedgerAccountRole.MarginLoanPayable] = new("2110", "Liabilities:Borrowings", LedgerNormalBalance.Credit, LedgerAccounts.MarginLoanPayable),
            [LedgerAccountRole.ShortSaleCollateralReceivable] = new("1130", "Assets:Receivables", LedgerNormalBalance.Debit, LedgerAccounts.ShortSaleCollateralReceivable),

            // One code covers every currency; each currency remains its own balance ("Cash (EUR)").
            [LedgerAccountRole.CashInCurrency] = new("1010", "Assets:Cash", LedgerNormalBalance.Debit, new LedgerAccount("Cash (Currency)", LedgerAccountType.Asset), SymbolScope.Currency),
            [LedgerAccountRole.CapitalCallReceivable] = Owned("1140", "Assets:Receivables", LedgerNormalBalance.Debit, "Capital Call Receivable", LedgerAccountType.Asset),
            [LedgerAccountRole.CapitalCallDefaultInterestReceivable] = Owned("1150", "Assets:Receivables", LedgerNormalBalance.Debit, "Capital Call Default Interest Receivable", LedgerAccountType.Asset),
            [LedgerAccountRole.GpClawbackReceivable] = Owned("1160", "Assets:Receivables", LedgerNormalBalance.Debit, "GP Clawback Receivable", LedgerAccountType.Asset),
            [LedgerAccountRole.OptionPremiumAsset] = new("1170", "Assets:Investments", LedgerNormalBalance.Debit, new LedgerAccount("Option Premium Asset", LedgerAccountType.Asset), SymbolScope.Required),
            [LedgerAccountRole.AllocationControl] = new("1180", "Assets:Clearing", LedgerNormalBalance.Debit, LedgerAccounts.AllocationControl),
            [LedgerAccountRole.FixedAssetCost] = Owned("1300", "Assets:Fixed Assets", LedgerNormalBalance.Debit, "Fixed Asset Cost", LedgerAccountType.Asset),
            [LedgerAccountRole.AccumulatedDepreciation] = Owned("1310", "Assets:Fixed Assets", LedgerNormalBalance.Credit, "Accumulated Depreciation", LedgerAccountType.Asset),
            [LedgerAccountRole.OptionPremiumLiability] = new("2120", "Liabilities:Investments Sold Short", LedgerNormalBalance.Credit, new LedgerAccount("Option Premium Liability", LedgerAccountType.Liability), SymbolScope.Required),
            [LedgerAccountRole.CommissionPayable] = Owned("2130", "Liabilities:Payables", LedgerNormalBalance.Credit, "Commission Payable", LedgerAccountType.Liability),
            [LedgerAccountRole.WithholdingTaxPayable] = Owned("2140", "Liabilities:Payables", LedgerNormalBalance.Credit, "Withholding Tax Payable", LedgerAccountType.Liability),
            [LedgerAccountRole.ManagementFeePayable] = Owned("2300", "Liabilities:Payables", LedgerNormalBalance.Credit, "Management Fee Payable", LedgerAccountType.Liability),
            [LedgerAccountRole.PerformanceFeePayable] = Owned("2310", "Liabilities:Payables", LedgerNormalBalance.Credit, "Performance Fee Payable", LedgerAccountType.Liability),
            [LedgerAccountRole.AccruedExpensesPayable] = Owned("2320", "Liabilities:Payables", LedgerNormalBalance.Credit, "Accrued Expenses Payable", LedgerAccountType.Liability),
            [LedgerAccountRole.FundDistributionPayable] = Owned("2330", "Liabilities:Payables", LedgerNormalBalance.Credit, "Fund Distribution Payable", LedgerAccountType.Liability),
            [LedgerAccountRole.RedemptionPayable] = Owned("2340", "Liabilities:Payables", LedgerNormalBalance.Credit, "Redemption Payable", LedgerAccountType.Liability),
            [LedgerAccountRole.RetainedEarnings] = new("3010", "Equity:Earnings", LedgerNormalBalance.Credit, LedgerAccounts.RetainedEarnings),
            [LedgerAccountRole.InvestorCapital] = Owned("3100", "Equity:Capital", LedgerNormalBalance.Credit, "Investor Capital", LedgerAccountType.Equity),
            [LedgerAccountRole.CarriedInterestAllocation] = Owned("3110", "Equity:Capital", LedgerNormalBalance.Credit, "Carried Interest Allocation", LedgerAccountType.Equity),
            [LedgerAccountRole.CorporateActionDistribution] = new("4055", "Revenue:Investment Income", LedgerNormalBalance.Credit, new LedgerAccount(LedgerAccounts.CorpActionDistributionAccountName, LedgerAccountType.Revenue), SymbolScope.SecurityKey),
            [LedgerAccountRole.UnrealizedGain] = new("4070", "Revenue:Investment Gains", LedgerNormalBalance.Credit, LedgerAccounts.UnrealizedGain),
            [LedgerAccountRole.RealizedFxGain] = new("4080", "Revenue:Investment Gains", LedgerNormalBalance.Credit, LedgerAccounts.RealizedFxGain),
            [LedgerAccountRole.UnrealizedFxGain] = new("4090", "Revenue:Investment Gains", LedgerNormalBalance.Credit, LedgerAccounts.UnrealizedFxGain),
            [LedgerAccountRole.CapitalCallDefaultInterestIncome] = Owned("4200", "Revenue:Fund", LedgerNormalBalance.Credit, "Capital Call Default Interest Income", LedgerAccountType.Revenue),
            [LedgerAccountRole.UnrealizedLoss] = new("5060", "Expenses:Investment Losses", LedgerNormalBalance.Debit, LedgerAccounts.UnrealizedLoss),
            [LedgerAccountRole.RealizedFxLoss] = new("5070", "Expenses:Investment Losses", LedgerNormalBalance.Debit, LedgerAccounts.RealizedFxLoss),
            [LedgerAccountRole.UnrealizedFxLoss] = new("5080", "Expenses:Investment Losses", LedgerNormalBalance.Debit, LedgerAccounts.UnrealizedFxLoss),
            [LedgerAccountRole.StockBorrowFeeExpense] = new("5090", "Expenses:Trading and Financing", LedgerNormalBalance.Debit, LedgerAccounts.StockBorrowFeeExpense),
            [LedgerAccountRole.ManagementFeeExpense] = Owned("5200", "Expenses:Fund", LedgerNormalBalance.Debit, "Management Fee Expense", LedgerAccountType.Expense),
            [LedgerAccountRole.PerformanceFeeExpense] = Owned("5210", "Expenses:Fund", LedgerNormalBalance.Debit, "Performance Fee Expense", LedgerAccountType.Expense),
            [LedgerAccountRole.FundOperatingExpense] = Owned("5220", "Expenses:Fund", LedgerNormalBalance.Debit, "Fund Operating Expense", LedgerAccountType.Expense),
            [LedgerAccountRole.WithholdingTaxExpense] = Owned("5230", "Expenses:Taxes", LedgerNormalBalance.Debit, "Withholding Tax Expense", LedgerAccountType.Expense),
            [LedgerAccountRole.DepreciationExpense] = Owned("5300", "Expenses:Depreciation", LedgerNormalBalance.Debit, "Depreciation Expense", LedgerAccountType.Expense)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<string, LedgerAccountRole> RolesByCode =
        Definitions.ToFrozenDictionary(pair => pair.Value.Code, pair => pair.Key, StringComparer.Ordinal);

    private static readonly FrozenDictionary<(string, LedgerAccountType), LedgerAccountRole> RolesByAccount =
        Definitions.ToFrozenDictionary(pair => (pair.Value.Account.Name, pair.Value.Account.AccountType), pair => pair.Key);

    /// <summary>Resolves an explicitly registered posting code with the same scope rules as its role.</summary>
    public LedgerAccount ResolveCode(string code, string? financialAccountId = null, string? symbol = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (!RolesByCode.TryGetValue(code.Trim(), out var role))
            throw new ArgumentException($"Posting account code '{code}' is not registered.", nameof(code));

        return Resolve(role, financialAccountId, symbol);
    }

    /// <summary>Resolves a registered per-security posting code by <see cref="LedgerSecurityKey"/>.</summary>
    public LedgerAccount ResolveCode(string code, string? financialAccountId, LedgerSecurityKey security)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        if (!RolesByCode.TryGetValue(code.Trim(), out var role))
            throw new ArgumentException($"Posting account code '{code}' is not registered.", nameof(code));

        return Resolve(role, financialAccountId, security);
    }

    /// <inheritdoc />
    public LedgerAccountChartReference? GetPostingReference(LedgerAccount account)
        => TryGetRegistered(account, out var role) ? Definitions[role].Reference : null;

    /// <summary>Every registered account with its code, type, normal balance and parent, in code order.</summary>
    public static IReadOnlyList<LedgerAccountRegistration> Registrations { get; } = Definitions
        .Select(static pair => new LedgerAccountRegistration(pair.Key, pair.Value.Code, pair.Value.Account.Name,
            pair.Value.Account.AccountType, pair.Value.NormalBalance, pair.Value.ParentPath))
        .OrderBy(static item => item.Code, StringComparer.Ordinal)
        .ToArray();

    /// <inheritdoc />
    public LedgerAccount GetDefinition(LedgerAccountRole role)
    {
        if (!Definitions.TryGetValue(role, out var definition))
            throw new ArgumentOutOfRangeException(nameof(role), role, "Posting account role is not registered.");

        return definition.Account with { Symbol = null, FinancialAccountId = null, SecurityId = null };
    }

    /// <inheritdoc />
    public LedgerAccount Resolve(
        LedgerAccountRole role,
        string? financialAccountId = null,
        string? symbol = null)
    {
        if (!Definitions.TryGetValue(role, out var definition))
            throw new ArgumentOutOfRangeException(nameof(role), role, "Posting account role is not registered.");

        var accountId = string.IsNullOrWhiteSpace(financialAccountId) ? null : financialAccountId.Trim();
        var normalizedSymbol = string.IsNullOrWhiteSpace(symbol) ? null : symbol.Trim().ToUpperInvariant();
        if (definition.SymbolScope == SymbolScope.SecurityKey)
            throw new ArgumentException(
                $"Posting account role '{role}' is keyed by Security Master identity; resolve it with a LedgerSecurityKey.",
                nameof(symbol));
        if (definition.SymbolScope == SymbolScope.Required && normalizedSymbol is null)
            throw new ArgumentException($"Posting account role '{role}' requires a symbol.", nameof(symbol));
        if (definition.SymbolScope == SymbolScope.Currency)
        {
            if (!IsCurrencyCode(normalizedSymbol))
                throw new ArgumentException($"Posting account role '{role}' requires a three-letter currency code as its symbol.", nameof(symbol));
            return LedgerAccounts.CashInCurrency(normalizedSymbol!, accountId);
        }
        if (definition.SymbolScope == SymbolScope.None && normalizedSymbol is not null)
            throw new ArgumentException($"Posting account role '{role}' does not accept a symbol.", nameof(symbol));
        if (definition.RequiresFinancialAccount && accountId is null)
            throw new ArgumentException($"Posting account role '{role}' requires a financial account.", nameof(financialAccountId));

        return definition.Account with { Symbol = normalizedSymbol, FinancialAccountId = accountId };
    }

    /// <inheritdoc />
    public LedgerAccount Resolve(
        LedgerAccountRole role,
        string? financialAccountId,
        LedgerSecurityKey security)
    {
        if (!Definitions.TryGetValue(role, out var definition))
            throw new ArgumentOutOfRangeException(nameof(role), role, "Posting account role is not registered.");
        if (definition.SymbolScope != SymbolScope.SecurityKey)
            throw new ArgumentException($"Posting account role '{role}' is not keyed by security.", nameof(security));
        if (security.SecurityId is null && security.Symbol is null)
            throw new ArgumentException($"Posting account role '{role}' requires a security key.", nameof(security));

        var accountId = string.IsNullOrWhiteSpace(financialAccountId) ? null : financialAccountId.Trim();
        if (definition.RequiresFinancialAccount && accountId is null)
            throw new ArgumentException($"Posting account role '{role}' requires a financial account.", nameof(financialAccountId));

        return definition.Account with
        {
            Symbol = security.Symbol,
            SecurityId = security.SecurityId,
            FinancialAccountId = accountId
        };
    }

    /// <inheritdoc />
    public bool TryGetRegistered(LedgerAccount account, out LedgerAccountRole role)
    {
        ArgumentNullException.ThrowIfNull(account);
        role = default;
        if (IsCurrencyCode(account.Symbol) &&
            account.SecurityId is null &&
            IsCanonicalOptional(account.FinancialAccountId, upper: false) &&
            account == LedgerAccounts.CashInCurrency(account.Symbol!, account.FinancialAccountId))
        {
            role = LedgerAccountRole.CashInCurrency;
            return true;
        }

        if (!RolesByAccount.TryGetValue((account.Name, account.AccountType), out var candidate) ||
            !IsCanonicalOptional(account.Symbol, upper: true) ||
            !IsCanonicalOptional(account.FinancialAccountId, upper: false))
            return false;

        var definition = Definitions[candidate];
        var symbolAccepted = definition.SymbolScope switch
        {
            SymbolScope.Required => account.Symbol is not null && account.SecurityId is null,
            SymbolScope.SecurityKey => account.Symbol is not null || account.SecurityId is not null,
            SymbolScope.None => account.Symbol is null && account.SecurityId is null,
            // Currency cash is matched above by its exact per-currency name; the template never posts.
            SymbolScope.Currency => false,
            _ => account.SecurityId is null
        };
        if (!symbolAccepted || (definition.RequiresFinancialAccount && account.FinancialAccountId is null))
            return false;

        role = candidate;
        return true;
    }

    // Resolve() trims scope values and upper-cases symbols, so only that canonical form is registered.
    private static bool IsCanonicalOptional(string? value, bool upper)
        => value is null ||
           (!string.IsNullOrWhiteSpace(value) && value == value.Trim() &&
            (!upper || value == value.ToUpperInvariant()));

    private static bool IsCurrencyCode(string? value)
        => value is { Length: 3 } && value.All(static c => c is >= 'A' and <= 'Z');

    // Belongs to a fund, investor, broker account or fixed asset, whose id is the account's financial-account scope.
    private static AccountDefinition Owned(string code, string parentPath, LedgerNormalBalance normalBalance, string name, LedgerAccountType type) =>
        new(code, parentPath, normalBalance, new LedgerAccount(name, type), RequiresFinancialAccount: true);

    private static AccountDefinition Loan(string code, string parentPath, LedgerNormalBalance normalBalance, string name, LedgerAccountType type) =>
        new(code, parentPath, normalBalance, new LedgerAccount(name, type), SymbolScope.Optional, RequiresFinancialAccount: true);

    private sealed record AccountDefinition(
        string Code,
        string ParentPath,
        LedgerNormalBalance NormalBalance,
        LedgerAccount Account,
        SymbolScope SymbolScope = SymbolScope.None,
        bool RequiresFinancialAccount = false)
    {
        public LedgerAccountChartReference Reference { get; } = new($"standard:{Code}", Revision, Code);
    }

    // SecurityKey: per-security roles keyed by LedgerSecurityKey (SecurityId, ticker for display).
    // Currency: the symbol is a currency code that also forms the account name.
    private enum SymbolScope { None, Optional, Required, SecurityKey, Currency }
}
