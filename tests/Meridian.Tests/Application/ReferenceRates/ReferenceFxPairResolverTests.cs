using FluentAssertions;
using Meridian.Application.ReferenceRates;
using Meridian.Contracts.ReferenceRates;

namespace Meridian.Tests.Application.ReferenceRates;

/// <summary>
/// Expected rates were computed separately with 40-digit decimal arithmetic and banker's rounding to
/// ten places: 1 / 1.0894 = 0.9179364788; 1.0894 / 0.8349 = 1.3048269254; 0.8349 / 1.0894 = 0.7663851661.
/// </summary>
[Trait("Category", "Unit")]
public sealed class ReferenceFxPairResolverTests
{
    private static readonly DateOnly Friday = new(2026, 11, 27);
    private static readonly DateOnly Monday = new(2026, 11, 30);

    private static ReferenceFxFixingBatch Batch(params (string Currency, DateOnly Date, decimal Rate)[] fixings) => new(
        "ecb", "EUR", Monday.AddDays(-10), Monday,
        fixings.Select(static f => new ReferenceFxFixingDto("ecb", "EUR", f.Currency, f.Date, f.Rate,
            f.Rate.ToString(System.Globalization.CultureInfo.InvariantCulture), $"EXR.D.{f.Currency}.EUR.SP00.A", null)).ToArray(),
        0, new DateTimeOffset(2026, 12, 7, 15, 0, 0, TimeSpan.Zero), new string('a', 64));

    private static readonly ReferenceFxFixingBatch Fixings = Batch(
        ("USD", Friday, 1.0957m), ("GBP", Friday, 0.83504m), ("USD", Monday, 1.0894m), ("GBP", Monday, 0.8349m), ("USD", Monday.AddDays(1), 2m));

    [Fact]
    public void FromTheBaseCurrency_IsThePublisherFixingUnchanged()
    {
        var result = ReferenceFxPairResolver.Resolve(Fixings, "EUR", "USD", Monday);

        result.Status.Should().Be(ReferenceFxResolutionStatus.Resolved);
        result.Method.Should().Be(ReferenceFxResolutionMethod.Direct);
        result.Rate.Should().Be(1.0894m);
        result.RoundedToDecimals.Should().BeNull();
        result.FixingDate.Should().Be(Monday);
        result.Evidence.Should().Contain("ECB reference rate of 2026-11-30: 1 EUR = 1.0894 USD").And.Contain(new string('a', 64));
    }

    [Fact]
    public void IntoTheBaseCurrency_IsTheRoundedReciprocal()
    {
        var result = ReferenceFxPairResolver.Resolve(Fixings, "usd", "eur", Monday);

        result.Method.Should().Be(ReferenceFxResolutionMethod.Inverse);
        result.Rate.Should().Be(0.9179364788m);
        result.RateText.Should().Be("0.9179364788");
        result.RoundedToDecimals.Should().Be(10);
    }

    [Fact]
    public void BetweenTwoOtherCurrencies_UsesBothFixingsOfTheSameDate()
    {
        var gbpUsd = ReferenceFxPairResolver.Resolve(Fixings, "GBP", "USD", Monday);
        var usdGbp = ReferenceFxPairResolver.Resolve(Fixings, "USD", "GBP", Monday);

        gbpUsd.Method.Should().Be(ReferenceFxResolutionMethod.Cross);
        gbpUsd.Rate.Should().Be(1.3048269254m);
        gbpUsd.Legs.Should().OnlyContain(static leg => leg.FixingDate == Monday).And.HaveCount(2);
        usdGbp.Rate.Should().Be(0.7663851661m);
    }

    [Fact]
    public void AWeekend_HasNoRate_AndNamesTheLastCompleteFixingDate()
    {
        var result = ReferenceFxPairResolver.Resolve(Fixings, "GBP", "USD", new DateOnly(2026, 11, 29));

        result.Status.Should().Be(ReferenceFxResolutionStatus.NoFixingOnDate);
        result.Rate.Should().BeNull();
        result.FixingDate.Should().BeNull();
        result.NearestEarlierFixingDate.Should().Be(Friday);
        result.Message.Should().Contain("2026-11-27");
    }

    [Fact]
    public void ADateWhereOnlyOneLegWasFixed_IsNotCompletedFromAnotherDate()
    {
        var batch = Batch(("USD", Friday, 1.0957m), ("GBP", Friday, 0.83504m), ("USD", Monday, 1.0894m));

        var result = ReferenceFxPairResolver.Resolve(batch, "GBP", "USD", Monday);

        result.Status.Should().Be(ReferenceFxResolutionStatus.NoFixingOnDate);
        result.Rate.Should().BeNull();
        result.NearestEarlierFixingDate.Should().Be(Friday);
    }

    [Fact]
    public void ACurrencyThePublisherDoesNotFix_IsReportedAsNotPublished()
    {
        var result = ReferenceFxPairResolver.Resolve(Fixings, "ARS", "USD", Monday);

        result.Status.Should().Be(ReferenceFxResolutionStatus.CurrencyNotPublished);
        result.Rate.Should().BeNull();
        result.Message.Should().Contain("ARS");
    }

    [Fact]
    public async Task TheSameCurrency_NeedsNoRateAndNoRequest()
    {
        var source = new CountingSource();

        var result = await ReferenceFxPairResolver.ResolveAsync(source, "USD", "usd", Monday);

        result.Status.Should().Be(ReferenceFxResolutionStatus.SameCurrency);
        result.Rate.Should().BeNull();
        source.Calls.Should().Be(0);
    }

    [Fact]
    public async Task ResolveAsync_AsksOnlyForTheNeededCurrenciesOverTheLookBack()
    {
        var source = new CountingSource();

        var result = await ReferenceFxPairResolver.ResolveAsync(source, "GBP", "EUR", Monday);

        source.Requested.Should().Equal("GBP");
        source.From.Should().Be(Monday.AddDays(-ReferenceFxPairResolver.LookBackDays));
        source.To.Should().Be(Monday);
        result.Status.Should().Be(ReferenceFxResolutionStatus.CurrencyNotPublished);
    }

    [Fact]
    public void PublisherThatMixesDirections_IsCombinedByEachFixingsOwnSides()
    {
        // 1 EUR = 0.8349 GBP and 1 USD = 0.9 EUR: 1 USD = 0.9 * 0.8349 GBP.
        var mixed = Fixings with
        {
            Fixings = [Fixings.Fixings.Single(static f => f.QuoteCurrency == "GBP" && f.FixingDate == Monday),
                new ReferenceFxFixingDto("ecb", "USD", "EUR", Monday, 0.9m, "0.9", "k", null)]
        };

        ReferenceFxPairResolver.Resolve(mixed, "USD", "GBP", Monday).Rate.Should().Be(0.75141m);
    }

    private sealed class CountingSource : IReferenceFxFixingSource
    {
        public int Calls { get; private set; }
        public IReadOnlyCollection<string> Requested { get; private set; } = [];
        public DateOnly From { get; private set; }
        public DateOnly To { get; private set; }
        public string Name => "ecb";
        public string DisplayName => "Synthetic";
        public string BaseCurrency => "EUR";

        public Task<ReferenceFxFixingBatch> GetFixingsAsync(IReadOnlyCollection<string> quoteCurrencies, DateOnly from, DateOnly to, CancellationToken ct = default)
        {
            Calls++;
            Requested = quoteCurrencies;
            From = from;
            To = to;
            return Task.FromResult(new ReferenceFxFixingBatch("ecb", "EUR", from, to, [], 0, DateTimeOffset.UnixEpoch, new string('b', 64)));
        }
    }
}
