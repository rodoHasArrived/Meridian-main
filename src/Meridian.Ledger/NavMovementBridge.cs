using System.Text.Json.Serialization;

namespace Meridian.Ledger;

/// <summary>What moved net assets between two closes.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<NavMovementCategory>))]
public enum NavMovementCategory
{
    Subscriptions,
    Redemptions,
    Distributions,
    OtherCapital,
    RealizedGainLoss,
    UnrealizedGainLoss,
    FxGainLoss,
    Income,
    ManagementFees,
    PerformanceFees,
    Expenses
}

/// <summary>
/// One account's contribution to the movement, signed as its effect on net assets. Accounts for
/// different securities share a name, so <see cref="Symbol"/> and <see cref="SecurityId"/> complete the identity.
/// </summary>
public sealed record NavMovementAccountLine(NavMovementCategory Category, string AccountName, string AccountType, string? FinancialAccountId, decimal Amount,
    string? Symbol = null, Guid? SecurityId = null);

/// <summary>One category's total effect on net assets.</summary>
public sealed record NavMovementComponent(NavMovementCategory Category, decimal Amount);

/// <summary>
/// Opening and closing net assets with the movement between them, explained by category.
/// <see cref="Residual"/> is zero when every journal in the window balances; a non-zero residual
/// means the ledger holds an unbalanced or out-of-scope entry and the bridge cannot be relied on.
/// </summary>
public sealed record NavMovementBridgeResult(
    DateOnly From,
    DateOnly To,
    decimal OpeningNetAssets,
    decimal ClosingNetAssets,
    IReadOnlyList<NavMovementComponent> Components,
    IReadOnlyList<NavMovementAccountLine> Accounts,
    decimal CapitalMovement,
    decimal Performance,
    decimal Residual,
    int JournalCount);

/// <summary>
/// Explains the change in ledger net assets between the close of <c>from</c> and the close of
/// <c>to</c>. Each journal that touches an asset or a liability is split into its capital part
/// (the equity it moves, named by its fund event) and its income part (each revenue and expense
/// line, by account). A journal that moves no asset or liability, such as a closing transfer or a
/// reclassification between income accounts, leaves net assets unchanged and is not shown, so the
/// categories always sum to the change in net assets.
/// </summary>
public static class NavMovementBridge
{
    public static NavMovementBridgeResult Build(IReadOnlyLedger ledger, DateOnly from, DateOnly to)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        if (to < from)
            throw new ArgumentException("The bridge must end on or after its start.", nameof(to));
        var start = EndOfDay(from);
        var end = EndOfDay(to);

        var accounts = new Dictionary<(NavMovementCategory, LedgerAccount), decimal>();
        var journals = 0;
        foreach (var entry in ledger.Journal.Where(entry => entry.Timestamp > start && entry.Timestamp <= end))
        {
            if (!entry.Lines.Any(static line => line.Account.AccountType is LedgerAccountType.Asset or LedgerAccountType.Liability))
                continue;
            journals++;
            var capital = CapitalCategory(entry);
            foreach (var line in entry.Lines)
            {
                var (category, amount) = line.Account.AccountType switch
                {
                    LedgerAccountType.Equity => (capital, line.Credit - line.Debit),
                    LedgerAccountType.Revenue => (IncomeCategory(line.Account, revenue: true), line.Credit - line.Debit),
                    LedgerAccountType.Expense => (IncomeCategory(line.Account, revenue: false), line.Credit - line.Debit),
                    _ => ((NavMovementCategory?)null, 0m)
                };
                if (category is not { } known || amount == 0m)
                    continue;
                accounts[(known, line.Account)] = accounts.GetValueOrDefault((known, line.Account)) + amount;
            }
        }

        var opening = NetAssets(ledger, start);
        var closing = NetAssets(ledger, end);
        var lines = accounts.Where(static pair => pair.Value != 0m)
            .Select(static pair => new NavMovementAccountLine(pair.Key.Item1, pair.Key.Item2.Name, pair.Key.Item2.AccountType.ToString(),
                pair.Key.Item2.FinancialAccountId, pair.Value, pair.Key.Item2.Symbol, pair.Key.Item2.SecurityId))
            .OrderBy(static line => line.Category).ThenByDescending(static line => Math.Abs(line.Amount)).ThenBy(static line => line.AccountName, StringComparer.Ordinal)
            .ThenBy(static line => line.Symbol, StringComparer.Ordinal)
            .ToArray();
        var components = Enum.GetValues<NavMovementCategory>()
            .Select(category => new NavMovementComponent(category, lines.Where(line => line.Category == category).Sum(static line => line.Amount)))
            .ToArray();
        var capitalMovement = components.Where(static item => IsCapital(item.Category)).Sum(static item => item.Amount);
        var performance = components.Where(static item => !IsCapital(item.Category)).Sum(static item => item.Amount);
        return new(from, to, opening, closing, components, lines, capitalMovement, performance,
            closing - opening - capitalMovement - performance, journals);
    }

    public static bool IsCapital(NavMovementCategory category) =>
        category is NavMovementCategory.Subscriptions or NavMovementCategory.Redemptions or NavMovementCategory.Distributions or NavMovementCategory.OtherCapital;

    private static NavMovementCategory CapitalCategory(JournalEntry entry)
    {
        var type = entry.Metadata.FundEventType?.Trim();
        if (Same(type, "Subscription") || Same(type, "CapitalCall") || Same(type, "Contribution"))
            return NavMovementCategory.Subscriptions;
        if (Same(type, "Redemption"))
            return NavMovementCategory.Redemptions;
        if (Same(type, "Distribution") || entry.Lines.Any(static line => Same(line.Account.Name, "Fund Distribution Payable")))
            return NavMovementCategory.Distributions;
        if (entry.Lines.Any(static line => Same(line.Account.Name, "Redemption Payable")))
            return NavMovementCategory.Redemptions;
        return NavMovementCategory.OtherCapital;
    }

    private static NavMovementCategory IncomeCategory(LedgerAccount account, bool revenue)
    {
        var name = account.Name;
        if (Same(name, "Management Fee Expense"))
            return NavMovementCategory.ManagementFees;
        if (Same(name, "Performance Fee Expense"))
            return NavMovementCategory.PerformanceFees;
        if (name.Contains("FX", StringComparison.Ordinal) || name.Contains("Foreign Exchange", StringComparison.OrdinalIgnoreCase))
            return NavMovementCategory.FxGainLoss;
        if (name.Contains("Unrealized", StringComparison.OrdinalIgnoreCase))
            return NavMovementCategory.UnrealizedGainLoss;
        if (name.Contains("Realized", StringComparison.OrdinalIgnoreCase))
            return NavMovementCategory.RealizedGainLoss;
        return revenue ? NavMovementCategory.Income : NavMovementCategory.Expenses;
    }

    private static decimal NetAssets(IReadOnlyLedger ledger, DateTimeOffset asOf)
    {
        var statements = LedgerFinancialStatementBuilder.BuildAsOf(ledger, asOf);
        return statements.TotalAssets - statements.TotalLiabilities;
    }

    private static DateTimeOffset EndOfDay(DateOnly date) => new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);

    private static bool Same(string? value, string expected) => string.Equals(value?.Trim(), expected, StringComparison.OrdinalIgnoreCase);
}
