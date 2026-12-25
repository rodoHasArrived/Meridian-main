using System.Globalization;
using FluentAssertions;
using Meridian.Application.Pipeline;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Meridian.Tests.Application.Pipeline;

public sealed class PersistentDedupLedgerTests : IAsyncLifetime
{
    private string _ledgerDirectory = null!;
    private PersistentDedupLedger? _firstLedger;
    private PersistentDedupLedger? _secondLedger;

    public Task InitializeAsync()
    {
        _ledgerDirectory = Path.Combine(Path.GetTempPath(), $"dedup_ledger_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_ledgerDirectory);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        if (_secondLedger is not null)
        {
            await _secondLedger.DisposeAsync();
        }

        if (_firstLedger is not null)
        {
            await _firstLedger.DisposeAsync();
        }

        try
        {
            if (Directory.Exists(_ledgerDirectory))
            {
                Directory.Delete(_ledgerDirectory, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup for transient file handles on Windows.
        }
    }

    [Fact]
    public async Task InitializeAsync_SecondIdleLedger_DoesNotBlockFirstWriter()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();

        _secondLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _secondLedger.InitializeAsync();

        var isDuplicate = await _firstLedger.IsDuplicateAsync(CreateTradeEvent("SPY", 1), CancellationToken.None);

        isDuplicate.Should().BeFalse();

        await _firstLedger.FlushAsync(CancellationToken.None);
        await _firstLedger.DisposeAsync();
        _firstLedger = null;

        var ledgerPath = Path.Combine(_ledgerDirectory, "dedup_ledger.jsonl");
        File.Exists(ledgerPath).Should().BeTrue();
        var lines = await File.ReadAllLinesAsync(ledgerPath);
        lines.Should().ContainSingle();
    }

    [Fact]
    public async Task Initialize_Synchronous_LoadsTheSameStateAsInitializeAsync()
    {
        var seen = CreateTradeEvent("AAPL", 1);
        var unseen = CreateTradeEvent("AAPL", 2);

        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();
        (await _firstLedger.IsDuplicateAsync(seen, CancellationToken.None)).Should().BeFalse();
        await _firstLedger.FlushAsync(CancellationToken.None);
        await _firstLedger.DisposeAsync();
        _firstLedger = null;

        // The synchronous load is what the DI composition uses; it must restore the persisted
        // identities exactly as the asynchronous load does.
        _secondLedger = new PersistentDedupLedger(_ledgerDirectory);
        _secondLedger.Initialize();

        (await _secondLedger.IsDuplicateAsync(seen, CancellationToken.None)).Should().BeTrue();
        (await _secondLedger.IsDuplicateAsync(unseen, CancellationToken.None)).Should().BeFalse();
    }

    [Fact]
    public void Initialize_Synchronous_WithNoLedgerFileOrMalformedLines_StartsUsable()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        var noFile = () => _firstLedger.Initialize();
        noFile.Should().NotThrow();

        File.WriteAllLines(
            Path.Combine(_ledgerDirectory, "dedup_ledger.jsonl"),
            ["not json", "", "{\"k\":null}"]);
        _secondLedger = new PersistentDedupLedger(_ledgerDirectory);
        var malformed = () => _secondLedger.Initialize();
        malformed.Should().NotThrow("malformed lines are skipped, as in the asynchronous load");
    }

    [Fact]
    public async Task IsDuplicateAsync_TradeMiss_PersistsLineAndReloadsAsDuplicate()
    {
        var evt = CreateTradeEvent("AAPL", 1);

        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();

        var firstSeen = await _firstLedger.IsDuplicateAsync(evt, CancellationToken.None);
        firstSeen.Should().BeFalse();

        await _firstLedger.FlushAsync(CancellationToken.None);
        await _firstLedger.DisposeAsync();
        _firstLedger = null;

        var ledgerPath = Path.Combine(_ledgerDirectory, "dedup_ledger.jsonl");
        File.Exists(ledgerPath).Should().BeTrue();

        var lines = await File.ReadAllLinesAsync(ledgerPath);
        lines.Should().ContainSingle();
        lines[0].Should().Contain("\"k\":\"TEST:AAPL:Trade:");
        lines[0].Should().Contain("\"t\":");

        _secondLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _secondLedger.InitializeAsync();

        var secondSeen = await _secondLedger.IsDuplicateAsync(evt, CancellationToken.None);
        secondSeen.Should().BeTrue();
    }

    [Fact]
    public async Task IsDuplicateAsync_AggregateBars_KeyOnWindowIdentityNotSequence()
    {
        // Streaming aggregate feeds carry no provider sequence (Polygon A/AM), so aggregate
        // dedup identity must be the bar window itself: a redelivered bar (same window, seq 0)
        // is a duplicate, while a different timeframe sharing the same start instant is not.
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();

        var start = new DateTimeOffset(2024, 1, 3, 14, 30, 0, TimeSpan.Zero);
        var minuteBar = CreateAggregateEvent("AAPL", start, Meridian.Domain.Models.AggregateTimeframe.Minute);
        var replayedMinuteBar = CreateAggregateEvent("AAPL", start, Meridian.Domain.Models.AggregateTimeframe.Minute);
        var secondBarSameStart = CreateAggregateEvent("AAPL", start, Meridian.Domain.Models.AggregateTimeframe.Second);
        var nextMinuteBar = CreateAggregateEvent("AAPL", start.AddMinutes(1), Meridian.Domain.Models.AggregateTimeframe.Minute);

        (await _firstLedger.IsDuplicateAsync(minuteBar, CancellationToken.None)).Should().BeFalse();
        (await _firstLedger.IsDuplicateAsync(replayedMinuteBar, CancellationToken.None))
            .Should().BeTrue("a redelivered aggregate bar for the same window is a duplicate even with sequence 0");
        (await _firstLedger.IsDuplicateAsync(secondBarSameStart, CancellationToken.None))
            .Should().BeFalse("a second-timeframe bar sharing the start instant is a distinct event");
        (await _firstLedger.IsDuplicateAsync(nextMinuteBar, CancellationToken.None))
            .Should().BeFalse("the next window is a distinct event despite the constant 0 sequence");
    }

    [Fact]
    public async Task IsDuplicateAsync_UnsequencedFallbackEvents_KeyOnTimestampNotAConstantSequence()
    {
        // data-pipeline-006: every unsequenced event outside the typed identities used to key on
        // "seq:0", so the second distinct event for a (source, symbol, type) was dropped as a
        // duplicate for the rest of the TTL window.
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();

        var at = new DateTimeOffset(2024, 1, 3, 14, 30, 0, TimeSpan.Zero);
        var first = MarketEvent.ResyncRequested(at, "AAPL", "gap detected", "TEST");
        var replayed = MarketEvent.ResyncRequested(at, "AAPL", "gap detected", "TEST");
        var later = MarketEvent.ResyncRequested(at.AddSeconds(5), "AAPL", "gap detected", "TEST");

        (await _firstLedger.IsDuplicateAsync(first, CancellationToken.None)).Should().BeFalse();
        (await _firstLedger.IsDuplicateAsync(replayed, CancellationToken.None))
            .Should().BeTrue("a replay of the same unsequenced event is still suppressed");
        (await _firstLedger.IsDuplicateAsync(later, CancellationToken.None))
            .Should().BeFalse("a later unsequenced event is a distinct event, not a duplicate");
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    [InlineData("tr-TR")]
    public void ComputeKeyForBenchmark_TradeAndQuote_PinTheirSha256Identity(string cultureName)
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            var timestamp = new DateTimeOffset(2024, 1, 3, 14, 30, 0, TimeSpan.FromHours(2));
            // Independently computed SHA-256 vectors cover every hex digit and all 16 retained
            // bytes. The long UTF-8 venue also exercises the pooled buffer. The trade vector is
            // identity v2 (data-pipeline-008): "v2|{UTC ticks}|{price}|{size}|{side}|{venue}|{seq}".
            // The quote identity is unchanged.
            var venue = string.Concat(Enumerable.Repeat("市場", 128));
            var trade = new Trade(timestamp, "AAPL", 100.25m, 107,
                AggressorSide.Buy, 42, "TEST", venue);
            var tradeEvent = MarketEvent.Trade(timestamp, "AAPL", trade, "TEST", 42);
            _firstLedger.ComputeKeyForBenchmark(tradeEvent).Should().Be(
                "TEST:AAPL:Trade:9b2e52c7500d0b36f5a1d59643ba2ac6");

            var quote = new BboQuotePayload(timestamp, "AAPL", 100.25m, 133,
                100.50m, 150, 100.375m, 0.25m, 43, "TEST", "XNAS");
            var quoteEvent = MarketEvent.BboQuote(timestamp, "AAPL", quote, "TEST", 43);
            _firstLedger.ComputeKeyForBenchmark(quoteEvent).Should().Be(
                "TEST:AAPL:BboQuote:da5f2e7484eb67c84bbb99901a4438a0");
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    [Fact]
    public void ComputeKeyForBenchmark_SameInstantReportedWithDifferentOffsets_IsOneTradeIdentity()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        var utc = new DateTimeOffset(2024, 1, 3, 12, 30, 0, TimeSpan.Zero);
        var newYork = utc.ToOffset(TimeSpan.FromHours(-5));

        _firstLedger.ComputeKeyForBenchmark(TradeAt(newYork, 100.25m, 42))
            .Should().Be(_firstLedger.ComputeKeyForBenchmark(TradeAt(utc, 100.25m, 42)));
    }

    [Fact]
    public void ComputeKeyForBenchmark_PriceWithTrailingZeroScale_IsOneTradeIdentity()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        var timestamp = new DateTimeOffset(2024, 1, 3, 12, 30, 0, TimeSpan.Zero);

        _firstLedger.ComputeKeyForBenchmark(TradeAt(timestamp, 100.50m, 42))
            .Should().Be(_firstLedger.ComputeKeyForBenchmark(TradeAt(timestamp, 100.5m, 42)));
    }

