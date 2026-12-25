using FluentAssertions;
using Meridian.Application.Accounting;
using Meridian.Contracts.Ledger;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Meridian.Tests.Application.Accounting;

public sealed class LedgerAuditCheckWorkerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
    private readonly LedgerAuditCheckSchedule _daily = LedgerAuditCheckSchedule.Create(24, 1000);

    [Theory]
    [InlineData(23, 999, null)]
    [InlineData(24, 0, LedgerAuditCheckTrigger.Scheduled)]
    [InlineData(1, 1000, LedgerAuditCheckTrigger.NewJournals)]
    [InlineData(30, 5000, LedgerAuditCheckTrigger.Scheduled)]
    public void ACheckIsDue_AfterTheIntervalOrEnoughNewJournals(int hoursAgo, long newJournals, LedgerAuditCheckTrigger? expected)
        => _daily.GetDueTrigger(new(Check(hoursAgo), newJournals), Now).Should().Be(expected);

    [Fact]
    public void TheFirstCheckIsDueAndOverdueImmediately()
    {
        _daily.GetDueTrigger(new(null, 0), Now).Should().Be(LedgerAuditCheckTrigger.Scheduled);
        _daily.IsOverdue(null, Now).Should().BeTrue();
    }

    [Fact]
    public void AFailedCheck_IsRepeatedOnlyByTheInterval()
    {
        // The journals after the break count as new, and would otherwise start a check every minute.
        _daily.GetDueTrigger(new(Check(1, succeeded: false), 50_000), Now).Should().BeNull();
        _daily.GetDueTrigger(new(Check(24, succeeded: false), 50_000), Now).Should().Be(LedgerAuditCheckTrigger.Scheduled);
    }

    [Theory]
    [InlineData(24, false)]
    [InlineData(25, true)]
    public void ACheckIsOverdue_AnHourAfterItWasDue(int hoursAgo, bool expected)
        => _daily.IsOverdue(Check(hoursAgo), Now).Should().Be(expected);

    [Theory]
    [InlineData(0, 0, 24, 0)]
    [InlineData(-5, -1, 24, 1000)]
    [InlineData(6, 250, 6, 250)]
    public void FullChecksCannotBeTurnedOff_ButTheJournalTriggerCan(int hours, int journals, int expectedHours, int expectedJournals)
    {
        var schedule = LedgerAuditCheckSchedule.Create(hours, journals);

        schedule.Should().Be(new LedgerAuditCheckSchedule(TimeSpan.FromHours(expectedHours), expectedJournals));
        if (expectedJournals == 0)
            schedule.GetDueTrigger(new(Check(1), 1_000_000), Now).Should().BeNull();
    }

    [Fact]
    public async Task TheWorker_RunsWhatIsDue_AndNothingElse()
    {
        var store = new RecordingStore { Progress = new(Check(1), 10) };
        using var worker = Worker(store);

        (await worker.TryRunDueCheckAsync(CancellationToken.None)).Should().BeTrue();
        store.Runs.Should().BeEmpty();

        store.Progress = new(Check(1), 1000);
        (await worker.TryRunDueCheckAsync(CancellationToken.None)).Should().BeTrue();
        store.Runs.Should().Equal(LedgerAuditCheckTrigger.NewJournals);
    }

    [Fact]
    public async Task TheWorker_KeepsRunningAfterACheckCouldNotRun()
    {
        var time = new FakeTimeProvider(Now);
        var store = new RecordingStore { Progress = new(null, 0), Failure = new TimeoutException() };
        using var worker = new LedgerAuditCheckWorker(store, _daily, NullLogger<LedgerAuditCheckWorker>.Instance, time);

        await worker.StartAsync(CancellationToken.None);
        await store.WaitForRunsAsync(1);
        store.Failure = null;
        for (var i = 0; i < 100 && store.Runs.Count < 2; i++)
        {
            time.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(20);
        }

        store.Runs.Should().HaveCountGreaterThanOrEqualTo(2);
        await worker.StopAsync(CancellationToken.None);
        worker.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
    }

    private LedgerAuditCheckWorker Worker(ILedgerAuditCheckStore store)
        => new(store, _daily, NullLogger<LedgerAuditCheckWorker>.Instance, new FakeTimeProvider(Now));

    private static LedgerAuditCheckResult Check(int hoursAgo, bool succeeded = true) => new(
        1, LedgerAuditCheckTrigger.Scheduled, null, Now.AddHours(-hoursAgo), Now.AddHours(-hoursAgo), succeeded, 10,
        succeeded ? null : LedgerEventAuditFailureKinds.CoverageMismatch, null, succeeded ? null : "broken");

    private sealed class RecordingStore : ILedgerAuditCheckStore
    {
        private readonly SemaphoreSlim _started = new(0);

        public LedgerAuditCheckProgress Progress { get; set; } = new(null, 0);
        public Exception? Failure { get; set; }
        public List<LedgerAuditCheckTrigger> Runs { get; } = [];

        public async Task WaitForRunsAsync(int count)
        {
            for (var i = 0; i < count; i++)
                (await _started.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeTrue();
        }

        public Task<LedgerAuditCheckResult> RunLedgerAuditCheckAsync(LedgerAuditCheckTrigger trigger, string? requestedBy, CancellationToken ct = default)
        {
            requestedBy.Should().BeNull();
            Runs.Add(trigger);
            _started.Release();
            return Failure is null ? Task.FromResult(Check(0) with { Trigger = trigger }) : Task.FromException<LedgerAuditCheckResult>(Failure);
        }

        public Task<LedgerAuditCheckProgress> GetLedgerAuditCheckProgressAsync(CancellationToken ct = default) => Task.FromResult(Progress);
        public Task<LedgerAuditCheckResult?> GetLatestLedgerAuditCheckAsync(CancellationToken ct = default) => Task.FromResult(Progress.Latest);
    }
}
