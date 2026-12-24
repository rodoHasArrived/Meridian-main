using FluentAssertions;
using Meridian.Ledger;
using Xunit;
using DomainLedger = Meridian.Ledger.Ledger;

namespace Meridian.Tests.Ledger;

public sealed class FundClassNavAllocatorTests
{
    [Fact]
    public void Movement_IsSharedByPriorNetAssets_AndSumsExactly()
    {
        // Class A 6,000,000 and class B 4,000,000 share a 100,000 gain: 60,000 and 40,000.
        var allocation = FundClassNavAllocator.Allocate([new("class-a", 6_000_000m), new("class-b", 4_000_000m)], 100_000m, "USD");

        allocation.Should().BeEquivalentTo(new[]
        {
            new FundClassNavAllocation("class-a", 6_000_000m, 0.6m, 60_000m, 6_060_000m),
            new FundClassNavAllocation("class-b", 4_000_000m, 0.4m, 40_000m, 4_040_000m)
        });
    }

    [Fact]
    public void Distribution_LowersOnlyItsOwnClass()
    {
        // A distributed 50,000 of its 600,000; the 100,000 gain is still shared 60:40.
        var allocation = FundClassNavAllocator.Allocate([new("class-a", 600_000m, 50_000m), new("class-b", 400_000m)], 100_000m, "USD");

        allocation.Select(static item => (item.AllocatedMovement, item.NetAssets)).Should().Equal((60_000m, 610_000m), (40_000m, 440_000m));
    }

    [Fact]
    public void Rounding_GoesToTheLargestRemainder_SoTheClassesTieToTheBook()
    {
        // 100.00 over three equal classes: 33.34, 33.33, 33.33 (the tie goes to the first identifier).
        var allocation = FundClassNavAllocator.Allocate([new("c", 1m), new("a", 1m), new("b", 1m)], 100m, "USD");

        allocation.Sum(static item => item.AllocatedMovement).Should().Be(100m);
        allocation.Single(static item => item.ShareClassId == "a").AllocatedMovement.Should().Be(33.34m);
        allocation.Where(static item => item.ShareClassId != "a").Should().OnlyContain(static item => item.AllocatedMovement == 33.33m);
    }

    [Fact]
    public void Loss_InAZeroDecimalCurrency_IsAllocatedInWholeUnits()
    {
        var allocation = FundClassNavAllocator.Allocate([new("a", 2m), new("b", 1m)], -10m, "JPY");

        allocation.Select(static item => item.AllocatedMovement).Should().Equal(-7m, -3m);
    }

    [Fact]
    public void Classes_WithNoNetAssets_CannotBeAllocatedTo()
    {
        var act = () => FundClassNavAllocator.Allocate([new("a", 0m)], 10m, "USD");

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ShadowBook_ComparedByLedgers_ReportsTheVarianceAndTheAccount()
    {
        var actual = new DomainLedger();
        var shadow = new DomainLedger();
        var at = new DateTimeOffset(2026, 1, 31, 12, 0, 0, TimeSpan.Zero);
        actual.PostLines(at, "Capital", [(LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m)]);
        shadow.PostLines(at, "Capital", [(LedgerAccounts.Cash, 10_000_000m, 0m), (LedgerAccounts.InvestorCapitalFor("lp-1"), 0m, 10_000_000m)]);
        // The administrator also accrued an audit fee the fund's book has not.
        shadow.PostLines(at, "Audit fee", [(LedgerAccounts.FundOperatingExpenseFor("fund"), 2_500m, 0m), (LedgerAccounts.AccruedExpensesPayableFor("fund"), 0m, 2_500m)]);

        var report = ShadowNavValidator.Validate(actual, shadow, new("fund", "actual"), new("fund", "shadow", LedgerViewKind.Other),
            at.AddHours(1), new ShadowNavValidationPolicy(1m, 1m));

        report.ActualNav.Should().Be(10_000_000m);
        report.ShadowNav.Should().Be(9_997_500m);
        report.NavVariance.Should().Be(2_500m);
        report.Findings.Where(static finding => finding.RequiresOverride).Select(static finding => finding.Account.Name)
            .Should().Contain("Accrued Expenses Payable");
    }
}
