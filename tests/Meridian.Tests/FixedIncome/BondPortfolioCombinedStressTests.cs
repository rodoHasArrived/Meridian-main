using System.Text.Json;
using FluentAssertions;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.FundStructure;
using Meridian.Instruments.FixedIncome;
using NSubstitute;

namespace Meridian.Tests.FixedIncome;

/// <summary>Protects paired coverage, native units, source identity and the opt-in compatibility boundary.</summary>
public sealed class BondPortfolioCombinedStressTests
{
    private static readonly Guid Account = Guid.Parse("52260000-0000-0000-0000-000000000001");
    private static readonly Guid Batch = Guid.Parse("52260000-0000-0000-0000-000000000002");
    private static readonly Guid First = Guid.Parse("52260000-0000-0000-0000-000000000003");
    private static readonly Guid Second = Guid.Parse("52260000-0000-0000-0000-000000000004");
    private static readonly Guid Third = Guid.Parse("52260000-0000-0000-0000-000000000005");
    private static readonly DateTimeOffset AsOf = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly BondCalculationContext Context = new(AsOf, new(2026, 1, 1), AsOf);
    private static readonly AccountCashForecastScopeDto Scope = new("synthetic-tenant", "synthetic-company",
        Account.ToString("D"), "synthetic-book", "USD");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Combined = "rates-and-spreads-up";

    [Fact]
    public async Task CalculateAsync_OmittedOptIn_PreservesFourScenariosAndLegacyJson()
    {
        var request = JsonSerializer.Deserialize<BondPortfolioRiskRequest>(
            JsonSerializer.Serialize(new BondPortfolioRiskRequest(Context), Json), Json)!;
        var fixture = Fixture([Holding(First, 100m)]);

        var result = await fixture.Service.CalculateAsync(Scope, request);

        request.IncludeCombinedRateSpread.Should().BeFalse();
        fixture.Calls.Should().HaveCount(5);
        result.Positions.Single().Scenarios.Select(row => row.Scenario)
            .Should().Equal("parallel-up", "parallel-down", "steepening", "spread-widening");
        result.Positions.Single().RateSpreadAttribution.Should().BeNull();
        result.ScenarioAnalysis.Should().BeNull();
        using var requestJson = JsonDocument.Parse(JsonSerializer.Serialize(request, Json));
        requestJson.RootElement.TryGetProperty("includeCombinedRateSpread", out _).Should().BeFalse();
        using var resultJson = JsonDocument.Parse(JsonSerializer.Serialize(result, Json));
        resultJson.RootElement.TryGetProperty("scenarioAnalysis", out _).Should().BeFalse();
        resultJson.RootElement.GetProperty("positions")[0].TryGetProperty("rateSpreadAttribution", out _).Should().BeFalse();
    }

