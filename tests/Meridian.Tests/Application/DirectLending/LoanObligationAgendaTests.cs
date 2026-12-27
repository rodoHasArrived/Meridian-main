using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>
/// The book-wide debt-service agenda over synthetic per-loan obligation views. Expected values are
/// set by hand from the fixture amounts, not computed by the code under test.
/// </summary>
public sealed class LoanObligationAgendaTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 15);
    private static readonly DateTimeOffset GeneratedAt = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid UsdLoan = Guid.Parse("f3000000-0000-0000-0000-000000000001");
    private static readonly Guid EurLoan = Guid.Parse("f3000000-0000-0000-0000-000000000002");
    private static readonly Guid OverpaidLoan = Guid.Parse("f3000000-0000-0000-0000-000000000003");
    private static readonly Guid UnprojectedLoan = Guid.Parse("f3000000-0000-0000-0000-000000000004");
    private static readonly Guid FailedLoan = Guid.Parse("f3000000-0000-0000-0000-000000000005");

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 3)]
    [InlineData(30, 7)]
    public void DueSoonWindow_NeverExtendsBeyondReadHorizon(int horizon, int expected)
    {
        var agenda = LoanObligationAgendaReader.Compose(AsOf, horizon, 7, GeneratedAt, []);
        agenda.DueSoonDays.Should().Be(expected);
    }

    [Fact]
    public void PartialReceiptWithRepeatedIntake_StaysOutstandingAndPastDueOnTheAgenda()
    {
        var first = Cash(UsdLoan, 60m, new DateOnly(2026, 9, 30), "wire-60", CurrencyCode.USD);
        var reimport = first with { CashTransactionId = Guid.NewGuid(), RecordedAt = first.RecordedAt.AddMinutes(5) };
        var agenda = Compose(Read(UsdLoan, "Alpha", CurrencyCode.USD, [("Interest", new DateOnly(2026, 9, 30), 100m)], [first, reimport]));

        var item = agenda.Items.Should().ContainSingle().Subject;
        item.ExpectedAmount.Should().Be(100m);
        item.AttributedAmount.Should().Be(60m);
        item.OutstandingAmount.Should().Be(40m, "the repeated $60 intake discharges nothing a second time");
        item.FulfillmentStatus.Should().Be("Partial");
        item.Attention.Should().Be("PastDue");
        item.DaysPastDue.Should().Be(15);
        item.ReceiptCount.Should().Be(1);
        agenda.Loans.Single().PossibleDuplicateReceiptCount.Should().Be(1);
        agenda.Warnings.Should().Contain(warning => warning.Contains("repeated intake", StringComparison.Ordinal));
    }

    [Fact]
    public void Currencies_AreNeverCombined_AndOverpaymentStaysExplicit()
    {
        var agenda = Compose(
            Read(UsdLoan, "Alpha", CurrencyCode.USD, [("Interest", new DateOnly(2026, 9, 30), 100m)],
                [Cash(UsdLoan, 60m, new DateOnly(2026, 9, 30), "wire-60", CurrencyCode.USD)]),
            Read(OverpaidLoan, "Gamma", CurrencyCode.USD, [("Interest", new DateOnly(2026, 9, 30), 100m)],
                [Cash(OverpaidLoan, 110m, new DateOnly(2026, 9, 30), "wire-110", CurrencyCode.USD)]),
            Read(EurLoan, "Beta", CurrencyCode.EUR, [("Interest", new DateOnly(2026, 10, 20), 60m)], []));

        agenda.Totals.Should().HaveCount(2);
        var eur = agenda.Totals.Single(total => total.Currency == "EUR");
        eur.ExpectedAmount.Should().Be(60m);
        eur.OutstandingAmount.Should().Be(60m);
        eur.PastDueOutstandingAmount.Should().Be(0m);
        eur.LoanCount.Should().Be(1);
        var usd = agenda.Totals.Single(total => total.Currency == "USD");
        usd.LoanCount.Should().Be(2);
        usd.ObligationCount.Should().Be(2);
        usd.ExpectedAmount.Should().Be(200m);
        usd.AttributedAmount.Should().Be(160m, "the overpaid obligation is covered at 100, not 110");
        usd.OutstandingAmount.Should().Be(40m);
        usd.PastDueOutstandingAmount.Should().Be(40m);
        usd.ExcessAmount.Should().Be(10m, "the $10 beyond expected is kept explicit and is not used for the other loan's $40");

        agenda.Items.Single(item => item.LoanId == OverpaidLoan).Attention.Should().Be("Covered");
        agenda.Items.Single(item => item.LoanId == EurLoan).Attention.Should().Be("DueSoon", "€60 is outstanding and due in five days");
    }

    [Fact]
    public void UnreadableAndUnprojectedLoans_AreListedNotCountedAsZero()
    {
        var agenda = Compose(
            Read(UsdLoan, "Alpha", CurrencyCode.USD, [("Interest", new DateOnly(2026, 11, 30), 100m)], []),
            Read(UnprojectedLoan, "Delta", CurrencyCode.USD, [], [], projected: false),
            new LoanObligationAgendaReader.LoanRead(Summary(FailedLoan, "Epsilon", CurrencyCode.USD), null, Failed: true));

        agenda.Status.Should().Be("Partial");
        agenda.Loans.Single(loan => loan.LoanId == UnprojectedLoan).ViewStatus.Should().Be("Unavailable");
        agenda.Loans.Single(loan => loan.LoanId == FailedLoan).ViewStatus.Should().Be("ReadFailed");
        agenda.Items.Should().ContainSingle().Which.Attention.Should().Be("Scheduled");
        agenda.Totals.Should().ContainSingle().Which.LoanCount.Should().Be(1, "loans without established obligations add no zero rows");
        agenda.Warnings.Should().Contain(warning => warning.Contains("Delta", StringComparison.Ordinal) && warning.Contains("Epsilon", StringComparison.Ordinal));
    }

    [Fact]
    public void NoEstablishedObligations_IsUnavailable_AndAnEmptyBookIsCurrent()
    {
        Compose(Read(UnprojectedLoan, "Delta", CurrencyCode.USD, [], [], projected: false)).Status.Should().Be("Unavailable");
        var empty = Compose();
        empty.Status.Should().Be("Current");
        empty.Items.Should().BeEmpty();
    }

    [Fact]
    public void Items_AreDatedFirst_ThenByAttention_AndComposeIsDeterministic()
    {
        var reads = new[]
        {
            Read(UsdLoan, "Alpha", CurrencyCode.USD, [("Interest", new DateOnly(2026, 12, 31), 100m), ("Interest", new DateOnly(2026, 9, 30), 100m)], []),
            Read(EurLoan, "Beta", CurrencyCode.EUR, [("Interest", new DateOnly(2026, 10, 15), 60m)], [])
        };

        var agenda = LoanObligationAgendaReader.Compose(AsOf, 90, 7, GeneratedAt, reads);

        agenda.Items.Select(item => (item.DueDate, item.Attention)).Should().Equal(
            (new DateOnly(2026, 9, 30), "PastDue"),
            (new DateOnly(2026, 10, 15), "DueToday"),
            (new DateOnly(2026, 12, 31), "Scheduled"));
        LoanObligationAgendaReader.Compose(AsOf, 90, 7, GeneratedAt, reads)
            .Should().BeEquivalentTo(agenda, options => options.WithStrictOrdering(), "the agenda is a pure presentation of the same retained reads");
    }

    [Theory]
    [InlineData(-1, 7)]
    [InlineData(3661, 7)]
    [InlineData(90, -1)]
    [InlineData(90, 91)]
    public void OutOfRangeWindows_AreRejected(int horizonDays, int dueSoonDays)
    {
        var act = () => LoanObligationAgendaReader.Compose(AsOf, horizonDays, dueSoonDays, GeneratedAt, []);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    private static LoanObligationAgendaDto Compose(params LoanObligationAgendaReader.LoanRead[] reads) =>
        LoanObligationAgendaReader.Compose(AsOf, 90, 7, GeneratedAt, reads);

    private static LoanObligationAgendaReader.LoanRead Read(
        Guid loanId, string facility, CurrencyCode currency,
        IReadOnlyList<(string Type, DateOnly Due, decimal Amount)> flows, IReadOnlyList<CashTransactionDto> cash, bool projected = true)
    {
        var run = new ProjectionRunDto(Guid.NewGuid(), loanId, 1, 1, AsOf, null, null, "synthetic", "terms-v1", "synthetic-engine",
            ProjectionRunStatus.Completed, null, GeneratedAt.AddDays(-60));
        var projectedFlows = flows.Select((flow, index) => new ProjectedCashFlowDto(Guid.NewGuid(), run.ProjectionRunId, loanId, index + 1,
            flow.Type, flow.Due, null, null, flow.Amount, currency, null, null, null, run.GeneratedAt)).ToArray();
        var view = LoanCashReconciliation.BuildFulfillment(new LoanCashReconciliation.FulfillmentInputs(
            loanId, facility, AsOf, 90, GeneratedAt, currency, projected ? [run] : [],
            projected ? new Dictionary<Guid, IReadOnlyList<ProjectedCashFlowDto>> { [run.ProjectionRunId] = projectedFlows } : [],
            cash, [], []));
        return new(Summary(loanId, facility, currency), view, Failed: false);
    }

    private static LoanSummaryDto Summary(Guid loanId, string facility, CurrencyCode currency) =>
        new(loanId, facility, Guid.Empty, "Synthetic Borrower", LoanStatus.Active, currency, 1_000m, 1_000m, 0m, 0m, 0m,
            new DateOnly(2026, 1, 1), new DateOnly(2029, 1, 1), null, null);

    private static CashTransactionDto Cash(Guid loanId, decimal amount, DateOnly settled, string externalRef, CurrencyCode currency) =>
        new(Guid.NewGuid(), loanId, "InterestPayment", settled, settled, settled, amount, currency, externalRef, Guid.NewGuid(),
            new DateTimeOffset(settled.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), false);
}
