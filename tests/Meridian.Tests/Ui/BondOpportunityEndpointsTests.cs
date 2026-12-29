using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Tenancy;
using Meridian.Identity.Auth;
using Meridian.Instruments.FixedIncome;
using Meridian.Storage.FixedIncome;
using Meridian.Storage.SecurityMaster;
using Meridian.Ui.Shared.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Meridian.Tests.Ui;

/// <summary>
/// Priced bond screens through the HTTP routes with the real terms screen, observation store, bond
/// workflow and study store over synthetic bonds. Every bond pays an annual coupon on 1 January and
/// settles on 1 January 2026, so expected yields are solved here by hand from one or two cash flows.
/// </summary>
public sealed partial class BondOpportunityEndpointsTests : IDisposable
{
    private const string Screen = "/api/reference-data/bonds/opportunities/screen";
    private const string Studies = "/api/reference-data/bonds/opportunities/studies";
    private static readonly DateOnly AsOf = new(2026, 1, 1);
    private static readonly DateTimeOffset Noon = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Transport = BondWorkflowEndpointsTests.Transport;

    private readonly string _root = Directory.CreateTempSubdirectory("bond-opportunity-").FullName;
    private readonly MutableClock _clock = new(Noon);
    private readonly List<BondReferenceDto> _references = [];
    private readonly Dictionary<Guid, SecurityDetailDto> _securities = [];
    // The workflow reads quotes as whoever is calling: an HTTP request here, or a declared background job.
    private readonly AsyncLocal<string?> _requestTenant = new();
    private int _quotes;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Screen_WithYieldAndFundingCriteria_ReturnsTheHandWorkedCandidatesAndExplainsEveryOther()
    {
        // Alpha and Beta deliberately share a name and ticker: only the canonical id tells them apart.
        var alpha = AddBond("SYN 5 28", "Alpha");
        var beta = AddBond("SYN 5 28", "Beta");
        var callable = AddBond("CALL 8 28", "Gamma", coupon: 8m, call: "2027-01-01");
        var unquoted = AddBond("DARK 5 28", "Delta");
        var euro = AddBond("EUR 5 28", "Epsilon", currency: "EUR");
        await using var app = await AppAsync();
        await QuoteAsync(app, alpha, 98m);
        await QuoteAsync(app, beta, 97m);
        await QuoteAsync(app, callable, 105m);
        await QuoteAsync(app, euro, 98m, currency: "EUR");

        var result = await ScreenAsync(app, Request() with
        {
            Criteria = [new(BondOpportunityMetric.YieldToWorst, Minimum: 0.05m), new(BondOpportunityMetric.YieldOverFunding, Minimum: 0.01m)],
            Funding = new(0.045m, "usd")
        });

        var alphaRow = Row(result, alpha);
        var betaRow = Row(result, beta);
        Value(alphaRow, BondOpportunityMetric.YieldToWorst).Should().BeApproximately(TwoYearYield(5m, 98m), 0.0000001m);
        Value(betaRow, BondOpportunityMetric.YieldToWorst).Should().BeApproximately(TwoYearYield(5m, 97m), 0.0000001m);
        Value(betaRow, BondOpportunityMetric.YieldOverFunding).Should().BeApproximately(TwoYearYield(5m, 97m) - 0.045m, 0.0000001m);
        (betaRow.Rank.Position, betaRow.Rank.OutOf, alphaRow.Rank.Position).Should().Be((1, 2, 2));
        alphaRow.PrimaryIdentifier.Should().Be(betaRow.PrimaryIdentifier);
        result.Rows.Take(2).Select(row => row.SecurityId).Should().Equal(beta, alpha);

        // Held to maturity the 8% bond passes; called at par in a year it returns 108 on 105.
        var calledRow = Row(result, callable);
        Value(calledRow, BondOpportunityMetric.Yield).Should().BeGreaterThan(0.05m);
        Value(calledRow, BondOpportunityMetric.YieldToWorst).Should().BeApproximately(108m / 105m - 1m, 0.0000001m);
        (calledRow.Status, calledRow.Shortlisted).Should().Be((BondOpportunityStatus.DoesNotQualify, false));

        var darkRow = Row(result, unquoted);
        (darkRow.Status, darkRow.Shortlisted, darkRow.Rank.Position).Should().Be((BondOpportunityStatus.NotPriced, false, null));
        darkRow.StatusReason.Should().Be("No quote is retained by the knowledge cutoff");

        // It clears the yield floor, but nothing converts a dollar funding rate into euros.
        var euroRow = Row(result, euro);
        euroRow.Status.Should().Be(BondOpportunityStatus.Incomplete);
        euroRow.StatusReason.Should().Contain("funding rate is in USD");
        result.Coverage.Sum(row => row.Bonds).Should().Be(5);
        result.Coverage.Should().Contain(new BondOpportunityCoverage(BondOpportunityStatus.Qualifies, "Meets every criterion", 2));
    }