    [Fact]
    public async Task CalculateAsync_JointCoverageDiffersFromStandalone_UsesIdenticalPairedPopulationAndNativeCurrency()
    {
        var fixture = Fixture([Holding(First, 1000m), Holding(Second, 2000m), Holding(Third, 3000m, "EUR")], request =>
        {
            var rate = request.RateShiftBps != 0m;
            var spread = request.SpreadShiftBps != 0m;
            decimal? value = request.SecurityId == First ? (rate && spread ? 860m : rate ? 900m : spread ? 950m : 1000m)
                : request.SecurityId == Second ? (spread ? null : rate ? 1800m : 2000m)
                : rate && spread ? 2580m : rate ? 2700m : spread ? 2850m : 3000m;
            return Model(request, value, request.SecurityId == Third ? "EUR" : "USD");
        });

        var result = await fixture.Service.CalculateAsync(Scope, OptIn());

        result.IsComplete.Should().BeFalse();
        var analysis = result.ScenarioAnalysis!;
        analysis.MethodologyVersion.Should().Be("bond-portfolio-stress-v1");
        analysis.Summaries.Should().HaveCount(10);
        var rates = Summary(result, "parallel-up", "USD");
        rates.KnownBaselinePresentValue.Should().Be(3000m);
        rates.KnownPresentValue.Should().Be(2700m);
        rates.CoveredPositions.Should().Be(2);
        var joint = Summary(result, Combined, "USD");
        joint.Positions.Should().Be(2);
        joint.CoveredPositions.Should().Be(1);
        joint.KnownBaselinePresentValue.Should().Be(1000m, "the unsupported second position cannot remain in the baseline denominator");
        joint.KnownPresentValue.Should().Be(860m);
        joint.KnownChange.Should().Be(-140m);
        joint.IsComplete.Should().BeFalse();
        joint.RateSpreadAttribution.Should().Be(new BondPortfolioRateSpreadAttribution(-100m, -50m, 10m, -140m));
        Summary(result, Combined, "EUR").KnownBaselinePresentValue.Should().Be(3000m);
        Summary(result, Combined, "EUR").KnownPresentValue.Should().Be(2580m);
        Summary(result, Combined, "EUR").KnownChange.Should().Be(-420m);
        Summary(result, Combined, "EUR").IsComplete.Should().BeTrue();
        result.Positions.Single(row => row.SecurityId == Second).RateSpreadAttribution.Should().BeNull();
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("face")]
    [InlineData("missing-model")]
    [InlineData("offsetting-conflict")]
    public async Task CalculateAsync_SourceHoldingsExcludedBeforeModeling_RetainsIdentityAndRefusesCompleteness(string unavailable)
    {
        var excluded = Holding(Second, 100m, "EUR");
        var rows = new List<CustodianPositionLineDto> { Holding(First, 100m) };
        rows.Add(unavailable switch
        {
            "identity" => excluded with { SecurityId = null },
            "face" => excluded with { Bond = null },
            _ => excluded
        });
        if (unavailable == "offsetting-conflict")
            rows.Add(excluded with { IsShort = true, Bond = excluded.Bond! with { PrincipalFactor = 0.9m, CurrentFace = 90m } });
        var fixture = Fixture(rows, request => unavailable == "missing-model" && request.SecurityId == Second
            ? null : Model(request, request.OriginalFace));

        var result = await fixture.Service.CalculateAsync(Scope, OptIn());

        result.IsComplete.Should().BeFalse();
        var analysis = result.ScenarioAnalysis!;
        analysis.UnmodeledHoldings.Should().HaveCount(unavailable == "offsetting-conflict" ? 2 : 1);
        analysis.UnmodeledHoldings.Should().OnlyContain(row => row.Identifier == Second.ToString("D")
            && row.Currency == "EUR" && !string.IsNullOrWhiteSpace(row.Reason));
        analysis.UnmodeledHoldings[0].SecurityId.Should().Be(unavailable == "identity" ? null : Second);
        analysis.Summaries.Should().OnlyContain(row => !row.IsComplete);
        var unknown = Summary(result, Combined, "EUR");
        unknown.CoveredPositions.Should().Be(0);
        unknown.KnownBaselinePresentValue.Should().BeNull();
        unknown.KnownPresentValue.Should().BeNull();
        unknown.KnownChange.Should().BeNull();
        unknown.RateSpreadAttribution.Should().BeNull();
    }

