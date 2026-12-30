using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Operations;
using Meridian.Core.Config;
using Meridian.Infrastructure.Adapters.Core;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Serilog;
using Xunit;

namespace Meridian.Tests.Providers;

/// <summary>
/// The backfill cross-provider validator uses the configured bar count and close tolerance
/// and returns a typed outcome: a missing, empty or failed comparison is never reported as agreement.
/// </summary>
public sealed class CrossProviderValidatorTests
{
    private const int Sessions = 10;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenRows_OnEitherSide_CannotProvideIndependentConfirmation(bool sourceOpen)
    {
        IReadOnlyList<HistoricalBar> Rows(string provider, bool open) => Bars(provider, 1m).Select(bar => bar with
        {
            AggregateWindow = new(UsEquityTradeDate.CalendarStartUtc(bar.SessionDate), "1Day",
                TimeSpan.FromDays(1), "daily", false)
            { IsPartial = open }
        }).ToArray();
        var validator = Create(null, comparison =>
        {
            comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(Rows("tiingo", !sourceOpen));
            return comparison;
        });
        var result = await validator.ValidateAsync(Rows("stooq", sourceOpen), "SPY", null, null, "stooq", CancellationToken.None);

        result.Status.Should().Be(ProviderCrossValidationStatus.NotCompared);
        result.BarsCompared.Should().Be(0);
        result.Samples.Should().BeEmpty();
    }


    private static IReadOnlyList<HistoricalBar> Bars(string source, decimal closeMultiplier, string symbol = "SPY",
        int offsetDays = 0, HistoricalPriceBasis basis = HistoricalPriceBasis.Raw)
        => Enumerable.Range(0, Sessions)
            .Select(i => new HistoricalBar(
                symbol,
                new DateOnly(2026, 10, 1).AddDays(i + offsetDays),
                100m + i, 105m + i, 95m + i, Math.Round((102m + i) * closeMultiplier, 4),
                1000L * (i + 1),
                source,
                i, PriceBasis: basis))
            .ToArray();

