using FluentAssertions;
using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Events;
using Meridian.Storage.Backfill;
using Meridian.Testing;

namespace Meridian.Tests.Storage;

/// <summary>
/// Scenario coverage for DL-45 decision F (#4868): a restated adjusted price series switches as a
/// whole or not at all. Every scenario uses a synthetic split-adjusted AAPL series from stooq with
/// three sessions first stored at 200, 202 and 204. After a 2-for-1 split the source restates them
/// as 100, 101 and 102. A reader must never mix the two price scales.
/// </summary>
public sealed class SeriesDownloadsScenarioTests
{
    private static readonly DateTimeOffset FirstStored = new(2026, 7, 2, 1, 0, 0, TimeSpan.Zero);
    private static readonly DateOnly Today = new(2026, 7, 2);
    private static readonly DateOnly Jan2 = new(2024, 1, 2);
    private static readonly DateOnly Jan3 = new(2024, 1, 3);
    private static readonly DateOnly Jan4 = new(2024, 1, 4);

    [Fact]
    public async Task OnlyTheLastSessionReFetched_KeepsTheWholeOriginalSeries()
    {
        // A gap-fill job fetched only 2024-01-04 after the split and saw the new scale (102).
        // Taking it would show a 50% drop between 01-03 and 01-04 that never traded.
        using var artifacts = TestArtifactDirectory.Create(nameof(OnlyTheLastSessionReFetched_KeepsTheWholeOriginalSeries));
        var stored = Originals().Append(At(Jan4, 102m, hour: 4)).ToArray();
        var reasons = new List<(decimal Close, BarVersionSetAside Reason)>();

        var used = await HistoricalBarVersions.SelectAsync(
            stored, new SeriesDownloads(artifacts.RootPath), Jan2, (item, reason) => reasons.Add((Close(item), reason)));

        used.Select(Close).Should().Equal(200m, 202m, 204m);
        reasons.Should().Equal((102m, BarVersionSetAside.PartialRestatement));
    }

