#if WINDOWS
using FluentAssertions;
using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Wpf.Services;
using Meridian.Wpf.Tests.Support;
using Meridian.Wpf.ViewModels.SecurityMaster;
using Meridian.Wpf.Views;

namespace Meridian.Wpf.Tests.ViewModels;

/// <summary>The desktop posts the browser's request and shows only what the server answered.</summary>
public sealed class BondOpportunityViewModelTests
{
    private static readonly Guid Bond = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid StudyId = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
    private static readonly DateTimeOffset Now = new(2026, 1, 10, 12, 0, 0, TimeSpan.Zero);
    private readonly IWorkstationBondOpportunityApiClient _client = Substitute.For<IWorkstationBondOpportunityApiClient>();

    private BondOpportunityViewModel Create() => new(_client, new FixedClock());

    [Fact]
    public void Request_SendsPercentagesAsExactFractions_AndLeavesBlankCriteriaOut()
    {
        var view = Create();
        Criterion(view, BondOpportunityMetric.YieldToWorst).Minimum = "5.1";
        Criterion(view, BondOpportunityMetric.Duration).Maximum = "3";
        view.FundingRate = "4.05";
        view.FundingCurrency = "usd";
        view.ExcludedIssuers = "Acme, Inc.\r\n\r\nOther plc";
        view.AcceptTrades = true;

        view.TryBuildRequest(out var request, out var problems).Should().BeTrue(string.Join(" ", problems));

        request.Criteria.Should().Equal(new BondOpportunityCriterion(BondOpportunityMetric.YieldToWorst, 0.051m), new BondOpportunityCriterion(BondOpportunityMetric.Duration, null, 3m));
        request.Funding.Should().Be(new BondOpportunityFunding(0.0405m, "USD"));
        request.ExcludedIssuers.Should().Equal("Acme, Inc.", "Other plc");
        request.Quotes.Categories.Should().HaveCount(4);
        (request.Terms.AsOf, request.Terms.KnownAtUtc, request.Terms.CouponKind, request.SettlementDate).Should().Be((new DateOnly(2026, 1, 10), Now, null, new DateOnly(2026, 1, 10)));
    }

    [Theory]
    [InlineData("5,1", "plain number")]
    [InlineData("high", "plain number")]
    public async Task Screen_RefusesAnAmbiguousNumberWithoutCallingTheServer(string typed, string message)
    {
        var view = Create();
        Criterion(view, BondOpportunityMetric.YieldToWorst).Minimum = typed;
        await view.ScreenCommand.ExecuteAsync(null);
        view.StatusText.Should().Contain(message);
        await _client.DidNotReceiveWithAnyArgs().ScreenAsync(default!, default);
    }