    [Fact]
    public async Task Screen_NeverOrdersAcrossCurrencies()
    {
        var dollar = AddBond("USD 5 28", "Alpha");
        var euro = AddBond("EUR 5 28", "Epsilon", currency: "EUR");
        await using var app = await AppAsync();
        await QuoteAsync(app, dollar, 98m);
        await QuoteAsync(app, euro, 90m, currency: "EUR");

        var result = await ScreenAsync(app, Request());

        Row(result, dollar).Rank.Should().Match<BondOpportunityRank>(rank => rank.Position == 1 && rank.OutOf == 1 && rank.Group!.StartsWith("USD"));
        Row(result, euro).Rank.Should().Match<BondOpportunityRank>(rank => rank.Position == 1 && rank.OutOf == 1 && rank.Group!.StartsWith("EUR"));
    }

    [Theory]
    [InlineData(BondOpportunityMissingData.Exclude, false)]
    [InlineData(BondOpportunityMissingData.KeepAsUnverified, true)]
    public async Task Screen_AppliesTheMissingDataPolicyAndNeverRanksAnUnverifiedBond(BondOpportunityMissingData policy, bool shortlisted)
    {
        var bond = AddBond("NOCURVE 5 28", "Alpha");
        await using var app = await AppAsync();
        await QuoteAsync(app, bond, 98m);

        var row = Row(await ScreenAsync(app, Request() with
        { MissingData = policy, Criteria = [new(BondOpportunityMetric.Duration, Maximum: 5m)] }), bond);

        (row.Status, row.Shortlisted, row.Rank.Position).Should().Be((BondOpportunityStatus.Incomplete, shortlisted, null));
        row.StatusReason.Should().StartWith("Duration: ").And.Contain("discount curve");
        row.Readings.Single().Criteria.Single().Value.Should().BeNull();
    }

    [Fact]
    public async Task Screen_WhenProvidersDisagree_ShowsBothReadingsAndPicksNeither()
    {
        var split = AddBond("SPLIT 5 28", "Alpha");
        var close = AddBond("CLOSE 5 28", "Beta");
        await using var app = await AppAsync();
        await QuoteAsync(app, split, 98m, "provider-a");
        await QuoteAsync(app, split, 101m, "provider-b");
        await QuoteAsync(app, close, 97m, "provider-a");
        await QuoteAsync(app, close, 97.5m, "provider-b");
        var request = Request() with { Criteria = [new(BondOpportunityMetric.YieldToWorst, Minimum: 0.05m)] };

        var both = await ScreenAsync(app, request);

        var splitRow = Row(both, split);
        (splitRow.Status, splitRow.Shortlisted).Should().Be((BondOpportunityStatus.DependsOnQuote, false));
        splitRow.Readings.Select(reading => (reading.Quote.Input.ProviderId, reading.Outcome)).Should().Equal(
            ("provider-a", BondOpportunityOutcome.Met), ("provider-b", BondOpportunityOutcome.NotMet));
        // Both prices qualify the other bond, but they are different yields, so its place is not asserted.
        var closeRow = Row(both, close);
        (closeRow.Status, closeRow.Shortlisted, closeRow.Rank.Position).Should().Be((BondOpportunityStatus.Qualifies, true, null));
        closeRow.Rank.Reason.Should().Contain("name one provider");

        var named = await ScreenAsync(app, request with { Quotes = request.Quotes with { ProviderId = "Provider-B" } });
        Row(named, split).Status.Should().Be(BondOpportunityStatus.DoesNotQualify);
        Row(named, close).Rank.Position.Should().Be(1);
    }

