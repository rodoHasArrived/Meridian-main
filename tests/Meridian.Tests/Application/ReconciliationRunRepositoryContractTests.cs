using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Tests.Application;

/// <summary>Derive once per backend. A second open of one partition must share the same history.</summary>
public abstract class ReconciliationRunRepositoryContractTests
{
    protected abstract IReconciliationRunRepository OpenPartition(string partition);
    protected IReconciliationRunRepository CreateRepository() => OpenPartition("default");

    [Fact]
    public async Task GetLatestForRunAsync_ReturnsMostRecentByCreatedAt()
    {
        var repository = CreateRepository();
        var older = BuildDetail("recon-older", "run-1", AsOf.AddHours(-2));
        var newer = BuildDetail("recon-newer", "run-1", AsOf);
        await repository.SaveAsync(older);
        await repository.SaveAsync(newer);

        var latest = await repository.GetLatestForRunAsync("run-1");

        latest.Should().NotBeNull();
        latest!.Summary.ReconciliationRunId.Should().Be("recon-newer");
    }

    [Fact]
    public async Task GetHistoryForRunAsync_ReturnsSummariesNewestFirst()
    {
        var repository = CreateRepository();
        await repository.SaveAsync(BuildDetail("recon-a", "run-1", AsOf.AddHours(-1)));
        await repository.SaveAsync(BuildDetail("recon-b", "run-1", AsOf));
        await repository.SaveAsync(BuildDetail("recon-other", "run-2", AsOf));

        var history = await repository.GetHistoryForRunAsync("run-1");

        history.Should().HaveCount(2);
        history[0].ReconciliationRunId.Should().Be("recon-b");
        history[1].ReconciliationRunId.Should().Be("recon-a");
    }

    [Fact]
    public async Task SaveAsync_OverwritesExistingRunWithSameId()
    {
        var repository = CreateRepository();
        await repository.SaveAsync(BuildDetail("recon-1", "run-1", AsOf, breakCount: 0));
        await repository.SaveAsync(BuildDetail("recon-1", "run-1", AsOf, breakCount: 5));

        var reopened = CreateRepository();
        var loaded = await reopened.GetByIdAsync("recon-1");

        loaded.Should().NotBeNull();
        loaded!.Summary.BreakCount.Should().Be(5);
    }

