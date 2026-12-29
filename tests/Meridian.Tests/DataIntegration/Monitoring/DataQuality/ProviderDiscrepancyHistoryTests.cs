using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.DataIntegration.Monitoring.DataQuality;
using Meridian.Execution.Sdk;
using Xunit;

namespace Meridian.Tests.DataIntegration.Monitoring.DataQuality;

/// <summary>Differences between live providers survive a restart and can be read against a strategy decision.</summary>
public sealed class ProviderDiscrepancyHistoryTests : IDisposable
{
    private static readonly TimeSpan Never = TimeSpan.FromDays(1);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"provider-differences-{Guid.NewGuid():N}");
    private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;

    private DateOnly Today => DateOnly.FromDateTime(_now.UtcDateTime);

    [Fact]
    public async Task RepeatedDifference_IsOneRowWithItsCountAndLargestValues_AndSurvivesARestart()
    {
        await using (var quality = Monitor())
        {
            quality.ProcessTrade("aapl", _now, 100m, 10m, provider: "polygon");
            quality.ProcessTrade("aapl", _now, 102m, 10m, provider: "alpaca"); // 2 / 102 = 1.960784%
            quality.ProcessTrade("aapl", _now, 105m, 10m, provider: "alpaca"); // 5 / 105 = 4.761905%
            quality.ProcessTrade("aapl", _now, 103m, 10m, provider: "alpaca"); // 3 / 103 = 2.912621%
        }

        // Universe discovery, gap analysis and exports read every *.jsonl* file below the data root.
        Directory.EnumerateFiles(_directory).Should().ContainSingle().Which.Should().NotContain(".jsonl");
        await using var restarted = Monitor();
        restarted.CrossProvider.GetRecentDiscrepancies().Should().BeEmpty("memory starts empty");
        var saved = await restarted.DiscrepancyHistory!.ReadAsync("AAPL", Today, "Trade");

        saved.UnreadableRows.Should().Be(0);
        saved.RowCount.Should().Be(1);
        var row = saved.Rows.Should().ContainSingle().Subject;
        row.Symbol.Should().Be("AAPL");
        row.Occurrences.Should().Be(3);
        (row.Provider1, row.Value1, row.Provider2, row.Value2).Should().Be(("alpaca", "105", "polygon", "100"));
        row.RelativeDifferencePercent.Should().Be(4.761905m);
        row.TolerancePercent.Should().Be(0.5);
        (await restarted.DiscrepancyHistory.ReadAsync("AAPL", Today, "Quote")).RowCount.Should().Be(0);
        (await restarted.DiscrepancyHistory.ReadAsync("MSFT", Today, "Trade")).RowCount.Should().Be(0);
    }

    [Fact]
    public async Task PendingDifference_IsReadable_AndIsNotCountedTwiceOnceWritten()
    {
        await using var history = new ProviderDiscrepancyHistory(_directory, 30, Never);
        history.Record(Difference(_now));

        (await history.ReadAsync("AAPL", Today, "Trade")).RowCount.Should().Be(1);
        await history.FlushAsync();
        (await history.ReadAsync("AAPL", Today, "Trade")).RowCount.Should().Be(1);
    }

    [Fact]
    public async Task LineCutShortByACrash_IsReported_AndDoesNotSwallowTheNextRow()
    {
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(Path.Combine(_directory, $"{Today:yyyy-MM-dd}.ndjson"), "{\"symbol\":\"AAPL\",\"fie");
        await using var history = new ProviderDiscrepancyHistory(_directory, 30, Never);
        history.Record(Difference(_now));
        await history.FlushAsync();

        var saved = await history.ReadAsync("AAPL", Today, "Trade");
        saved.UnreadableRows.Should().Be(1);
        saved.Rows.Should().ContainSingle();
    }

    [Fact]
    public async Task FailedWrite_IsRetriedWithoutLosingTheCount()
    {
        await using var history = new ProviderDiscrepancyHistory(_directory, 30, Never);
        // A directory where the day's file belongs makes the write fail.
        var path = Path.Combine(_directory, $"{Today:yyyy-MM-dd}.ndjson");
        Directory.CreateDirectory(path);
        history.Record(Difference(_now));
        await history.FlushAsync();
        history.Record(Difference(_now));
        Directory.Delete(path);
        await history.FlushAsync();

        (await history.ReadAsync("AAPL", Today, "Trade")).Rows.Should().ContainSingle().Which.Occurrences.Should().Be(2);
    }

    [Fact]
    public async Task OnlyDayFilesPastThePeriodKept_AreDeleted()
    {
        Directory.CreateDirectory(_directory);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        string Day(int ago) => $"{today.AddDays(-ago):yyyy-MM-dd}.ndjson";
        foreach (var name in new[] { Day(31), Day(30), Day(29), Day(0), "notes.ndjson" })
            await File.WriteAllTextAsync(Path.Combine(_directory, name), "");
        await using var history = new ProviderDiscrepancyHistory(_directory, 30, Never);

        await history.FlushAsync();

        Directory.EnumerateFiles(_directory).Select(Path.GetFileName).Should().BeEquivalentTo([Day(29), Day(0), "notes.ndjson"]);
    }

    [Fact]
    public void DecisionAgreement_JudgesTheDecisionsOwnPrice_EvenBeforeTheComparisonSeesIt()
    {
        using var comparisons = new CrossProviderComparisonService();
        var source = new CrossProviderDecisionAgreementSource(comparisons);
        comparisons.RecordTrade("AAPL", "POLYGON", _now, 100m, 10m);
        comparisons.RecordTrade("AAPL", "ALPACA", _now, 100m, 10m);
        comparisons.RecordQuote("AAPL", "POLYGON", _now, 100m, 0m, 1m, 1m);
        comparisons.RecordQuote("AAPL", "ALPACA", _now, 100m, 101m, 1m, 1m);

        // ALPACA's bad tick has not been compared yet; its previous one agreed.
        var disputed = source.Read("AAPL", "ALPACA", _now, TradeAt(125m));
        disputed.Dispute.Should().Be(new StrategyDecisionDispute("Price", "125", "POLYGON", "100", 20m, 0.5));
        source.Read("AAPL", "ALPACA", _now, new BboQuotePayload(_now, "AAPL", 100m, 1, 101m, 1, 100.5m, 1m, 1)).Status
            .Should().Be(StrategyDecisionAgreementStatuses.NotCompared, "nobody else supplied an ask");
    }

    [Fact]
    public void DecisionAgreement_SaysDisputedWithinToleranceOrNotCompared()
    {
        using var comparisons = new CrossProviderComparisonService();
        var source = new CrossProviderDecisionAgreementSource(comparisons);
        comparisons.RecordTrade("AAPL", "ALPACA", _now, 0.00002m, 10m);

        source.Read("AAPL", "ALPACA", _now, TradeAt(0.00002m)).Status
            .Should().Be(StrategyDecisionAgreementStatuses.NotCompared, "one source alone proves nothing");

        comparisons.RecordTrade("AAPL", "POLYGON", _now, 0.000025m, 10m);
        var disputed = source.Read("AAPL", "POLYGON", _now, TradeAt(0.000025m));
        disputed.Status.Should().Be(StrategyDecisionAgreementStatuses.Disputed);
        // 0.000005 / 0.000025 = 20%, and the exact values are kept.
        disputed.Dispute.Should().Be(new StrategyDecisionDispute("Price", "0.000025", "ALPACA", "0.00002", 20m, 0.5));

        comparisons.RecordTrade("AAPL", "POLYGON", _now, 0.00002m, 10m);
        var agreed = source.Read("AAPL", "ALPACA", _now, TradeAt(0.00002m));
        agreed.Status.Should().Be(StrategyDecisionAgreementStatuses.WithinTolerance);
        agreed.Dispute.Should().BeNull();

        source.Read("AAPL", "ALPACA", _now.AddMinutes(1), TradeAt(0.00002m)).Status
            .Should().Be(StrategyDecisionAgreementStatuses.NotCompared, "an old comparison says nothing about this price");
        source.Read("AAPL", "IB", _now, TradeAt(0.000025m)).Status
            .Should().Be(StrategyDecisionAgreementStatuses.Disputed, "a provider that was quiet until now is still judged on its price");
        source.Read("AAPL", "ALPACA", _now, new BboQuotePayload(_now, "AAPL", 0.00002m, 1, 0.00002m, 1, 0.00002m, 0m, 1)).Status
            .Should().Be(StrategyDecisionAgreementStatuses.NotCompared);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, recursive: true);
    }

    private DataQualityMonitoringService Monitor() => new(new DataQualityMonitoringConfig
    {
        DiscrepancyHistoryDirectory = _directory,
        CrossProviderConfig = new CrossProviderConfig { ComparisonWindowSeconds = 60 }
    });

    private Trade TradeAt(decimal price) => new(_now, "AAPL", price, 1, AggressorSide.Buy, 1);

    private static ProviderDiscrepancy Difference(DateTimeOffset at) => new(
        at, "PriceDifference", "alpaca", "polygon", "Price", "101.0000", "100.0000", 1d, DiscrepancySeverity.Medium)
    { Symbol = "AAPL", RelativeDifferencePercent = 0.990099m };
}