    [Fact]
    public async Task CalculateAsync_ZeroAndMissingValues_PreservesObservedZeroWithoutInventingUnavailableTotals()
    {
        var fixture = Fixture([Holding(First, 100m), Holding(Second, 100m, "EUR")], request =>
            Model(request, request.SecurityId == First ? 0m : null, request.SecurityId == First ? "USD" : "EUR"));

        var result = await fixture.Service.CalculateAsync(Scope, OptIn());

        var zero = Summary(result, Combined, "USD");
        zero.CoveredPositions.Should().Be(1);
        zero.KnownBaselinePresentValue.Should().Be(0m);
        zero.KnownPresentValue.Should().Be(0m);
        zero.KnownChange.Should().Be(0m);
        zero.RateSpreadAttribution.Should().Be(new BondPortfolioRateSpreadAttribution(0m, 0m, 0m, 0m));
        zero.IsComplete.Should().BeTrue();
        var absent = Summary(result, Combined, "EUR");
        absent.CoveredPositions.Should().Be(0);
        absent.KnownBaselinePresentValue.Should().BeNull();
        absent.KnownPresentValue.Should().BeNull();
        absent.KnownChange.Should().BeNull();
        absent.IsComplete.Should().BeFalse();
    }

    [Fact]
    public async Task CalculateAsync_OneStandaloneOperandUnavailable_KeepsJointValueWithoutInventingAttribution()
    {
        var fixture = Fixture([Holding(First, 100m)], request => Model(request,
            request.SpreadShiftBps > 0m && request.RateShiftBps == 0m ? null
                : request.SpreadShiftBps > 0m ? 85m : request.RateShiftBps > 0m ? 90m : 100m));

        var result = await fixture.Service.CalculateAsync(Scope, OptIn());

        result.Positions.Single().RateSpreadAttribution.Should().BeNull();
        var joint = Summary(result, Combined, "USD");
        joint.KnownChange.Should().Be(-15m);
        joint.RateSpreadAttribution.Should().BeNull();
        result.IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData("model")]
    [InlineData("terms")]
    [InlineData("currency")]
    [InlineData("cutoff")]
    [InlineData("source")]
    public async Task CalculateAsync_JointCalculationChangesBaselineEvidence_RefusesComparison(string changed)
    {
        var fixture = Fixture([Holding(First, 100m)], request =>
        {
            var result = Model(request, 100m);
            if (request.RateShiftBps == 0m || request.SpreadShiftBps == 0m)
                return result;
            return changed switch
            {
                "model" => result with { ModelVersion = "changed-model" },
                "terms" => result with { Context = result.Context with { SecurityVersion = 8 } },
                "currency" => result with { Currency = "EUR" },
                "cutoff" => result with { Context = result.Context with { KnownAt = AsOf.AddDays(1) } },
                _ => result with { Inputs = [new("SecurityTerms", First.ToString("D"), 7, new string('b', 64))] }
            };
        });

        var result = await fixture.Service.CalculateAsync(Scope, OptIn());

        var position = result.Positions.Single();
        position.Scenarios.Single(row => row.Scenario == Combined).PresentValue.Should().BeNull();
        position.Issues.Should().Contain(issue => issue.Contains("baseline identity or calculation inputs changed"));
        position.RateSpreadAttribution.Should().BeNull();
        Summary(result, Combined, "USD").KnownPresentValue.Should().BeNull();
        result.IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData("conflicting")]
    [InlineData("missing")]
    public async Task CalculateAsync_NativeCurrencyCannotBeEstablished_ExcludesAllMonetaryScenarioTotals(string currency)
    {
        var row = Holding(First, 100m, currency == "missing" ? "" : "EUR");
        var fixture = Fixture([row], request => Model(request, 100m, currency == "missing" ? "" : "USD"));

        var result = await fixture.Service.CalculateAsync(Scope, OptIn());

        result.ScenarioAnalysis!.Summaries.Should().OnlyContain(summary => summary.KnownPresentValue == null
            && summary.KnownBaselinePresentValue == null && summary.KnownChange == null && !summary.IsComplete);
        result.Positions.Single().RateSpreadAttribution.Should().BeNull();
        result.IsComplete.Should().BeFalse();
    }

