using FluentAssertions;
using Meridian.Contracts.Integrations;
using Meridian.DataIntegration.FinancialSync;
using static Meridian.Tests.Contracts.FinancialSyncFixtures;

namespace Meridian.Tests.DataIntegration.FinancialSync;

public sealed class FinancialImportControlServiceTests
{
    private readonly FinancialAccountBinding _account = new("bank", Guid.NewGuid(), Guid.NewGuid(), "USD");
    private FinancialSyncRequest Request => new(Scope, Guid.NewGuid(), "operator", "test", "v1", [_account]);

    private static FinancialSyncPage PageOf(params FinancialObservation[] rows) =>
        FinancialSyncPage.Create(1, 1, null, false, rows, "next");

    [Fact]
    public void Controls_TieOutPostedAmountsOnlyToComparableIndependentBalances()
    {
        var page = PageOf(new("bank", "t1", FinancialOperation.Added, Date, null, 27.10m, "USD", false),
            new("bank", "t2", FinancialOperation.Added, Date, null, -100m, "USD", false),
            new("bank", "t3", FinancialOperation.Added, Date, null, 10m, "USD", false),
            new("bank", "p", FinancialOperation.Added, Date, null, 45m, "USD", true));
        var window = new FinancialBalanceWindow(_account.AccountId, "USD", Date.AddDays(-1), 1000m, Date, 1062.90m);
        FinancialImportPlan Plan(params FinancialBalanceWindow[] windows) =>
            FinancialImportControlService.Validate(Request, 1, [page], [], windows);
        Plan().Verification.Should().Be(FinancialVerification.Unavailable);
        Plan(window with { Currency = "EUR" }).Verification.Should().Be(FinancialVerification.Unavailable);
        Plan(window).Verification.Should().Be(FinancialVerification.Verified);
        Plan(window).Controls.Single().Outflows.Should().Be(37.10m);
        var difference = Plan(window with { Closing = 1062.91m });
        difference.Verification.Should().Be(FinancialVerification.Variance);
        difference.Controls.Single().Variance.Should().Be(0.01m);
        difference.Issues.Single().Blocking.Should().BeFalse();
    }

    [Fact]
    public void AFlatBalanceWithOnlyPendingRowsDoesNotProveCoverage()
    {
        var pending = new FinancialObservation("bank", "p", FinancialOperation.Added, Date, null, 10m, "USD", true);
        var flat = new FinancialBalanceWindow(_account.AccountId, "USD", Date.AddDays(-1), 1000m, Date, 1000m);
        foreach (var page in new[] { PageOf(), PageOf(pending) })
        {
            var result = FinancialImportControlService.Validate(Request, 1, [page], [], [flat]);
            result.Verification.Should().Be(FinancialVerification.Unavailable);
            result.Controls.Single().Variance.Should().BeNull();
        }
    }

    [Fact]
    public void AnExcludedRemovalAffectsOnlyItsOwnAccount()
    {
        var other = new FinancialAccountBinding("other", Guid.NewGuid(), Guid.NewGuid(), "USD");
        var request = Request with { Accounts = [_account, other] };
        var page = PageOf(new("bank", "orphan", FinancialOperation.Removed),
            new("other", "wire", FinancialOperation.Added, Date, null, -25m, "USD", false));
        var window = new FinancialBalanceWindow(other.AccountId, "USD", Date.AddDays(-1), 1000m, Date, 1025m);
        var result = FinancialImportControlService.Validate(request, 1, [page], [], [window], new HashSet<int> { 1 });
        result.Controls.Single(c => c.AccountId == other.AccountId).Verification.Should().Be(FinancialVerification.Verified);
        result.Verification.Should().Be(FinancialVerification.Unavailable);
    }

    [Fact]
    public void Controls_CannotCombineAttemptsOrPublishPartialPages()
    {
        var page = PageOf();
        var partial = FinancialSyncPage.Create(1, 1, null, true, [], "next");
        foreach (var pages in new[] { new[] { partial }, new[] { page, page }, new[] { page with { NextCursor = "changed" } } })
            Assert.Throws<InvalidDataException>(() => FinancialImportControlService.Validate(Request, 1, pages, [], []));
        Assert.Throws<InvalidDataException>(() => FinancialImportControlService.Validate(Request, 2, [page], [], []));
    }

    [Fact]
    public void Revalidation_CountsExclusionsAndUnresolvedItemsOnlyOnce()
    {
        var posted = new FinancialObservation("bank", "t", FinancialOperation.Added, Date, null, 12, "USD", false);
        var page = PageOf(posted, posted, new("bank", "other", FinancialOperation.Removed),
            posted with { ExternalAccountId = "unmapped" });
        var plan = FinancialImportControlService.Validate(Request, 1, [page], [], [], new HashSet<int> { 3 });
        plan.Counts.Should().Be(new FinancialImportCounts(4, 1, 1, 1, 1, Posted: 1));
        plan.Issues.Single().Code.Should().Be("unmapped-account");
    }
}
