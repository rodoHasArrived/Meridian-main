using FluentAssertions;
using Meridian.Contracts.Integrations;

namespace Meridian.Tests.Contracts;

public sealed class FinancialBalanceControlTests
{
    private static FinancialControlTotal Compare(decimal opening, decimal observed, params decimal[] amounts) =>
        FinancialBalanceControl.Compare(Guid.NewGuid(), "USD", new(2026, 1, 1), new(2026, 1, 31),
            opening, observed, amounts, Guid.NewGuid(), Guid.NewGuid());

    [Fact]
    public void ProviderSignAndSixPlaceVarianceAreExact()
    {
        var proof = Compare(2000m, 2010m, 12.111111m, -22.111112m);
        proof.Inflows.Should().Be(22.111112m);
        proof.Outflows.Should().Be(12.111111m);
        proof.ExpectedClosing.Should().Be(2010.000001m);
        proof.Variance.Should().Be(-0.000001m);
        proof.Verification.Should().Be(FinancialVerification.Variance);
        Compare(-50, -55, 5).Verification.Should().Be(FinancialVerification.Verified);
    }

    [Fact]
    public void CannotRoundIntoAnAccidentalMatch()
    {
        Assert.Throws<InvalidDataException>(() => Compare(0, 0, 0.0000001m));
        var batch = Enumerable.Repeat(999999999999999999m, 80_000).Append(0.000001m).ToArray();
        Assert.Throws<InvalidDataException>(() => Compare(0, 0, batch));
    }
}
