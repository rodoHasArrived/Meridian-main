using FluentAssertions;
using Meridian.Execution.Events;
using Microsoft.Extensions.Logging.Abstractions;

namespace Meridian.Tests.Execution.Enhancements;

public sealed partial class EventDrivenDecouplingTests
{
    [Fact]
    public async Task LedgerPostingConsumer_RetriesFailedPostingInProcess_WithoutRestart()
    {
        var store = new InMemoryTradeFillPostingStore(TestPostingScope);
        var target = new InMemoryTradeFillLedgerPostingTarget();
        var consumer = CreateRetryingConsumer(store, target, TimeSpan.FromMilliseconds(50));

        consumer.Publish(MakeBuyEvent("AAPL"));

        await WaitForPostedCountAsync(store, 1);
        (await store.LoadPendingAsync()).Should().BeEmpty("the transient failure is retried by the running consumer");
        target.RetainedEntries.Count(entry => entry.Metadata.ActivityType == "trade-fill")
            .Should().Be(1, "a retry must book the fill exactly once");
        await consumer.DisposeAsync();
    }

    [Fact]
    public async Task LedgerPostingConsumer_RetryDoesNotDelayOrDuplicateLaterFills()
    {
        var store = new InMemoryTradeFillPostingStore(TestPostingScope);
        var target = new InMemoryTradeFillLedgerPostingTarget();
        var consumer = CreateRetryingConsumer(store, target, TimeSpan.FromMilliseconds(50));

        consumer.Publish(MakeBuyEvent("AAPL"));
        consumer.Publish(MakeBuyEvent("MSFT"));
        consumer.Publish(MakeBuyEvent("NVDA"));

        await WaitForPostedCountAsync(store, 3);
        target.RetainedEntries.Count(entry => entry.Metadata.ActivityType == "trade-fill").Should().Be(3);
        await consumer.DisposeAsync();
    }

    [Fact]
    public async Task LedgerPostingConsumer_WithRetryDisabled_LeavesFailedPostingPendingForRestart()
    {
        var store = new InMemoryTradeFillPostingStore(TestPostingScope);
        var consumer = CreateRetryingConsumer(store, new InMemoryTradeFillLedgerPostingTarget(), TimeSpan.Zero);

        consumer.Publish(MakeBuyEvent("AAPL"));
        await WaitForFailureRecordedAsync(store);
        await Task.Delay(200);

        store.PostedCount.Should().Be(0);
        (await store.LoadPendingAsync()).Should().ContainSingle()
            .Which.FailureCount.Should().Be(1, "restart-only replay makes no further in-process attempts");
        await consumer.DisposeAsync();
    }

    [Fact]
    public void LedgerPostingConsumer_RejectsNegativeRetryInterval()
    {
        var act = () => CreateRetryingConsumer(
            new InMemoryTradeFillPostingStore(TestPostingScope),
            new InMemoryTradeFillLedgerPostingTarget(),
            TimeSpan.FromSeconds(-1));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task AccountingHandoffStatus_WhenPostingIsOff_ReportsNotConnected()
    {
        var status = await DisabledTradeFillAccountingHandoffStatusSource.Instance.GetStatusAsync();

        status.State.Should().Be(TradeFillAccountingHandoffState.NotConnected);
        status.Detail.Should().Contain("not booked to a ledger");
        status.Issues.Should().BeEmpty();
    }

    [Fact]
    public async Task AccountingHandoffStatus_ReportsFailedPostingThenHealthyOnceBooked()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"meridian-handoff-status-{Guid.NewGuid():N}");
        try
        {
            var store = new InMemoryTradeFillPostingStore(TestPostingContext);
            await using var failureStore = new AtomicTradeFillHandoffFailureStore(
                new TradeFillHandoffFailureStoreOptions(directory, TestPostingContext));
            var failing = CreateRetryingConsumer(store, new InMemoryTradeFillLedgerPostingTarget(), TimeSpan.Zero);
            var evt = MakeBuyEvent("AAPL");
            failing.Publish(evt);
            await WaitForFailureRecordedAsync(store);

            var degraded = await new TradeFillAccountingHandoffStatusSource(failing, store, failureStore).GetStatusAsync();

            degraded.State.Should().Be(TradeFillAccountingHandoffState.Degraded);
            degraded.PostingScope.Should().Be(TestPostingScope);
            degraded.FailedPostingCount.Should().Be(1);
            degraded.RetainedHandoffFailureCount.Should().Be(0);
            var issue = degraded.Issues.Should().ContainSingle().Which;
            issue.FillId.Should().Be(evt.FillId);
            issue.Symbol.Should().Be("AAPL");
            issue.Stage.Should().Be(TradeFillAccountingHandoffStage.LedgerPosting);
            issue.LastFailure.Should().Contain("simulated transient Security Master failure");
            await failing.DisposeAsync();

            // An OMS-retained fill the consumer never accepted is reported as its own stage.
            var unaccepted = MakeBuyEvent("MSFT");
            await failureStore.RetainAsync(unaccepted, "posting store unavailable");
            var recovered = new LedgerPostingConsumer(
                new InMemoryTradeFillLedgerPostingTarget(),
                NullLogger<LedgerPostingConsumer>.Instance,
                store,
                TestPostingContext,
                securityValidationGate: new PassingSecurityValidationGate());
            await WaitForPostedCountAsync(store, 1);
            var source = new TradeFillAccountingHandoffStatusSource(recovered, store, failureStore);

            var retained = await source.GetStatusAsync();

            retained.State.Should().Be(TradeFillAccountingHandoffState.Degraded);
            retained.FailedPostingCount.Should().Be(0);
            retained.Issues.Should().ContainSingle()
                .Which.Stage.Should().Be(TradeFillAccountingHandoffStage.PublisherAcceptance);

            await failureStore.MarkReplayedAsync(unaccepted.FillId);
            var healthy = await source.GetStatusAsync();

            healthy.State.Should().Be(TradeFillAccountingHandoffState.Healthy);
            healthy.PendingPostingCount.Should().Be(0);
            healthy.Issues.Should().BeEmpty();
            await recovered.DisposeAsync();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private static LedgerPostingConsumer CreateRetryingConsumer(
        InMemoryTradeFillPostingStore store,
        InMemoryTradeFillLedgerPostingTarget target,
        TimeSpan retryInterval)
        => LedgerPostingConsumer.CreateWithAccountingAdapter(
            target,
            NullLogger<LedgerPostingConsumer>.Instance,
            store,
            TestPostingContext,
            automatedAccounting: null,
            securityValidationGate: new FailOnceSecurityValidationGate(),
            failedPostingRetryInterval: retryInterval);

    private static async Task WaitForPostedCountAsync(InMemoryTradeFillPostingStore store, int expected)
    {
        var timeoutAt = DateTimeOffset.UtcNow.AddSeconds(10);
        while (store.PostedCount < expected)
        {
            if (DateTimeOffset.UtcNow >= timeoutAt)
                throw new TimeoutException($"Timed out waiting for {expected} posted trade fills; {store.PostedCount} posted.");
            await Task.Delay(10);
        }
    }

    private static async Task WaitForFailureRecordedAsync(InMemoryTradeFillPostingStore store)
    {
        var timeoutAt = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!(await store.LoadPendingAsync()).Any(static posting => posting.FailureCount > 0))
        {
            if (DateTimeOffset.UtcNow >= timeoutAt)
                throw new TimeoutException("Timed out waiting for a recorded posting failure.");
            await Task.Delay(10);
        }
    }
}