    [Fact]
    public async Task OneDownloadCoveringTheSeriesToToday_SwitchesEverySession()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(OneDownloadCoveringTheSeriesToToday_SwitchesEverySession));
        var restated = Restated(hour: 4);
        await Record(artifacts.RootPath, "after-split", Jan2, Today, hour: 4, restated);
        var reasons = new List<(decimal Close, BarVersionSetAside Reason)>();

        var used = await HistoricalBarVersions.SelectAsync(
            [.. Originals(), .. restated], new SeriesDownloads(artifacts.RootPath), Jan2, (item, reason) => reasons.Add((Close(item), reason)));

        used.Select(Close).Should().Equal(100m, 101m, 102m);
        reasons.Should().BeEquivalentTo(new[]
        {
            (200m, BarVersionSetAside.SeriesReplaced),
            (202m, BarVersionSetAside.SeriesReplaced),
            (204m, BarVersionSetAside.SeriesReplaced),
        });
    }

    [Fact]
    public async Task DownloadStartingAfterTheReadersFirstDay_IsUsedOnlyByAReplayThatStartsThere()
    {
        // The refreshing download began on 01-03. A backtest from 01-02 would see 200 then 101,
        // so it keeps the originals. A replay window that starts on 01-03 sees only the new scale.
        using var artifacts = TestArtifactDirectory.Create(nameof(DownloadStartingAfterTheReadersFirstDay_IsUsedOnlyByAReplayThatStartsThere));
        var restated = Restated(hour: 4).Where(item => Session(item) >= Jan3).ToArray();
        await Record(artifacts.RootPath, "from-jan-3", Jan3, Today, hour: 4, restated);
        MarketEvent[] all = [.. Originals(), .. restated];

        var fromJan2 = await HistoricalBarVersions.SelectAsync(all, new SeriesDownloads(artifacts.RootPath));
        var fromJan3 = await HistoricalBarVersions.SelectAsync(
            [.. all.Where(item => Session(item) >= Jan3)], new SeriesDownloads(artifacts.RootPath), Jan3, onSetAside: null);

        fromJan2.Select(Close).Should().Equal(200m, 202m, 204m);
        fromJan3.Select(Close).Should().Equal(101m, 102m);
    }

    [Fact]
    public async Task RerunAtAnEarlierDataCutoff_IgnoresTheLaterDownloadAndRepeatsTheFirstResult()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(RerunAtAnEarlierDataCutoff_IgnoresTheLaterDownloadAndRepeatsTheFirstResult));
        var restated = Restated(hour: 4);
        await Record(artifacts.RootPath, "after-split", Jan2, Today, hour: 4, restated);
        MarketEvent[] all = [.. Originals(), .. restated];

        // The first run read the store at 03:00; the download was stored at 04:00.
        var rerunAtFirstCutoff = await HistoricalBarVersions.SelectAsync(all, new SeriesDownloads(artifacts.RootPath, Hour(3)));
        var cutoffAtReceipt = await HistoricalBarVersions.SelectAsync(all, new SeriesDownloads(artifacts.RootPath, Hour(4)));

        rerunAtFirstCutoff.Select(Close).Should().Equal(200m, 202m, 204m);
        cutoffAtReceipt.Select(Close).Should().Equal(100m, 101m, 102m);
    }

    [Fact]
    public async Task TwoCompleteDownloads_TheNewestWins_ButAnIncompleteNewerOneDoesNotDisplaceIt()
    {
        // A second 2-for-1 split restates the series again to 50, 50.5 and 51.
        using var artifacts = TestArtifactDirectory.Create(nameof(TwoCompleteDownloads_TheNewestWins_ButAnIncompleteNewerOneDoesNotDisplaceIt));
        var firstSplit = Restated(hour: 4);
        var secondSplit = new[] { At(Jan2, 50m, 6), At(Jan3, 50.5m, 6), At(Jan4, 51m, 6) };
        MarketEvent[] all = [.. Originals(), .. firstSplit, .. secondSplit];
        await Record(artifacts.RootPath, "first-split", Jan2, Today, hour: 4, firstSplit);

        // The second-split download stopped after 01-03, long before the day it ran.
        await Record(artifacts.RootPath, "second-split-partial", Jan2, Jan3, hour: 6, secondSplit[..2]);
        var whilePartial = await HistoricalBarVersions.SelectAsync(all, new SeriesDownloads(artifacts.RootPath));

        await Record(artifacts.RootPath, "second-split-full", Jan2, Today, hour: 7, secondSplit);
        var afterFull = await HistoricalBarVersions.SelectAsync(all, new SeriesDownloads(artifacts.RootPath));

        whilePartial.Select(Close).Should().Equal(100m, 101m, 102m);
        afterFull.Select(Close).Should().Equal(50m, 50.5m, 51m);
    }

    [Theory]
    [InlineData("yahoo", HistoricalPriceBasis.SplitAdjusted)]
    [InlineData("stooq", HistoricalPriceBasis.FullyAdjusted)]
    public async Task DownloadOfAnotherSourceOrBasis_DoesNotSwitchThisSeries(string source, HistoricalPriceBasis basis)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(DownloadOfAnotherSourceOrBasis_DoesNotSwitchThisSeries));
        var other = new[] { At(Jan2, 100m, 4, source, basis), At(Jan3, 101m, 4, source, basis), At(Jan4, 102m, 4, source, basis) };
        await Record(artifacts.RootPath, "other-series", Jan2, Today, hour: 4, other);
        var restated = Restated(hour: 4);

        var used = await HistoricalBarVersions.SelectAsync([.. Originals(), .. restated], new SeriesDownloads(artifacts.RootPath));

        used.Where(item => item.Source == "stooq" && Basis(item) == HistoricalPriceBasis.SplitAdjusted)
            .Select(Close).Should().Equal(200m, 202m, 204m);
    }

    [Theory]
    [InlineData(5, 8, true)]  // Friday through Monday skips only the weekend.
    [InlineData(4, 8, false)] // Friday was never requested.
    [InlineData(4, 9, false)]
    [InlineData(4, 10, false)]
    public async Task SplitRequests_SwitchOnlyWhenNoWeekdayIsMissing(int firstEnd, int nextStart, bool switches)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(SplitRequests_SwitchOnlyWhenNoWeekdayIsMissing));
        var restated = Restated(hour: 4);
        await Record(artifacts.RootPath, "split-requests", Jan2, new DateOnly(2024, 1, firstEnd), hour: 4, restated);
        await Record(artifacts.RootPath, "split-requests", new DateOnly(2024, 1, nextStart), Today, hour: 4, At(new DateOnly(2025, 6, 2), 110m, hour: 4));

        var used = await HistoricalBarVersions.SelectAsync([.. Originals(), .. restated], new SeriesDownloads(artifacts.RootPath));

        used.Select(Close).Should().Equal(switches ? [100m, 101m, 102m] : [200m, 202m, 204m]);
    }

    [Theory]
    [InlineData(2, true)]  // Friday through a Sunday receipt.
    [InlineData(3, false)] // Thursday leaves Friday uncovered.
    [InlineData(5, false)]
    [InlineData(6, false)]
    public async Task DownloadEndingBeforeReceipt_SwitchesOnlyWhenNoWeekdayIsMissing(int daysBeforeReceipt, bool switches)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(DownloadEndingBeforeReceipt_SwitchesOnlyWhenNoWeekdayIsMissing));
        var received = new DateTimeOffset(2026, 7, 12, 4, 0, 0, TimeSpan.Zero);
        var through = DateOnly.FromDateTime(received.UtcDateTime).AddDays(-daysBeforeReceipt);
        var restated = Restated(hour: 4).Select(item => item with { ReceivedAtUtc = received }).ToArray();
        await new SeriesDownloads(artifacts.RootPath).RecordAsync("ends-early", Jan2, through, received, restated);

        var used = await HistoricalBarVersions.SelectAsync([.. Originals(), .. restated], new SeriesDownloads(artifacts.RootPath));

        used.Select(Close).Should().Equal(switches ? [100m, 101m, 102m] : [200m, 202m, 204m]);
    }

    [Fact]
    public async Task SessionStoredAfterTheDownloadRan_StaysInTheSwitchedSeries()
    {
        // 01-05 was first stored after the download, so it is on the new scale and must not be dropped.
        using var artifacts = TestArtifactDirectory.Create(nameof(SessionStoredAfterTheDownloadRan_StaysInTheSwitchedSeries));
        var restated = Restated(hour: 4);
        await Record(artifacts.RootPath, "after-split", Jan2, Today, hour: 4, restated);
        var later = At(new DateOnly(2024, 1, 5), 103m, hour: 6);

        var used = await HistoricalBarVersions.SelectAsync([.. Originals(), .. restated, later], new SeriesDownloads(artifacts.RootPath));

        used.Select(Close).Should().Equal(100m, 101m, 102m, 103m);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("{}")]
    public async Task DamagedDownloadRecord_StopsTheReadInsteadOfGuessingAPriceScale(string content)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(DamagedDownloadRecord_StopsTheReadInsteadOfGuessingAPriceScale));
        var directory = Path.Combine(artifacts.RootPath, "_status", "series-downloads", "sym-AAPL");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "damaged.json"), content);

        var read = () => HistoricalBarVersions.SelectAsync(Originals(), new SeriesDownloads(artifacts.RootPath));

        (await read.Should().ThrowAsync<InvalidDataException>()).Which.Message.Should().Contain("damaged.json").And.Contain("AAPL");
    }

    [Fact]
    public async Task AsTradedCorrection_UsesTheLatestVersionWithoutAnyDownloadRecord()
    {
        // As-traded bars have one scale; a vendor correction of 01-03 takes effect on its own.
        using var artifacts = TestArtifactDirectory.Create(nameof(AsTradedCorrection_UsesTheLatestVersionWithoutAnyDownloadRecord));
        var raw = new[] { At(Jan2, 200m, 1, basis: HistoricalPriceBasis.Raw), At(Jan3, 202m, 1, basis: HistoricalPriceBasis.Raw) };
        var correction = At(Jan3, 202.5m, 4, basis: HistoricalPriceBasis.Raw);
        await Record(artifacts.RootPath, "raw", Jan3, Jan3, hour: 4, correction);

        var used = await HistoricalBarVersions.SelectAsync([.. raw, correction], new SeriesDownloads(artifacts.RootPath));

        used.Select(Close).Should().Equal(200m, 202.5m);
        Directory.Exists(Path.Combine(artifacts.RootPath, "_status", "series-downloads")).Should().BeFalse();
    }

    private static MarketEvent[] Originals() => [At(Jan2, 200m, 1), At(Jan3, 202m, 1), At(Jan4, 204m, 1)];

    private static MarketEvent[] Restated(int hour) => [At(Jan2, 100m, hour), At(Jan3, 101m, hour), At(Jan4, 102m, hour)];

    private static Task Record(string root, string downloadId, DateOnly from, DateOnly to, int hour, params MarketEvent[] bars)
        => new SeriesDownloads(root).RecordAsync(downloadId, from, to, Hour(hour), bars);

    private static MarketEvent At(
        DateOnly session, decimal close, int hour, string source = "stooq", HistoricalPriceBasis basis = HistoricalPriceBasis.SplitAdjusted)
    {
        var bar = new HistoricalBar("AAPL", session, close, close, close, close, 1_000, source, PriceBasis: basis);
        return MarketEvent.HistoricalBar(bar.ToTimestampUtc(), bar.Symbol, bar, bar.Source) with { ReceivedAtUtc = Hour(hour) };
    }

    /// <summary>Hour <paramref name="hour"/> of the download day (2026-07-02, UTC).</summary>
    private static DateTimeOffset Hour(int hour) => FirstStored.AddHours(hour - 1);

    private static decimal Close(MarketEvent item) => ((HistoricalBar)item.Payload).Close;

    private static DateOnly Session(MarketEvent item) => ((HistoricalBar)item.Payload).SessionDate;

    private static HistoricalPriceBasis Basis(MarketEvent item) => ((HistoricalBar)item.Payload).PriceBasis;
}
