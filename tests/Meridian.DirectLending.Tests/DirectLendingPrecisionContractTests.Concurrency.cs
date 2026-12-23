using FluentAssertions;
using Meridian.Application.DirectLending;
using Meridian.Contracts.DirectLending;

namespace Meridian.DirectLending.Tests;

/// <summary>
/// Creation, accrual-date and projection contracts shared by the local and PostgreSQL services
/// (issue #2612). The failure mode under guard: two callers race one loan identity or one accrual
/// date and a backend books it twice, or reports the losing caller differently.
/// </summary>
public sealed partial class DirectLendingPrecisionContractTests
{
    [Fact]
    public Task Local_ConcurrentCreatesOfOneLoanIdRetainOneLoan() =>
        AssertConcurrentCreationAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ConcurrentCreatesOfOneLoanIdRetainOneLoan()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertConcurrentCreationAsync(db!.Service);
    }

    [Fact]
    public Task Local_CreatesWithoutALoanIdAreDistinctLoans() =>
        AssertUnidentifiedCreationAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_CreatesWithoutALoanIdAreDistinctLoans()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertUnidentifiedCreationAsync(db!.Service);
    }

    [Fact]
    public Task Local_ConcurrentAccrualRetriesReturnOneEntry() =>
        AssertConcurrentAccrualRetryAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ConcurrentAccrualRetriesReturnOneEntry()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertConcurrentAccrualRetryAsync(db!.Service);
    }

    [Fact]
    public Task Local_CompetingAccrualsForOneDateAccrueOnce() =>
        AssertCompetingAccrualAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_CompetingAccrualsForOneDateAccrueOnce()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertCompetingAccrualAsync(db!.Service);
    }

    [Fact]
    public Task Local_ServicingProjectionsMatchTheLiveLoanAndItsHistory() =>
        AssertServicingProjectionAsync(new InMemoryDirectLendingService());

    [DirectLendingDatabaseFact]
    [Trait("Category", "Integration")]
    public async Task Postgres_ServicingProjectionsMatchTheLiveLoanAndItsHistory()
    {
        await using var db = await DirectLendingPostgresTestDatabase.CreateOrSkipAsync();
        db.Should().NotBeNull();
        await AssertServicingProjectionAsync(db!.Service);
    }

    private static async Task AssertConcurrentCreationAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loanId = Guid.NewGuid();
        var requests = Enumerable.Range(0, 4).Select(index => new CreateLoanRequest(loanId, $"Facility {index}",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date))).ToArray();

        var outcomes = await RaceAsync(requests, request => service.CreateLoanAsync(request));

        var winner = outcomes.Should().ContainSingle(outcome => outcome.Error == null).Which;
        outcomes.Where(outcome => outcome.Error is not null).Should().HaveCount(3)
            .And.OnlyContain(outcome => outcome.Error!.Error.Code == DirectLendingErrorCode.Validation
                && outcome.Error.Error.Message.Contains("already exists"));
        (await service.GetLoanAsync(loanId))!.FacilityName.Should().Be(winner.Result!.FacilityName);
        (await service.GetHistoryAsync(loanId)).Should().ContainSingle();
        // The identical request is refused too: creation is not an idempotent command.
        var again = () => service.CreateLoanAsync(requests.Single(request => request.FacilityName == winner.Result.FacilityName));
        (await again.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Validation);
    }

    private static async Task AssertUnidentifiedCreationAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var request = new CreateLoanRequest(null, "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date));

        var first = await service.CreateLoanAsync(request);
        var second = await service.CreateLoanAsync(request);

        first.LoanId.Should().NotBe(Guid.Empty).And.NotBe(second.LoanId);
    }

    private static async Task AssertConcurrentAccrualRetryAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loanId = await CreateDrawnLoanAsync(service, date);
        var metadata = new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false);

        var outcomes = await RaceAsync(new int[4],
            _ => service.PostDailyAccrualAsync(loanId, new PostDailyAccrualRequest(date), metadata));

        outcomes.Should().OnlyContain(outcome => outcome.Error == null);
        outcomes.Select(outcome => outcome.Result!.AccrualEntryId).Distinct().Should().ContainSingle();
        await AssertAccruedOnceAsync(service, loanId, outcomes[0].Result!);
    }

    private static async Task AssertCompetingAccrualAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loanId = await CreateDrawnLoanAsync(service, date);

        var outcomes = await RaceAsync(new int[4], _ => service.PostDailyAccrualAsync(loanId, new PostDailyAccrualRequest(date),
            new DirectLendingCommandMetadataDto(Guid.NewGuid(), null, null, "contract", false)));

        var winner = outcomes.Should().ContainSingle(outcome => outcome.Error == null).Which;
        // A loser that read after the winner sees the date guard; one that read before it loses the
        // version check. Both are structured refusals and neither accrues.
        outcomes.Where(outcome => outcome.Error is not null).Should().OnlyContain(outcome =>
            outcome.Error!.Error.Code == DirectLendingErrorCode.Validation
            || outcome.Error.Error.Code == DirectLendingErrorCode.ConcurrencyConflict);
        await AssertAccruedOnceAsync(service, loanId, winner.Result!);
        var late = () => service.PostDailyAccrualAsync(loanId, new PostDailyAccrualRequest(date));
        (await late.Should().ThrowAsync<DirectLendingCommandException>()).Which.Error.Code
            .Should().Be(DirectLendingErrorCode.Validation);
    }

    private static async Task AssertServicingProjectionAsync(IDirectLendingService service)
    {
        var date = new DateOnly(2026, 3, 22);
        var loanId = await CreateDrawnLoanAsync(service, date);
        await service.PostDailyAccrualAsync(loanId, new PostDailyAccrualRequest(date));
        await service.ApplyPrincipalPaymentAsync(loanId, new ApplyPrincipalPaymentRequest(200m, date.AddDays(1), "principal"));
        await service.AssessFeeAsync(loanId, new AssessFeeRequest("fee", 5m, date.AddDays(1), null));

        var live = (await service.GetServicingStateAsync(loanId))!;
        live.Balances.PrincipalOutstanding.Should().Be(800m);
        (await service.GetServicingProjectionAsync(loanId))!.Balances.Should().Be(live.Balances);
        (await service.GetDrawdownLotProjectionsAsync(loanId)).Should().BeEquivalentTo(live.DrawdownLots);
        (await service.GetServicingRevisionProjectionsAsync(loanId)).Should().BeEquivalentTo(live.RevisionHistory);
        (await service.GetAccrualEntryProjectionsAsync(loanId)).Should().BeEquivalentTo(live.AccrualEntries);
        var rebuilt = (await service.RebuildStateFromHistoryAsync(loanId))!.Servicing;
        rebuilt.Balances.Should().Be(live.Balances);
        rebuilt.LastAccrualDate.Should().Be(live.LastAccrualDate);
        rebuilt.ServicingRevision.Should().Be(live.ServicingRevision);

        var missing = Guid.NewGuid();
        (await service.GetServicingProjectionAsync(missing)).Should().BeNull();
        (await service.GetDrawdownLotProjectionsAsync(missing)).Should().BeEmpty();
        (await service.GetServicingRevisionProjectionsAsync(missing)).Should().BeEmpty();
        (await service.GetAccrualEntryProjectionsAsync(missing)).Should().BeEmpty();
        (await service.RebuildStateFromHistoryAsync(missing)).Should().BeNull();
    }

    private static async Task AssertAccruedOnceAsync(IDirectLendingService service, Guid loanId, DailyAccrualEntryDto entry)
    {
        var state = (await service.GetServicingStateAsync(loanId))!;
        state.AccrualEntries.Should().ContainSingle().Which.AccrualEntryId.Should().Be(entry.AccrualEntryId);
        state.Balances.InterestAccruedUnpaid.Should().Be(entry.InterestAmount).And.BePositive();
        (await service.GetHistoryAsync(loanId)).Should().ContainSingle(item => item.EventType == "loan.daily-accrual-posted");
    }

    private static async Task<Guid> CreateDrawnLoanAsync(IDirectLendingService service, DateOnly date)
    {
        var loan = await service.CreateLoanAsync(new CreateLoanRequest(Guid.NewGuid(), "Facility",
            new BorrowerInfoDto(Guid.NewGuid(), "Borrower", null), date, Terms(CurrencyCode.USD, date)));
        await service.ActivateLoanAsync(loan.LoanId, new ActivateLoanRequest(date));
        await service.BookDrawdownAsync(loan.LoanId, new BookDrawdownRequest(1000m, date, date, "draw"));
        return loan.LoanId;
    }

    // Only a structured refusal is an outcome; any other exception fails the test.
    private static async Task<(TResult? Result, DirectLendingCommandException? Error)[]> RaceAsync<TInput, TResult>(
        IReadOnlyList<TInput> inputs, Func<TInput, Task<TResult>> command) where TResult : class?
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = inputs.Select(input => Task.Run(async () =>
        {
            await start.Task;
            try
            {
                return (Result: (TResult?)await command(input), Error: (DirectLendingCommandException?)null);
            }
            catch (DirectLendingCommandException error)
            {
                return (Result: default(TResult), Error: error);
            }
        })).ToArray();
        start.SetResult();
        return await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(30));
    }
}