    [Fact]
    public void ComputeKeyForBenchmark_IdenticalPrintsWithDifferentSequences_AreDistinctTrades()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        var timestamp = new DateTimeOffset(2024, 1, 3, 12, 30, 0, TimeSpan.Zero);

        _firstLedger.ComputeKeyForBenchmark(TradeAt(timestamp, 100.25m, 43))
            .Should().NotBe(_firstLedger.ComputeKeyForBenchmark(TradeAt(timestamp, 100.25m, 42)),
                "two genuine prints that share every other field are told apart by the provider sequence");
    }

    private static MarketEvent TradeAt(DateTimeOffset timestamp, decimal price, long sequence)
        => MarketEvent.Trade(timestamp, "AAPL",
            new Trade(timestamp, "AAPL", price, 100, AggressorSide.Buy, sequence, "TEST", "XNAS"),
            "TEST", sequence);

    [Fact]
    public async Task Appends_SupersededLinesReachThreshold_CompactsToOneLinePerIdentityAndKeepsDurability()
    {
        const int identities = 10;
        var events = Enumerable.Range(1, identities).Select(i => CreateTradeEvent("AAPL", i)).ToArray();
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory, compactionMinLines: identities);
        await _firstLedger.InitializeAsync();

        // A legacy line per identity, then a durability-confirmed line for the same identity:
        // twenty appended lines describing ten identities.
        foreach (var evt in events)
            (await _firstLedger.IsDuplicateAsync(evt)).Should().BeFalse();
        // These appends start a compaction of their own. A commit that lands while it still runs starts no
        // second one, so let it finish first.
        await _firstLedger.AutomaticCompaction;
        var reservations = new List<DedupReservation>();
        foreach (var evt in events)
        {
            var reserved = await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery);
            reserved.Status.Should().Be(DedupReservationStatus.Reserved);
            reservations.Add(reserved.Reservation);
        }
        await _firstLedger.CommitDurableAsync(reservations);

        await _firstLedger.AutomaticCompaction;
        _firstLedger.DiskLineCount.Should().Be(identities, "nothing ever called CompactAsync before; the ledger now compacts itself");
        await _firstLedger.DisposeAsync();
        _firstLedger = null;
        (await ReadLedgerLinesAsync()).Should().HaveCount(identities);

        // The compacted file must load to the same state: every identity durability-confirmed.
        _secondLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _secondLedger.InitializeAsync();
        foreach (var evt in events)
        {
            (await _secondLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery)).Status
                .Should().Be(DedupReservationStatus.Duplicate);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AutomaticCompaction_AndEitherReloadPath_UseTheInjectedClock(bool synchronousReload)
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2001, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var events = new[] { CreateTradeEvent("AAPL", 1), CreateTradeEvent("AAPL", 2) };
        _firstLedger = new PersistentDedupLedger(
            _ledgerDirectory, entryTtl: TimeSpan.FromMinutes(1), compactionMinLines: 2, timeProvider: time);
        await _firstLedger.InitializeAsync();
        foreach (var evt in events)
            (await _firstLedger.IsDuplicateAsync(evt)).Should().BeFalse();
        // These appends start a compaction of their own. A commit that lands while it still runs starts no
        // second one, so let it finish first.
        await _firstLedger.AutomaticCompaction;

        var reservations = new List<DedupReservation>();
        foreach (var evt in events)
        {
            var claim = await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery);
            claim.Status.Should().Be(DedupReservationStatus.Reserved);
            reservations.Add(claim.Reservation);
        }
        await _firstLedger.CommitDurableAsync(reservations);
        await _firstLedger.AutomaticCompaction;
        _firstLedger.DiskLineCount.Should().Be(2,
            "the automatic rewrite must retain fresh entries in the configured clock domain");
        await _firstLedger.DisposeAsync();
        _firstLedger = null;

        _secondLedger = new PersistentDedupLedger(
            _ledgerDirectory, entryTtl: TimeSpan.FromMinutes(1), timeProvider: time);
        if (synchronousReload)
            _secondLedger.Initialize();
        else
            await _secondLedger.InitializeAsync();
        foreach (var evt in events)
            (await _secondLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery)).Status
                .Should().Be(DedupReservationStatus.Duplicate);
    }

    [Fact]
    public async Task Appends_AfterRestartWithMostlyExpiredFile_CompactOnTheFirstWrite()
    {
        // A file left behind by earlier runs: every line is past the TTL.
        var expiredTicks = DateTimeOffset.UtcNow.AddDays(-7).Ticks;
        await File.WriteAllLinesAsync(
            LedgerPath,
            Enumerable.Range(0, 50).Select(i => $"{{\"k\":\"expired-{i}\",\"t\":{expiredTicks.ToString(CultureInfo.InvariantCulture)}}}"));
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory, compactionMinLines: 20);
        await _firstLedger.InitializeAsync();
        _firstLedger.DiskLineCount.Should().Be(50);

        (await _firstLedger.IsDuplicateAsync(CreateTradeEvent("SPY", 1))).Should().BeFalse();
        await _firstLedger.AutomaticCompaction;

        await _firstLedger.DisposeAsync();
        _firstLedger = null;
        (await ReadLedgerLinesAsync()).Should().ContainSingle("startup no longer re-reads lines that expired long ago");
    }

    [Fact]
    public async Task CommitDurableAsync_FsyncsLedgerAndDirectoryBeforePublishing_DirectoryOncePerProcess()
    {
        var steps = new List<string>();
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        _firstLedger.FlushToDisk = stream =>
        {
            stream.Name.Should().Be(LedgerPath);
            steps.Add("fsync");
            stream.Flush(flushToDisk: true);
        };
        _firstLedger.SyncLedgerDirectory = (directory, _) =>
        {
            directory.Should().Be(_ledgerDirectory);
            steps.Add("dirsync");
            return Task.CompletedTask;
        };
        await _firstLedger.InitializeAsync();

        for (var i = 1; i <= 2; i++)
        {
            var reserved = await _firstLedger.TryReserveAsync(CreateTradeEvent("SPY", i), DedupLookupScope.WalRecovery);
            reserved.Status.Should().Be(DedupReservationStatus.Reserved);
            await _firstLedger.CommitDurableAsync([reserved.Reservation]);
        }

        steps.Should().Equal(
            ["fsync", "dirsync", "fsync"],
            "every commit fsyncs its lines, and the new ledger's directory entry is made durable once");
    }

    [Fact]
    public async Task CommitDurableAsync_FsyncFails_DoesNotPublishTheCommitAndRetrySucceeds()
    {
        var evt = CreateTradeEvent("SPY", 1);
        var failFsync = true;
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        _firstLedger.FlushToDisk = stream =>
        {
            if (failFsync)
                throw new IOException("simulated fsync failure");
            stream.Flush(flushToDisk: true);
        };
        await _firstLedger.InitializeAsync();

        var reserved = await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery);
        var commit = () => _firstLedger.CommitDurableAsync([reserved.Reservation]);

        await commit.Should().ThrowAsync<IOException>();
        _firstLedger.Release(reserved.Reservation).Should().BeTrue(
            "a commit whose lines never reached stable storage must leave the claim pending, not committed");

        var retried = await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery);
        retried.Status.Should().Be(DedupReservationStatus.Reserved, "the identity was never published as durable");

        failFsync = false;
        await _firstLedger.CommitDurableAsync([retried.Reservation]);
        (await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery)).Status
            .Should().Be(DedupReservationStatus.Duplicate);
    }

    [Fact]
    public async Task CommitDurableAsync_ByDefault_FailsClosedWhenTheDirectoryCannotBeSynced()
    {
        var evt = CreateTradeEvent("SPY", 1);
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();
        var reserved = await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery);

        Meridian.Storage.Archival.AtomicFileWriter.DirectorySyncFaultInjector.Value =
            dir => dir == _ledgerDirectory ? ("fsync", 5) : null;
        try
        {
            var commit = () => _firstLedger.CommitDurableAsync([reserved.Reservation]);
            await commit.Should().ThrowAsync<Meridian.Storage.Archival.DirectorySyncException>();
        }
        finally
        {
            Meridian.Storage.Archival.AtomicFileWriter.DirectorySyncFaultInjector.Value = null;
        }

        await _firstLedger.CommitDurableAsync([reserved.Reservation]);
        (await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery)).Status
            .Should().Be(DedupReservationStatus.Duplicate, "the retried commit publishes once the directory syncs");
    }

    [Fact]
    public async Task Compaction_FsyncsDirectoryAfterTheRename()
    {
        const int identities = 4;
        var renameObserved = new List<bool>();
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory, compactionMinLines: identities);
        _firstLedger.SyncLedgerDirectory = (directory, _) =>
        {
            // True only for a sync that runs after compaction replaced the ledger.
            renameObserved.Add(!File.Exists(LedgerPath + ".tmp") && _firstLedger.DiskLineCount == identities);
            return Task.CompletedTask;
        };
        await _firstLedger.InitializeAsync();

        var events = Enumerable.Range(1, identities).Select(i => CreateTradeEvent("AAPL", i)).ToArray();
        foreach (var evt in events)
            (await _firstLedger.IsDuplicateAsync(evt)).Should().BeFalse();
        // These appends start a compaction of their own. A commit that lands while it still runs starts no
        // second one, so let it finish first.
        await _firstLedger.AutomaticCompaction;
        var reservations = new List<DedupReservation>();
        foreach (var evt in events)
            reservations.Add((await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery)).Reservation);
        await _firstLedger.CommitDurableAsync(reservations);

        await _firstLedger.AutomaticCompaction;
        _firstLedger.DiskLineCount.Should().Be(identities, "the commit crossed the threshold and compacted");
        renameObserved.Should().HaveCount(2).And.EndWith(true,
            "the commit syncs the directory once and compaction syncs it again after its rename");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyLedger_IsAdoptedOnceAndKeepsDurabilityConfirmedEntries(bool synchronousLoad)
    {
        var evt = CreateTradeEvent("SPY", 1);
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();
        var reserved = await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery);
        await _firstLedger.CommitDurableAsync([reserved.Reservation]);
        await _firstLedger.DisposeAsync();
        _firstLedger = null;

        var workloadDirectory = Path.Combine(_ledgerDirectory, "collector");
        _secondLedger = new PersistentDedupLedger(workloadDirectory, legacyLedgerDirectory: _ledgerDirectory);
        if (synchronousLoad)
            _secondLedger.Initialize();
        else
            await _secondLedger.InitializeAsync();

        File.Exists(LedgerPath).Should().BeFalse("the legacy ledger moved into the workload directory");
        File.Exists(Path.Combine(workloadDirectory, "dedup_ledger.jsonl")).Should().BeTrue();
        (await _secondLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery)).Status
            .Should().Be(DedupReservationStatus.Duplicate, "the adopted entry still suppresses WAL replay");
    }

    [Fact]
    public async Task LegacyLedger_IsLeftAloneWhenTheWorkloadAlreadyHasALedger()
    {
        var workloadDirectory = Path.Combine(_ledgerDirectory, "collector");
        Directory.CreateDirectory(workloadDirectory);
        await File.WriteAllTextAsync(Path.Combine(workloadDirectory, "dedup_ledger.jsonl"), string.Empty);
        await File.WriteAllTextAsync(LedgerPath, string.Empty);

        _firstLedger = new PersistentDedupLedger(workloadDirectory, legacyLedgerDirectory: _ledgerDirectory);
        await _firstLedger.InitializeAsync();

        File.Exists(LedgerPath).Should().BeTrue("adoption never overwrites a ledger the workload already owns");
    }

    [Fact]
    public async Task Appends_BelowThreshold_DoNotCompact()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory, compactionMinLines: 100);
        await _firstLedger.InitializeAsync();
        var evt = CreateTradeEvent("SPY", 1);

        (await _firstLedger.IsDuplicateAsync(evt)).Should().BeFalse();
        var reserved = await _firstLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery);
        await _firstLedger.CommitDurableAsync([reserved.Reservation]);

        await _firstLedger.DisposeAsync();
        _firstLedger = null;
        (await ReadLedgerLinesAsync()).Should().HaveCount(2, "both lines for the identity stay until the file is worth rewriting");
    }

    [Fact]
    public async Task Appends_LedgerNeverLoaded_DoNotCompactAwayLinesItNeverRead()
    {
        // Compaction rewrites the file from memory, so an instance that did not load the file
        // must leave lines it does not know about alone.
        var freshTicks = DateTimeOffset.UtcNow.Ticks;
        var existing = Enumerable.Range(0, 5)
            .Select(i => $"{{\"k\":\"unread-{i}\",\"t\":{freshTicks.ToString(CultureInfo.InvariantCulture)},\"v\":2}}")
            .ToArray();
        await File.WriteAllLinesAsync(LedgerPath, existing);
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory, compactionMinLines: 5);

        for (var sequence = 1; sequence <= 20; sequence++)
            (await _firstLedger.IsDuplicateAsync(CreateTradeEvent("SPY", sequence))).Should().BeFalse();

        await _firstLedger.DisposeAsync();
        _firstLedger = null;
        var lines = await ReadLedgerLinesAsync();
        lines.Should().HaveCount(existing.Length + 20);
        lines.Take(existing.Length).Should().Equal(existing);
    }

    [Fact]
    public async Task IsDuplicateAsync_AdmissionCancelled_IsNotWrittenByALaterCompaction()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory, compactionMinLines: 2);
        await _firstLedger.InitializeAsync();
        var kept = CreateTradeEvent("IWM", 1);
        var cancelled = CreateTradeEvent("IWM", 2);
        (await _firstLedger.IsDuplicateAsync(kept)).Should().BeFalse();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var admission = async () => await _firstLedger.IsDuplicateAsync(cancelled, cts.Token);
        await admission.Should().ThrowAsync<OperationCanceledException>();

        // The failed admission recorded nothing durable, so neither a rewrite nor a restart may
        // treat its retry as a duplicate.
        await _firstLedger.CompactAsync();
        (await ReadLedgerLinesAsync()).Should().ContainSingle();
        await _firstLedger.DisposeAsync();
        _firstLedger = null;

        _secondLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _secondLedger.InitializeAsync();
        (await _secondLedger.IsDuplicateAsync(kept)).Should().BeTrue();
        (await _secondLedger.IsDuplicateAsync(cancelled)).Should().BeFalse();
    }

    [Fact]
    public async Task FlushAsync_WhileAppendsCompactTheLedger_DoesNotThrow()
    {
        // Compaction closes the writer while it holds the write lock. A flush that saw the writer
        // open and then waited for that lock must not dereference the closed writer.
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory, compactionMinLines: 2);
        await _firstLedger.InitializeAsync();
        var ledger = _firstLedger;
        var appendsDone = 0;

        var flusher = Task.Run(async () =>
        {
            while (Volatile.Read(ref appendsDone) == 0)
                await ledger.FlushAsync();
        });

        try
        {
            // With one line per identity the file doubles between compactions: about eleven here.
            for (var sequence = 1; sequence <= 2_000; sequence++)
                (await ledger.IsDuplicateAsync(CreateTradeEvent("QQQ", sequence))).Should().BeFalse();
        }
        finally
        {
            Volatile.Write(ref appendsDone, 1);
        }

        // Awaiting the flusher rethrows anything a flush threw.
        await flusher.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task Compaction_KeepsWhatCommitsMeanwhile_AndLosesNothingWhenItIsCutShort()
    {
        const int before = 3_000;
        const int during = 1_000;
        var events = Enumerable.Range(1, before + during).Select(i => CreateTradeEvent("AAPL", i)).ToArray();
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();
        await CommitAsync(_firstLedger, events.Take(before));

        var compactions = Task.Run(async () =>
        {
            for (var i = 0; i < 10; i++)
                await _firstLedger.CompactAsync();
        });
        foreach (var chunk in events.Skip(before).Chunk(10))
            await CommitAsync(_firstLedger, chunk);
        await compactions;
        await _firstLedger.CompactAsync();

        _firstLedger.DiskLineCount.Should().Be(events.Length);
        await _firstLedger.DisposeAsync();
        _firstLedger = null;

        // What a crash during a later rewrite leaves behind: the old file and a partial new one.
        await File.WriteAllTextAsync(LedgerPath + ".tmp", "{\"k\":\"par");
        (await ReadLedgerLinesAsync()).Should().HaveCount(events.Length);
        _secondLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _secondLedger.InitializeAsync();
        foreach (var evt in events)
            (await _secondLedger.TryReserveAsync(evt, DedupLookupScope.WalRecovery)).Status
                .Should().Be(DedupReservationStatus.Duplicate);
        await _secondLedger.CompactAsync();
        _secondLedger.DiskLineCount.Should().Be(events.Length);
        File.Exists(LedgerPath + ".tmp").Should().BeFalse();
    }

    [Fact]
    public async Task Compaction_StatesAConfirmationThatALaterLegacySightingRefreshed()
    {
        var older = DateTimeOffset.UtcNow.AddHours(-2).Ticks;
        var newer = DateTimeOffset.UtcNow.AddHours(-1).Ticks;
        await File.WriteAllLinesAsync(LedgerPath,
        [
            string.Create(CultureInfo.InvariantCulture, $"{{\"k\":\"a\",\"t\":{older},\"v\":2}}"),
            "torn {",
            string.Create(CultureInfo.InvariantCulture, $"{{\"k\":\"b\",\"t\":{newer}}}"),
            string.Create(CultureInfo.InvariantCulture, $"{{\"k\":\"a\",\"t\":{newer}}}"),
        ]);
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();

        await _firstLedger.CompactAsync();

        (await ReadLedgerLinesAsync()).Should().BeEquivalentTo(
            string.Create(CultureInfo.InvariantCulture, $"{{\"k\":\"b\",\"t\":{newer}}}"),
            string.Create(CultureInfo.InvariantCulture, $"{{\"k\":\"a\",\"t\":{newer},\"v\":2}}"));
    }

    [Fact]
    public async Task Compaction_DropsLinesOfACommitThatNeverReachedTheDisk()
    {
        _firstLedger = new PersistentDedupLedger(_ledgerDirectory);
        await _firstLedger.InitializeAsync();
        var kept = CreateTradeEvent("SPY", 1);
        var failed = CreateTradeEvent("SPY", 2);
        await CommitAsync(_firstLedger, [kept]);
        _firstLedger.FlushToDisk = _ => throw new IOException("simulated fsync failure");
        var commit = () => CommitAsync(_firstLedger, [failed]);
        await commit.Should().ThrowAsync<IOException>();

        await _firstLedger.CompactAsync();

        (await ReadLedgerLinesAsync()).Should().ContainSingle();
    }

    private static async Task CommitAsync(PersistentDedupLedger ledger, IEnumerable<MarketEvent> events)
    {
        var reservations = new List<DedupReservation>();
        foreach (var evt in events)
        {
            var claim = await ledger.TryReserveAsync(evt, DedupLookupScope.LiveIngress);
            claim.Status.Should().Be(DedupReservationStatus.Reserved);
            reservations.Add(claim.Reservation);
        }

        await ledger.CommitDurableAsync(reservations);
    }

    private string LedgerPath => Path.Combine(_ledgerDirectory, "dedup_ledger.jsonl");

    private async Task<string[]> ReadLedgerLinesAsync()
        => [.. (await File.ReadAllLinesAsync(LedgerPath)).Where(static line => !string.IsNullOrWhiteSpace(line))];

    private static MarketEvent CreateAggregateEvent(
        string symbol,
        DateTimeOffset start,
        Meridian.Domain.Models.AggregateTimeframe timeframe)
    {
        var end = timeframe == Meridian.Domain.Models.AggregateTimeframe.Second
            ? start.AddSeconds(1)
            : start.AddMinutes(1);
        var bar = new Meridian.Domain.Models.AggregateBar(
            Symbol: symbol,
            StartTime: start,
            EndTime: end,
            Open: 100m,
            High: 101m,
            Low: 99m,
            Close: 100.5m,
            Volume: 1_000,
            Timeframe: timeframe,
            Source: "POLYGON",
            SequenceNumber: 0);

        return MarketEvent.AggregateBar(end, symbol, bar, source: "POLYGON");
    }

    // The ledger identifies a trade by timestamp, price, size, aggressor and venue; the sequence
    // number is not part of it. Stamping fixtures with the wall clock therefore let two trades
    // built in the same clock tick collapse into one identity, which failed tests intermittently.
    // Each sequence gets its own fixed timestamp instead.
    private static readonly DateTimeOffset TradeFixtureEpoch = new(2026, 1, 5, 14, 30, 0, TimeSpan.Zero);

    private static MarketEvent CreateTradeEvent(string symbol, long sequence)
    {
        var trade = new Trade(
            Timestamp: TradeFixtureEpoch.AddMilliseconds(sequence),
            Symbol: symbol,
            Price: 100.25m,
            Size: 100,
            Aggressor: AggressorSide.Buy,
            SequenceNumber: sequence,
            StreamId: "TEST",
            Venue: "XNAS");

        return MarketEvent.Trade(
            DateTimeOffset.UtcNow,
            symbol,
            trade,
            "TEST",
            sequence);
    }
}
