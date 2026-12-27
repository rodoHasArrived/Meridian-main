using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>
/// #4594 moved the debt-service agenda from loan-by-loan reads to grouped reads. The grouped
/// contract says both give the same evidence, so the same retained book must produce the same
/// agenda either way, with the same money on it. The book is synthetic and every expected figure is
/// set by hand from the fixture amounts:
/// <list type="bullet">
/// <item>Alder Senior Term (USD): terms amended to v2. Current run expects $100 interest on 30 Sep and
/// $120 on 20 Oct; the superseded v1 run also expected $95 on 30 Nov, which v2 retired. A $60 wire
/// settled on 30 Sep. The latest reconciliation ran against the v1 run and left one open exception.</item>
/// <item>Birch Unitranche (EUR): €60 interest due 20 Oct, nothing received.</item>
/// <item>Cedar Bridge (USD): booked but never projected.</item>
/// <item>Dogwood Mezzanine (USD): listed in the portfolio summary but no longer retained.</item>
/// </list>
/// </summary>
public sealed class LoanObligationAgendaGroupedReadParityTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 15);
    private static readonly DateTimeOffset GeneratedAt = new(2026, 10, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly Guid Alder = Guid.Parse("f4000000-0000-0000-0000-00000000000a");
    private static readonly Guid Birch = Guid.Parse("f4000000-0000-0000-0000-00000000000b");
    private static readonly Guid Cedar = Guid.Parse("f4000000-0000-0000-0000-00000000000c");
    private static readonly Guid Dogwood = Guid.Parse("f4000000-0000-0000-0000-00000000000d");

    private static readonly Guid AlderPriorRun = Guid.Parse("a1000000-0000-0000-0000-000000000001");
    private static readonly Guid AlderCurrentRun = Guid.Parse("a1000000-0000-0000-0000-000000000002");
    private static readonly Guid BirchRun = Guid.Parse("b1000000-0000-0000-0000-000000000001");
    private static readonly Guid AlderOlderRecon = Guid.Parse("a2000000-0000-0000-0000-000000000001");
    private static readonly Guid AlderLatestRecon = Guid.Parse("a2000000-0000-0000-0000-000000000002");

    private readonly SyntheticBook _book = new();

    [Fact]
    public async Task GroupedAndLoanByLoanReads_OfTheSameBook_GiveTheSameAgendaAndTheSameMoney()
    {
        var oneByOne = _book.LoanByLoanService();
        var grouped = _book.GroupedService();

        var fromLoans = await ReadAsync(oneByOne);
        var fromGroups = await ReadAsync(grouped);

        fromGroups.Should().BeEquivalentTo(fromLoans, options => options.WithStrictOrdering(),
            "grouped reads are an optimization and must not change what an operator sees");
        await grouped.DidNotReceive().GetLoanAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await grouped.DidNotReceive().GetProjectedCashFlowsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());

        // The figures themselves, set by hand from the fixture.
        fromGroups.Items.Select(static item => (item.FacilityName, item.DueDate, item.ExpectedAmount, item.OutstandingAmount, item.Attention))
            .Should().Equal(
                ("Alder Senior Term", new DateOnly(2026, 9, 30), 100m, 40m, "PastDue"),
                ("Alder Senior Term", new DateOnly(2026, 10, 20), 120m, 120m, "DueSoon"),
                ("Birch Unitranche", new DateOnly(2026, 10, 20), 60m, 60m, "DueSoon"));

        var usd = fromGroups.Totals.Single(static total => total.Currency == "USD");
        usd.LoanCount.Should().Be(1, "Cedar and Dogwood have no established obligations and add no zero rows");
        usd.ExpectedAmount.Should().Be(220m);
        usd.AttributedAmount.Should().Be(60m);
        usd.OutstandingAmount.Should().Be(160m);
        usd.PastDueOutstandingAmount.Should().Be(40m);
        var eur = fromGroups.Totals.Single(static total => total.Currency == "EUR");
        eur.ExpectedAmount.Should().Be(60m);
        eur.OutstandingAmount.Should().Be(60m, "euros are never netted against the dollar receipt");

        var alder = fromGroups.Loans.Single(static loan => loan.LoanId == Alder);
        alder.Basis!.ProjectionRunId.Should().Be(AlderCurrentRun);
        alder.Basis.LoanTermsVersion.Should().Be(2);
        alder.RetiredObligationCount.Should().Be(1, "v2 retired the $95 November coupon the v1 run expected");
        alder.Reconciliation!.ReconciliationRunId.Should().Be(AlderLatestRecon);
        alder.Reconciliation.UsesCurrentProjection.Should().BeFalse("the latest reconciliation ran against the superseded v1 run");
        alder.Reconciliation.OpenExceptionCount.Should().Be(1, "the resolved exception and another loan's exception do not count");
        alder.Warnings.Should().Contain(static warning => warning.Contains("different projection run", StringComparison.Ordinal));

        fromGroups.Loans.Single(static loan => loan.LoanId == Cedar).ViewStatus.Should().Be("Unavailable");
        var dogwood = fromGroups.Loans.Single(static loan => loan.LoanId == Dogwood);
        dogwood.ViewStatus.Should().Be("Unavailable", "a loan that is no longer retained is missing, not unreadable");
        dogwood.StatusDetail.Should().Contain("not found");
        fromGroups.Status.Should().Be("Partial");
        fromGroups.Warnings.Should().Contain(static warning =>
            warning.Contains("Cedar Bridge", StringComparison.Ordinal) && warning.Contains("Dogwood Mezzanine", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GroupReadOutage_IsReadAgainLoanByLoan_WithTheSameFiguresAndNoLoanMarkedFailed()
    {
        var expected = await ReadAsync(_book.LoanByLoanService());
        var grouped = _book.GroupedService();
        ((IDirectLendingBookEvidenceReader)grouped)
            .ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("synthetic: evidence store connection reset"));
        _book.ConfigureLoanByLoan(grouped);

        var agenda = await ReadAsync(grouped);

        agenda.Should().BeEquivalentTo(expected, options => options.WithStrictOrdering());
        agenda.Loans.Should().NotContain(static loan => loan.ViewStatus == "ReadFailed",
            "every loan was readable on its own; only the shared read failed");
        await grouped.Received(1).GetLoanAsync(Alder, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LoanListedTwiceInThePortfolioSummary_IsRequestedOnceAndItsMoneyIsNotDoubled()
    {
        _book.ListAlderTwice = true;
        var grouped = _book.GroupedService();

        var agenda = await ReadAsync(grouped);

        agenda.Loans.Count(static loan => loan.LoanId == Alder).Should().Be(1);
        agenda.Items.Count(static item => item.LoanId == Alder).Should().Be(2);
        agenda.Totals.Single(static total => total.Currency == "USD").ExpectedAmount.Should().Be(220m, "not 440");
        await ((IDirectLendingBookEvidenceReader)grouped).Received(1).ReadObligationEvidenceAsync(
            Arg.Is<IReadOnlyCollection<Guid>>(static ids => ids.Count(id => id == Alder) == 1 && ids.Count == 4),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancellationDuringTheLoanByLoanFallback_StopsTheReadInsteadOfMarkingTheLoanFailed()
    {
        var grouped = _book.GroupedService();
        ((IDirectLendingBookEvidenceReader)grouped)
            .ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new IOException("synthetic"));
        _book.ConfigureLoanByLoan(grouped);
        grouped.GetLoanAsync(Alder, Arg.Any<CancellationToken>()).ThrowsAsync(new OperationCanceledException("operator closed the screen"));

        var read = () => ReadAsync(grouped);

        await read.Should().ThrowAsync<OperationCanceledException>(
            "a cancelled read must not be published as an agenda with Alder shown as ReadFailed");
    }

    [Fact]
    public async Task CancelledToken_StopsAfterTheGroupReadWithoutComposingAnAgenda()
    {
        using var cancellation = new CancellationTokenSource();
        var grouped = _book.GroupedService();
        ((IDirectLendingBookEvidenceReader)grouped)
            .ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                cancellation.Cancel();
                return _book.Evidence(call.Arg<IReadOnlyCollection<Guid>>());
            });

        var read = () => LoanObligationAgendaReader.ReadAsync(grouped, AsOf, 90, 7, GeneratedAt, cancellation.Token);

        await read.Should().ThrowAsync<OperationCanceledException>();
    }

    private static Task<LoanObligationAgendaDto> ReadAsync(IDirectLendingService service) =>
        LoanObligationAgendaReader.ReadAsync(service, AsOf, 90, 7, GeneratedAt);

    /// <summary>One retained book, served either loan by loan or in groups.</summary>
    private sealed class SyntheticBook
    {
        private readonly Dictionary<Guid, LoanContractDetailDto> _contracts;
        private readonly Dictionary<Guid, ProjectionRunDto[]> _projectionRuns;
        private readonly Dictionary<Guid, ProjectedCashFlowDto[]> _flowsByRun;
        private readonly Dictionary<Guid, CashTransactionDto[]> _cash;
        private readonly Dictionary<Guid, ReconciliationRunDto[]> _reconciliationRuns;
        private readonly Dictionary<Guid, ReconciliationResultDto[]> _resultsByRun;
        private readonly ReconciliationExceptionDto[] _exceptions;

        public bool ListAlderTwice { get; set; }

        public SyntheticBook()
        {
            _contracts = new()
            {
                [Alder] = Contract(Alder, "Alder Senior Term", CurrencyCode.USD, termsVersion: 2),
                [Birch] = Contract(Birch, "Birch Unitranche", CurrencyCode.EUR, termsVersion: 1),
                [Cedar] = Contract(Cedar, "Cedar Bridge", CurrencyCode.USD, termsVersion: 1)
                // Dogwood is not retained.
            };

            var alderPrior = Run(AlderPriorRun, Alder, 1, "alder-terms-v1", ProjectionRunStatus.Superseded, GeneratedAt.AddDays(-90));
            var alderCurrent = Run(AlderCurrentRun, Alder, 2, "alder-terms-v2", ProjectionRunStatus.Completed, GeneratedAt.AddDays(-20)) with
            {
                SupersedesProjectionRunId = AlderPriorRun
            };
            var birch = Run(BirchRun, Birch, 1, "birch-terms-v1", ProjectionRunStatus.Completed, GeneratedAt.AddDays(-30));
            _projectionRuns = new()
            {
                [Alder] = [alderPrior, alderCurrent],
                [Birch] = [birch],
                [Cedar] = []
            };
            _flowsByRun = new()
            {
                [AlderPriorRun] =
                [
                    Flow(alderPrior, 1, new DateOnly(2026, 9, 30), 100m, CurrencyCode.USD),
                    Flow(alderPrior, 2, new DateOnly(2026, 11, 30), 95m, CurrencyCode.USD)
                ],
                [AlderCurrentRun] =
                [
                    Flow(alderCurrent, 1, new DateOnly(2026, 9, 30), 100m, CurrencyCode.USD),
                    Flow(alderCurrent, 2, new DateOnly(2026, 10, 20), 120m, CurrencyCode.USD)
                ],
                [BirchRun] = [Flow(birch, 1, new DateOnly(2026, 10, 20), 60m, CurrencyCode.EUR)]
            };
            _cash = new()
            {
                [Alder] =
                [
                    new(Guid.Parse("a3000000-0000-0000-0000-000000000001"), Alder, "InterestPayment",
                        new DateOnly(2026, 9, 30), new DateOnly(2026, 9, 30), new DateOnly(2026, 9, 30), 60m, CurrencyCode.USD,
                        "wire-alder-60", Guid.Parse("a3000000-0000-0000-0000-0000000000e1"),
                        new DateTimeOffset(2026, 9, 30, 18, 0, 0, TimeSpan.Zero), IsVoided: false)
                ],
                [Birch] = [],
                [Cedar] = []
            };

            var olderRecon = new ReconciliationRunDto(AlderOlderRecon, Alder, AlderPriorRun,
                new DateTimeOffset(2026, 8, 31, 9, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 8, 31, 9, 5, 0, TimeSpan.Zero), "Completed");
            var latestRecon = new ReconciliationRunDto(AlderLatestRecon, Alder, AlderPriorRun,
                new DateTimeOffset(2026, 9, 30, 20, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 9, 30, 20, 5, 0, TimeSpan.Zero), "Completed");
            _reconciliationRuns = new() { [Alder] = [olderRecon, latestRecon], [Birch] = [], [Cedar] = [] };

            var matched = Result(Guid.Parse("a4000000-0000-0000-0000-000000000001"), AlderLatestRecon, "Matched", 60m);
            var unmatched = Result(Guid.Parse("a4000000-0000-0000-0000-000000000002"), AlderLatestRecon, "Unmatched", null);
            var stale = Result(Guid.Parse("a4000000-0000-0000-0000-000000000003"), AlderOlderRecon, "Unmatched", null);
            _resultsByRun = new() { [AlderLatestRecon] = [matched, unmatched], [AlderOlderRecon] = [stale] };
            _exceptions =
            [
                Exception(Guid.Parse("a5000000-0000-0000-0000-000000000001"), unmatched.ReconciliationResultId, "Open"),
                Exception(Guid.Parse("a5000000-0000-0000-0000-000000000002"), matched.ReconciliationResultId, "Resolved"),
                Exception(Guid.Parse("a5000000-0000-0000-0000-000000000003"), stale.ReconciliationResultId, "Open"),
                // Another loan's exception on a result this book does not hold.
                Exception(Guid.Parse("a5000000-0000-0000-0000-000000000004"), Guid.Parse("c4000000-0000-0000-0000-000000000001"), "Open")
            ];
        }

        /// <summary>A service that can only read one loan at a time.</summary>
        public IDirectLendingService LoanByLoanService()
        {
            var service = Substitute.For<IDirectLendingService>();
            ConfigureLoanByLoan(service);
            return service;
        }

        /// <summary>A service that also reads groups of loans; its per-loan reads are left unconfigured.</summary>
        public IDirectLendingService GroupedService()
        {
            var service = Substitute.For<IDirectLendingService, IDirectLendingBookEvidenceReader>();
            service.GetPortfolioSummaryAsync(Arg.Any<CancellationToken>()).Returns(_ => Portfolio());
            ((IDirectLendingBookEvidenceReader)service)
                .ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
                .Returns(call => Evidence(call.Arg<IReadOnlyCollection<Guid>>()));
            return service;
        }

        public void ConfigureLoanByLoan(IDirectLendingService service)
        {
            service.GetPortfolioSummaryAsync(Arg.Any<CancellationToken>()).Returns(_ => Portfolio());
            service.GetLoanAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => _contracts.GetValueOrDefault(call.Arg<Guid>()));
            service.GetProjectionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyList<ProjectionRunDto>)_projectionRuns.GetValueOrDefault(call.Arg<Guid>(), []));
            service.GetProjectedCashFlowsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyList<ProjectedCashFlowDto>)_flowsByRun.GetValueOrDefault(call.Arg<Guid>(), []));
            service.GetCashTransactionsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyList<CashTransactionDto>)_cash.GetValueOrDefault(call.Arg<Guid>(), []));
            service.GetPaymentAllocationsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<PaymentAllocationDto>)[]);
            service.GetHistoryAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<LoanEventLineageDto>)[]);
            service.GetReconciliationRunsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyList<ReconciliationRunDto>)_reconciliationRuns.GetValueOrDefault(call.Arg<Guid>(), []));
            service.GetReconciliationResultsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
                .Returns(call => (IReadOnlyList<ReconciliationResultDto>)_resultsByRun.GetValueOrDefault(call.Arg<Guid>(), []));
            service.GetReconciliationExceptionsAsync(Arg.Any<CancellationToken>())
                .Returns((IReadOnlyList<ReconciliationExceptionDto>)_exceptions);
        }

        /// <summary>The grouped contract: a loan that is not retained has no entry.</summary>
        public IReadOnlyDictionary<Guid, LoanObligationEvidence> Evidence(IReadOnlyCollection<Guid> loanIds)
        {
            var evidence = new Dictionary<Guid, LoanObligationEvidence>();
            foreach (var loanId in loanIds)
            {
                if (!_contracts.TryGetValue(loanId, out var contract))
                    continue;
                var runs = _projectionRuns[loanId];
                var flows = LoanObligationFulfillmentReader.BasisRuns(runs)
                    .ToDictionary(static runId => runId, runId => (IReadOnlyList<ProjectedCashFlowDto>)_flowsByRun[runId]);
                var latest = LoanObligationFulfillmentReader.LatestReconciliation(loanId, _reconciliationRuns[loanId]);
                evidence[loanId] = new LoanObligationEvidence(contract, runs, flows, _cash[loanId], [], [], latest,
                    latest is null ? [] : _resultsByRun[latest.ReconciliationRunId],
                    latest is null ? [] : _exceptions);
            }

            return evidence;
        }

        private LoanPortfolioSummaryDto Portfolio()
        {
            LoanSummaryDto[] loans =
            [
                Summary(Alder, "Alder Senior Term", CurrencyCode.USD),
                Summary(Birch, "Birch Unitranche", CurrencyCode.EUR),
                Summary(Cedar, "Cedar Bridge", CurrencyCode.USD),
                Summary(Dogwood, "Dogwood Mezzanine", CurrencyCode.USD),
                .. ListAlderTwice ? [Summary(Alder, "Alder Senior Term", CurrencyCode.USD)] : Array.Empty<LoanSummaryDto>()
            ];
            return new LoanPortfolioSummaryDto(loans.Length, loans.Length, 0, 0, 0, 0m, 0m, 0m, 0m, 0m, 0m, loans);
        }

        private static LoanSummaryDto Summary(Guid loanId, string facility, CurrencyCode currency) =>
            new(loanId, facility, Guid.Empty, "Synthetic Borrower", LoanStatus.Active, currency, 1_000_000m, 1_000_000m, 0m, 0m, 0m,
                new DateOnly(2026, 1, 1), new DateOnly(2029, 1, 1), null, null);

        private static LoanContractDetailDto Contract(Guid loanId, string facility, CurrencyCode currency, int termsVersion)
        {
            var terms = new DirectLendingTermsDto(
                OriginationDate: new DateOnly(2026, 1, 1),
                MaturityDate: new DateOnly(2029, 1, 1),
                CommitmentAmount: 1_000_000m,
                BaseCurrency: currency,
                RateTypeKind: RateTypeKind.Fixed,
                FixedAnnualRate: 0.08m,
                InterestIndexName: null,
                SpreadBps: null,
                FloorRate: null,
                CapRate: null,
                DayCountBasis: DayCountBasis.Act360,
                PaymentFrequency: PaymentFrequency.Monthly,
                AmortizationType: AmortizationType.Bullet,
                CommitmentFeeRate: null,
                DefaultRateSpreadBps: null,
                PrepaymentAllowed: true,
                CovenantsJson: null);
            return new LoanContractDetailDto(loanId, facility, new BorrowerInfoDto(Guid.Empty, "Synthetic Borrower", Guid.Empty),
                LoanStatus.Active, new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 1), null, termsVersion, terms,
                [new LoanTermsVersionDto(termsVersion, $"terms-v{termsVersion}", terms, "loan.created", null, GeneratedAt.AddDays(-200))]);
        }

        private static ProjectionRunDto Run(Guid runId, Guid loanId, int termsVersion, string termsHash, ProjectionRunStatus status, DateTimeOffset generatedAt) =>
            new(runId, loanId, termsVersion, termsVersion, DateOnly.FromDateTime(generatedAt.UtcDateTime), null, null, "synthetic",
                termsHash, "synthetic-engine", status, null, generatedAt);

        private static ProjectedCashFlowDto Flow(ProjectionRunDto run, int sequence, DateOnly due, decimal amount, CurrencyCode currency) =>
            new(new Guid(run.ProjectionRunId.ToString("N")[..24] + sequence.ToString("D8")), run.ProjectionRunId, run.LoanId, sequence,
                "Interest", due, null, null, amount, currency, null, null, null, run.GeneratedAt);

        private static ReconciliationResultDto Result(Guid resultId, Guid runId, string status, decimal? actual) =>
            new(resultId, runId, Alder, null, null, status, 100m, actual, actual is null ? null : actual - 100m,
                new DateOnly(2026, 9, 30), actual is null ? null : new DateOnly(2026, 9, 30), "synthetic-rule", null, [],
                new DateTimeOffset(2026, 9, 30, 20, 5, 0, TimeSpan.Zero));

        private static ReconciliationExceptionDto Exception(Guid exceptionId, Guid resultId, string status) =>
            new(exceptionId, resultId, "AmountVariance", "High", status, null, null,
                new DateTimeOffset(2026, 9, 30, 20, 5, 0, TimeSpan.Zero),
                status == "Resolved" ? new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero) : null);
    }
}
