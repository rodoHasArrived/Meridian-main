using FluentAssertions;
using Meridian.Contracts.FundStructure;
using Meridian.PortfolioRecords.FundAccounts;
using Xunit;

namespace Meridian.Tests.PortfolioRecords.FundAccounts;

/// <summary>
/// The run summary's <c>BreakAmountTotal</c> is a monetary figure; it must not absorb the
/// position-count check, whose variance is a number of statement lines.
/// </summary>
public sealed class AccountReconciliationChecksTests
{
    private static AccountReconciliationResultDto Break(string category, decimal variance) => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        CheckLabel: category + "Check",
        IsMatch: false,
        Category: category,
        Status: "Break",
        ExpectedAmount: 0m,
        ActualAmount: variance,
        Variance: variance,
        Reason: "test break");

    [Fact]
    public void BuildAccountRun_MissingBankClose_PreservesUnverifiedCashAndOrderedChecks()
    {
        var date = new DateOnly(2026, 11, 6);
        var now = new DateTimeOffset(2026, 11, 7, 0, 0, 0, TimeSpan.Zero);
        var request = new ReconcileAccountRequest(Guid.NewGuid(), date, "ops");
        var manual = new AccountBalanceSnapshotDto(Guid.NewGuid(), request.AccountId, null, date,
            "USD", 100m, null, null, null, "manual", now, null);
        var sync = manual with { SnapshotId = Guid.NewGuid(), RecordedAt = now.AddMinutes(-1), Source = "brokerage-sync:test" };
        var flat = new CustodianStatementBatchDto(Guid.NewGuid(), request.AccountId, date, "Bank", "csv", 0, now, "ops");

        var (run, results) = AccountReconciliationChecks.BuildAccountRun(request, now, [sync, manual], [], [], [flat]);

        results.Select(r => r.Category).Should().Equal("Cash", "Continuity", "Positions");
        results.Select(r => r.Status).Should().Equal("Unverified", "Matched", "Matched");
        run.Status.Should().Be("Unverified");
        run.TotalMatched.Should().Be(2);
        run.TotalBreaks.Should().Be(0);
        run.BreakAmountTotal.Should().Be(0m);

        var (empty, omitted) = AccountReconciliationChecks.BuildAccountRun(request, now, [], [], [], []);
        omitted.Should().BeEmpty();
        empty.Status.Should().Be("Unverified");
        empty.TotalChecks.Should().Be(0);
    }

    [Fact]
    public void BuildRunSummary_PositionCountBreak_IsExcludedFromMonetaryBreakTotal()
    {
        var results = new[]
        {
            Break("Cash", -250m),
            Break("Continuity", 40m),
            Break("Positions", 3m), // three missing statement lines, not three dollars
        };

        var run = AccountReconciliationChecks.BuildRunSummary(
            Guid.NewGuid(),
            Guid.NewGuid(),
            new DateOnly(2026, 11, 6),
            "tester",
            new DateTimeOffset(2026, 11, 7, 0, 0, 0, TimeSpan.Zero),
            results);

        run.TotalBreaks.Should().Be(3, "the position-count break still counts as a break");
        run.BreakAmountTotal.Should().Be(290m, "only cash-denominated variances sum into the money total");
    }
}
