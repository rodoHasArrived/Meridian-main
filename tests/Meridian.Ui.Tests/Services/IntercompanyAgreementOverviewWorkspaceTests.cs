using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FundStructure;
using Meridian.Contracts.Ledger;
using Meridian.Ui.Services.Services.Accounting;
using NSubstitute;

namespace Meridian.Ui.Tests.Services;

public sealed class IntercompanyAgreementOverviewWorkspaceTests
{
    private static readonly DateOnly AsOf = new(2026, 11, 30);

    [Fact]
    public async Task Select_WhileCollapsed_DoesNotLoad_UntilExpanded()
    {
        var client = Client();
        var agreement = Guid.NewGuid();
        client.GetAgreementOverviewAsync(agreement, AsOf, null, Arg.Any<CancellationToken>()).Returns(Ok(Overview(agreement)));
        using var workspace = new IntercompanyAgreementOverviewWorkspace(client);

        workspace.Select(agreement, AsOf);
        await client.DidNotReceive().GetAgreementOverviewAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>());

        workspace.IsExpanded = true;
        await WaitUntilAsync(() => workspace.Overview is not null);

        workspace.Books.Should().ContainSingle();
        workspace.HeaderSummary.Should().Be("Active as of 2026-11-30 · ends in 12 days");
        workspace.StatusText.Should().Be("Overview loaded.");
    }

    [Fact]
    public async Task Load_KeepsOnlyTheLatestSelection_AndCancelsTheEarlierOne()
    {
        var client = Client();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var firstToken = CancellationToken.None;
        var pending = new TaskCompletionSource<ApiResponse<IntercompanyAgreementOverviewDto>>();
        client.GetAgreementOverviewAsync(first, AsOf, null, Arg.Any<CancellationToken>())
            .Returns(call => { firstToken = call.ArgAt<CancellationToken>(3); return pending.Task; });
        client.GetAgreementOverviewAsync(second, AsOf, null, Arg.Any<CancellationToken>()).Returns(Ok(Overview(second)));
        using var workspace = new IntercompanyAgreementOverviewWorkspace(client) { IsExpanded = true };

        workspace.Select(first, AsOf);
        workspace.Select(second, AsOf);
        await WaitUntilAsync(() => workspace.Overview is not null);
        pending.SetResult(await Ok(Overview(first)));
        await Task.Yield();

        firstToken.IsCancellationRequested.Should().BeTrue();
        workspace.Overview!.Header.AgreementId.Should().Be(second);
    }

    [Fact]
    public async Task Failure_IsShown_WithoutStaleRows()
    {
        var client = Client();
        var agreement = Guid.NewGuid();
        client.GetAgreementOverviewAsync(agreement, AsOf, null, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<IntercompanyAgreementOverviewDto>.Fail("Overview authority is offline.", 503));
        using var workspace = new IntercompanyAgreementOverviewWorkspace(client) { IsExpanded = true };

        workspace.Select(agreement, AsOf);
        await WaitUntilAsync(() => !workspace.IsLoading && workspace.StatusText == "Overview authority is offline.");

        workspace.Books.Should().BeEmpty();
        workspace.Overview.Should().BeNull();
    }

    [Fact]
    public void Row_ShowsCountsAndAccessStates_WithReasons()
    {
        var row = IntercompanyAgreementOverviewWorkspace.Row(Book());

        row.Profiles.Should().Be("No access");
        row.AccrualSchedules.Should().Be("Not applicable");
        row.Proposals.Should().Be("30+");
        row.Breaks.Should().Be("Unavailable");
        row.Confirmations.Should().Be("None");
        row.Cases.Should().Be("1");
        row.Reasons.Should().Contain("Profiles: You do not have access to this section for this book.");
    }

    [Fact]
    public async Task SelectedBookDetail_ListsTopRows_AndWhereTheFullListIs()
    {
        var client = Client();
        var agreement = Guid.NewGuid();
        client.GetAgreementOverviewAsync(agreement, AsOf, null, Arg.Any<CancellationToken>()).Returns(Ok(Overview(agreement)));
        using var workspace = new IntercompanyAgreementOverviewWorkspace(client) { IsExpanded = true };
        workspace.Select(agreement, AsOf);
        await WaitUntilAsync(() => workspace.Books.Count == 1);

        workspace.SelectedBook = workspace.Books.Single();

        workspace.SelectedBookDetail.Should().Contain("txn-1 · 2026-11-01 · Pending")
            .And.Contain("Showing the first 1 of 30. The full list is on the Fund Ledger Counterpart proposals tab.")
            .And.Contain("Expiring · Open · 3 days overdue")
            .And.Contain("Continue on the Fund Ledger Lifecycle queue tab.")
            .And.Contain("Continue on the Fund Ledger Balance confirmation tab.")
            .And.NotContain("/api/");
        // Refused, not-applicable and unavailable sections get no pointer: their source screen would answer the same way.
        workspace.SelectedBookDetail.Should().NotContain("Accounting profiles tab")
            .And.NotContain("Accrual schedules tab");
    }

    [Theory]
    [InlineData("Aged breaks", "the Fund Ledger Counterpart proposals tab")]
    [InlineData("Accrual schedules", "the Fund Ledger Accrual schedules tab")]
    [InlineData("Profiles", "the browser workstation's Accounting → Consolidation → Entity operations → Accounting profiles tab")]
    public void SourceDestination_NamesAnOpenableScreen(string section, string expected)
        => IntercompanyAgreementOverviewWorkspace.SourceDestination(section).Should().Be(expected);

    private static IWorkstationIntercompanyAgreementApiClient Client() => Substitute.For<IWorkstationIntercompanyAgreementApiClient>();

    private static Task<ApiResponse<IntercompanyAgreementOverviewDto>> Ok(IntercompanyAgreementOverviewDto overview)
        => Task.FromResult(ApiResponse<IntercompanyAgreementOverviewDto>.Ok(overview, 200));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
            await Task.Delay(10);
        condition().Should().BeTrue();
    }

    private static IntercompanyOverviewSectionStatusDto Status(IntercompanyOverviewSectionStateDto state, int count = 0, string? reason = null,
        bool truncated = false, string route = "/source") => new(state, count, truncated, reason, route);

    private static IntercompanyAgreementOverviewBookDto Book()
    {
        var proposal = new IntercompanyProposalDto(new IntercompanyProposalSourceDto(Guid.NewGuid(), "tenant-a", "company-a", Guid.NewGuid(),
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "txn-1", new DateOnly(2026, 11, 1), "USD", []),
            "digest", IntercompanyProposalStatusDto.Pending, 0, DateTimeOffset.UnixEpoch);
        var workItem = new IntercompanyAgreementWorkItemDto("case-1", Guid.NewGuid(), Guid.NewGuid(), 1, "Expiring", "Warning", "Ends soon", "Act",
            null, AsOf, true, true, IntercompanyAgreementWorkItemStateDto.Open, null, null, null, null, 3, "fingerprint", 1, null, []);
        return new(Guid.NewGuid(), "fund-a", Guid.NewGuid(), "Lender", "Lender book",
            new(Status(IntercompanyOverviewSectionStateDto.NotPermitted, reason: "You do not have access to this section for this book."), []),
            new(Status(IntercompanyOverviewSectionStateDto.NotApplicable, reason: "Requires access to this book's accounting profiles."), []),
            new(Status(IntercompanyOverviewSectionStateDto.Available, 30, truncated: true, route: "/api/ledger/intercompany/proposals"), [proposal]),
            new(Status(IntercompanyOverviewSectionStateDto.Unavailable, reason: "Durable intercompany proposal delivery is unavailable."), []),
            new(Status(IntercompanyOverviewSectionStateDto.Empty), [], []),
            new(Status(IntercompanyOverviewSectionStateDto.Available, 1), [workItem]),
            new(Status(IntercompanyOverviewSectionStateDto.Empty), 0, null));
    }

    private static IntercompanyAgreementOverviewDto Overview(Guid agreementId)
    {
        var header = new IntercompanyAgreementOverviewHeaderDto(agreementId, 1, "IC-1", "Loan", Guid.NewGuid(), "Lender", Guid.NewGuid(), "Borrower",
            IntercompanyAgreementTypeDto.Loan, "USD", AsOf, IntercompanyAgreementStatusDto.Active, 1, 1, null, null,
            AsOf.AddDays(12), null, 12, []);
        return new(header, [new(AsOf.AddDays(12), "Expiry", "Approved terms end (exclusive end date).")], [Book()], false, DateTimeOffset.UnixEpoch, []);
    }
}