    private static CrossProviderValidator Create(CrossProviderTolerancePolicy? policy,
        Func<IHistoricalDataProvider, IHistoricalDataProvider>? configureComparison = null)
    {
        var source = Substitute.For<IHistoricalDataProvider>();
        source.Name.Returns("stooq");
        var comparison = Substitute.For<IHistoricalDataProvider>();
        comparison.Name.Returns("tiingo");
        comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Bars("tiingo", 1.003m)); // every close 0.3% higher
        configureComparison?.Invoke(comparison);
        return new CrossProviderValidator(
            [source, comparison],
            (symbol, _, _) => Task.FromResult(symbol),
            Log.Logger,
            policy is null ? null : () => policy);
    }

    private static Task<ProviderCrossValidationResult> Validate(CrossProviderValidator validator, string symbol = "SPY")
        => validator.ValidateAsync(Bars("stooq", 1m, symbol), symbol, null, null, "stooq", CancellationToken.None);

    [Fact]
    public async Task DefaultPolicy_KeepsHistoricalBehaviour()
    {
        var result = await Validate(Create(null));

        result.Discrepancies.Should().Be(0, "0.3% is inside the default 1% close tolerance");
        result.Status.Should().Be(ProviderCrossValidationStatus.Agreed);
        result.BarsCompared.Should().Be(5);
        result.SourceProviderId.Should().Be("stooq");
        result.ComparisonProviderId.Should().Be("tiingo");
        result.TolerancePercent.Should().Be(1.0);
        result.Samples.Should().BeEmpty();
    }

    [Fact]
    public async Task StrictTolerance_ChecksOnlyConfiguredNumberOfBars()
    {
        var policy = new CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 0.2);

        var result = await Validate(Create(policy));

        result.Discrepancies.Should().Be(5, "the default still compares the first five bars");
        result.Status.Should().Be(ProviderCrossValidationStatus.Discrepant);
        result.Samples.Should().HaveCount(5);
        result.Samples[0].SessionDate.Should().Be(new DateOnly(2026, 10, 1));
        result.Samples[0].SourceClose.Should().Be(102m);
        result.Samples[0].ComparisonClose.Should().Be(102.306m);
    }

    [Fact]
    public async Task NullBarLimit_ChecksEveryBar()
    {
        var policy = new CrossProviderTolerancePolicy(BackfillCloseTolerancePercent: 0.2, BackfillBarsToCompare: null);

        var result = await Validate(Create(policy));

        result.Discrepancies.Should().Be(Sessions);
        result.BarsCompared.Should().Be(Sessions);
        result.BarsToCompare.Should().BeNull();
    }

    [Fact]
    public void MidpointBps_MeasuresAgainstTheMidpoint()
    {
        CrossProviderValidator.MidpointBps(100.00m, 100.50m).Should().Be(49.88m);
        CrossProviderValidator.MidpointBps(100.50m, 100.00m).Should().Be(49.88m);
        CrossProviderValidator.MidpointBps(0m, 0m).Should().Be(0m);
    }

    [Fact]
    public async Task NoOtherProvider_IsReportedAsNoComparisonProvider()
    {
        var source = Substitute.For<IHistoricalDataProvider>();
        source.Name.Returns("stooq");
        var validator = new CrossProviderValidator([source], (symbol, _, _) => Task.FromResult(symbol), Log.Logger);

        var result = await Validate(validator);

        result.Status.Should().Be(ProviderCrossValidationStatus.NoComparisonProvider);
        result.ComparisonProviderId.Should().BeNull();
        result.BarsCompared.Should().Be(0);
    }

    [Fact]
    public async Task EmptyComparison_IsReportedAsComparisonEmpty()
    {
        var validator = Create(null, comparison =>
        {
            comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(Array.Empty<HistoricalBar>());
            return comparison;
        });

        (await Validate(validator)).Status.Should().Be(ProviderCrossValidationStatus.ComparisonEmpty);
    }

    [Fact]
    public async Task FailedComparison_IsReportedAsComparisonFailed()
    {
        var validator = Create(null, comparison =>
        {
            comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .ThrowsAsync(new HttpRequestException("comparison unavailable"));
            return comparison;
        });

        var result = await Validate(validator);

        result.Status.Should().Be(ProviderCrossValidationStatus.ComparisonFailed);
        result.ComparisonProviderId.Should().Be("tiingo");
    }

    [Fact]
    public async Task NonOverlappingSessions_AreReportedAsNotCompared()
    {
        var validator = Create(null, comparison =>
        {
            comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(Bars("tiingo", 1m, offsetDays: 100));
            return comparison;
        });

        var result = await Validate(validator);

        result.Status.Should().Be(ProviderCrossValidationStatus.NotCompared);
        result.BarsCompared.Should().Be(0);
    }

    [Theory]
    [InlineData("SPY", HistoricalPriceBasis.SplitAdjusted)]
    [InlineData("SPY", HistoricalPriceBasis.Unknown)]
    [InlineData("QQQ", HistoricalPriceBasis.Raw)]
    public async Task IncompatibleBasisOrInstrument_IsNotEvidenceOfAgreement(string symbol, HistoricalPriceBasis basis)
    {
        var validator = Create(null, comparison =>
        {
            comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(Bars("tiingo", 1m, symbol, basis: basis));
            return comparison;
        });

        var result = await Validate(validator);

        result.Status.Should().Be(ProviderCrossValidationStatus.NotCompared);
        result.BarsCompared.Should().Be(0);
        result.Samples.Should().BeEmpty();
    }

    [Fact]
    public async Task AnObservedSource_IsNotComparedAgainstASimulatedProvider()
    {
        var validator = Create(null, comparison =>
        {
            comparison.IsSimulated.Returns(true);
            return comparison;
        });

        var result = await Validate(validator);

        result.Status.Should().Be(ProviderCrossValidationStatus.NoComparisonProvider);
    }

    [Fact]
    public async Task DuplicateSourceAndComparisonSessions_AreExcluded()
    {
        var primary = Bars("stooq", 1m);
        var secondary = Bars("tiingo", 1m);
        var validator = Create(new CrossProviderTolerancePolicy(BackfillBarsToCompare: null), comparison =>
        {
            comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
                .Returns(secondary.Append(secondary[1]).ToArray());
            return comparison;
        });

        var result = await validator.ValidateAsync(primary.Append(primary[0]).ToArray(), "SPY", null, null, "stooq", CancellationToken.None);

        result.Status.Should().Be(ProviderCrossValidationStatus.Agreed);
        result.BarsCompared.Should().Be(Sessions - 2);
    }

    [Fact]
    public async Task Samples_AreBoundedButDiscrepanciesAreCountedInFull()
    {
        var source = Substitute.For<IHistoricalDataProvider>();
        source.Name.Returns("stooq");
        var comparison = Substitute.For<IHistoricalDataProvider>();
        comparison.Name.Returns("tiingo");
        var sessions = ProviderCrossValidationResult.MaxSamples + 5;
        HistoricalBar[] Make(string provider, decimal close) => Enumerable.Range(0, sessions)
            .Select(i => new HistoricalBar("SPY", new DateOnly(2026, 1, 1).AddDays(i), close, close, close, close, 1, provider, i,
                PriceBasis: HistoricalPriceBasis.Raw))
            .ToArray();
        comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .Returns(Make("tiingo", 110m));
        var validator = new CrossProviderValidator([source, comparison], (symbol, _, _) => Task.FromResult(symbol), Log.Logger,
            () => new CrossProviderTolerancePolicy(BackfillBarsToCompare: null));

        var result = await validator.ValidateAsync(Make("stooq", 100m), "SPY", null, null, "stooq", CancellationToken.None);

        result.Discrepancies.Should().Be(sessions);
        result.Samples.Should().HaveCount(ProviderCrossValidationResult.MaxSamples);
    }

    [Fact]
    public async Task RefusedAdmission_SkipsTheComparisonWithoutCallingTheProvider()
    {
        var source = Substitute.For<IHistoricalDataProvider>();
        source.Name.Returns("stooq");
        var comparison = Substitute.For<IHistoricalDataProvider>();
        comparison.Name.Returns("tiingo");
        var validator = new CrossProviderValidator([source, comparison], (symbol, _, _) => Task.FromResult(symbol), Log.Logger,
            admitComparison: (_, _) => ValueTask.FromResult<IDisposable?>(null));

        var result = await Validate(validator);

        result.Status.Should().Be(ProviderCrossValidationStatus.ComparisonSkipped);
        _ = comparison.DidNotReceive().GetDailyBarsAsync(
            Arg.Any<string>(), Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailedComparison_IsFedBackAndTheLeaseIsReleased()
    {
        var failure = new HttpRequestException("429");
        var source = Substitute.For<IHistoricalDataProvider>();
        source.Name.Returns("stooq");
        var comparison = Substitute.For<IHistoricalDataProvider>();
        comparison.Name.Returns("tiingo");
        comparison.GetDailyBarsAsync("SPY", Arg.Any<DateOnly?>(), Arg.Any<DateOnly?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(failure);
        var lease = Substitute.For<IDisposable>();
        Exception? recorded = null;
        var validator = new CrossProviderValidator([source, comparison], (symbol, _, _) => Task.FromResult(symbol), Log.Logger,
            admitComparison: (_, _) => ValueTask.FromResult<IDisposable?>(lease),
            recordComparisonFailure: (_, ex) => recorded = ex);

        var result = await Validate(validator);

        result.Status.Should().Be(ProviderCrossValidationStatus.ComparisonFailed);
        recorded.Should().BeSameAs(failure);
        lease.Received(1).Dispose();
    }

    [Fact]
    public async Task UnsafeSymbol_IsWithheldFromTheResult()
    {
        var source = Substitute.For<IHistoricalDataProvider>();
        source.Name.Returns("stooq");
        var validator = new CrossProviderValidator([source], (symbol, _, _) => Task.FromResult(symbol), Log.Logger);

        var result = await Validate(validator, "sk-secretvalue");

        result.Symbol.Should().Be(CrossProviderValidator.WithheldSymbol);
    }
}
