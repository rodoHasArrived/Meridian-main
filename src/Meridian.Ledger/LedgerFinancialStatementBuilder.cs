using Meridian.Contracts.Ledger;

namespace Meridian.Ledger;

/// <summary>
/// Builds financial-statement read models from a ledger trial balance and optional chart hierarchy.
/// </summary>
public static partial class LedgerFinancialStatementBuilder
{
    /// <summary>
    /// Builds trial-balance, income-statement, and balance-sheet rows from the current ledger state.
    /// </summary>
    public static LedgerFinancialStatements Build(
        IReadOnlyLedger ledger,
        ChartOfAccounts? chart = null,
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);

        return Build(
            ledger.TrialBalance(financialAccountId, lineDimensions),
            asOf: null,
            chart,
            financialAccountId);
    }

    /// <summary>
    /// Builds trial-balance, income-statement, and balance-sheet rows as of a point in time.
    /// </summary>
    public static LedgerFinancialStatements BuildAsOf(
        IReadOnlyLedger ledger,
        DateTimeOffset asOf,
        ChartOfAccounts? chart = null,
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);

        return Build(
            ledger.TrialBalanceAsOf(asOf, financialAccountId, lineDimensions),
            asOf,
            chart,
            financialAccountId);
    }

    /// <summary>
    /// Book net assets of a ledger, or of one dimension scope of it, as of a point in time. Fee bases,
    /// NAV movements and capital-account reconciliation read NAV here.
    /// </summary>
    public static decimal NetAssetsAsOf(
        IReadOnlyLedger ledger, DateTimeOffset asOf, LedgerLineDimensionSet? lineDimensions = null)
        => BuildAsOf(ledger, asOf, lineDimensions: lineDimensions).NetAssets;

    /// <summary>
    /// Builds the point-in-time statements as of <paramref name="asOf"/> and augments them with a
    /// statement of cash flows and a statement of changes in partners' capital derived from the
    /// journal activity over (<paramref name="periodStart"/>, <paramref name="asOf"/>].
    /// </summary>
    public static LedgerFinancialStatements BuildForPeriod(
        IReadOnlyLedger ledger,
        DateTimeOffset periodStart,
        DateTimeOffset asOf,
        ChartOfAccounts? chart = null,
        string? financialAccountId = null,
        LedgerLineDimensionSet? lineDimensions = null)
        => BuildPeriodStatements(ledger, periodStart, asOf, chart, financialAccountId, lineDimensions, control: null).Statements;

    private sealed record PeriodInputs(
        DateTimeOffset Start,
        DateTimeOffset AsOf,
        IReadOnlyDictionary<LedgerAccount, decimal> BeginningBalances,
        IReadOnlyDictionary<LedgerAccount, decimal> EndingBalances,
        JournalEntry[] Entries);

    internal static (LedgerFinancialStatements Statements, JournalEntry[] Entries) BuildPeriodStatements(
        IReadOnlyLedger ledger,
        DateTimeOffset periodStart,
        DateTimeOffset asOf,
        ChartOfAccounts? chart,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions,
        LedgerStatementControlDefinition? control)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        if (asOf < periodStart)
            throw new ArgumentException("As-of timestamp cannot precede the period start.", nameof(asOf));

        var opening = OpeningCutoff(periodStart, control);
        var endingBalances = ledger.TrialBalanceAsOf(asOf, financialAccountId, lineDimensions);
        var statements = Build(endingBalances, asOf, chart, financialAccountId);
        var period = new PeriodInputs(periodStart, asOf,
            opening == asOf ? endingBalances : ledger.TrialBalanceAsOf(opening, financialAccountId, lineDimensions),
            endingBalances, PeriodEntries(ledger.Journal, opening, asOf));

        return (statements with
        {
            CashFlow = BuildCashFlowStatement(period, financialAccountId, lineDimensions, control),
            PartnersCapital = BuildPartnersCapitalStatement(period, financialAccountId, lineDimensions, statements.NetIncome),
            PeriodIncome = control is null ? null : BuildPeriodIncome(
                period.Entries, periodStart, asOf, chart, financialAccountId, lineDimensions)
        }, period.Entries);
    }

    internal static DateTimeOffset OpeningCutoff(DateTimeOffset periodStart, LedgerStatementControlDefinition? control) =>
        control is null || periodStart == DateTimeOffset.MinValue ? periodStart : periodStart.AddTicks(-1);

    private static LedgerCashFlowStatement BuildCashFlowStatement(
        PeriodInputs period,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions,
        LedgerStatementControlDefinition? control)
    {
        var beginningCash = SumCashBalances(period.BeginningBalances);
        var endingCash = SumCashBalances(period.EndingBalances);

        var operating = 0m;
        var investing = 0m;
        var financing = 0m;
        var exchangeRateEffects = 0m;
        var fxJournals = control?.CashFxRevaluationJournalIds.ToHashSet();
        var lineTotals = new Dictionary<(LedgerCashFlowCategory Category, string Description, LedgerAccountType CounterpartyType), decimal>();

        foreach (var entry in period.Entries)
        {
            if (fxJournals?.Contains(entry.JournalEntryId) == true)
            {
                var scopedLines = entry.Lines.Where(line => MatchesScope(line, financialAccountId, lineDimensions)).ToArray();
                if (scopedLines.Any(line => LedgerCashAccounts.IsCash(line.Account)))
                {
                    if (scopedLines.Sum(static line => line.Debit - line.Credit) != 0m
                        || scopedLines.Any(line => LedgerCashAccounts.IsCash(line.Account)
                            && line.Currency is { IsFunctionalCurrency: false }))
                        throw new LedgerValidationException($"FX revaluation '{entry.JournalEntryId:D}' requires complete scope and no foreign cash movement.");

                    exchangeRateEffects += scopedLines.Where(line => LedgerCashAccounts.IsCash(line.Account))
                        .Sum(static line => line.Debit - line.Credit);
                    continue;
                }
            }
            var counterpartLines = LedgerCashFlowAttribution.CashCounterparts(entry,
                    line => MatchesScope(line, financialAccountId, lineDimensions))
                .Where(static line => line.Amount != 0m);

            // Counterpart credits supply cash; counterpart debits consume it. Preserve each booked
            // amount instead of allocating net cash by unsigned weights, which turns expenses into
            // inflows when a contribution and its payment share a journal. Balanced scoped legs
            // already reconcile exactly, without another currency-rounding allocation. An explicit
            // producer-retained activity category instead classifies that group's actual net cash;
            // realized gain/loss and carrying-basis relief are not additional cash movements.
            foreach (var contribution in counterpartLines)
            {
                var amount = contribution.Amount;
                var category = contribution.Category ?? CategorizeCashFlow(contribution.CounterpartyType);
                switch (category)
                {
                    case LedgerCashFlowCategory.Operating:
                        operating += amount;
                        break;
                    case LedgerCashFlowCategory.Investing:
                        investing += amount;
                        break;
                    default:
                        financing += amount;
                        break;
                }

                var key = (category, contribution.Description, contribution.CounterpartyType);
                lineTotals[key] = lineTotals.TryGetValue(key, out var existing) ? existing + amount : amount;
            }
        }

        var lines = lineTotals
            .Where(static pair => pair.Value != 0m)
            .OrderBy(static pair => pair.Key.Category)
            .ThenBy(static pair => pair.Key.Description, StringComparer.Ordinal)
            .Select(static pair => new LedgerCashFlowLine(pair.Key.Category, pair.Key.Description, pair.Key.CounterpartyType, pair.Value))
            .ToArray();

        return new LedgerCashFlowStatement(
            period.Start,
            period.AsOf,
            beginningCash,
            endingCash,
            operating,
            investing,
            financing,
            lines)
        { ExchangeRateEffects = exchangeRateEffects };
    }

    private static LedgerPartnersCapitalStatement BuildPartnersCapitalStatement(
        PeriodInputs period,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions,
        decimal netIncome)
    {
        // Opening and closing capital come from dimension-scoped trial balances so a scoped report
        // never discloses or reconciles against balances outside its scope.
        var beginningBalances = period.BeginningBalances;
        var endingBalances = period.EndingBalances;
        var equityAccounts = beginningBalances.Keys
            .Concat(endingBalances.Keys)
            .Where(static account => account.AccountType == LedgerAccountType.Equity)
            .Distinct()
            .ToArray();

        var movements = equityAccounts.ToDictionary(
            static account => account,
            static _ => (Contributions: 0m, Distributions: 0m, Allocated: 0m, Income: 0m, Expense: 0m, Fee: 0m, Other: 0m));

        foreach (var entry in period.Entries)
        {
            var equityLines = entry.Lines
                .Where(line => line.Account.AccountType == LedgerAccountType.Equity
                    && MatchesScope(line, financialAccountId, lineDimensions)
                    && movements.ContainsKey(line.Account))
                .ToArray();
            if (equityLines.Length == 0)
                continue;

            // Only counterpart legs within the report scope may classify the movement, so a batched
            // journal that also touches other funds/dimensions cannot misclassify this scope's
            // contribution as an allocation (or vice versa).
            var hasIncomeCounterpart = entry.Lines.Any(line =>
                MatchesScope(line, financialAccountId, lineDimensions)
                && (line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense
                    || (line.Account.AccountType == LedgerAccountType.Equity
                        && line.Account.Name.Equals("Retained Earnings", StringComparison.Ordinal))));
            // Contributions and distributions settle through cash, receivables, or payables
            // (subscription-receivable and distribution-payable clearing), so treat asset and
            // liability counterparts alike as capital movement rather than "other".
            var hasSettlementCounterpart = entry.Lines.Any(line =>
                MatchesScope(line, financialAccountId, lineDimensions)
                && line.Account.AccountType is LedgerAccountType.Asset or LedgerAccountType.Liability);

            // When an entry closes P&L directly into named capital accounts, split the allocated
            // movement into the fee and (non-fee) expense amounts moved out of P&L — measured with
            // the closing sign, where a credited expense leg reduces capital — so the income/gain
            // component falls out as the balancing figure. This keeps each line's decomposition tied
            // to its allocated result exactly (income − expense − fee == allocated) while attributing
            // the fee and expense drivers a fund accountant reports separately.
            var allocatedLines = equityLines
                .Where(line => hasIncomeCounterpart
                    && !line.Account.Name.Equals("Retained Earnings", StringComparison.Ordinal))
                .ToArray();
            var (closedExpense, closedFee) = ClassifyClosedExpenseAndFee(entry, financialAccountId, lineDimensions);
            var allocatedTotal = allocatedLines.Sum(static line => line.Credit - line.Debit);
            var attributedExpense = 0m;
            var attributedFee = 0m;

            for (var index = 0; index < allocatedLines.Length; index++)
            {
                var line = allocatedLines[index];
                var signed = line.Credit - line.Debit;
                decimal expense;
                decimal fee;
                if (index == allocatedLines.Length - 1)
                {
                    expense = closedExpense - attributedExpense;
                    fee = closedFee - attributedFee;
                }
                else if (allocatedTotal != 0m)
                {
                    expense = LedgerCurrencyRounding.RoundCurrency(closedExpense * signed / allocatedTotal);
                    fee = LedgerCurrencyRounding.RoundCurrency(closedFee * signed / allocatedTotal);
                    attributedExpense += expense;
                    attributedFee += fee;
                }
                else
                {
                    expense = 0m;
                    fee = 0m;
                }

                var current = movements[line.Account];
                current.Allocated += signed;
                current.Expense += expense;
                current.Fee += fee;
                // Income/gain is the residual so income − expense − fee == the allocated movement exactly.
                current.Income += signed + expense + fee;
                movements[line.Account] = current;
            }

            foreach (var line in equityLines)
            {
                var isRetainedEarnings = line.Account.Name.Equals("Retained Earnings", StringComparison.Ordinal);
                if (hasIncomeCounterpart && !isRetainedEarnings)
                    continue; // already handled as an allocation above.

                var signed = line.Credit - line.Debit;
                var current = movements[line.Account];
                if (hasSettlementCounterpart)
                {
                    if (signed >= 0m)
                        current.Contributions += signed;
                    else
                        current.Distributions += -signed;
                }
                else
                {
                    current.Other += signed;
                }

                movements[line.Account] = current;
            }
        }

        var rollForwards = equityAccounts
            .Select(account =>
            {
                var beginning = beginningBalances.TryGetValue(account, out var openingBalance) ? openingBalance : 0m;
                var ending = endingBalances.TryGetValue(account, out var closingBalance) ? closingBalance : 0m;
                var movement = movements[account];
                return new LedgerPartnersCapitalRollForward(
                    account,
                    account.Name,
                    account.FinancialAccountId,
                    beginning,
                    movement.Contributions,
                    movement.Distributions,
                    movement.Allocated,
                    movement.Income,
                    movement.Expense,
                    movement.Fee,
                    movement.Other,
                    ending);
            })
            .Where(static rollForward =>
                rollForward.BeginningCapital != 0m
                || rollForward.EndingCapital != 0m
                || rollForward.Contributions != 0m
                || rollForward.Distributions != 0m
                || rollForward.AllocatedResult != 0m
                || rollForward.OtherMovements != 0m)
            .ToList();

        // Net income not yet closed to equity still belongs to the partners; carry it as an
        // undistributed line so ending capital ties to balance-sheet ending equity
        // (TotalEquity + NetIncome). The passed net income is cumulative as of the report date, so the
        // opening balance holds prior-period undistributed P&L and only the current period's activity
        // is the allocated movement — otherwise an interim period that opens with unclosed prior P&L
        // would double-count it and fail to reconcile.
        //
        // Derive the allocated result from period revenue/expense ACTIVITY rather than the net-income
        // balance delta. When the period contains a normal closing entry that moves prior P&L into
        // Retained Earnings, the revenue/expense balances fall without any current-period loss; using
        // the delta would report that reclassification as a spurious period loss with an offsetting
        // "other" movement. The amount closed to equity during the period is routed to other movements
        // instead, so the roll-forward still ties to ending undistributed income.
        var netIncomeAtStart = NetIncomeOf(beginningBalances);
        var (periodNetIncome, undistributedIncome, undistributedExpense, undistributedFee) =
            PeriodPnlComponentsFromActivity(period.Entries, financialAccountId, lineDimensions);
        var closedToEquity = (netIncome - netIncomeAtStart) - periodNetIncome;
        if (netIncome != 0m || netIncomeAtStart != 0m || periodNetIncome != 0m || closedToEquity != 0m)
        {
            rollForwards.Add(new LedgerPartnersCapitalRollForward(
                new LedgerAccount("Undistributed Net Income", LedgerAccountType.Equity),
                "Undistributed Net Income",
                InvestorId: null,
                BeginningCapital: netIncomeAtStart,
                Contributions: 0m,
                Distributions: 0m,
                AllocatedResult: periodNetIncome,
                IncomeGainAllocations: undistributedIncome,
                ExpenseAllocations: undistributedExpense,
                FeeAllocations: undistributedFee,
                OtherMovements: closedToEquity,
                EndingCapital: netIncome));
        }

        var orderedRollForwards = rollForwards
            .OrderBy(static rollForward => rollForward.AccountName, StringComparer.Ordinal)
            .ThenBy(static rollForward => rollForward.InvestorId ?? string.Empty, StringComparer.Ordinal)
            .ToArray();

        return new LedgerPartnersCapitalStatement(
            period.Start,
            period.AsOf,
            orderedRollForwards.Sum(static rollForward => rollForward.BeginningCapital),
            orderedRollForwards.Sum(static rollForward => rollForward.Contributions),
            orderedRollForwards.Sum(static rollForward => rollForward.Distributions),
            orderedRollForwards.Sum(static rollForward => rollForward.AllocatedResult),
            orderedRollForwards.Sum(static rollForward => rollForward.IncomeGainAllocations),
            orderedRollForwards.Sum(static rollForward => rollForward.ExpenseAllocations),
            orderedRollForwards.Sum(static rollForward => rollForward.FeeAllocations),
            orderedRollForwards.Sum(static rollForward => rollForward.OtherMovements),
            orderedRollForwards.Sum(static rollForward => rollForward.EndingCapital),
            orderedRollForwards);
    }

    // IReadOnlyLedger.Journal is chronological. Both bounds use the first strictly later
    // posting so equal timestamps stay together, in their original posting order.
    private static JournalEntry[] PeriodEntries(
        IReadOnlyList<JournalEntry> journal, DateTimeOffset opening, DateTimeOffset asOf)
    {
        var first = FirstAfter(opening);
        var end = FirstAfter(asOf);
        var entries = new JournalEntry[end - first];
        for (var index = first; index < end; index++)
            entries[index - first] = journal[index];
        return entries;

        int FirstAfter(DateTimeOffset cutoff)
        {
            var low = 0;
            var high = journal.Count;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (journal[mid].Timestamp <= cutoff)
                    low = mid + 1;
                else
                    high = mid;
            }
            return low;
        }
    }

    private static decimal SumCashBalances(IReadOnlyDictionary<LedgerAccount, decimal> scopedTrialBalance)
        => scopedTrialBalance
            .Where(pair => LedgerCashAccounts.IsCash(pair.Key))
            .Sum(static pair => pair.Value);

    private static decimal NetIncomeOf(IReadOnlyDictionary<LedgerAccount, decimal> trialBalance)
        => SumTrialBalance(trialBalance, LedgerAccountType.Revenue)
           - SumTrialBalance(trialBalance, LedgerAccountType.Expense);

    // Accumulate the signed net in posting order alongside the components. Reconstructing
    // it from the three final totals would change the order of decimal arithmetic.
    private static (decimal Net, decimal Income, decimal Expense, decimal Fee) PeriodPnlComponentsFromActivity(
        JournalEntry[] entries,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions)
    {
        var net = 0m;
        var income = 0m;
        var expense = 0m;
        var fee = 0m;
        foreach (var entry in entries)
        {
            if (IsClosingTransfer(entry, financialAccountId, lineDimensions))
                continue;

            foreach (var line in entry.Lines)
            {
                if (!MatchesScope(line, financialAccountId, lineDimensions))
                    continue;

                if (line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense)
                    net += line.Credit - line.Debit;

                switch (line.Account.AccountType)
                {
                    case LedgerAccountType.Revenue:
                        income += line.Credit - line.Debit;
                        break;
                    case LedgerAccountType.Expense when LedgerAccounts.IsFundFeeExpenseAccount(line.Account):
                        fee += line.Debit - line.Credit;
                        break;
                    case LedgerAccountType.Expense:
                        expense += line.Debit - line.Credit;
                        break;
                }
            }
        }

        return (net, income, expense, fee);
    }

    internal static bool IsClosingTransfer(
        JournalEntry entry,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions)
    {
        var hasRetainedEarnings = false;
        var hasTemporaryAccount = false;
        var scopedDebits = 0m;
        var scopedCredits = 0m;
        foreach (var line in entry.Lines)
        {
            if (!MatchesScope(line, financialAccountId, lineDimensions))
                continue;

            scopedDebits += line.Debit;
            scopedCredits += line.Credit;
            if (line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense)
            {
                hasTemporaryAccount = true;
                continue;
            }

            if (line.Account.AccountType == LedgerAccountType.Equity
                && line.Account.Name.Equals("Retained Earnings", StringComparison.Ordinal))
            {
                hasRetainedEarnings = true;
                continue;
            }

            return false;
        }

        if (hasRetainedEarnings)
            return true;

        // A zero-result close has no retained-earnings leg. Recognize the producer's retained
        // close provenance rather than treating every balanced P&L reclassification as a close.
        // A reversal retains that provenance, so reopening does not manufacture period activity.
        return hasTemporaryAccount
               && scopedDebits == scopedCredits
               && string.Equals(entry.Metadata.ActivityType, "period-close", StringComparison.OrdinalIgnoreCase)
               && entry.Metadata.Tags is { } tags
               && tags.TryGetValue("close.periodId", out var periodId) && !string.IsNullOrWhiteSpace(periodId)
               && tags.TryGetValue("close.projectionFingerprint", out var fingerprint) && !string.IsNullOrWhiteSpace(fingerprint)
               && entry.Lines.All(static line => line.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense
                   || line.Account.AccountType == LedgerAccountType.Equity
                   && line.Account.Name.Equals("Retained Earnings", StringComparison.Ordinal));
    }

    /// <summary>
    /// Sums the fund-fee and (non-fee) operating-expense amounts closed OUT of P&amp;L into named
    /// capital accounts within one journal entry, measured with the closing sign where a credited
    /// expense leg reduces capital. Used to attribute the fee and expense drivers of a direct
    /// per-partner allocation; the income/gain component is then the balancing figure so a line's
    /// decomposition ties exactly to its allocated movement.
    /// </summary>
    private static (decimal Expense, decimal Fee) ClassifyClosedExpenseAndFee(
        JournalEntry entry,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions)
    {
        var expense = 0m;
        var fee = 0m;
        foreach (var line in entry.Lines)
        {
            if (!MatchesScope(line, financialAccountId, lineDimensions)
                || line.Account.AccountType != LedgerAccountType.Expense)
            {
                continue;
            }

            if (LedgerAccounts.IsFundFeeExpenseAccount(line.Account))
                fee += line.Credit - line.Debit;
            else
                expense += line.Credit - line.Debit;
        }

        return (expense, fee);
    }

    private static LedgerCashFlowCategory CategorizeCashFlow(LedgerAccountType counterpartyType)
        => counterpartyType switch
        {
            LedgerAccountType.Revenue or LedgerAccountType.Expense => LedgerCashFlowCategory.Operating,
            LedgerAccountType.Asset => LedgerCashFlowCategory.Investing,
            _ => LedgerCashFlowCategory.Financing,
        };

    private static bool MatchesScope(
        LedgerEntry line,
        string? financialAccountId,
        LedgerLineDimensionSet? lineDimensions)
        => LedgerDimensionScope.MatchesLine(line, financialAccountId, lineDimensions);

    private static LedgerFinancialStatements Build(
        IReadOnlyDictionary<LedgerAccount, decimal> trialBalance,
        DateTimeOffset? asOf,
        ChartOfAccounts? chart,
        string? financialAccountId)
    {
        var statementChart = BuildStatementChart(trialBalance, chart, financialAccountId);
        var rows = statementChart.AggregateBalances(trialBalance);

        var incomeRows = rows
            .Where(row => row.Account.AccountType is LedgerAccountType.Revenue or LedgerAccountType.Expense)
            .ToList();
        var balanceSheetRows = rows
            .Where(row => row.Account.AccountType is LedgerAccountType.Asset or LedgerAccountType.Liability or LedgerAccountType.Equity)
            .ToList();

        var totalAssets = SumTrialBalance(trialBalance, LedgerAccountType.Asset);
        var totalLiabilities = SumTrialBalance(trialBalance, LedgerAccountType.Liability);
        var totalEquity = SumTrialBalance(trialBalance, LedgerAccountType.Equity);
        var totalRevenue = SumTrialBalance(trialBalance, LedgerAccountType.Revenue);
        var totalExpenses = SumTrialBalance(trialBalance, LedgerAccountType.Expense);
        var netIncome = totalRevenue - totalExpenses;

        return new LedgerFinancialStatements(
            asOf,
            rows,
            incomeRows,
            balanceSheetRows,
            totalAssets,
            totalLiabilities,
            totalEquity,
            totalRevenue,
            totalExpenses,
            netIncome);
    }

    private static ChartOfAccounts BuildStatementChart(
        IReadOnlyDictionary<LedgerAccount, decimal> trialBalance,
        ChartOfAccounts? chart,
        string? financialAccountId)
    {
        var result = new ChartOfAccounts();

        if (chart is not null)
        {
            foreach (var node in chart.Accounts)
            {
                result.Register(
                    node.Path,
                    node.Account.AccountType,
                    node.Account.Symbol,
                    node.Account.FinancialAccountId);
            }
        }

        var accountsByPath = trialBalance.Keys
            .Where(account => LedgerDimensionScope.MatchesFinancialAccount(account, financialAccountId))
            .GroupBy(account => account.Name, StringComparer.OrdinalIgnoreCase);

        foreach (var accountGroup in accountsByPath)
        {
            var accounts = accountGroup.ToList();
            var account = accounts[0];
            if (accounts.Any(candidate => candidate.AccountType != account.AccountType))
            {
                throw new ArgumentException(
                    $"Chart account '{account.Name}' has conflicting account types.",
                    nameof(trialBalance));
            }

            var existing = result.Find(account.Name);
            if (existing is not null)
            {
                if (accounts.Any(candidate => candidate.AccountType != existing.Account.AccountType))
                {
                    throw new ArgumentException(
                        $"Chart account '{account.Name}' is registered with a different account type.",
                        nameof(chart));
                }

                continue;
            }

            var symbols = accounts
                .Select(candidate => candidate.Symbol)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var financialAccountIds = accounts
                .Select(candidate => candidate.FinancialAccountId)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            result.Register(
                account.Name,
                account.AccountType,
                symbols.Count == 1 ? symbols[0] : null,
                financialAccountIds.Count == 1 ? financialAccountIds[0] : null);
        }

        return result;
    }

    private static decimal SumTrialBalance(
        IReadOnlyDictionary<LedgerAccount, decimal> trialBalance,
        LedgerAccountType accountType)
    {
        var total = 0m;
        foreach (var (account, balance) in trialBalance)
        {
            if (account.AccountType == accountType)
                total += balance;
        }

        return total;
    }

}
