using System.Collections.Concurrent;
using FluentAssertions;
using Meridian.Application.Backfill;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Backfill;
using Meridian.Storage.Backfill;
using Meridian.Contracts.SecurityMaster;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Tests.Integration;
using Xunit;
using AppBackfillRequest = Meridian.Application.Backfill.BackfillRequest;

namespace Meridian.Tests.Application.Backfill;

/// <summary>
/// Verifies era-correct per-chunk symbol resolution: a daily backfill spanning a ticker
/// rename queries the provider with the ticker of that era while landing every bar under
/// the canonical requested symbol, so renamed securities keep one continuous series.
/// </summary>
public sealed class HistoricalBackfillEraSymbolTests : IAsyncLifetime
{
    private static readonly DateOnly RenameDate = new(2022, 6, 9);

    private InMemoryStorageSink _sink = null!;
    private EventPipeline _pipeline = null!;

    public Task InitializeAsync()
    {
        _sink = new InMemoryStorageSink();
        _pipeline = new EventPipeline(_sink, capacity: 10_000, enablePeriodicFlush: false);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _pipeline.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_PreRenameRange_QueriesEraTickerAndLandsUnderCanonicalSymbol()
    {
        var requestedSymbols = new ConcurrentBag<string>();
        var provider = MakeRecordingProvider(requestedSymbols);
        var service = new HistoricalBackfillService(
            [provider],
            symbolTimelineResolver: new StubTimelineResolver());

        var result = await service.RunAsync(
            new AppBackfillRequest("test", ["META"], From: new DateOnly(2022, 1, 3), To: new DateOnly(2022, 1, 4)),
            _pipeline);

        result.Success.Should().BeTrue();
        requestedSymbols.Should().NotBeEmpty();
        requestedSymbols.Should().OnlyContain(symbol => symbol == "FB",
            "chunks starting before the rename must query the provider with the era ticker");
        _sink.StoredEvents.Should().NotBeEmpty();
        _sink.StoredEvents.Should().OnlyContain(evt => evt.Symbol == "META",
            "fetched bars must land under the canonical requested symbol");
        _sink.StoredEvents.Select(evt => (HistoricalBar)evt.Payload).Should()
            .OnlyContain(bar => bar.PriceBasis == HistoricalPriceBasis.DividendAdjusted,
                "canonical symbol retagging must preserve the provider's price basis")
            .And.OnlyContain(bar => bar.ExactVolume == 1_000.5m);
    }

    [Fact]
    public async Task RunAsync_PostRenameRange_QueriesRequestedSymbolUnchanged()
    {
        var requestedSymbols = new ConcurrentBag<string>();
        var provider = MakeRecordingProvider(requestedSymbols);
        var service = new HistoricalBackfillService(
            [provider],
            symbolTimelineResolver: new StubTimelineResolver());

        await service.RunAsync(
            new AppBackfillRequest("test", ["META"], From: new DateOnly(2023, 1, 3), To: new DateOnly(2023, 1, 4)),
            _pipeline);

        requestedSymbols.Should().NotBeEmpty();
        requestedSymbols.Should().OnlyContain(symbol => symbol == "META");
    }

    [Fact]
    public async Task RunAsync_WithoutTimelineResolver_BehaviourIsUnchanged()
    {
        var requestedSymbols = new ConcurrentBag<string>();
        var provider = MakeRecordingProvider(requestedSymbols);
        var service = new HistoricalBackfillService([provider]);

        await service.RunAsync(
            new AppBackfillRequest("test", ["META"], From: new DateOnly(2022, 1, 3), To: new DateOnly(2022, 1, 4)),
            _pipeline);

        requestedSymbols.Should().NotBeEmpty();
        requestedSymbols.Should().OnlyContain(symbol => symbol == "META");
    }

    [Fact]
    public async Task RunAsync_TimelineResolverThrows_FallsBackToRequestedSymbol()
    {
        var requestedSymbols = new ConcurrentBag<string>();
        var provider = MakeRecordingProvider(requestedSymbols);
        var service = new HistoricalBackfillService(
            [provider],
            symbolTimelineResolver: new ThrowingTimelineResolver());

        var result = await service.RunAsync(
            new AppBackfillRequest("test", ["META"], From: new DateOnly(2022, 1, 3), To: new DateOnly(2022, 1, 4)),
            _pipeline);

        result.Success.Should().BeTrue("symbology failures must never break a backfill run");
        requestedSymbols.Should().NotBeEmpty();
        requestedSymbols.Should().OnlyContain(symbol => symbol == "META");
    }

    [Fact]
    public async Task AmbiguousTickerWindow_RefusesBeforeAnyProviderRequest()
    {
        var requests = new ConcurrentBag<string>();
        using var service = new HistoricalBackfillService([MakeRecordingProvider(requests)],
            symbolTimelineResolver: new AmbiguousResolver());
        var result = await service.RunAsync(new AppBackfillRequest("test", ["META"],
            From: new(2022, 1, 3), To: new(2022, 1, 4)), _pipeline);
        result.Success.Should().BeFalse();
        requests.Should().BeEmpty();
        _sink.StoredEvents.Should().BeEmpty();
    }

    [Fact]
    public async Task Replay_ReceivedCutoffSelectsOriginalBars_ConflictingTickerRevisionsOtherwiseRefuse()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var day = new DateOnly(2022, 1, 3);
            var received = new DateTimeOffset(2022, 1, 4, 0, 0, 0, TimeSpan.Zero);
            var window = new BackfillTickerWindow(Guid.NewGuid(), 9, "FB", DateTimeOffset.UnixEpoch, null);
            var bar = new HistoricalBar("META", day, 100m, 101m, 99m, 100m, 1000, "test", PriceBasis: HistoricalPriceBasis.Raw);
            var item = Meridian.Domain.Events.MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source);
            var batches = new BackfillStatusStore(root.FullName).Batches;
            async Task<string> Retain(long version)
            {
                var batch = BackfillBatchRevision.Create("test", "test", "feed", "META", "daily", day, day,
                    null, [day], [day], [BackfillBatchRevision.HashRow(item)], tickerWindow: window with { SecurityVersion = version });
                return (await batches.PublishAsync(batch)).RevisionId;
            }