    [Fact]
    public async Task Screen_ReadsOnlyQuotesKnownAndTimedByTheCutoffs_AndDoesNotFallBackToAStaleOne()
    {
        var late = AddBond("LATE 5 28", "Alpha");
        var stale = AddBond("STALE 5 28", "Beta");
        var trade = AddBond("TRADE 5 28", "Gamma");
        await using var app = await AppAsync();
        await QuoteAsync(app, stale, 98m, date: new(2025, 12, 20));
        await QuoteAsync(app, trade, 98m, category: BondQuoteCategory.ReportedTrade);
        var cutoff = _clock.Now;
        _clock.Now = Noon.AddHours(2);
        await QuoteAsync(app, late, 90m);

        var before = await ScreenAsync(app, Request() with { Terms = Terms(cutoff) });
        Row(before, late).StatusReason.Should().Be("No quote is retained by the knowledge cutoff");
        Row(before, stale).StatusReason.Should().Be("The latest quote is more than 7 days old");
        Row(before, trade).StatusReason.Should().Be("No quote of an accepted category");

        var after = await ScreenAsync(app, Request());
        Row(after, late).Status.Should().Be(BondOpportunityStatus.Qualifies);
        // The earlier screen can still be repeated exactly.
        (await ScreenAsync(app, Request() with { Terms = Terms(cutoff) })).ContentSha256.Should().Be(before.ContentSha256);
    }

    [Fact]
    public async Task Screen_WithoutADiscountCurve_DoesNotMoveAQuoteToAnotherSettlementDate()
    {
        var bond = AddBond("MOVE 5 28", "Alpha");
        await using var app = await AppAsync();
        await QuoteAsync(app, bond, 98m, settlement: new(2026, 1, 5));

        var row = Row(await ScreenAsync(app, Request() with { Criteria = [new(BondOpportunityMetric.YieldToWorst, Minimum: 0m)] }), bond);

        row.Status.Should().Be(BondOpportunityStatus.Incomplete);
        row.StatusReason.Should().Contain("settles 2026-01-05").And.Contain("discount curve");
    }

    [Fact]
    public async Task Screen_WhenPricedTermsAreNotTheVersionThatMatched_LeavesTheBondUnjudged()
    {
        var bond = AddBond("AMENDED 5 28", "Alpha");
        _references[0] = _references[0] with { Version = 10 };
        await using var app = await AppAsync();
        await QuoteAsync(app, bond, 98m);

        var row = Row(await ScreenAsync(app, Request()), bond);

        (row.Status, row.Shortlisted).Should().Be((BondOpportunityStatus.Incomplete, false));
        row.StatusReason.Should().Contain("different version");
    }

    [Fact]
    public async Task Screen_FlagsAnExcludedOrUnknownIssuerWithoutChangingItsStandingOrAnyRecord()
    {
        var excluded = AddBond("HELD 5 28", "Alpha");
        var unknown = AddBond("ANON 5 28", null);
        await using var app = await AppAsync();
        await QuoteAsync(app, excluded, 98m);
        await QuoteAsync(app, unknown, 98m);
        var files = Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).ToArray();

        var result = await ScreenAsync(app, Request() with { ExcludedIssuers = ["ALPHA"] });

