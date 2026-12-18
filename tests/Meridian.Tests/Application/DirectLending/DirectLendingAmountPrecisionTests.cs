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

    [Theory]
    [InlineData(CurrencyCode.USD, "1000.005")]
    [InlineData(CurrencyCode.JPY, "1000.5")]
    public async Task InMemoryCommands_RejectCommitmentsTheDurablePathCannotStoreExactly(
        CurrencyCode currency, string invalidAmount)
    {
        var service = new InMemoryDirectLendingService();
        var valid = Terms(currency, 1000m);
        var invalid = valid with { CommitmentAmount = Parse(invalidAmount) };
        var request = new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), valid.OriginationDate, invalid);

        var create = () => service.CreateLoanAsync(request);
        var createError = await create.Should().ThrowAsync<DirectLendingCommandException>();
        createError.Which.Error.Should().Be(DirectLendingServiceSupport.ValidateCreateRequest(request));

        var loan = await service.CreateLoanAsync(request with { Terms = valid });
        var amend = () => service.AmendTermsAsync(loan.LoanId, new AmendLoanTermsRequest(invalid, "amend"));
        var amendError = await amend.Should().ThrowAsync<DirectLendingCommandException>();
        amendError.Which.Error.Should().Be(DirectLendingServiceSupport.ValidateTerms(invalid));
        (await service.GetLoanAsync(loan.LoanId))!.TermsVersions.Should().ContainSingle();
    }

    [Theory]
    [InlineData(CurrencyCode.USD, "0.005")]
    [InlineData(CurrencyCode.JPY, "0.5")]
    public async Task InMemoryServicing_RejectsAmountsTheDurablePathCannotStoreWithoutMutation(
        CurrencyCode currency, string invalidAmount)
    {
        var service = new InMemoryDirectLendingService();
        var terms = Terms(currency, 1000m);
        var date = terms.OriginationDate;
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, terms));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(100m, date, date, "draw"));
        var amount = Parse(invalidAmount);
        var before = await service.GetServicingStateAsync(loan.LoanId);
        var historyCount = (await service.GetHistoryAsync(loan.LoanId)).Count;

        Func<Task>[] commands =
        [
            () => service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(amount, date, date, "draw")),
            () => service.ApplyPrincipalPaymentAsync(loan.LoanId, new ApplyPrincipalPaymentRequest(amount, date, "principal")),
            () => service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(amount, date, null, "payment")),
            () => service.AssessFeeAsync(loan.LoanId, new AssessFeeRequest("fee", amount, date, null)),
            () => service.ApplyWriteOffAsync(loan.LoanId, new ApplyWriteOffRequest(amount, date, "write-off")),
            () => service.RestructureLoanAsync(loan.LoanId, new RestructureLoanRequest(
                RestructuringType.PrincipalHaircut, "restructure", date, HaircutAmount: amount))
        ];
        foreach (var command in commands)
        {
            var failure = await command.Should().ThrowAsync<DirectLendingCommandException>();
            failure.Which.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
            (await service.GetServicingStateAsync(loan.LoanId)).Should().BeEquivalentTo(before);
            (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(historyCount);
        }

        await service.ApplyMixedPaymentAsync(loan.LoanId, new ApplyMixedPaymentRequest(101m, date, null, "excess"));
        var withUnappliedCash = await service.GetServicingStateAsync(loan.LoanId);
        withUnappliedCash!.Balances.UnappliedCash.Should().Be(1m);
        historyCount = (await service.GetHistoryAsync(loan.LoanId)).Count;
        Func<Task>[] cashCommands =
        [
            () => service.ApplyUnappliedCashAsync(loan.LoanId, new ApplyUnappliedCashRequest(amount, date, null, "apply")),
            () => service.RefundUnappliedCashAsync(loan.LoanId, new RefundUnappliedCashRequest(amount, date, "refund"))
        ];
        foreach (var command in cashCommands)
        {
            var failure = await command.Should().ThrowAsync<DirectLendingCommandException>();
            failure.Which.Error.Code.Should().Be(DirectLendingErrorCode.Validation);
            (await service.GetServicingStateAsync(loan.LoanId)).Should().BeEquivalentTo(withUnappliedCash);
            (await service.GetHistoryAsync(loan.LoanId)).Should().HaveCount(historyCount);
        }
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
