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
        await using var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 1_000 }, Clock);

        store.Record(Record(Now, 1.0m));
        store.Record(Record(Now.AddMilliseconds(400), 1.2m));
        store.Record(Record(Now.AddMilliseconds(1_000), 1.1m));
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
    public void FullQueue_DropsInsteadOfBlockingTheMarketDataPath()
    {
        var store = new JsonlProviderDiscrepancyStore(_root, new() { MinRecordIntervalMilliseconds = 0, MaxPendingRecords = 1 }, Clock);
        try
        {
            var record = () =>
            {
                for (var index = 0; index < 2_000; index++)
                    store.Record(Record(Now.AddMilliseconds(index), 1m));
            };

            record.ExecutionTime().Should().BeLessThan(TimeSpan.FromSeconds(5));
            (store.WrittenCount + store.DroppedCount).Should().BeLessThanOrEqualTo(2_000);
        }
        finally
        {
            store.Dispose();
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
}
