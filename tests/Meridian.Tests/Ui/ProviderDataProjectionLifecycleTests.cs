using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using FluentAssertions;
using Meridian.ProviderSdk;
using Meridian.Ui.Shared.Services;
using Xunit;

namespace Meridian.Tests.Ui;

/// <summary>
/// Synthetic operator/feed-interruption scenarios: leaving a live provider screen drains its
/// subscriptions, failed feeds remain visible, and a slow workstation reads the latest snapshot.
/// </summary>
public sealed class ProviderDataProjectionLifecycleTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_OperatorLeavesLiveScreen_DisposalCancelsAndAwaitsProviderCleanup(bool optionalNews)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new ControlledProvider(holdCleanup: true);
        var service = CreateService(provider, optionalNews);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();
        try
        {
            (await watch.MoveNextAsync()).Should().BeTrue();
            await provider.Started.Task.WaitAsync(timeout.Token);

            var disposal = watch.DisposeAsync().AsTask();
            await provider.CleanupStarted.Task.WaitAsync(timeout.Token);
            disposal.IsCompleted.Should().BeFalse("leaving the screen must await provider cleanup");
            timeout.IsCancellationRequested.Should().BeFalse("the iterator owns its subscription lifetime");

            provider.ReleaseCleanup.TrySetResult();
            await disposal.WaitAsync(timeout.Token);
            provider.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
        }
        finally
        {
            provider.ReleaseCleanup.TrySetResult();
        }
    }

    [Fact]
    public async Task Scenario_ProviderFeedFails_ReaderReceivesOriginalErrorAndSiblingStops()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failed = new ControlledProvider();
        var sibling = new ControlledProvider();
        var service = new ProviderDataReadModelService([failed], [new ControlledNews(sibling)]);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();
        (await watch.MoveNextAsync()).Should().BeTrue();
        await sibling.Started.Task.WaitAsync(timeout.Token);
        var failure = new InvalidDataException("Synthetic provider stream interrupted");
        failed.Complete(failure);

        Func<Task> read = () => watch.MoveNextAsync().AsTask();
        var thrown = await read.Should().ThrowAsync<InvalidDataException>();
        thrown.Which.Should().BeSameAs(failure);
        failed.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
        sibling.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
        timeout.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public async Task Scenario_FeedFailureAndThrowingCancellationCallback_OriginalFailureWinsAfterSiblingDrains()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failed = new ControlledProvider();
        var sibling = new ControlledProvider(holdCleanup: true)
        {
            CancellationFailure = new InvalidOperationException("Synthetic cancellation callback failure")
        };
        var service = new ProviderDataReadModelService([failed], [new ControlledNews(sibling)]);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();
        try
        {
            (await watch.MoveNextAsync()).Should().BeTrue();
            var pendingRead = watch.MoveNextAsync().AsTask();
            var failure = new InvalidDataException("Synthetic primary feed failure");
            failed.Complete(failure);
            await sibling.CleanupStarted.Task.WaitAsync(timeout.Token);
            pendingRead.IsCompleted.Should().BeFalse("a broken cancellation callback must not skip the sibling drain");

            sibling.ReleaseCleanup.TrySetResult();
            Func<Task> read = () => pendingRead;
            var thrown = await read.Should().ThrowAsync<InvalidDataException>();
            thrown.Which.Should().BeSameAs(failure);
            sibling.CancellationCallbackInvoked.Task.IsCompletedSuccessfully.Should().BeTrue();
            sibling.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
        }
        finally
        {
            sibling.ReleaseCleanup.TrySetResult();
        }
    }

    [Fact]
    public async Task Scenario_ThrowingCancellationCallbackWithoutFeedFailure_DisposalSurfacesCleanupErrorAfterDrain()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var callbackFailure = new InvalidOperationException("Synthetic cancellation callback failure");
        var provider = new ControlledProvider(holdCleanup: true) { CancellationFailure = callbackFailure };
        var service = new ProviderDataReadModelService([provider]);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();
        try
        {
            (await watch.MoveNextAsync()).Should().BeTrue();
            var disposal = watch.DisposeAsync().AsTask();
            await provider.CleanupStarted.Task.WaitAsync(timeout.Token);
            disposal.IsCompleted.Should().BeFalse();

            provider.ReleaseCleanup.TrySetResult();
            Func<Task> dispose = () => disposal;
            var thrown = await dispose.Should().ThrowAsync<AggregateException>();
            thrown.Which.Flatten().InnerExceptions.Should().Contain(callbackFailure);
            provider.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
        }
        finally
        {
            provider.ReleaseCleanup.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_WorkstationReadsSlowly_BurstRefreshesCoalesceAndRetainLatestSnapshot(bool optionalNews)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new ControlledProvider();
        var service = CreateService(provider, optionalNews);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();
        (await watch.MoveNextAsync()).Should().BeTrue();
        Sequence(watch.Current, optionalNews).Should().Be(0);

        // Provider acknowledgements prove each update passed through the watch pump while the
        // operator remained on the initial snapshot. No timer or scheduling delay is needed.
        for (var sequence = 1; sequence <= 100; sequence++)
            await provider.EmitAsync(sequence, timeout.Token);
        provider.Complete();
        await provider.Stopped.Task.WaitAsync(timeout.Token);

        (await watch.MoveNextAsync()).Should().BeTrue();
        Sequence(watch.Current, optionalNews).Should().Be(100);
        (await watch.MoveNextAsync()).Should().BeFalse("only one pending refresh is needed for the current snapshot");
    }

    [Fact]
    public async Task Scenario_TenantOperatorCancelsWatch_ScopeRemainsExactAndCleanupDrains()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var provider = new ScopedProvider(holdCleanup: true);
        var service = new ProviderDataReadModelService([provider]);
        await using var watch = service.WatchAsync(" tenant-alpha ", " company-alpha ", caller.Token).GetAsyncEnumerator();
        try
        {
            (await watch.MoveNextAsync()).Should().BeTrue();
            provider.ReadScope.Should().Be(("tenant-alpha", "company-alpha"));
            provider.WatchScope.Should().Be(("tenant-alpha", "company-alpha"));
            watch.Current.ScannerResults.Should().ContainSingle().Which.Item.Symbol.Should().Be("ALPHA");
            var pendingRead = watch.MoveNextAsync().AsTask();
            await caller.CancelAsync();
            await provider.CleanupStarted.Task.WaitAsync(timeout.Token);
            pendingRead.IsCompleted.Should().BeFalse("cancellation still awaits provider cleanup");

            provider.ReleaseCleanup.TrySetResult();
            Func<Task> read = () => pendingRead;
            await read.Should().ThrowAsync<OperationCanceledException>();
            provider.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
            provider.UnscopedReads.Should().Be(0);
            provider.UnscopedWatches.Should().Be(0);
        }
        finally
        {
            provider.ReleaseCleanup.TrySetResult();
        }
    }

    [Fact]
    public async Task Scenario_UnscopedWatch_ExcludesTenantProviderSubscriptionsAndRows()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new ScopedProvider();
        var service = new ProviderDataReadModelService([provider]);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();

        (await watch.MoveNextAsync()).Should().BeTrue();
        watch.Current.ScannerResults.Should().BeEmpty();
        (await watch.MoveNextAsync()).Should().BeFalse();
        provider.UnscopedReads.Should().Be(0);
        provider.UnscopedWatches.Should().Be(0);
        provider.Started.Task.IsCompleted.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_ProviderWatchCannotStart_OriginalFailureIsVisibleAndPriorPumpDrains(bool throwOnEnumeration)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sibling = new ControlledProvider();
        var failure = new InvalidOperationException("Synthetic watch construction failure");
        var service = new ProviderDataReadModelService([sibling, new FailingWatchProvider(failure, throwOnEnumeration)]);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();
        (await watch.MoveNextAsync()).Should().BeTrue();

        Func<Task> read = () => watch.MoveNextAsync().AsTask();
        var thrown = await read.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(failure);
        sibling.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task Scenario_AlreadyCancelledScreen_ProviderSubscriptionsAreNotOpened()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await timeout.CancelAsync();
        var provider = new ControlledProvider();
        var service = new ProviderDataReadModelService([provider]);
        await using var watch = service.WatchAsync().GetAsyncEnumerator(timeout.Token);

        Func<Task> read = () => watch.MoveNextAsync().AsTask();
        await read.Should().ThrowAsync<OperationCanceledException>();
        provider.Started.Task.IsCompleted.Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scenario_InitialSnapshotFails_StartedProviderSubscriptionStillDrains(bool throwOnCancellation)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var failure = new InvalidDataException("Synthetic provider snapshot failure");
        var provider = new FailingSnapshotProvider(failure)
        {
            CancellationFailure = throwOnCancellation ? new InvalidOperationException("Synthetic cleanup failure") : null
        };
        var service = new ProviderDataReadModelService([provider]);
        await using var watch = service.WatchAsync(timeout.Token).GetAsyncEnumerator();

        Func<Task> read = () => watch.MoveNextAsync().AsTask();
        var thrown = await read.Should().ThrowAsync<InvalidDataException>();
        thrown.Which.Should().BeSameAs(failure);
        provider.Started.Task.IsCompletedSuccessfully.Should().BeTrue();
        provider.Stopped.Task.IsCompletedSuccessfully.Should().BeTrue();
    }

    private static ProviderDataReadModelService CreateService(ControlledProvider provider, bool optionalNews) => optionalNews
        ? new ProviderDataReadModelService([], [new ControlledNews(provider)])
        : new ProviderDataReadModelService([provider]);

    private static int Sequence(ProviderDataProjectionSnapshot snapshot, bool optionalNews) => optionalNews
        ? int.Parse(snapshot.News.Single().Item.NewsId, CultureInfo.InvariantCulture)
        : snapshot.ScannerResults.Single().Item.Rank;

    private static ProviderDataRequestReadModel Request(int sequence)
    {
        var observedAt = new DateTimeOffset(2026, 12, 5, 14, 30, 0, TimeSpan.Zero).AddSeconds(sequence);
        var evidence = new ProviderDataProvenance("synthetic", "synthetic-connection", observedAt,
            observedAt, "synthetic-verified", "scanner", "synthetic", "scanner", "ALPHA", "request-1", "scanner-alpha");
        return new ProviderDataRequestReadModel(1, "synthetic", "scanner", ProviderDataRequestStatus.Streaming,
            observedAt, evidence, ScannerResults: [new(sequence, "ALPHA", "XNAS", null, null, null, null, null, evidence)]);
    }

    private class ControlledProvider : IProviderDataReadService
    {
        private readonly Channel<(ProviderDataRequestReadModel Row, TaskCompletionSource Consumed)> _events =
            Channel.CreateUnbounded<(ProviderDataRequestReadModel, TaskCompletionSource)>();
        private ProviderDataRequestReadModel _current = Request(0);

        public ControlledProvider(bool holdCleanup = false)
        {
            if (!holdCleanup)
                ReleaseCleanup.TrySetResult();
        }

        public Exception? CancellationFailure { get; init; }
        public TaskCompletionSource CancellationCallbackInvoked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CleanupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseCleanup { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected ProviderDataRequestReadModel Current => Volatile.Read(ref _current);

        public virtual IReadOnlyList<ProviderDataRequestReadModel> GetRequests() => [Current];
        public virtual IAsyncEnumerable<ProviderDataRequestReadModel> WatchAsync(CancellationToken cancellationToken = default)
            => WatchCore(cancellationToken);

        public async Task EmitAsync(int sequence, CancellationToken cancellationToken)
        {
            var row = Request(sequence);
            Volatile.Write(ref _current, row);
            var consumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await _events.Writer.WriteAsync((row, consumed), cancellationToken);
            await consumed.Task.WaitAsync(cancellationToken);
        }

        public void Complete(Exception? error = null) => _events.Writer.TryComplete(error);

        protected async IAsyncEnumerable<ProviderDataRequestReadModel> WatchCore(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            using var cancellationRegistration = cancellationToken.Register(() =>
            {
                CancellationCallbackInvoked.TrySetResult();
                if (CancellationFailure is not null)
                    throw CancellationFailure;
            });
            Started.TrySetResult();
            try
            {
                await foreach (var emission in _events.Reader.ReadAllAsync(cancellationToken))
                {
                    yield return emission.Row;
                    emission.Consumed.TrySetResult();
                }
            }
            finally
            {
                CleanupStarted.TrySetResult();
                await ReleaseCleanup.Task;
                Stopped.TrySetResult();
            }
        }
    }

    private sealed class ScopedProvider(bool holdCleanup = false) : ControlledProvider(holdCleanup), ITenantScopedProviderDataReadService
    {
        public int UnscopedReads { get; private set; }
        public int UnscopedWatches { get; private set; }
        public (string Tenant, string Company)? ReadScope { get; private set; }
        public (string Tenant, string Company)? WatchScope { get; private set; }

        public override IReadOnlyList<ProviderDataRequestReadModel> GetRequests()
        {
            UnscopedReads++;
            throw new InvalidOperationException("Unscoped reads must not be used");
        }

        public override IAsyncEnumerable<ProviderDataRequestReadModel> WatchAsync(CancellationToken cancellationToken = default)
        {
            UnscopedWatches++;
            throw new InvalidOperationException("Unscoped watches must not be used");
        }

        public IReadOnlyList<ProviderDataRequestReadModel> GetRequests(string tenantId, string companyId)
        {
            ReadScope = (tenantId, companyId);
            return companyId == "company-alpha" ? [Current] : [];
        }

        public IAsyncEnumerable<ProviderDataRequestReadModel> WatchAsync(string tenantId, string companyId, CancellationToken cancellationToken = default)
        {
            WatchScope = (tenantId, companyId);
            return WatchCore(cancellationToken);
        }
    }

    private sealed class ControlledNews(ControlledProvider provider) : IProviderNewsReadService
    {
        public string ProviderFamily => "synthetic";
        public IReadOnlyList<ProviderNewsItem> GetNews() => provider.GetRequests().Select(ToNews).ToArray();
        public async IAsyncEnumerable<ProviderNewsItem> WatchNewsAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await foreach (var row in provider.WatchAsync(cancellationToken))
                yield return ToNews(row);
        }

        private static ProviderNewsItem ToNews(ProviderDataRequestReadModel row) => new(
            row.ScannerResults!.Single().Rank.ToString(CultureInfo.InvariantCulture), "Synthetic headline", row.UpdatedAt,
            "ALPHA", "synthetic", null, row.Provenance);
    }

    private sealed class FailingWatchProvider(Exception error, bool throwOnEnumeration) : ControlledProvider
    {
        public override IAsyncEnumerable<ProviderDataRequestReadModel> WatchAsync(CancellationToken cancellationToken = default)
            => throwOnEnumeration ? new FailingEnumerable(error) : throw error;
    }

    private sealed class FailingEnumerable(Exception error) : IAsyncEnumerable<ProviderDataRequestReadModel>
    {
        public IAsyncEnumerator<ProviderDataRequestReadModel> GetAsyncEnumerator(CancellationToken cancellationToken = default)
            => throw error;
    }

    private sealed class FailingSnapshotProvider(Exception error) : ControlledProvider
    {
        public override IReadOnlyList<ProviderDataRequestReadModel> GetRequests() => throw error;
    }
}