            var original = await Retain(9);
            var correction = await Retain(10);
            async IAsyncEnumerable<Meridian.Domain.Events.MarketEvent> Rows()
            {
                yield return item with { BackfillRevisionId = original, ReceivedAtUtc = received };
                await Task.Yield();
                yield return item with { BackfillRevisionId = correction, ReceivedAtUtc = received.AddDays(1) };
            }
            async Task<List<string>> Replay(DateTimeOffset? cutoff)
            {
                var evidence = new Meridian.Backtesting.Engine.BacktestInputEvidence(root.FullName,
                    new Meridian.Platform.Scheduling.HistoricalSessionScheduleResolver(null), cutoff);
                var ids = new List<string>();
                var eligible = evidence.ReceivedByCutoffAsync(Rows(), default);
                await foreach (var row in evidence.VerifyAsync(eligible, default))
                    ids.Add(row.BackfillRevisionId!);
                return ids;
            }
            (await Replay(received)).Should().Equal(original);
            var ambiguous = () => Replay(null);
            await ambiguous.Should().ThrowAsync<InvalidDataException>().WithMessage("*Conflicting ticker windows*");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class AmbiguousResolver : IHistoricalTickerWindowResolver
    {
        public Task<string> ResolveTickerForDateAsync(string symbol, DateOnly date, CancellationToken ct = default) =>
            Task.FromResult(symbol);

        public Task<BackfillTickerWindow?> ResolveWindowAsync(string symbol, DateOnly from, DateOnly through,
            CancellationToken ct = default) => throw new InvalidOperationException("Ambiguous ticker ownership.");
    }

