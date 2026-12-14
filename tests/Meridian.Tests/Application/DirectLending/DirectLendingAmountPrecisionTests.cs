using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>
/// The scale a direct-lending command amount may carry: the currency's minor units, capped at the
/// two decimals the numeric(24,2) projection columns retain. Expectations are the ISO 4217 minor
/// units, not values read back from the production table.
/// </summary>
public sealed class DirectLendingAmountPrecisionTests
{
    [Theory]
    [InlineData(CurrencyCode.USD, 2)]
    [InlineData(CurrencyCode.EUR, 2)]
    [InlineData(CurrencyCode.GBP, 2)]
    [InlineData(CurrencyCode.JPY, 0)]
    [InlineData(CurrencyCode.Other, 2)]
    public void AllowedScale_IsTheMinorUnitCappedAtTheStoredScale(CurrencyCode currency, int expected)
        => DirectLendingAmountPrecision.AllowedScale(currency).Should().Be(expected);

    [Theory]
    [InlineData("1000.01", CurrencyCode.USD)]
    [InlineData("1000.10", CurrencyCode.USD)]
    [InlineData("1000.000", CurrencyCode.USD)]
    [InlineData("150000000", CurrencyCode.JPY)]
    [InlineData("150000000.00", CurrencyCode.JPY)]
    [InlineData("0.01", CurrencyCode.Other)]
    public void Validate_AcceptsAmountsThatAreAlreadyExact(string amount, CurrencyCode currency)
        => DirectLendingAmountPrecision.Validate(Parse(amount), currency, "Amount").Should().BeNull();

    [Theory]
    [InlineData("1000.005", CurrencyCode.USD)]
    [InlineData("0.001", CurrencyCode.EUR)]
    [InlineData("1000.5", CurrencyCode.JPY)]
    [InlineData("1000.125", CurrencyCode.Other)]
    public void Validate_RefusesAmountsTheStoreWouldRound(string amount, CurrencyCode currency)
    {
        var message = DirectLendingAmountPrecision.Validate(Parse(amount), currency, "Drawdown amount");
        message.Should().NotBeNull();
        message.Should().Contain("Drawdown amount").And.Contain(amount);
    }

    [Fact]
    public void ValidateTerms_RefusesAFractionalYenCommitment()
    {
        var error = DirectLendingServiceSupport.ValidateTerms(Terms(CurrencyCode.JPY, 150_000_000.5m));
        error.Should().NotBeNull();
        error!.Code.Should().Be(DirectLendingErrorCode.Validation);
        DirectLendingServiceSupport.ValidateTerms(Terms(CurrencyCode.JPY, 150_000_000m)).Should().BeNull();
    }

    private static decimal Parse(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    private static DirectLendingTermsDto Terms(CurrencyCode currency, decimal commitment) =>
        new(
            OriginationDate: new DateOnly(2026, 3, 22),
            MaturityDate: new DateOnly(2029, 3, 22),
            CommitmentAmount: commitment,
            BaseCurrency: currency,
            RateTypeKind: RateTypeKind.Fixed,
            FixedAnnualRate: 0.08m,
            InterestIndexName: null,
            SpreadBps: null,
            FloorRate: null,
            CapRate: null,
            DayCountBasis: DayCountBasis.Act360,
            PaymentFrequency: PaymentFrequency.Quarterly,
            AmortizationType: AmortizationType.InterestOnly,
            CommitmentFeeRate: 0.03m,
            DefaultRateSpreadBps: 200m,
            PrepaymentAllowed: true,
            CovenantsJson: null);
}
