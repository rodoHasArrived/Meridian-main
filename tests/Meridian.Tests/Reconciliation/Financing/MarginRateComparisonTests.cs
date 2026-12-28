using FluentAssertions;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.FinancialOperations.Reconciliation.Financing;

namespace Meridian.Tests.Reconciliation.Financing;

public sealed class MarginRateComparisonTests
{
    private static readonly DateOnly First = new(2026, 12, 14);
    private static readonly DateOnly Today = First.AddDays(3);
    private static readonly DateTimeOffset Start = new(2026, 12, 14, 19, 0, 0, TimeSpan.Zero);
    private static readonly MarginRateComparisonRequest Request = new(
        Guid.NewGuid(), Guid.NewGuid(), Today, "version", First, First.AddDays(1), true, true);
    private static readonly MarginInterestChargeDto Charge = new("version", "debit", "-1.50", Start.AddDays(3), Start.AddDays(3), "import");
    private static readonly MarginLoanDayDto Day = new(First, 12_000m, "USD", Start, 1, true, [], true);
    private static readonly MarginLoanAccountHistoryDto Account = new(
        Request.FundAccountId, "alpaca", "A", "live", First, First.AddDays(1), 2, 2, 2, 0, false, true, 0,
        [Day, Day with { Date = First.AddDays(1), Loan = 6_000m, ReportedAt = Start.AddDays(1) }], Request.LinkId);
    private static readonly SecurityRateObservationDto Opening = new("nyfed", "SOFRINDEX", 1m, "1", SecurityRateUnit.IndexLevel,
        "Index level", First, null, null, null, Start.AddDays(3), "Unchanged", SecurityRateObservationKind.ObservedFixing, "USD");
    private static readonly SecurityRateObservationDto Closing = Opening with { ObservationDate = First.AddDays(2), Value = 1.00025m };

    [Fact]
    public void UsesTheTwoExactIndexBoundariesAndVariablePrincipalWithoutRoundingIntermediateAmounts()
    {
        var result = MarginRateComparison.Compare(Request, Account, Charge, Today, [Closing, Opening])!;
        result.LoanDaysUsd.Should().Be("18000");
        result.AnnualizedChargePercent.Should().Be("3.000000");
        result.CompoundedSofrPercent.Should().Be("4.500000");
        result.DifferenceBasisPoints.Should().Be("-150.0000");
        result.DailyReports.Should().Equal(Account.Days);
        result.Closing.Date.Should().Be(Request.LastDay.AddDays(1));
        result.Charge.Should().Be(Charge);
    }

    [Fact]
    public void RetainsTinyAmountsAndVeryLargePrincipalWithoutDecimalOverflow()
    {
        var huge = Account with { Days = Account.Days.Select(day => day with { Loan = decimal.MaxValue }).ToArray() };
        var compared = MarginRateComparison.Compare(Request, huge, Charge with { SignedAmount = "-" + decimal.MaxValue }, Today, [Opening, Closing])!;
        compared.LoanDaysUsd.Should().Be("158456325028528675187087900670");
        compared.AnnualizedChargePercent.Should().Be("18000.000000");
        var tiny = Account with { Days = Account.Days.Select(day => day with { Loan = 0.0000000000000000000000000001m }).ToArray() };
        MarginRateComparison.Compare(Request, tiny, Charge, Today, [Opening, Closing])!.LoanDaysUsd
            .Should().Be("0.0000000000000000000000000002");
    }

    [Fact]
    public void RefusesGapsUnreadableDaysShortExposureCurrencyChangesZeroLoansAndDifferentLinks()
    {
        var unusable = new[]
        {
            Account with { HistoryReadable = false }, Account with { UnreadableLineCount = 1 },
            Account with { Days = [Day] }, Account with { Days = [Day, Day] }, Account with { LinkId = Guid.NewGuid() },
            Account with { Environment = "paper" }, Account with { FundAccountId = Guid.NewGuid() },
            Account with { Days = Account.Days.Select(day => day with { Loan = 0m }).ToArray() }
        };
        foreach (var account in unusable)
            MarginRateComparison.Compare(Request, account, Charge, Today, [Opening, Closing]).Should().BeNull();
        foreach (var day in new[] { Day with { Loan = null }, Day with { IsComplete = false },
            Day with { CompleteUsdLoanBasis = false }, Day with { Loan = -1m }, Day with { Currency = "CAD" },
            Day with { ReportCount = 0 }, Day with { ReportedAt = Start.AddDays(1) } })
            MarginRateComparison.Refusal(Request, Account with { Days = [day, Account.Days[1]] }, Charge, Today).Should().NotBeNull();
    }

    [Fact]
    public void NoUnconfirmedPeriodCreditOrStaleVersionCanBeCompared()
    {
        foreach (var request in new[] { Request with { ConfirmLiveStatementAccount = false },
            Request with { ConfirmPeriodAndAct360 = false }, Request with { LastDay = Today },
            Request with { ChargedOn = First }, Request with { FirstDay = Today.AddDays(-400) } })
            MarginRateComparison.Refusal(request, Account, Charge, Today).Should().NotBeNull();
        foreach (var charge in new[] { Charge with { SignedAmount = "0" }, Charge with { SignedAmount = "1" },
            Charge with { Version = "older" }, Charge with { ChargedAtUtc = Start } })
            MarginRateComparison.Refusal(Request, Account, charge, Today).Should().NotBeNull();
    }

    [Fact]
    public void DeclinesMissingRepeatedUndatedAndWrongUnitEvidence()
    {
        foreach (var closing in new[] { Opening, Closing with { ObservationDate = First.AddDays(1) },
            Closing with { Unit = SecurityRateUnit.Percent }, Closing with { RetrievedAt = default },
            Closing with { Currency = "CAD" }, Closing with { Value = 0m }, Closing with { SeriesId = "SOFR" },
            Closing with { Provider = "another" }, Closing with { Kind = SecurityRateObservationKind.Assumption } })
            MarginRateComparison.Compare(Request, Account, Charge, Today, [Opening, closing]).Should().BeNull();
        MarginRateComparison.Compare(Request, Account, Charge, Today, [Opening, Closing, Closing]).Should().BeNull();
        MarginRateComparison.Compare(Request, Account, Charge, Today, [Opening]).Should().BeNull();
    }
}
