using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;
using Meridian.Ui.Shared.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Meridian.Tests.Application.DirectLending;

/// <summary>Book screens ask for loans in groups, and only read loan by loan when a group fails.</summary>
public sealed class LoanObligationAgendaBookReadTests
{
    private static readonly DateOnly AsOf = new(2026, 10, 15);
    private static readonly Guid[] Loans = Enumerable.Range(1, IDirectLendingBookEvidenceReader.LoansPerRead + 1)
        .Select(static number => new Guid(number, 0, 0, new byte[8])).ToArray();
    private static readonly Guid LastLoan = Loans[^1];
    private readonly IDirectLendingService _service = Substitute.For<IDirectLendingService, IDirectLendingBookEvidenceReader>();

    private IDirectLendingBookEvidenceReader Reader => (IDirectLendingBookEvidenceReader)_service;

    public LoanObligationAgendaBookReadTests()
    {
        _service.GetPortfolioSummaryAsync(Arg.Any<CancellationToken>()).Returns(new LoanPortfolioSummaryDto(
            Loans.Length, Loans.Length, 0, 0, 0, 0m, 0m, 0m, 0m, 0m, 0m, Loans.Select(Summary).ToArray()));
        _service.GetReconciliationExceptionsAsync(Arg.Any<CancellationToken>()).Returns([]);
    }

    [Fact]
    public async Task Agenda_ReadsLoansInGroups()
    {
        Reader.ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, LoanObligationEvidence>());

        var agenda = await ReadAgendaAsync();

        agenda.Loans.Should().HaveCount(Loans.Length);
        await Reader.Received(2).ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await _service.DidNotReceive().GetLoanAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Agenda_WhenAGroupFails_ReadsOnlyThatGroupLoanByLoan()
    {
        Reader.ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<Guid, LoanObligationEvidence>());
        Reader.ReadObligationEvidenceAsync(Arg.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(LastLoan)), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidDataException("synthetic"));
        _service.GetLoanAsync(LastLoan, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidDataException("synthetic"));

        var agenda = await ReadAgendaAsync();

        agenda.Loans.Where(static loan => loan.ViewStatus == "ReadFailed").Should().ContainSingle().Which.LoanId.Should().Be(LastLoan);
        await _service.Received(1).GetLoanAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Agenda_WhenCancelled_DoesNotFallBack()
    {
        Reader.ReadObligationEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new OperationCanceledException());

        await FluentActions.Awaiting(ReadAgendaAsync).Should().ThrowAsync<OperationCanceledException>();

        await _service.DidNotReceive().GetLoanAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Operations_ReadsLoansInGroups()
    {
        Reader.ReadOperationsEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(static call => call.Arg<IReadOnlyCollection<Guid>>().ToDictionary(
                static id => id, static _ => new LoanOperationsEvidence(null, null, [], [], [], [])));

        var operations = await new DirectLendingOperationsReadService(_service).GetOperationsAsync();

        operations.Journals.Select(static row => row.LoanId).Should().Equal(Loans);
        await Reader.Received(2).ReadOperationsEvidenceAsync(Arg.Any<IReadOnlyCollection<Guid>>(), Arg.Any<CancellationToken>());
        await _service.DidNotReceive().GetServicingStateAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _service.DidNotReceive().GetJournalsAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    private Task<LoanObligationAgendaDto> ReadAgendaAsync() =>
        LoanObligationAgendaReader.ReadAsync(_service, AsOf, 90, 7, DateTimeOffset.UnixEpoch);

    private static LoanSummaryDto Summary(Guid loanId) =>
        new(loanId, $"Facility {loanId:N}", Guid.Empty, "Synthetic Borrower", LoanStatus.Active, CurrencyCode.USD, 1_000m, 0m, 0m, 0m, 0m,
            new DateOnly(2026, 1, 1), new DateOnly(2029, 1, 1), null, null);
}