        Row(result, excluded).Should().Match<BondOpportunityRow>(row => row.Status == BondOpportunityStatus.Qualifies && !row.Shortlisted);
        Row(result, excluded).Restrictions.Single().Should().Contain("excluded-issuer list");
        Row(result, unknown).Restrictions.Single().Should().Contain("not recorded");
        Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Should().BeEquivalentTo(files);
    }

    [Fact]
    public async Task Screen_NamesBondsAReferenceFilterCouldNotCheck_AndNotTheOnesItMatched()
    {
        var matched = AddBond("KNOWN 5 28", "Alpha");
        var anonymous = AddBond("ANON 5 28", null);
        AddBond("OTHER 5 28", "Beta");
        await using var app = await AppAsync();
        await QuoteAsync(app, matched, 98m);

        var result = await ScreenAsync(app, Request() with { Terms = Terms(_clock.Now) with { Issuer = "alpha" } });

        result.Rows.Select(row => row.SecurityId).Should().Equal(matched);
        result.TermsGaps.Select(gap => gap.SecurityId).Should().Equal(anonymous);
    }

    [Fact]
    public async Task Screen_RefusesAPopulationItCannotEvaluateWhole()
    {
        for (var index = 0; index <= BondOpportunityService.MaximumBonds; index++)
            AddBond($"MANY {index}", "Alpha");
        await using var app = await AppAsync();

        using var response = await app.GetTestClient().PostAsJsonAsync(Screen, Request(), Transport);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await response.Content.ReadAsStringAsync()).Should().Contain("More than 100 bonds match");
    }

    [Fact]
    public async Task Screen_WhenCancelledPartWay_ThrowsInsteadOfReturningTheBondsReadSoFar()
    {
        var bond = AddBond("ONE 5 28", "Alpha");
        AddBond("TWO 5 28", "Beta");
        await using var app = await AppAsync();
        await QuoteAsync(app, bond, 98m);
        using var cancellation = new CancellationTokenSource();
        var workflow = Substitute.For<IBondWorkflowService>();
        workflow.CalculateAsync(Arg.Any<BondWorkflowRequest>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            await cancellation.CancelAsync();
            return (BondWorkflowResult?)null;
        });
        var service = new BondOpportunityService(app.Services.GetRequiredService<IBondScreeningService>(),
            app.Services.GetRequiredService<IBondMarketDataService>(), workflow, _clock);

        var act = () => service.ScreenAsync("tenant", Request(), cancellation.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Theory]
    [InlineData("no-bound")]
    [InlineData("reversed")]
    [InlineData("duplicate")]
    [InlineData("no-funding")]
    [InlineData("no-category")]
    [InlineData("settles-before")]
    [InlineData("knows-before")]
    public async Task Screen_RefusesAnIllFormedRule(string problem)
    {
        AddBond("ONE 5 28", "Alpha");
        await using var app = await AppAsync();
        var request = problem switch
        {
            "no-bound" => Request() with { Criteria = [new(BondOpportunityMetric.Yield)] },
            "reversed" => Request() with { Criteria = [new(BondOpportunityMetric.Yield, 0.06m, 0.05m)] },
            "duplicate" => Request() with { Criteria = [new(BondOpportunityMetric.Yield, 0.05m), new(BondOpportunityMetric.Yield, Maximum: 0.09m)] },
            "no-funding" => Request() with { RankBy = BondOpportunityMetric.YieldOverFunding },
            "no-category" => Request() with { Quotes = new([]) },
            "settles-before" => Request() with { SettlementDate = AsOf.AddDays(-1) },
            _ => Request() with { Terms = Terms(Noon.AddDays(-1)) }
        };

        using var response = await app.GetTestClient().PostAsJsonAsync(Screen, request, Transport);

        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task Journey_ScreenRetainRestartRecheckAndCompare_KeepsTheStudyAndExplainsEveryChange()
    {
        var steady = AddBond("STEADY 5 28", "Alpha");
        var leaver = AddBond("LEAVER 5 28", "Beta");
        var joiner = AddBond("JOINER 5 28", "Gamma");
        var silent = AddBond("SILENT 5 28", "Delta");
        BondOpportunityStudy saved;
        await using (var app = await AppAsync())
        {
            await QuoteAsync(app, steady, 97m);
            await QuoteAsync(app, leaver, 98m);
            await QuoteAsync(app, joiner, 101m);
            await QuoteAsync(app, silent, 98m, "provider-a");
            var request = Request() with { Criteria = [new(BondOpportunityMetric.YieldToWorst, Minimum: 0.05m)] };
            var reviewed = await ScreenAsync(app, request);
            reviewed.Rows.Where(row => row.Shortlisted).Select(row => row.SecurityId).Should().BeEquivalentTo([steady, leaver, silent]);
            using var response = await app.GetTestClient().PostAsJsonAsync(Studies,
                new BondOpportunityStudySaveRequest("  Two-year carry  ", request, reviewed.ContentSha256), Transport);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            saved = (await response.Content.ReadFromJsonAsync<BondOpportunityStudy>(Transport))!;
            (saved.Name, saved.SavedBy, saved.Result.ContentSha256).Should().Be(("Two-year carry", "operator", reviewed.ContentSha256));
        }

        // A week later, in a new process: one price rose, one fell, and one provider went quiet.
        _clock.Now = Noon.AddDays(9);
        await using var restarted = await AppAsync();
        var client = restarted.GetTestClient();
        var today = new DateOnly(2026, 1, 10);
        await QuoteAsync(restarted, steady, 97m, date: today, settlement: today);
        await QuoteAsync(restarted, leaver, 102m, date: today, settlement: today);
        await QuoteAsync(restarted, joiner, 98m, date: today, settlement: today);

        using var recheckResponse = await client.PostAsJsonAsync($"{Studies}/{saved.StudyId}/recheck",
            new BondOpportunityRecheckRequest(today, _clock.Now, today), Transport);
        recheckResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var recheck = (await recheckResponse.Content.ReadFromJsonAsync<BondOpportunityRecheck>(Transport))!;

        recheck.Joined.Single().SecurityId.Should().Be(joiner);
        recheck.Left.Single().SecurityId.Should().Be(leaver);
        recheck.Left.Single().Reasons.Single().Should().StartWith("Yield to worst: met at 6.0").And.Contain("→ not met at")
            .And.Contain("Before: Synthetic source 98 on 2026-01-01").And.Contain("Now: Synthetic source 102 on 2026-01-10");
        // No longer priced is not the same as no longer attractive.
        recheck.Unresolved.Single().SecurityId.Should().Be(silent);
        recheck.Unresolved.Single().Reasons.Single().Should().Contain("more than 7 days old");

        var reopened = (await client.GetFromJsonAsync<BondOpportunityStudy>($"{Studies}/{saved.StudyId}", Transport))!;
        JsonSerializer.Serialize(reopened, Transport).Should().Be(JsonSerializer.Serialize(saved, Transport));
        BondOpportunityService.ContentHash(reopened.Result).Should().Be(saved.Result.ContentSha256);
        var listed = (await client.GetFromJsonAsync<BondOpportunityStudyList>(Studies, Transport))!;
        (listed.UnreadableStudies, listed.Studies.Single()).Should().Be((0, BondOpportunityService.Summarize(saved)));

        // Advance the retained shortlist into the existing bond comparison on exactly the reviewed quotes.
        var result = reopened.Result;
        var context = new BondCalculationContext(result.EconomicAsOf, result.Request.SettlementDate, result.Request.Terms.KnownAtUtc);
        var picks = result.Rows.Where(row => row.Shortlisted).Take(2).ToArray();
        using var comparisonResponse = await client.PostAsJsonAsync("/api/reference-data/bonds/comparisons/preview",
            new BondComparisonRequest("from-study", context, [.. picks.Select(row => new BondWorkflowRequest(row.SecurityId, context, 10000m)
            { QuoteObservationId = row.Readings.Single().Quote.ObservationId })])
            { ScreeningCriteria = result.Request.Terms with { Cursor = null } }, Transport);
        comparisonResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var comparison = (await comparisonResponse.Content.ReadFromJsonAsync<BondComparisonResult>(Transport))!;
        comparison.Bonds.Select(row => row.YieldToWorst).Should().Equal(picks.Select(row => (decimal?)Value(row, BondOpportunityMetric.YieldToWorst)));
        comparison.Bonds.First().TotalCash.Should().Be(9700m);
    }

    [Fact]
    public async Task Retain_WhenEvidenceChangedSinceTheReview_IsRefusedAndStoresNothing()
    {
        var bond = AddBond("ONE 5 28", "Alpha");
        await using var app = await AppAsync();
        await QuoteAsync(app, bond, 98m);
        var reviewed = await ScreenAsync(app, Request());
        _references[0] = _references[0] with { IssuerName = "Renamed" };

        using var response = await app.GetTestClient().PostAsJsonAsync(Studies,
            new BondOpportunityStudySaveRequest("Study", Request(), reviewed.ContentSha256), Transport);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await app.GetTestClient().GetFromJsonAsync<BondOpportunityStudyList>(Studies, Transport))!.Studies.Should().BeEmpty();
    }

    [Fact]
    public async Task Studies_AreReadableOnlyInTheirCompany_AndSavingNeedsAResearchPermission()
    {
        AddBond("ONE 5 28", "Alpha");
        await using var owner = await AppAsync();
        var result = await ScreenAsync(owner, Request());
        var body = new BondOpportunityStudySaveRequest("Study", Request(), result.ContentSha256);
        using var saved = await owner.GetTestClient().PostAsJsonAsync(Studies, body, Transport);
        var study = (await saved.Content.ReadFromJsonAsync<BondOpportunityStudy>(Transport))!;

        await using var other = await AppAsync(company: "other-company");
        (await other.GetTestClient().GetAsync($"{Studies}/{study.StudyId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.GetTestClient().GetFromJsonAsync<BondOpportunityStudyList>(Studies, Transport))!.Studies.Should().BeEmpty();

        await using var viewer = await AppAsync(permissions: UserPermission.ViewSecurityMaster);
        (await viewer.GetTestClient().PostAsJsonAsync(Studies, body, Transport)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await viewer.GetTestClient().GetAsync($"{Studies}/{study.StudyId}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var outsider = await AppAsync(permissions: UserPermission.ManageStrategies);
        (await outsider.GetTestClient().PostAsJsonAsync(Screen, Request(), Transport)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Studies_WithADamagedFile_ReportItAndStillListTheOthers()
    {
        AddBond("ONE 5 28", "Alpha");
        await using var app = await AppAsync();
        var result = await ScreenAsync(app, Request());
        var ids = new List<Guid>();
        foreach (var name in new[] { "Kept", "Damaged" })
        {
            using var response = await app.GetTestClient().PostAsJsonAsync(Studies,
                new BondOpportunityStudySaveRequest(name, Request(), result.ContentSha256), Transport);
            ids.Add((await response.Content.ReadFromJsonAsync<BondOpportunityStudy>(Transport))!.StudyId);
        }
        var path = Directory.EnumerateFiles(_root, $"{ids[1]:N}.json", SearchOption.AllDirectories).Single();
        await File.WriteAllTextAsync(path, (await File.ReadAllTextAsync(path)).Replace("Damaged", "Altered", StringComparison.Ordinal));

        var listed = (await app.GetTestClient().GetFromJsonAsync<BondOpportunityStudyList>(Studies, Transport))!;

        listed.Studies.Single().Name.Should().Be("Kept");
        listed.UnreadableStudies.Should().Be(1);
        (await app.GetTestClient().GetAsync($"{Studies}/{ids[1]}")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    /// <summary>Annual effective yield of coupon c after one and two 365-day years plus par: c·v + (100 + c)·v² = price.</summary>
    private static decimal TwoYearYield(decimal coupon, decimal price)
    {
        var (c, p) = ((double)coupon, (double)price);
        var v = (-c + Math.Sqrt(c * c + 4d * (100d + c) * p)) / (2d * (100d + c));
        return (decimal)(1d / v - 1d);
    }

    private static BondScreeningQuery Terms(DateTimeOffset knownAt) => new(AsOf, knownAt, AsOf, AsOf.AddYears(5));
    private BondOpportunityRequest Request() => new(Terms(_clock.Now), AsOf,
        new([BondQuoteCategory.IndicativeQuote, BondQuoteCategory.EvaluatedValuation]));

    private static BondOpportunityRow Row(BondOpportunityResult result, Guid id) => result.Rows.Single(row => row.SecurityId == id);
    private static decimal Value(BondOpportunityRow row, BondOpportunityMetric metric)
        => row.Readings.Single().Metrics.Single(value => value.Metric == metric).Value!.Value;

    private static async Task<BondOpportunityResult> ScreenAsync(WebApplication app, BondOpportunityRequest request)
    {
        using var response = await app.GetTestClient().PostAsJsonAsync(Screen, request, Transport);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<BondOpportunityResult>(Transport))!;
    }

    private Guid AddBond(string name, string? issuer, decimal coupon = 5m, string currency = "USD", string? call = null)
    {
        var id = Guid.NewGuid();
        var terms = new Dictionary<string, object?>
        {
            ["assetClassTermsVersion"] = call is null ? 2 : 3,
            ["issueDate"] = "2025-01-01",
            ["maturity"] = "2028-01-01",
            ["couponType"] = "Fixed",
            ["couponRate"] = coupon,
            ["dayCount"] = "30/360",
            ["par"] = 100m,
            ["paymentFrequency"] = "Annual",
            ["isCallable"] = call is not null,
            ["scheduleConventions"] = new { accrualAdjusted = false, couponRateUnit = "Percent", couponCashBasis = "Level" }
        };
        if (call is not null)
        {
            terms["callDate"] = call;
            terms["callSchedule"] = new[] { new { callDate = call, callPrice = 100m, exerciseStyle = "European", priceBasis = "PercentOfPar" } };
        }
        _securities[id] = new(id, "Bond", SecurityStatusDto.Active, name, currency, JsonSerializer.SerializeToElement(new { }),
            JsonSerializer.SerializeToElement(terms), [], [], 9, Noon.AddYears(-1), null);
        _references.Add(new(id, name, currency, issuer, "Senior", name,
            new(id, BondLifecycleStat.Active, new(2025, 1, 1), call is null ? null : DateOnly.Parse(call), new(2028, 1, 1), call is not null, 9),
            new(id, "30/360", 1, null, "Fixed", coupon, null, null, 9), 9));
        return id;
    }

    private async Task QuoteAsync(WebApplication app, Guid bond, decimal price, string provider = "provider-a", string currency = "USD",
        DateOnly? date = null, DateOnly? settlement = null, BondQuoteCategory category = BondQuoteCategory.IndicativeQuote)
    {
        var day = date ?? AsOf;
        var published = new DateTimeOffset(day.ToDateTime(new TimeOnly(9, 0)), TimeSpan.Zero);
        await app.Services.GetRequiredService<IBondMarketDataService>().ImportAsync("tenant", "fixture", new([
            new($"quote-{++_quotes}", 1, BondMarketObservationKind.Quote, provider, "bond-quote", day, BondMarketValueUnit.PercentOfPar,
                price, "Synthetic source", new string('a', 64), "synthetic", published, bond, currency,
                Quote: new(category, BondQuotePriceBasis.Clean, settlement ?? AsOf))]));
    }

    private async Task<WebApplication> AppAsync(string company = "company",
        UserPermission permissions = UserPermission.ViewSecurityMaster | UserPermission.ManageStrategies)
    {
        var securities = Substitute.For<ISecurityMasterQueryService>();
        securities.GetRecordedByIdAsOfAsync(Arg.Any<Guid>(), Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(call => _securities.GetValueOrDefault(call.ArgAt<Guid>(0)));
        var references = Substitute.For<IBondReferenceService>();
        references.GetMaturityLadderPageAsync(default, default, default, default, default, default).ReturnsForAnyArgs(call =>
        {
            var offset = int.Parse(call.ArgAt<string?>(3) ?? "0");
            var page = _references.Skip(offset).Take(call.ArgAt<int>(2)).ToArray();
            return new BondReferencePageDto(page, offset + page.Length < _references.Count ? $"{offset + page.Length}" : null);
        });
        var market = new BondMarketDataService(new FileBondMarketDataStore(_root), _clock);
        var workflow = new BondWorkflowService(securities, new StaticBusinessDayCalendarSource([BusinessDayCalendars.WeekendsOnly]),
            quotes: new BondMarketWorkflowObservationSource(market, () => FundScopeTenantAuthority.CurrentTenantId ?? _requestTenant.Value
                ?? throw new InvalidOperationException("No tenant is established for this read.")));
        var screening = new BondScreeningService(references, market, _clock);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(_clock);
        builder.Services.AddSingleton<IBondMarketDataService>(market);
        builder.Services.AddSingleton<IBondWorkflowService>(workflow);
        builder.Services.AddSingleton<IBondScreeningService>(screening);
        builder.Services.AddSingleton<IBondComparisonService>(new BondComparisonService(workflow));
        builder.Services.AddSingleton<IBondOpportunityService>(new BondOpportunityService(screening, market, workflow, _clock));
        var studies = new FileBondOpportunityStudyStore(_root);
        var monitors = new FileBondOpportunityMonitorStore(_root);
        builder.Services.AddSingleton<IBondOpportunityStudyStore>(studies);
        builder.Services.AddSingleton<IBondOpportunityMonitorStore>(monitors);
        builder.Services.AddSingleton(new BondOpportunityMonitorService(
            new BondOpportunityService(screening, market, workflow, _clock), studies, monitors, _clock));
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.Items[LoginSessionMiddleware.CurrentUserKey] = "operator";
            context.Items[LoginSessionMiddleware.CurrentUserPermissionsKey] = permissions;
            context.Items[LoginSessionMiddleware.CurrentTenantIdKey] = "tenant";
            context.Items[LoginSessionMiddleware.CurrentUserCompanyIdKey] = company;
            _requestTenant.Value = "tenant";
            await next();
        });
        app.MapBondWorkflowEndpoints();
        app.MapWorkstationEndpoints(Transport);
        await app.StartAsync();
        return app;
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
