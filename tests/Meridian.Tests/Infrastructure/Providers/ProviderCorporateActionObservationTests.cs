using FluentAssertions;
using Meridian.Infrastructure.Adapters.Core;

namespace Meridian.Tests.Infrastructure.Providers;

[Trait("Category", "Unit")]
public sealed class ProviderCorporateActionObservationTests
{
    [Theory]
    [InlineData(null, CorporateActionObservationState.Missing, null)]
    [InlineData("1", CorporateActionObservationState.Neutral, null)]
    [InlineData("0", CorporateActionObservationState.Invalid, null)]
    [InlineData("-2", CorporateActionObservationState.Invalid, null)]
    [InlineData("2", CorporateActionObservationState.Declared, "2")]
    [InlineData("0.125", CorporateActionObservationState.Declared, "0.125")]
    public void SplitFactor(string? factor, CorporateActionObservationState state, string? value)
        => ProviderCorporateActionObservation.ClassifySplitFactor(Parse(factor))
            .Should().Be(new CorporateActionObservation(state, Parse(value)));

    [Theory]
    [InlineData(null, null, CorporateActionObservationState.Missing, null)]
    [InlineData("4", null, CorporateActionObservationState.Invalid, null)]
    [InlineData("2", "0", CorporateActionObservationState.Invalid, null)]
    [InlineData("-1", "2", CorporateActionObservationState.Invalid, null)]
    [InlineData("3", "3", CorporateActionObservationState.Neutral, null)]
    [InlineData("4", "1", CorporateActionObservationState.Declared, "4")]
    [InlineData("1", "8", CorporateActionObservationState.Declared, "0.125")]
    public void SplitRatio(string? numerator, string? denominator, CorporateActionObservationState state, string? value)
        => ProviderCorporateActionObservation.ClassifySplitRatio(Parse(numerator), Parse(denominator))
            .Should().Be(new CorporateActionObservation(state, Parse(value)));

    [Theory]
    [InlineData(null, CorporateActionObservationState.Missing, null)]
    [InlineData("0", CorporateActionObservationState.Neutral, null)]
    [InlineData("-0.01", CorporateActionObservationState.Invalid, null)]
    [InlineData("0.24", CorporateActionObservationState.Declared, "0.24")]
    public void CashDividend(string? amount, CorporateActionObservationState state, string? value)
        => ProviderCorporateActionObservation.ClassifyCashDividend(Parse(amount))
            .Should().Be(new CorporateActionObservation(state, Parse(value)));

    private static decimal? Parse(string? value)
        => value is null ? null : decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
}
