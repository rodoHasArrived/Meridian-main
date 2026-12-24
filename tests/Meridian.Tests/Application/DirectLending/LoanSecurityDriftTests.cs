using System.Text.Json;
using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.DirectLending;
using Meridian.Contracts.SecurityMaster;
using Meridian.Instruments.AssetOperations;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>Loans compared with the Security Master securities they are linked to.</summary>
public sealed class LoanSecurityDriftTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Maturity = new(2030, 6, 30);
    private readonly InMemoryDirectLendingService _loans = new();
    private readonly Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService _securities =
        Substitute.For<Meridian.Contracts.SecurityMaster.ISecurityMasterQueryService>();
    private readonly IDirectLoanReferenceService _references = Substitute.For<IDirectLoanReferenceService>();

    [Fact]
    public async Task LoanLinkedToTheWrongSecurity_ListsEveryDifference_AndOnlyCurrencyBlocksPosting()
    {
        await LoanAsync("Alpine Term Loan B", Security("USD", "CorporateBond", new DateOnly(2029, 6, 30), 450m), CurrencyCode.EUR, 525m);
        await LoanAsync("Northwind Unitranche", Security("EUR", "DirectLoan", Maturity, 525m), CurrencyCode.EUR, 525m);

        var report = await ReadAsync();

        report.LoansCompared.Should().Be(2);
        report.LoansWithDifferences.Should().Be(1);
        report.LoansNotCompared.Should().Be(0);
        var loan = report.Loans.Should().ContainSingle().Subject;
        loan.FacilityName.Should().Be("Alpine Term Loan B");
        loan.Status.Should().Be("Differs");
        loan.Differences.Should().Equal(
            new LoanSecurityDifferenceDto("currency", "EUR", "USD", true),
            new LoanSecurityDifferenceDto("assetClass", "DirectLoan", "CorporateBond", false),
            new LoanSecurityDifferenceDto("maturity", "2030-06-30", "2029-06-30", false),
            new LoanSecurityDifferenceDto("spreadBps", "525", "450", false));
    }

    [Fact]
    public async Task UnlinkedMissingAndUnreadableLoans_AreNotCompared_NeverCountedAsAgreeing()
    {
        await LoanAsync("A unlinked", null, CurrencyCode.USD, 500m);
        await LoanAsync("B missing", Guid.NewGuid(), CurrencyCode.USD, 500m);
        var broken = Guid.NewGuid();
        _securities.GetByIdAsync(broken, Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException("Synthetic outage."));
        await LoanAsync("C unreadable", broken, CurrencyCode.USD, 500m);

        var report = await ReadAsync();

        report.LoansCompared.Should().Be(0);
        report.LoansNotCompared.Should().Be(3);
        report.Loans.Should().OnlyContain(loan => loan.Status == "NotCompared" && loan.Reason != null && loan.Differences.Count == 0);
    }

    [Fact]
    public async Task FieldsTheSecurityDoesNotState_AreNamed_NeverCountedAsAgreeing()
    {
        await LoanAsync("A no reference row", Security("USD", "DirectLoan", null, null, hasReference: false), CurrencyCode.USD, 500m);
        await LoanAsync("B no spread", Security("USD", "DirectLoan", Maturity, null), CurrencyCode.USD, 500m);
        await LoanAsync("C no maturity, other spread", Security("USD", "DirectLoan", null, 450m), CurrencyCode.USD, 500m);
        await LoanAsync("D agrees", Security("USD", "DirectLoan", Maturity, 500m), CurrencyCode.USD, 500m);

        var report = await ReadAsync();

        report.LoansCompared.Should().Be(2, "only C and D were compared far enough to say whether they agree");
        report.LoansWithDifferences.Should().Be(1);
        report.LoansNotCompared.Should().Be(2);
        report.Loans.Select(loan => (loan.FacilityName, loan.Status)).Should().Equal(
            ("A no reference row", "PartlyCompared"), ("B no spread", "PartlyCompared"), ("C no maturity, other spread", "Differs"));
        report.Loans[0].Reason.Should().Be("The security states no maturity or spread, so these were not compared.");
        report.Loans[1].Reason.Should().Be("The security states no spread, so this was not compared.");
        report.Loans[2].Reason.Should().Be("The security states no maturity, so this was not compared.");
        report.Loans[2].Differences.Should().ContainSingle().Which.Field.Should().Be("spreadBps");
    }

    [Theory]
    [InlineData(CurrencyCode.USD, "USD", null)]
    [InlineData(CurrencyCode.USD, " usd ", null)]
    [InlineData(CurrencyCode.USD, "", null)]
    [InlineData(CurrencyCode.EUR, "USD", "USD")]
    [InlineData(CurrencyCode.Other, "CHF", null)]
    [InlineData(CurrencyCode.Other, "GBP", "GBP")]
    public void Currency_ConflictsOnlyWhenBothSidesStateOne(CurrencyCode loan, string security, string? expected)
        => LoanSecurityDriftReader.ConflictingCurrency(loan, security).Should().Be(expected);

    private Task<LoanSecurityDriftReportDto> ReadAsync() => LoanSecurityDriftReader.ReadAsync(_loans, _securities, _references, Now);

    private Guid Security(string currency, string assetClass, DateOnly? maturity, decimal? spreadBps, bool hasReference = true)
    {
        var id = Guid.NewGuid();
        _securities.GetByIdAsync(id, Arg.Any<CancellationToken>()).Returns(new SecurityDetailDto(id, assetClass, SecurityStatusDto.Active,
            "Linked security", currency, JsonSerializer.SerializeToElement(new { }), JsonSerializer.SerializeToElement(new { }), [], [], 3, Now, null));
        _references.GetReferenceAsync(id, Arg.Any<CancellationToken>()).Returns(!hasReference ? null : new DirectLoanReferenceDto(id, "Linked security", currency,
            "Borrower", maturity, "SOFR", spreadBps, null, null, null, "LX123456", 3));
        return id;
    }

    private Task<LoanContractDetailDto> LoanAsync(string facility, Guid? securityId, CurrencyCode currency, decimal spreadBps)
        => _loans.CreateLoanAsync(new(Guid.NewGuid(), facility, new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), new DateOnly(2026, 6, 30),
            new DirectLendingTermsDto(new DateOnly(2026, 6, 30), Maturity, 5_000_000m, currency, RateTypeKind.Floating, null, "SOFR", spreadBps,
                null, null, DayCountBasis.Act360, PaymentFrequency.Quarterly, AmortizationType.Bullet, null, null, true, null,
                SecurityMasterReference: securityId is { } id
                    ? new DirectLendingSecurityMasterReferenceDto(id, "LX123456", "steward", "approval-1", "ledger-map-1") : null)));
}
