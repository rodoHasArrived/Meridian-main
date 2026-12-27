using FluentAssertions;
using Meridian.Ledger;
using Xunit;
using DomainLedger = Meridian.Ledger.Ledger;

namespace Meridian.Tests.Ledger;

/// <summary>
/// Synthetic fund over January 2026: opening 10,000,000; subscription 1,000,000; redemption
/// 400,000 (payable); realized gain 300,000; unrealized loss 50,000; FX gain 12,000; dividend
/// 8,000; management fee 16,986.30; audit fee 2,500; distribution 100,000. Closing 10,750,513.70.
/// </summary>
public sealed class NavMovementBridgeTests
{
    private const string Fund = "fund-bridge";
    private readonly DomainLedger _ledger = new();

    [Fact]
    public void Bridge_ExplainsEveryUnitOfTheMovement_ByCategory()
    {
        Post(new(2025, 12, 31), null, (LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m));
        Post(new(2026, 1, 5), "Subscription", (LedgerAccounts.Cash, 1_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-2"), 0m, 1_000_000m));
        Post(new(2026, 1, 9), "Redemption", (LedgerAccounts.InvestorCapitalFor("lp-1"), 400_000m, 0m), (LedgerAccounts.RedemptionPayableFor("lp-1"), 0m, 400_000m));
        Post(new(2026, 1, 12), null, (LedgerAccounts.Cash, 300_000m, 0m), (LedgerAccounts.RealizedGain, 0m, 300_000m));
        Post(new(2026, 1, 31), null, (LedgerAccounts.UnrealizedLoss, 50_000m, 0m), (LedgerAccounts.Cash, 0m, 50_000m));
        Post(new(2026, 1, 31), null, (LedgerAccounts.Cash, 12_000m, 0m), (LedgerAccounts.UnrealizedFxGainFor("EUR-OPERATING"), 0m, 12_000m));
        Post(new(2026, 1, 20), null, (LedgerAccounts.Cash, 8_000m, 0m), (LedgerAccounts.DividendIncome, 0m, 8_000m));
        Post(new(2026, 1, 31), null, (LedgerAccounts.ManagementFeeExpenseFor(Fund), 16_986.30m, 0m), (LedgerAccounts.ManagementFeePayableFor(Fund), 0m, 16_986.30m));
        Post(new(2026, 1, 31), null, (LedgerAccounts.FundOperatingExpenseFor(Fund), 2_500m, 0m), (LedgerAccounts.AccruedExpensesPayableFor(Fund), 0m, 2_500m));
        Post(new(2026, 1, 31), "Distribution", (LedgerAccounts.InvestorCapitalFor("lp-1"), 100_000m, 0m), (LedgerAccounts.FundDistributionPayableFor("lp-1"), 0m, 100_000m));
        // A closing transfer moves no net assets and is not shown.
        Post(new(2026, 1, 31), null, (LedgerAccounts.RealizedGain, 300_000m, 0m), (LedgerAccounts.RetainedEarnings, 0m, 300_000m));

        var bridge = NavMovementBridge.Build(_ledger, new(2025, 12, 31), new(2026, 1, 31));

        bridge.OpeningNetAssets.Should().Be(10_000_000m);
        bridge.ClosingNetAssets.Should().Be(10_750_513.70m);
        Amount(bridge, NavMovementCategory.Subscriptions).Should().Be(1_000_000m);
        Amount(bridge, NavMovementCategory.Redemptions).Should().Be(-400_000m);
        Amount(bridge, NavMovementCategory.Distributions).Should().Be(-100_000m);
        Amount(bridge, NavMovementCategory.RealizedGainLoss).Should().Be(300_000m);
        Amount(bridge, NavMovementCategory.UnrealizedGainLoss).Should().Be(-50_000m);
        Amount(bridge, NavMovementCategory.FxGainLoss).Should().Be(12_000m);
        Amount(bridge, NavMovementCategory.Income).Should().Be(8_000m);
        Amount(bridge, NavMovementCategory.ManagementFees).Should().Be(-16_986.30m);
        Amount(bridge, NavMovementCategory.Expenses).Should().Be(-2_500m);
        bridge.CapitalMovement.Should().Be(500_000m);
        bridge.Performance.Should().Be(250_513.70m);
        bridge.Residual.Should().Be(0m);
        bridge.JournalCount.Should().Be(9);
    }

    [Fact]
    public void Bridge_NamesTheSecurity_WhenTwoAccountsShareAName()
    {
        var security = Guid.Parse("57e691da-69dc-4b66-b61a-1b9dc03d84a4");
        var apple = new LedgerAccount("Unrealized Gain", LedgerAccountType.Revenue, "AAPL");
        var microsoft = new LedgerAccount("Unrealized Gain", LedgerAccountType.Revenue, "MSFT", SecurityId: security);
        Post(new(2026, 1, 31), null, (LedgerAccounts.Cash, 70_000m, 0m), (apple, 0m, 70_000m));
        Post(new(2026, 1, 31), null, (LedgerAccounts.Cash, 40_000m, 0m), (microsoft, 0m, 40_000m));

        var bridge = NavMovementBridge.Build(_ledger, new(2025, 12, 31), new(2026, 1, 31));

        bridge.Accounts.Select(static line => (line.AccountName, line.Symbol, line.SecurityId, line.Amount)).Should().Equal(
            ("Unrealized Gain", "AAPL", (Guid?)null, 70_000m), ("Unrealized Gain", "MSFT", security, 40_000m));
    }

    [Fact]
    public void Bridge_OverAnEmptyWindow_IsZero()
    {
        Post(new(2025, 12, 31), null, (LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m));

        var bridge = NavMovementBridge.Build(_ledger, new(2026, 1, 31), new(2026, 1, 31));

        bridge.OpeningNetAssets.Should().Be(10_000_000m);
        bridge.ClosingNetAssets.Should().Be(10_000_000m);
        bridge.Components.Should().OnlyContain(static item => item.Amount == 0m);
        bridge.Residual.Should().Be(0m);
    }

    [Fact]
    public void Bridge_EndingBeforeItStarts_IsRefused()
    {
        var act = () => NavMovementBridge.Build(_ledger, new(2026, 2, 1), new(2026, 1, 31));

        act.Should().Throw<ArgumentException>();
    }

    private static decimal Amount(NavMovementBridgeResult bridge, NavMovementCategory category)
        => bridge.Components.Single(item => item.Category == category).Amount;

    private void Post(DateOnly date, string? fundEventType, params (LedgerAccount account, decimal debit, decimal credit)[] lines)
        => _ledger.PostLines(new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero), $"Seeded {date:yyyy-MM-dd}", lines,
            fundEventType is null ? null : new JournalEntryMetadata(FundEventType: fundEventType));
}