    [Fact]
    public async Task CorrectedTickerWindow_ChangesRevisionOnly_ProviderCorrectionChangesContent_RestartKeepsOriginal()
    {
        var day = new DateOnly(2022, 1, 3);
        var original = new BackfillTickerWindow(Guid.NewGuid(), 9, "FB", DateTimeOffset.UnixEpoch,
            new DateTimeOffset(2022, 6, 9, 0, 0, 0, TimeSpan.Zero));
        BackfillBatchRevision Batch(BackfillTickerWindow? window, char row) =>
            BackfillBatchRevision.Create("test", "test", "feed", "META", "daily", day, day, null,
                [day], [day], [new string(row, 64)], tickerWindow: window);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            var store = new BackfillBatchStore(directory.FullName);
            // Written by the pre-window assembly at 1cd79a5f84, before this test's reader existed.
            var legacy = Batch(null, 'a');
            legacy.Receipt.RevisionId.Should().Be("6b0559ca2aca3a3dd91f4ba8dbd11d611b7590f2b06dbe8da96b05df6677066b");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "security-master", "recovery", "batch-1cd79a5f84.json"),
                Path.Combine(directory.FullName, legacy.Receipt.RevisionId + ".json"));
            (await store.ReadAsync(legacy.Receipt.RevisionId))!.Receipt.TickerWindow.Should().BeNull();
            var first = await store.PublishAsync(Batch(original, 'a'));
            var corrected = await store.PublishAsync(Batch(original with
            {
                SecurityVersion = 10,
                ValidTo = original.ValidTo!.Value.AddDays(-1)
            }, 'a'));
            corrected.RevisionId.Should().NotBe(first.RevisionId);
            corrected.ContentHash.Should().Be(first.ContentHash);
            var changed = await store.PublishAsync(Batch(original, 'b'));
            changed.ContentHash.Should().NotBe(first.ContentHash);
            var restart = new BackfillBatchStore(directory.FullName);
            (await restart.ReadAsync(first.RevisionId))!.Receipt.TickerWindow.Should().Be(original);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static RecordingProvider MakeRecordingProvider(ConcurrentBag<string> requestedSymbols)
        => new("test", (symbol, from, _, _) =>
        {
            requestedSymbols.Add(symbol);
            var sessionDate = from ?? new DateOnly(2022, 1, 3);
            return Task.FromResult<IReadOnlyList<HistoricalBar>>(
                [new HistoricalBar(symbol, sessionDate, 100m, 101m, 99m, 100.5m, 1_000, "test",
                    PriceBasis: HistoricalPriceBasis.DividendAdjusted)
                { ExactVolume = 1_000.5m }]);
        });

    /// <summary>META traded as FB strictly before the rename date.</summary>
    private sealed class StubTimelineResolver : IHistoricalSymbolTimelineResolver
    {
        public Task<string> ResolveTickerForDateAsync(string symbol, DateOnly date, CancellationToken ct = default)
            => Task.FromResult(
                string.Equals(symbol, "META", StringComparison.OrdinalIgnoreCase) && date < RenameDate
                    ? "FB"
                    : symbol);
    }

    private sealed class ThrowingTimelineResolver : IHistoricalSymbolTimelineResolver
    {
        public Task<string> ResolveTickerForDateAsync(string symbol, DateOnly date, CancellationToken ct = default)
            => throw new InvalidOperationException("symbology store unavailable");
    }

    private sealed class RecordingProvider : IHistoricalDataProvider
    {
        private readonly Func<string, DateOnly?, DateOnly?, CancellationToken, Task<IReadOnlyList<HistoricalBar>>> _fetch;

        public RecordingProvider(
            string name,
            Func<string, DateOnly?, DateOnly?, CancellationToken, Task<IReadOnlyList<HistoricalBar>>> fetch)
        {
            Name = DisplayName = name;
            _fetch = fetch;
        }

        public string Name { get; }
        public string DisplayName { get; }
        public string Description => string.Empty;

        public Task<IReadOnlyList<HistoricalBar>> GetDailyBarsAsync(
            string symbol, DateOnly? from, DateOnly? to, CancellationToken ct = default)
            => _fetch(symbol, from, to, ct);
    }
}