    [Theory]
    [InlineData(-1, 50)]
    [InlineData(10001, 50)]
    [InlineData(100, -1)]
    [InlineData(100, 10001)]
    public async Task CalculateAsync_InvalidBasisPointInputs_RejectsBeforeSourceReads(int rate, int spread)
    {
        var fixture = Fixture([Holding(First, 100m)]);
        var action = () => fixture.Service.CalculateAsync(Scope,
            new(Context, rate, spread) { IncludeCombinedRateSpread = true });

        await action.Should().ThrowAsync<ArgumentException>();
        await fixture.Source.DidNotReceive().GetHoldingsAsync(Arg.Any<Guid>(), Arg.Any<DateOnly>(),
            Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CalculateAsync_CancellationBeforeOrDuringLastScenario_DoesNotReturnPartialAnalysis(bool duringLast)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var fixture = Fixture([Holding(First, 100m)], request =>
        {
            if (duringLast && request.RateShiftBps > 0m && request.SpreadShiftBps > 0m)
                cancellation.Cancel();
            return Model(request, 100m);
        });
        if (!duringLast)
            cancellation.Cancel();
        var action = () => fixture.Service.CalculateAsync(Scope, OptIn(), cancellation.Token)
            .WaitAsync(TimeSpan.FromSeconds(10));

        await action.Should().ThrowAsync<OperationCanceledException>();
        fixture.Calls.Should().HaveCount(duringLast ? 6 : 0);
    }

    private static BondPortfolioRiskRequest OptIn() => new(Context, 100m, 50m) { IncludeCombinedRateSpread = true };
    private static BondPortfolioScenarioSummary Summary(BondPortfolioRiskResult result, string scenario, string currency)
        => result.ScenarioAnalysis!.Summaries.Single(row => row.Scenario == scenario && row.Currency == currency);

    private static (BondPortfolioRiskService Service, IAccountBondHoldingsSource Source, List<BondWorkflowRequest> Calls) Fixture(
        IReadOnlyList<CustodianPositionLineDto> rows, Func<BondWorkflowRequest, BondWorkflowResult?>? calculate = null)
    {
        var source = Substitute.For<IAccountBondHoldingsSource>();
        source.GetHoldingsAsync(Account, Arg.Any<DateOnly>(), Arg.Any<DateTimeOffset?>(), Arg.Any<CancellationToken>())
            .Returns(new AccountBondHoldingsSnapshotDto(Account, new(2026, 1, 1), Batch,
                new string('a', 64), "synthetic-reviewed-statement", rows));
        var calls = new List<BondWorkflowRequest>();
        var models = Substitute.For<IBondWorkflowService>();
        models.CalculateAsync(Arg.Any<BondWorkflowRequest>(), Arg.Any<CancellationToken>()).Returns(info =>
        {
            var request = info.Arg<BondWorkflowRequest>();
            calls.Add(request);
            return Task.FromResult(calculate is null ? Model(request, request.OriginalFace) : calculate(request));
        });
        var reference = Substitute.For<IBondReferenceService>();
        return (new(source, models, reference), source, calls);
    }

    private static BondWorkflowResult Model(BondWorkflowRequest request, decimal? value, string currency = "USD")
    {
        var context = request.Context with { SecurityVersion = 7 };
        return new(request.SecurityId, currency, "synthetic-comparable-model", context,
            request.OriginalFace, request.OriginalFace, 0m, value, value, 0m, value, value, 0m, 0m, 0m, 0m, null,
            [], [new("SecurityTerms", request.SecurityId.ToString("D"), 7, new string('a', 64))], [], [])
        { Request = request with { Context = context }, OriginalDirtyConsideration = request.OriginalFace };
    }

    private static CustodianPositionLineDto Holding(Guid security, decimal face, string currency = "USD")
        => new(security, Batch, Account, new(2026, 1, 1), security.ToString("D"), "SecurityId", face,
            face, currency, "Synthetic bond", "Bond", false, SecurityId: security,
            Bond: new(face, face, 1m, 1m, BondHoldingQuoteBasis.PercentOfCurrentFace, 100m,
                false, 0m, InvoiceBasis: BondHoldingInvoiceBasis.Nominal));
}