    [Fact]
    public async Task Screen_ShowsEachProvidersFigure_AndAnEditRemovesTheAnswer()
    {
        var result = Result();
        _client.ScreenAsync(default!, default).ReturnsForAnyArgs(ApiResponse<BondOpportunityResult>.Ok(result));
        var view = Create();
        view.SaveCommand.CanExecute(null).Should().BeFalse();

        await view.ScreenCommand.ExecuteAsync(null);

        var row = view.Rows.Single();
        row.YieldToWorst.Should().Be("6.092%\n4.466%");
        row.Duration.Should().Be("Not available\nNot available");
        row.Order.Should().Be("Not on the shortlist");
        row.Standing.Should().StartWith("Depends on the quote");
        view.CoverageText.Should().Contain("1 · Depends on the quote");
        view.StudyName = "Carry";
        view.SaveCommand.CanExecute(null).Should().BeTrue();

        view.Issuer = "Changed";
        view.Rows.Should().BeEmpty();
        view.SaveCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Screen_AnsweredAfterAnEdit_IsDiscarded()
    {
        var pending = new TaskCompletionSource<ApiResponse<BondOpportunityResult>>();
        _client.ScreenAsync(default!, default).ReturnsForAnyArgs(pending.Task);
        var view = Create();
        var run = view.ScreenCommand.ExecuteAsync(null);
        view.IsBusy.Should().BeTrue();
        view.Currency = "EUR";
        pending.SetResult(ApiResponse<BondOpportunityResult>.Ok(Result()));
        await run;
        view.Rows.Should().BeEmpty();
        (view.IsBusy, view.StatusText).Should().Be((false, "Inputs changed. Price the bonds again."));
    }

    [Theory]
    [InlineData(403, "your role does not allow it")]
    [InlineData(422, "More than 100 bonds match")]
    public async Task Screen_ShowsTheServersRefusal_AndCanBeRetried(int status, string expected)
    {
        _client.ScreenAsync(default!, default).ReturnsForAnyArgs(ApiResponse<BondOpportunityResult>.Fail("More than 100 bonds match.", status));
        var view = Create();
        await view.ScreenCommand.ExecuteAsync(null);
        view.StatusText.Should().Contain(expected);
        view.Rows.Should().BeEmpty();
        view.ScreenCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Study_SavesTheReviewedResult_SchedulesIt_AndClearsReviewedChanges()
    {
        var result = Result();
        var study = new BondOpportunityStudy(StudyId, "Carry", Now, "operator", result);
        _client.ScreenAsync(default!, default).ReturnsForAnyArgs(ApiResponse<BondOpportunityResult>.Ok(result));
        _client.SaveStudyAsync(default!, default).ReturnsForAnyArgs(ApiResponse<BondOpportunityStudy>.Ok(study));
        _client.ListStudiesAsync(default).ReturnsForAnyArgs(ApiResponse<BondOpportunityStudyList>.Ok(new([new(StudyId, "Carry", Now, "operator", new(2026, 1, 1), 1, 0)], 0)));
        var view = Create();
        await view.ScreenCommand.ExecuteAsync(null);
        view.StudyName = " Carry ";
        await view.SaveCommand.ExecuteAsync(null);

        await _client.Received(1).SaveStudyAsync(Arg.Is<BondOpportunityStudySaveRequest>(body => body.Name == "Carry" && body.ExpectedContentSha256 == result.ContentSha256), Arg.Any<CancellationToken>());
        view.HasStudy.Should().BeTrue();
        view.SelectedStudy!.StudyId.Should().Be(StudyId);
        view.ScheduleAction.Should().Be("Recheck every weekday");
        view.MarkReviewedCommand.CanExecute(null).Should().BeFalse();

        var run = new BondOpportunityMonitorRun(Now, new(2026, 1, 9), new(2026, 1, 9), 0, [], [new(Bond, "SYN 5 28", ["Yield to worst: met at 6.092% → not met at 3.926%."])], [], true);
        var monitor = new BondOpportunityMonitor(StudyId, "Carry", true, "operator", Now, [run]);
        _client.SetMonitorAsync(StudyId, true, Arg.Any<CancellationToken>()).Returns(ApiResponse<BondOpportunityMonitor>.Ok(monitor));
        _client.MarkReviewedAsync(StudyId, Now, Arg.Any<CancellationToken>())
            .Returns(ApiResponse<BondOpportunityMonitor>.Ok(monitor with { ReviewedThroughUtc = Now, ReviewedBy = "operator" }));
        await view.ToggleScheduleCommand.ExecuteAsync(null);
        view.ScheduleAction.Should().Be("Stop rechecking");
        view.Runs.Single().Should().Match<BondStudyRunDisplayRow>(row => row.Review == "To review" && row.Outcome == "0 joined, 1 left, 0 not judged" && row.Changes.Contains("not met at 3.926%"));

        await view.MarkReviewedCommand.ExecuteAsync(null);
        view.Runs.Single().Review.Should().Be("Reviewed");
        view.MarkReviewedCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task OpenStudy_NeverScheduled_IsNotAnError_AndARecheckLeavesItUnchanged()
    {
        var study = new BondOpportunityStudy(StudyId, "Carry", Now, "operator", Result());
        _client.ListStudiesAsync(default).ReturnsForAnyArgs(ApiResponse<BondOpportunityStudyList>.Ok(new([new(StudyId, "Carry", Now, "operator", new(2026, 1, 1), 1, 0)], 1)));
        _client.GetStudyAsync(StudyId, Arg.Any<CancellationToken>()).Returns(ApiResponse<BondOpportunityStudy>.Ok(study));
        _client.GetMonitorAsync(StudyId, Arg.Any<CancellationToken>()).Returns(ApiResponse<BondOpportunityMonitor>.Fail("Not found", 404));
        _client.RecheckAsync(StudyId, default!, default).ReturnsForAnyArgs(ApiResponse<BondOpportunityRecheck>.Ok(new(
            new(StudyId, "Carry", Now, "operator", new(2026, 1, 1), 1, 0), Result(), [], [], [new(Bond, "SYN 5 28", ["It has no usable quote now."])])));
        var view = Create();
        await view.LoadStudiesCommand.ExecuteAsync(null);
        view.StatusText.Should().Contain("1 saved studies or schedules failed verification");
        await view.OpenStudyCommand.ExecuteAsync(null);
        view.ScheduleText.Should().Be("This study is not rechecked on a schedule.");
        view.StatusText.Should().NotContain("could not");

        await view.RecheckCommand.ExecuteAsync(null);
        view.ChangesText.Should().Contain("Can no longer be judged (1)").And.Contain("It has no usable quote now.");
        view.StatusText.Should().Contain("The saved study is unchanged.");
        view.StudyName = "Copy";
        view.SaveCommand.CanExecute(null).Should().BeFalse("only a newly priced screen can be saved");
    }

    [Fact]
    public async Task Holdings_AreComparedAtTheScreensCutoffs_AndClearedWhenTheAccountChanges()
    {
        var (account, book) = (Guid.NewGuid(), Guid.NewGuid());
        var result = Result();
        _client.ScreenAsync(default!, default).ReturnsForAnyArgs(ApiResponse<BondOpportunityResult>.Ok(result));
        _client.CompareHoldingsAsync(default, default, default!, default).ReturnsForAnyArgs(ApiResponse<BondHoldingsOverlapResult>.Ok(new(account, new(2025, 12, 31), null, null,
            [new(Bond, "USD", "Alpha", new(Bond, "SYN 5 28", "USD", 100_000m), [], 0.75m, null, true)], ["Issuers are matched on the exact recorded name."])));
        var view = Create();
        await view.ScreenCommand.ExecuteAsync(null);
        await view.CompareHoldingsCommand.ExecuteAsync(null);
        view.StatusText.Should().Be("Enter the account ID and its ledger book ID.");

        (view.AccountId, view.LedgerBookId, view.IssuerLimit) = (account.ToString(), book.ToString(), "7.5");
        await view.CompareHoldingsCommand.ExecuteAsync(null);

        await _client.Received(1).CompareHoldingsAsync(book, account, Arg.Is<BondHoldingsOverlapRequest>(body => body.IssuerLimit == 0.075m
            && body.AsOf == result.Request.Terms.AsOf && body.KnownAtUtc == result.Request.Terms.KnownAtUtc), Arg.Any<CancellationToken>());
        view.Rows.Single().Holdings.Should().Be("At issuer limit\nHolds 100,000 USD face\nIssuer is 75% of USD bond face");
        view.IssuerLimit = "10";
        view.Rows.Single().Holdings.Should().BeEmpty();
    }

    [Fact]
    public void Page_LoadsAndBindsTheStatusAndGrid()
    {
        WpfTestThread.Run(() =>
        {
            var page = new BondOpportunityPage();
            page.DataContext.Should().BeOfType<BondOpportunityViewModel>();
        });
    }

    [Fact]
    public void InboxRoute_OpensTheDesktopPage()
        => OperatorInboxRouteMap.ResolvePageTag(UiApiRoutes.ReferenceDataBondOpportunityStudies).Should().Be("BondOpportunities");

    private static BondCriterionInput Criterion(BondOpportunityViewModel view, BondOpportunityMetric metric) => view.Criteria.Single(row => row.Metric == metric);

    private static BondOpportunityResult Result()
    {
        var asOf = new DateOnly(2026, 1, 1);
        BondOpportunityReading Reading(string source, decimal price, decimal yield, BondOpportunityOutcome outcome) => new(
            new(Guid.NewGuid(), new(source, 1, BondMarketObservationKind.Quote, source, "quote", asOf, BondMarketValueUnit.PercentOfPar, price, source, new string('a', 64), "synthetic",
                Now, Bond, "USD", Quote: new(BondQuoteCategory.IndicativeQuote, BondQuotePriceBasis.Clean, asOf)), Now, "fixture", new string('b', 64)),
            Now, "AnnualEffective", [new(BondOpportunityMetric.YieldToWorst, yield), new(BondOpportunityMetric.Duration, null, "No curve")], [], outcome, []);
        return new("bond-opportunity-screen-v1", new(new(asOf, Now.AddDays(-9), asOf, asOf.AddYears(5)), asOf, new([BondQuoteCategory.IndicativeQuote])), Now,
            [new(Bond, "SYN 5 28", "SYN", "Alpha", "USD", new(2028, 1, 1), "Fixed", false, 9, [], BondOpportunityStatus.DependsOnQuote, "It fails on one quote", false, [],
                new(null, null, null, null, "Not on the shortlist"), [Reading("A", 98m, 0.0609218m, BondOpportunityOutcome.Met), Reading("B", 101m, 0.0446618m, BondOpportunityOutcome.NotMet)])],
            [new(BondOpportunityStatus.DependsOnQuote, "It fails on one quote", 1)], [], ["Not a recommendation."], new string('c', 64));
    }

    private sealed class FixedClock : TimeProvider { public override DateTimeOffset GetUtcNow() => Now; }
}
#endif
