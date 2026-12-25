using System.Text;
using FluentAssertions;
using Meridian.Contracts.DataQuality;
using Meridian.Core.Config;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Meridian.Tests.Execution.ProviderDispute;

/// <summary>
/// Durable retention of live cross-provider discrepancies: what is written, how it is bounded, and
/// how a restart reads it back. Compiled with the execution tests because the order-path annotation
/// consumes the same store.
/// </summary>
public sealed class ProviderDiscrepancyRetentionTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T15:30:00Z");
    private static readonly TimeProvider Clock = new FixedClock(Now);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Meridian.Tests", "provider-discrepancies", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ComparisonDiscrepancies_ArePersistedAndReadBackAfterRestart()
    {
        using (var comparison = new CrossProviderComparisonService())
        {
            await using var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0 });
            store.Attach(comparison);

            var at = DateTimeOffset.UtcNow;
            comparison.RecordTrade("spy", "alpaca", at, 100m, 10m);
            comparison.RecordTrade("spy", "polygon", at, 102m, 10m);
            await store.FlushAsync();

            store.WrittenCount.Should().Be(1);
        }

        await using var reopened = new JsonlProviderDiscrepancyStore(_root);
        var (records, truncated) = await reopened.ReadAsync("SPY", DateOnly.FromDateTime(DateTime.UtcNow), 10);

        truncated.Should().BeFalse();
        var record = records.Should().ContainSingle().Subject;
        record.Symbol.Should().Be("SPY");
        record.EventType.Should().Be("Trade");
        record.Field.Should().Be("Price");
        new[] { record.Provider1, record.Provider2 }.Should().BeEquivalentTo("alpaca", "polygon");
        record.RelativeDifferencePercent.Should().BeApproximately(1.9608m, 0.0001m);
        record.TolerancePercent.Should().Be(CrossProviderTolerancePolicy.DefaultPriceTolerancePercent);
        record.IsInformational.Should().BeFalse();
    }

    [Fact]
    public async Task RepeatDiscrepanciesForTheSamePair_ArePersistedOncePerInterval_ButAllStayInMemory()
    {
        var clock = new ManualClock(Now);
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 1_000 }, clock);

        clock.RecordAt(store, Now, Record(Now, 1.0m));
        clock.RecordAt(store, Now.AddMilliseconds(400), Record(Now.AddMilliseconds(400), 1.2m));
        clock.RecordAt(store, Now.AddMilliseconds(1_000), Record(Now.AddMilliseconds(1_000), 1.1m));
        await store.FlushAsync();

        store.WrittenCount.Should().Be(2);
        store.GetRecent("SPY", Now.AddSeconds(-1), Now.AddSeconds(2)).Should().HaveCount(3);
        var (records, _) = await store.ReadAsync("SPY", DateOnly.FromDateTime(Now.UtcDateTime), 10);
        records.Select(item => item.RelativeDifferencePercent).Should().Equal(1.0m, 1.1m);
    }

    [Fact]
    public async Task DayFileStopsAtItsRecordCap_AndCountsTheOverflowAsDropped()
    {
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0, MaxRecordsPerDay = 2 }, Clock);

        for (var index = 0; index < 5; index++)
            store.Record(Record(Now.AddSeconds(index), 1m + index));
        await store.FlushAsync();

        store.WrittenCount.Should().Be(2);
        store.DroppedCount.Should().Be(3);
        var (records, _) = await store.ReadAsync("SPY", DateOnly.FromDateTime(Now.UtcDateTime), 10);
        records.Should().HaveCount(2);

        var coverage = await store.ReadCoverageAsync(DateOnly.FromDateTime(Now.UtcDateTime));
        coverage.DayCapReached.Should().BeTrue();
        coverage.DayCapReachedAt.Should().Be(Now, "receipt time of the first record the cap dropped");
        coverage.DroppedCount.Should().Be(3);
        coverage.DroppedHoursUtc.Should().Equal(15);
    }

    [Fact]
    public async Task Retention_DeletesDayFilesOlderThanTheWindow_AndKeepsRecentOnes()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "2026-11-20.jsonl"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "2026-11-24.jsonl"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "2026-11-25.jsonl"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(_root, "notes.jsonl"), "{}\n");
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { RetentionDays = 7 }, Clock);

        await store.ApplyRetentionAsync();

        // Seven UTC days ending 2026-12-01 start on 2026-11-25.
        File.Exists(Path.Combine(_root, "2026-11-20.jsonl")).Should().BeFalse();
        File.Exists(Path.Combine(_root, "2026-11-24.jsonl")).Should().BeFalse();
        File.Exists(Path.Combine(_root, "2026-11-25.jsonl")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "notes.jsonl")).Should().BeTrue("files that are not day files are not the store's to delete");
    }

    [Fact]
    public async Task Retention_AlsoDeletesExpiredCoverageSidecars()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "2026-11-24.coverage.json"), "{}");
        await File.WriteAllTextAsync(Path.Combine(_root, "2026-11-25.coverage.json"), "{}");
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { RetentionDays = 7 }, Clock);

        await store.ApplyRetentionAsync();

        File.Exists(Path.Combine(_root, "2026-11-24.coverage.json")).Should().BeFalse();
        File.Exists(Path.Combine(_root, "2026-11-25.coverage.json")).Should().BeTrue();
    }

    [Fact]
    public async Task ReceiptTimeIsStampedFromTheStoreClock_AndFilesTheRecord_WhileObservedAtStaysAsEvidence()
    {
        // The provider feed's clock is a day behind; receipt time decides the day file and the window.
        var providerTime = Now.AddDays(-1).AddMinutes(-7);
        await using (var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0 }, Clock))
        {
            store.Record(Record(providerTime, 1m) with { RecordedAt = Now.AddYears(-3) });
            store.GetRecent("SPY", Now.AddSeconds(-1), Now).Should().ContainSingle()
                .Which.RecordedAt.Should().Be(Now, "a supplied receipt time is replaced by the store's");
            await store.FlushAsync();
        }

        File.Exists(Path.Combine(_root, "2026-12-01.jsonl")).Should().BeTrue();
        File.Exists(Path.Combine(_root, "2026-11-30.jsonl")).Should().BeFalse();
        await using var reopened = new JsonlProviderDiscrepancyStore(_root, clock: Clock);
        var record = (await reopened.ReadAsync("SPY", new DateOnly(2026, 12, 1), 10)).Records.Should().ContainSingle().Subject;
        record.ObservedAt.Should().Be(providerTime);
        record.RecordedAt.Should().Be(Now);
    }

    [Fact]
    public async Task LinesWrittenBeforeReceiptTimeWasStamped_ReadBackWithObservedAtAsTheirReceiptTime()
    {
        Directory.CreateDirectory(_root);
        // Exact shape the first release wrote: no recordedAt, filed by the observed day.
        await File.WriteAllTextAsync(Path.Combine(_root, "2026-12-01.jsonl"),
            "{\"symbol\":\"SPY\",\"eventType\":\"Trade\",\"field\":\"Price\",\"discrepancyType\":\"PriceDifference\","
            + "\"provider1\":\"alpaca\",\"provider2\":\"polygon\",\"value1\":\"100\",\"value2\":\"101\","
            + "\"relativeDifferencePercent\":0.99,\"tolerancePercent\":0.5,\"assetClass\":null,\"isInformational\":false,"
            + "\"severity\":\"High\",\"observedAt\":\"2026-12-01T09:15:00+00:00\"}\n");
        await using var store = new JsonlProviderDiscrepancyStore(_root, clock: Clock);

        var record = (await store.ReadAsync("SPY", new DateOnly(2026, 12, 1), 10)).Records.Should().ContainSingle().Subject;

        record.RecordedAt.Should().BeNull();
        record.ReceivedAt().Should().Be(DateTimeOffset.Parse("2026-12-01T09:15:00Z"));
        (await store.ReadCoverageAsync(new DateOnly(2026, 12, 1))).Known.Should().BeFalse(
            "a day retained before coverage was recorded is reported as not covered, not as watched");
    }

    [Fact]
    public async Task Coverage_StartsAtAttachment_AdvancesOnFlush_AndSurvivesARestartAsSeparateIntervals()
    {
        var clock = new ManualClock(Now);
        var day = DateOnly.FromDateTime(Now.UtcDateTime);
        using var comparison = new CrossProviderComparisonService();
        await using (var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0 }, clock))
        {
            store.Record(Record(Now, 1m));
            await store.FlushAsync();
            (await store.ReadCoverageAsync(day)).FirstCoveredAt.Should().BeNull("nothing was listening before attachment");

            clock.UtcNow = Now.AddMinutes(1);
            store.Attach(comparison);
            clock.UtcNow = Now.AddMinutes(20);
            await store.FlushAsync();

            var running = await store.ReadCoverageAsync(day);
            running.Known.Should().BeTrue();
            running.Intervals.Should().Equal(new RetainedDiscrepancyCoverageInterval(Now.AddMinutes(1), Now.AddMinutes(20)));
            store.Detach(comparison);
            clock.UtcNow = Now.AddMinutes(25);
        }

        File.Exists(Path.Combine(_root, "2026-12-01.coverage.json")).Should().BeTrue();
        clock.UtcNow = Now.AddMinutes(40);
        await using var reopened = new JsonlProviderDiscrepancyStore(_root, clock: clock);
        reopened.Attach(comparison);
        clock.UtcNow = Now.AddMinutes(50);
        await reopened.FlushAsync();

        var coverage = await reopened.ReadCoverageAsync(day);
        coverage.Intervals.Should().Equal(
            new RetainedDiscrepancyCoverageInterval(Now.AddMinutes(1), Now.AddMinutes(20)),
            new RetainedDiscrepancyCoverageInterval(Now.AddMinutes(40), Now.AddMinutes(50)));
        coverage.FirstCoveredAt.Should().Be(Now.AddMinutes(1));
        coverage.LastCoveredAt.Should().Be(Now.AddMinutes(50));
        coverage.DroppedCount.Should().Be(0);
        coverage.DayCapReached.Should().BeFalse();
        (await reopened.ReadCoverageAsync(day.AddDays(-1))).Should().Be(RetainedDiscrepancyCoverage.Unknown);
        reopened.Detach(comparison);
    }

    [Fact]
    public async Task Coverage_NeverAdvancesPastARecordThatIsStampedButNotYetQueued()
    {
        var clock = new ManualClock(Now);
        var day = DateOnly.FromDateTime(Now.UtcDateTime);
        using var comparison = new CrossProviderComparisonService();
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0 }, clock);
        store.Attach(comparison);
        RetainedDiscrepancyCoverage? whileInFlight = null;
        store.AfterStampForTesting = _ =>
        {
            // The recording thread is "preempted" here: time moves on and a flush checkpoints coverage.
            clock.UtcNow = Now.AddMinutes(10);
            store.FlushAsync().GetAwaiter().GetResult();
            whileInFlight = store.ReadCoverageAsync(day).GetAwaiter().GetResult();
        };

        clock.RecordAt(store, Now.AddMinutes(2), Record(Now.AddMinutes(2), 1m));
        store.AfterStampForTesting = null;

        whileInFlight!.LastCoveredAt.Should().Be(Now.AddMinutes(2),
            "coverage stops at the receipt time of a record that is neither written nor counted as dropped");
        await store.FlushAsync();
        var settled = await store.ReadCoverageAsync(day);
        settled.LastCoveredAt.Should().Be(Now.AddMinutes(10));
        store.WrittenCount.Should().Be(1);
        store.Detach(comparison);
    }

    [Fact]
    public async Task Coverage_ThatRunsPastMidnight_IsSplitAcrossBothUtcDays()
    {
        var start = DateTimeOffset.Parse("2026-12-01T23:50:00Z");
        var clock = new ManualClock(start);
        using var comparison = new CrossProviderComparisonService();
        await using var store = new JsonlProviderDiscrepancyStore(_root, clock: clock);
        store.Attach(comparison);

        clock.UtcNow = start.AddMinutes(20);
        await store.FlushAsync();

        var midnight = DateTimeOffset.Parse("2026-12-02T00:00:00Z");
        (await store.ReadCoverageAsync(new DateOnly(2026, 12, 1))).Intervals
            .Should().Equal(new RetainedDiscrepancyCoverageInterval(start, midnight));
        (await store.ReadCoverageAsync(new DateOnly(2026, 12, 2))).Intervals
            .Should().Equal(new RetainedDiscrepancyCoverageInterval(midnight, start.AddMinutes(20)));
        store.Detach(comparison);
    }

    [Fact]
    public async Task DisabledRetention_ReportsNoCoverage()
    {
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { Enabled = false }, Clock);
        using var comparison = new CrossProviderComparisonService();
        store.Attach(comparison);

        (await store.ReadCoverageAsync(DateOnly.FromDateTime(Now.UtcDateTime))).Known.Should().BeFalse();
        store.Detach(comparison);
    }

    [Fact]
    public async Task ReadAsync_SkipsATornTail_AndOtherSymbols_AndReportsTruncation()
    {
        await using (var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0 }, Clock))
        {
            store.Record(Record(Now, 1m));
            store.Record(Record(Now.AddSeconds(1), 2m));
            store.Record(Record(Now.AddSeconds(2), 3m) with { Symbol = "QQQ" });
            store.Record(Record(Now.AddSeconds(3), 4m));
            await store.FlushAsync();
        }

        await File.AppendAllTextAsync(Path.Combine(_root, "2026-12-01.jsonl"), "{\"symbol\":\"SPY\",\"fie", Encoding.UTF8);
        await using var reopened = new JsonlProviderDiscrepancyStore(_root, clock: Clock);

        var (limited, truncated) = await reopened.ReadAsync("spy", new DateOnly(2026, 12, 1), 2);
        limited.Should().HaveCount(2);
        truncated.Should().BeTrue();
        var (all, moreRetained) = await reopened.ReadAsync("SPY", new DateOnly(2026, 12, 1), 10);
        all.Select(item => item.RelativeDifferencePercent).Should().Equal(1m, 2m, 4m);
        moreRetained.Should().BeFalse();
        (await reopened.ReadAsync("SPY", new DateOnly(2026, 11, 30), 10)).Records.Should().BeEmpty();
    }

    [Fact]
    public async Task DisabledRetention_WritesNothing_ButKeepsTheInMemoryIndex()
    {
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { Enabled = false }, Clock);

        store.Record(Record(Now, 1m));
        await store.FlushAsync();

        Directory.Exists(_root).Should().BeFalse();
        store.GetRecent("SPY", Now.AddSeconds(-1), Now).Should().ContainSingle();
    }

    [Fact]
    public async Task FullQueue_DropsInsteadOfBlockingTheMarketDataPath_AndAccountsForEveryRecord()
    {
        var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0, MaxPendingRecords = 1 }, Clock);
        var record = () =>
        {
            for (var index = 0; index < 2_000; index++)
                store.Record(Record(Now.AddMilliseconds(index), 1m));
        };

        record.ExecutionTime().Should().BeLessThan(TimeSpan.FromSeconds(5));
        await store.DisposeAsync();

        // Once drained, each offered record was either written or counted as dropped: none vanished.
        (store.WrittenCount + store.DroppedCount).Should().Be(2_000);
        store.WrittenCount.Should().BeGreaterThan(0);
        await using var reopened = new JsonlProviderDiscrepancyStore(_root, clock: Clock);
        var (records, _) = await reopened.ReadAsync("SPY", DateOnly.FromDateTime(Now.UtcDateTime), 5_000);
        records.Should().HaveCount((int)store.WrittenCount);
        if (store.DroppedCount > 0)
        {
            var coverage = await reopened.ReadCoverageAsync(DateOnly.FromDateTime(Now.UtcDateTime));
            coverage.DroppedCount.Should().Be(store.DroppedCount, "queue drops are attributed to their receipt day");
            coverage.DroppedHoursUtc.Should().Equal(15);
        }
    }

    [Theory]
    [InlineData("RetentionDays", "0")]
    [InlineData("RetentionDays", "91")]
    [InlineData("MaxPendingRecords", "0")]
    [InlineData("MinRecordIntervalMilliseconds", "-1")]
    [InlineData("DisputeWindowSeconds", "0")]
    [InlineData("DisputeWindowSeconds", "ten")]
    [InlineData("Enabled", "maybe")]
    public void Options_RejectOutOfRangeOrMalformedValues(string key, string value)
    {
        var act = () => ProviderDiscrepancyRetentionOptions.Parse(
            name => name == $"{ProviderDiscrepancyRetentionOptions.SectionKey}:{key}" ? value : null);

        act.Should().Throw<ArgumentException>().WithMessage($"*{key}*");
    }

    [Fact]
    public void Options_AbsentKeysKeepDefaults_AndPresentKeysApply()
    {
        var options = ProviderDiscrepancyRetentionOptions.Parse(name => name switch
        {
            "ProviderDiscrepancyRetention:RetentionDays" => "30",
            "ProviderDiscrepancyRetention:DisputeWindowSeconds" => " 15 ",
            _ => null
        });

        options.RetentionDays.Should().Be(30);
        options.DisputeWindowSeconds.Should().Be(15);
        options.MaxPendingRecords.Should().Be(ProviderDiscrepancyRetentionOptions.Default.MaxPendingRecords);
        options.Enabled.Should().BeTrue();
    }

    [Fact]
    public void Composition_UsesConfiguredRetention_AndFallsBackToDefaultsWhenInvalid()
    {
        static Microsoft.Extensions.Configuration.IConfiguration Config(params (string Key, string Value)[] values) =>
            new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(values.Select(pair => new KeyValuePair<string, string?>(pair.Key, pair.Value)))
                .Build();

        Meridian.Application.Composition.Features.PipelineFeatureRegistration
            .ResolveDiscrepancyRetentionOptions(Config(("ProviderDiscrepancyRetention:RetentionDays", "14")))
            .RetentionDays.Should().Be(14);
        Meridian.Application.Composition.Features.PipelineFeatureRegistration
            .ResolveDiscrepancyRetentionOptions(Config(("ProviderDiscrepancyRetention:RetentionDays", "900")))
            .Should().Be(ProviderDiscrepancyRetentionOptions.Default);
        Meridian.Application.Composition.Features.PipelineFeatureRegistration
            .ResolveDiscrepancyRetentionOptions(null)
            .Should().Be(ProviderDiscrepancyRetentionOptions.Default);
    }

    [Fact]
    public void Store_RejectsInvalidOptionsAtConstruction()
    {
        var act = () => new JsonlProviderDiscrepancyStore(_root, new() { RetentionDays = 0 });

        act.Should().Throw<ArgumentException>();
    }

    internal static ProviderDiscrepancyRecord Record(
        DateTimeOffset at, decimal percent, string field = "Price", bool informational = false, string symbol = "SPY") =>
        new(symbol, field == "Price" || field == "Volume" ? "Trade" : "Quote", field, field + "Difference",
            "alpaca", "polygon", "100.0000", "101.0000", percent, 0.5, null, informational, "High", at);

    internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>A receipt clock the test moves, forwards or backwards.</summary>
    internal sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => UtcNow;

        /// <summary>Records <paramref name="record"/> as received at <paramref name="receivedAt"/>.</summary>
        public void RecordAt(JsonlProviderDiscrepancyStore store, DateTimeOffset receivedAt, ProviderDiscrepancyRecord record)
        {
            UtcNow = receivedAt;
            store.Record(record);
        }
    }
}