    [Fact]
    public async Task SaveWithFirstObservationContinuityAsync_ConcurrentOutOfOrderWritersPreserveEarliestObservation()
    {
        var earlierAt = new DateTimeOffset(2026, 8, 4, 8, 0, 0, TimeSpan.Zero);
        var laterAt = earlierAt.AddHours(3);
        var earlierWriter = CreateRepository();
        var laterWriter = CreateRepository();

        await Task.WhenAll(
            laterWriter.SaveWithFirstObservationContinuityAsync(
                BuildContinuityDetail("reconciliation-later", "run-concurrent", laterAt)),
            earlierWriter.SaveWithFirstObservationContinuityAsync(
                BuildContinuityDetail("reconciliation-earlier", "run-concurrent", earlierAt)));

        var latest = await CreateRepository().GetLatestForRunAsync("run-concurrent");

        latest.Should().NotBeNull();
        latest!.Summary.ReconciliationRunId.Should().Be("reconciliation-later");
        latest.Breaks.Should().ContainSingle();
        latest.Breaks[0].FirstObservedAt.Should().Be(earlierAt);
        latest.Breaks[0].LogicalBreakIdentity.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task SaveWithFirstObservationContinuityAsync_EqualTimestampUsesCommitOrderNotRandomRunId()
    {
        var observedAt = new DateTimeOffset(2026, 8, 4, 8, 0, 0, TimeSpan.Zero);
        var repository = CreateRepository();
        await repository.SaveWithFirstObservationContinuityAsync(
            BuildContinuityDetail("reconciliation-zzzz-break", "run-equal-time", observedAt));
        await repository.SaveWithFirstObservationContinuityAsync(
            BuildMatchedContinuityDetail("reconciliation-aaaa-match", "run-equal-time", observedAt));

        var latest = await CreateRepository().GetLatestForRunAsync("run-equal-time");

        latest.Should().NotBeNull();
        latest!.Summary.ReconciliationRunId.Should().Be("reconciliation-aaaa-match");
        latest.Matches.Should().ContainSingle();

        var reopenedAt = observedAt.AddMinutes(1);
        var reopened = await repository.SaveWithFirstObservationContinuityAsync(
            BuildContinuityDetail("reconciliation-reopened", "run-equal-time", reopenedAt));
        reopened.Breaks[0].FirstObservedAt.Should().Be(reopenedAt);
    }

    [Fact]
    public async Task ExecuteWithLatestForRunLeaseAsync_ReentryFailsFastInsteadOfDeadlocking()
    {
        var createdAt = new DateTimeOffset(2026, 8, 4, 8, 0, 0, TimeSpan.Zero);
        var repository = CreateRepository();
        var reentrantReader = CreateRepository();
        await repository.SaveAsync(BuildDetail("reconciliation-reentrant", "run-reentrant", createdAt));

        var act = () => repository.ExecuteWithLatestForRunLeaseAsync(
            "run-reentrant",
            async (_, ct) =>
            {
                _ = await reentrantReader.GetLatestForRunAsync("run-reentrant", ct);
                return true;
            });

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*cannot re-enter*");
    }

    private static readonly DateTimeOffset AsOf = new(2026, 8, 31, 17, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task RetryingEarlierObservationAfterResolution_PreservesCommitOrder()
    {
        var repository = CreateRepository();
        var oldBreak = BuildContinuityDetail("z", "R", AsOf);
        await repository.SaveAsync(oldBreak);
        await repository.SaveAsync(BuildMatchedContinuityDetail("a", "R", AsOf));
        await repository.SaveWithFirstObservationContinuityAsync(oldBreak);

        var reader = CreateRepository();
        (await reader.GetHistoryForRunAsync("R")).Select(item => item.ReconciliationRunId).Should().Equal("a", "z");
        (await reader.GetLatestForRunAsync("R"))!.Matches.Should().ContainSingle();
        var next = await reader.SaveWithFirstObservationContinuityAsync(BuildContinuityDetail("next", "R", AsOf.AddDays(1)));
        next.Breaks.Single().FirstObservedAt.Should().Be(AsOf.AddDays(1));
    }

    [Fact]
    public async Task InterveningMatch_RecalculatesAgeBeforeRetryAndAcrossReopen()
    {
        var repository = CreateRepository();
        var observed = AsOf.AddHours(2);
        var later = BuildContinuityDetail("later", "R", observed.AddMinutes(5));
        later = later with { Breaks = [later.Breaks[0] with { FirstObservedAt = observed }] };
        await repository.SaveAsync(BuildContinuityDetail("first", "R", AsOf));
        var carried = await repository.SaveWithFirstObservationContinuityAsync(later);
        carried.Breaks[0].FirstObservedAt.Should().Be(AsOf);
        carried.Breaks[0].SourceFirstObservedAt.Should().Be(observed);

        await CreateRepository().SaveAsync(BuildMatchedContinuityDetail("match", "R", AsOf.AddHours(1)));
        var reopened = CreateRepository();
        var current = (await reopened.GetLatestForRunAsync("R"))!;
        current.Breaks[0].FirstObservedAt.Should().Be(observed);
        current.Breaks[0].SourceFirstObservedAt.Should().BeNull();
        var retried = await reopened.SaveWithFirstObservationContinuityAsync(later);
        retried.Should().BeEquivalentTo(current);
        (await CreateRepository().GetHistoryForRunAsync("R")).Should().HaveCount(3);
    }

    [Fact]
    public async Task Identity_BelongsToOneStrategyAndBankWithinAPartition()
    {
        var original = BuildContinuityDetail("same", "R", AsOf);
        var first = OpenPartition("tenant-a");
        var second = OpenPartition("tenant-b");
        await first.SaveAsync(original);
        (await second.GetByIdAsync("same")).Should().BeNull();
        (await second.GetHistoryForRunAsync("R")).Should().BeEmpty();
        var bank = Guid.Parse("d23bb228-784f-484a-81be-f2bf9bfe617a");
        var other = original with { Summary = original.Summary with { BankEntityId = bank } };
        await second.SaveAsync(other);
        var changeBank = () => first.SaveAsync(other);
        var changeRun = () => first.SaveAsync(original with { Summary = original.Summary with { RunId = "r" } });
        await changeBank.Should().ThrowAsync<InvalidOperationException>().WithMessage("*bank entity*");
        await changeRun.Should().ThrowAsync<InvalidOperationException>().WithMessage("*strategy run*");
        (await first.GetLatestForRunAsync("r")).Should().BeNull();
        (await first.GetByIdAsync("same"))!.Summary.Should().Be(original.Summary);
        (await second.GetByIdAsync("same"))!.Summary.Should().Be(other.Summary);
        (await second.GetByIdAsync("SAME")).Should().BeNull();
    }

    [Fact]
    public async Task MutatingInputOrReturnedCollections_CannotChangeRetainedEvidence()
    {
        var original = BuildMatchedContinuityDetail("id", "R", AsOf);
        var measure = new ReconciliationBreakMeasureDto(ReconciliationBreakMeasureKindDto.Value, 1m, 1m, 0m, 0.01m, "USD");
        var measures = new List<ReconciliationBreakMeasureDto> { measure };
        var input = new List<ReconciliationMatchDto> { original.Matches.Single() with { Measures = measures } };
        var repository = CreateRepository();
        var saved = await repository.SaveWithFirstObservationContinuityAsync(original with { Matches = input });
        input.Clear();
        measures.Clear();
        var match = saved.Matches.Should().ContainSingle().Which;
        match.LogicalBreakIdentity.Should().NotBeNullOrWhiteSpace();
        match.CorrelationKeys!.RunId.Should().Be("R");
        var expected = match with { Measures = [measure] };
        VerifyAndClear(saved);
        VerifyAndClear((await repository.GetByIdAsync("id"))!);
        await repository.ExecuteWithLatestForRunLeaseAsync("R", (latest, _) =>
        {
            VerifyAndClear(latest!);
            return Task.FromResult(true);
        });
        VerifyAndClear((await repository.GetLatestForRunAsync("R"))!);
        (await repository.GetByIdAsync("id"))!.Matches.Should().ContainSingle().Which.Should().BeEquivalentTo(expected);

        void VerifyAndClear(ReconciliationRunDetail result)
        {
            var row = result.Matches.Should().ContainSingle().Which;
            row.Should().BeEquivalentTo(expected);
            ClearIfMutable(row.Measures);
            ClearIfMutable(result.Matches);
        }

        static void ClearIfMutable<T>(IReadOnlyList<T> items)
        {
            if (items is ICollection<T> { IsReadOnly: false } rows)
                rows.Clear();
            else if (items is T[] array)
                Array.Clear(array);
        }
    }

    [Fact]
    public async Task InvalidComparisonRows_DoNotPoisonHistory()
    {
        var repository = CreateRepository();
        var original = BuildContinuityDetail("id", "R", AsOf);
        await repository.SaveAsync(original);
        var missing = () => repository.SaveAsync(original with { Matches = null! });
        var malformed = () => repository.SaveAsync(original with { Breaks = [null!] });
        await missing.Should().ThrowAsync<ArgumentException>();
        await malformed.Should().ThrowAsync<ArgumentException>();
        var omitted = () => repository.SaveAsync(original with { Breaks = [] });
        var unscoped = () => repository.SaveAsync(original with { Breaks = [original.Breaks[0] with { CheckId = " " }] });
        var miscounted = () => repository.SaveAsync(original with { Summary = original.Summary with { OpenBreakCount = 0 } });
        await omitted.Should().ThrowAsync<ArgumentException>();
        await unscoped.Should().ThrowAsync<ArgumentException>();
        await miscounted.Should().ThrowAsync<ArgumentException>();
        (await CreateRepository().GetByIdAsync("id"))!.Breaks.Should().ContainSingle();
    }

    [Fact]
    public async Task AlreadyCancelled_NeverWritesOrEntersCallback()
    {
        var repository = CreateRepository();
        var detail = BuildDetail("id", "R", AsOf);
        var cancelled = new CancellationToken(canceled: true);
        var entered = false;
        Func<Task>[] operations = [
            () => repository.SaveAsync(detail, cancelled),
            () => repository.SaveWithFirstObservationContinuityAsync(detail, cancelled),
            () => repository.GetByIdAsync("id", cancelled),
            () => repository.GetLatestForRunAsync("R", cancelled),
            () => repository.GetHistoryForRunAsync("R", cancelled),
            () => repository.ExecuteWithLatestForRunLeaseAsync("R", (_, _) => Task.FromResult(entered = true), cancelled)
        ];
        foreach (var operation in operations)
            await operation.Should().ThrowAsync<OperationCanceledException>();
        entered.Should().BeFalse();
        (await repository.GetHistoryForRunAsync("R")).Should().BeEmpty();
    }

    [Fact]
    public async Task WaitingWriterCanCancelAndFailedCallbackReleasesLease()
    {
        var owner = CreateRepository();
        var writer = CreateRepository();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = owner.ExecuteWithLatestForRunLeaseAsync<bool>("R", async (snapshot, ct) =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            throw new InvalidOperationException("simulated abort");
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var cancellation = new CancellationTokenSource();
            var pending = writer.SaveAsync(BuildDetail("aborted", "R", AsOf), cancellation.Token);
            pending.IsCompleted.Should().BeFalse();
            await cancellation.CancelAsync();
            var wait = () => pending.WaitAsync(TimeSpan.FromSeconds(10));
            await wait.Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            release.TrySetResult();
        }
        var read = () => lease.WaitAsync(TimeSpan.FromSeconds(10));
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage("simulated abort");
        await writer.SaveAsync(BuildDetail("complete", "R", AsOf)).WaitAsync(TimeSpan.FromSeconds(10));
        (await owner.GetHistoryForRunAsync("R")).Should().ContainSingle().Which.ReconciliationRunId.Should().Be("complete");
    }

    protected static ReconciliationRunDetail BuildDetail(
        string reconciliationRunId,
        string runId,
        DateTimeOffset createdAt,
        int breakCount = 0)
        => new(
            new ReconciliationRunSummary(
                ReconciliationRunId: reconciliationRunId,
                RunId: runId,
                CreatedAt: createdAt,
                PortfolioAsOf: createdAt,
                LedgerAsOf: createdAt,
                MatchCount: 0,
                BreakCount: breakCount,
                OpenBreakCount: breakCount,
                HasTimingDrift: false,
                AmountTolerance: 0.01m,
                MaxAsOfDriftMinutes: 10),
            Matches: [],
            Breaks: Enumerable.Range(0, breakCount)
                .Select(index => BuildContinuityDetail(reconciliationRunId, runId, createdAt).Breaks[0]
                    with
                { CheckId = $"check-{index}" }).ToArray());

    private static ReconciliationRunDetail BuildContinuityDetail(
        string reconciliationRunId,
        string runId,
        DateTimeOffset createdAt)
        => new(
            new ReconciliationRunSummary(
                ReconciliationRunId: reconciliationRunId,
                RunId: runId,
                CreatedAt: createdAt,
                PortfolioAsOf: createdAt,
                LedgerAsOf: createdAt,
                MatchCount: 0,
                BreakCount: 1,
                OpenBreakCount: 1,
                HasTimingDrift: false,
                AmountTolerance: 0.01m,
                MaxAsOfDriftMinutes: 10),
            Matches: [],
            Breaks:
            [
                new ReconciliationBreakDto(
                    "cash-balance",
                    "Cash balance",
                    ReconciliationBreakCategory.AmountMismatch,
                    ReconciliationBreakStatus.Open,
                    "ledger",
                    1m,
                    2m,
                    1m,
                    ReconciliationBreakSeverity.High,
                    "Cash differs.",
                    null,
                    null)
                {
                    FirstObservedAt = createdAt
                }
            ]);

    private static ReconciliationRunDetail BuildMatchedContinuityDetail(
        string reconciliationRunId,
        string runId,
        DateTimeOffset createdAt)
        => new(
            new ReconciliationRunSummary(
                ReconciliationRunId: reconciliationRunId,
                RunId: runId,
                CreatedAt: createdAt,
                PortfolioAsOf: createdAt,
                LedgerAsOf: createdAt,
                MatchCount: 1,
                BreakCount: 0,
                OpenBreakCount: 0,
                HasTimingDrift: false,
                AmountTolerance: 0.01m,
                MaxAsOfDriftMinutes: 10),
            Matches:
            [
                new ReconciliationMatchDto(
                    "cash-balance",
                    "Cash balance",
                    "portfolio",
                    "ledger",
                    1m,
                    1m,
                    0m,
                    null,
                    null)
            ],
            Breaks: []);
}

public sealed class InMemoryReconciliationRunRepositoryTests : ReconciliationRunRepositoryContractTests
{
    private readonly Dictionary<string, InMemoryReconciliationRunRepository> _stores = new(StringComparer.Ordinal);

    protected override IReconciliationRunRepository OpenPartition(string partition)
    {
        if (!_stores.TryGetValue(partition, out var store))
            _stores.Add(partition, store = new());
        return store;
    }
}
