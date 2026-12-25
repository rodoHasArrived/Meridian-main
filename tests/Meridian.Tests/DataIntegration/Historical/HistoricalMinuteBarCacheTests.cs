using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Meridian.DataIntegration.Historical;
using Xunit;

namespace Meridian.Tests.DataIntegration.Historical;

/// <summary>When chart bars may come from memory, and when the file must be read.</summary>
public sealed class HistoricalMinuteBarCacheTests : IDisposable
{
    private static readonly HistoricalBarsQuery Chart = new("AAPL", 5, ForDisplay: true);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-minute-bars-" + Guid.NewGuid().ToString("N"));
    private readonly ConcurrentQueue<string> _opened = [];

    // These hosts report no change time, so every request reads every file there.
    private static bool HasChangeTime => OperatingSystem.IsLinux() || OperatingSystem.IsWindows();

    public HistoricalMinuteBarCacheTests() => Directory.CreateDirectory(Path.Combine(_root, "AAPL", "Trade"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task ClosedFile_IsReadOnceForEveryIntervalAndRange()
    {
        if (!HasChangeTime)
            return;
        Write("2024-06-03", 100m);
        Write("2024-06-04", 200m);
        var service = Service();

        var first = await service.GetBarsAsync(Chart);
        var hourly = await service.GetBarsAsync(Chart with { IntervalMinutes = 60, From = new DateOnly(2024, 6, 4) });

        first.Bars.Select(bar => bar.Close).Should().Equal(100m, 200m);
        hourly.Bars.Should().ContainSingle().Which.Close.Should().Be(200m);
        _opened.Should().HaveCount(2, "the second request needs no file");
    }

    [Fact]
    public async Task QueryThatIsNotForDisplay_ReadsEveryFileAgain()
    {
        Write("2024-06-03", 100m);
        var service = Service();

        await service.GetBarsAsync(Chart);
        await service.GetBarsAsync(Chart with { ForDisplay = false });
        await service.GetBarsAsync(Chart with { ForDisplay = false });

        _opened.Should().HaveCount(3);
    }

    [Fact]
    public async Task FileOfToday_AndFileWithoutADate_AreReadOnEveryRequest()
    {
        var clock = new HistoricalBarsEquivalenceTests.LaterClock(TimeSpan.FromHours(1));
        Write($"{clock.GetUtcNow():yyyy-MM-dd}", 100m);
        File.WriteAllText(Path.Combine(_root, "AAPL", "Trade", "data.jsonl"), Line("2024-06-03", 50m));
        var service = Service(clock: clock);

        await service.GetBarsAsync(Chart);
        await service.GetBarsAsync(Chart);

        _opened.Should().HaveCount(4);
    }

    [Fact]
    public async Task FileChangedJustNow_IsReadOnEveryRequest()
    {
        var path = Write("2024-06-03", 100m);
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 6, 4, 0, 0, 0, DateTimeKind.Utc));
        var service = Service(clock: TimeProvider.System);

        await service.GetBarsAsync(Chart);
        await service.GetBarsAsync(Chart);

        _opened.Should().HaveCount(2, "an old last-write time does not make a new file old");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameLengthReplacementWithItsLastWriteTimePutBack_IsNoticed(bool inPlace)
    {
        var path = Write("2024-06-03", 100m);
        var written = new DateTime(2024, 6, 4, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(path, written);
        var service = Service();
        (await service.GetBarsAsync(Chart)).Bars.Single().Close.Should().Be(100m);
        var length = new FileInfo(path).Length;
        // The change time of a file is set from a clock that ticks every few milliseconds.
        await Task.Delay(50);

        if (inPlace)
        {
            File.WriteAllText(path, Line("2024-06-03", 999m));
        }
        else
        {
            File.WriteAllText(path + ".new", Line("2024-06-03", 999m));
            File.Move(path + ".new", path, overwrite: true);
        }

        File.SetLastWriteTimeUtc(path, written);
        new FileInfo(path).Length.Should().Be(length);
        File.GetLastWriteTimeUtc(path).Should().Be(written);

        (await service.GetBarsAsync(Chart)).Bars.Single().Close.Should().Be(999m);
    }

    [Fact]
    public async Task FileThatChangesWhileItIsRead_IsReadAgain()
    {
        var path = Write("2024-06-03", 100m);
        var appended = false;
        var service = Service(open: file =>
        {
            var stream = File.OpenRead(file);
            if (!appended)
            {
                appended = true;
                Thread.Sleep(50);
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }

            return stream;
        });

        await service.GetBarsAsync(Chart);
        await service.GetBarsAsync(Chart);

        _opened.Should().HaveCount(2);
    }

    [Fact]
    public async Task FailedRead_IsNotKept()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "AAPL", "Trade", "2024-06-03.jsonl.gz"), "not a gzip stream");
        var service = Service();

        (await service.GetBarsAsync(Chart)).Success.Should().BeFalse();
        var opened = _opened.Count;
        (await service.GetBarsAsync(Chart)).Success.Should().BeFalse();

        _opened.Should().HaveCount(2 * opened);
    }

    [Fact]
    public async Task ConcurrentRequests_ReadAFileOnce_AndACanceledOneDoesNotStopTheOthers()
    {
        if (!HasChangeTime)
            return;
        Write("2024-06-03", 100m);
        using var reading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var canceled = new CancellationTokenSource();
        var service = Service(open: file =>
        {
            reading.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            return File.OpenRead(file);
        });

        var first = Task.Run(() => service.GetBarsAsync(Chart, canceled.Token));
        reading.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        var others = Enumerable.Range(0, 8).Select(_ => Task.Run(() => service.GetBarsAsync(Chart))).ToArray();
        await canceled.CancelAsync();
        release.Set();

        var results = await Task.WhenAll(others);
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        results.Should().OnlyContain(result => result.Bars.Single().Close == 100m);
        _opened.Should().HaveCountLessThanOrEqualTo(2, "the canceled read is done again once, for all the others");
    }

    [Fact]
    public async Task Memory_StaysUnderItsLimit_AndDropsTheFileUsedLongestAgo()
    {
        if (!HasChangeTime)
            return;
        for (var day = 1; day <= 9; day++)
            Write($"2024-06-0{day}", day);
        var probe = new HistoricalMinuteBarCache();
        await Service(cache: probe).GetBarsAsync(Chart);
        var limit = probe.Bytes / 3;
        var cache = new HistoricalMinuteBarCache(limit);
        var service = Service(cache: cache);

        foreach (var day in new[] { 1, 2, 3, 1, 4 })
            await service.GetBarsAsync(Chart with { From = new DateOnly(2024, 6, day), To = new DateOnly(2024, 6, day) });
        cache.Bytes.Should().BePositive().And.BeLessThanOrEqualTo(limit);
        _opened.Clear();
        await service.GetBarsAsync(Chart with { From = new DateOnly(2024, 6, 3), To = new DateOnly(2024, 6, 4) });
        await service.GetBarsAsync(Chart with { To = new DateOnly(2024, 6, 1) });
        _opened.Should().BeEmpty("only the second file made room for the fourth");
        await service.GetBarsAsync(Chart with { From = new DateOnly(2024, 6, 2), To = new DateOnly(2024, 6, 2) });
        _opened.Should().ContainSingle();
    }

    [Fact]
    public async Task RangeLargerThanTheMemoryLimit_ReusesThePartThatFits()
    {
        if (!HasChangeTime)
            return;
        for (var day = 1; day <= 9; day++)
            Write($"2024-06-0{day}", day);
        Directory.CreateDirectory(Path.Combine(_root, "MSFT", "Trade"));
        for (var day = 1; day <= 3; day++)
            File.WriteAllText(Path.Combine(_root, "MSFT", "Trade", $"2024-06-0{day}.jsonl"), Line($"2024-06-0{day}", 1m).Replace("AAPL", "MSFT"));
        var probe = new HistoricalMinuteBarCache();
        await Service(cache: probe).GetBarsAsync(Chart);
        var service = Service(cache: new HistoricalMinuteBarCache(probe.Bytes / 3));
        await service.GetBarsAsync(Chart with { Symbol = "MSFT" });

        var opened = new List<int>();
        for (var request = 0; request < 3; request++)
        {
            _opened.Clear();
            var result = await service.GetBarsAsync(Chart);
            result.Bars.Select(bar => bar.Close).Should().Equal(1m, 2m, 3m, 4m, 5m, 6m, 7m, 8m, 9m);
            opened.Add(_opened.Count);
        }

        opened.Should().Equal(9, 6, 6);
    }

    [Theory]
    [InlineData("two letter cases")]
    [InlineData("rounded in a minute")]
    [InlineData("rounded over minutes")]
    public async Task FileThatNeedsItsSingleTrades_IsTheOnlyOneReadAgain(string kind)
    {
        if (!HasChangeTime)
            return;
        for (var day = 1; day <= 5; day++)
            Write($"2024-06-0{day}", day);
        // Two of these prices fit in a decimal with all their digits. Their sum does not.
        const decimal precise = 500.00000000000000000000000001m;
        File.WriteAllText(Path.Combine(_root, "AAPL", "Trade", "2024-06-03.jsonl"), kind switch
        {
            "two letter cases" => Line("2024-06-03", 7m, source: "IB") + Line("2024-06-03", 8m, source: "ib") + Line("2024-06-03", 9m, source: "IB"),
            "rounded in a minute" => Line("2024-06-03", precise) + Line("2024-06-03", precise),
            _ => Line("2024-06-03", precise) + Line("2024-06-03", precise, minute: 31)
        });
        var expected = await new HistoricalBarsOracle(_root).GetBarsAsync(Chart);
        expected.Bars.Should().HaveCount(5);
        var service = Service();
        await service.GetBarsAsync(Chart);
        _opened.Clear();

        var result = await service.GetBarsAsync(Chart);

        JsonSerializer.Serialize(result.Bars).Should().Be(JsonSerializer.Serialize(expected.Bars));
        result.Sources.Should().Equal(expected.Sources);
        _opened.Should().ContainSingle().Which.Should().EndWith("2024-06-03.jsonl");
    }

    [Fact]
    public async Task RequestsThatWaitForAFailedRead_ShareIt_AndALaterOneReadsAgain()
    {
        var cache = new HistoricalMinuteBarCache();
        var failed = new HistoricalMinuteBars([], [], isOrderDependent: false, readAsText: true, new IOException("damaged"));
        var finish = new TaskCompletionSource<HistoricalMinuteBars>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        Task<HistoricalMinuteBars> Request() => cache.GetOrReadAsync("file", "AAPL", default, new object(), _ =>
        {
            Interlocked.Increment(ref reads);
            return finish.Task;
        }, CancellationToken.None);

        // Each call runs until it waits, so all eight are waiting before the read finishes.
        var waiting = Enumerable.Range(0, 8).Select(_ => Request()).ToArray();
        finish.SetResult(failed);
        (await Task.WhenAll(waiting)).Should().OnlyContain(result => ReferenceEquals(result, failed));
        reads.Should().Be(1);

        await Request();
        reads.Should().Be(2);
        cache.Bytes.Should().Be(0);
    }

    [Theory]
    [InlineData("AAPL/Trade/2024-06-03.jsonl", true)]
    [InlineData("AAPL/BboQuote/2024-06-03.jsonl.gz", false)]
    [InlineData("AAPL/HistoricalBar/2024-06-03.jsonl", false)]
    [InlineData("AAPL/HistoricalTrade/2024-06-03.jsonl", false)]
    [InlineData("AAPL/Unknown/2024-06-03.jsonl", true)]
    [InlineData("AAPL/AAPL_2024-06-03.jsonl", true)]
    [InlineData("AAPL/L2Snapshot.jsonl", false)]
    [InlineData("AAPL/live_Quote.jsonl.gz", false)]
    [InlineData("AAPL_BboQuote_2024-06-03.jsonl", false)]
    [InlineData("AAPL_BboQuote_2024-06-03.revision-000001.jsonl", false)]
    [InlineData("AAPL_BboQuote.merged-0123456789abcdef0123456789abcdef.jsonl.gz", false)]
    [InlineData("AAPL_Trade_2024-06-03_Quote.jsonl", true)]
    [InlineData("Quote/2024-06-03.jsonl", true)]
    [InlineData("BRK.B_Depth_2024-06-03.jsonl", false)]
    [InlineData("AAPL_quotes_2024-06-03.jsonl", true)]
    public void MayHoldTrades_OnlyLeavesOutFilesNamedForAnotherEventType(string path, bool expected) =>
        HistoricalTradeFile.MayHoldTrades(path).Should().Be(expected);

    [Fact]
    public async Task GetBarsAsync_DoesNotOpenQuoteFiles()
    {
        Write("2024-06-03", 100m);
        Directory.CreateDirectory(Path.Combine(_root, "AAPL", "BboQuote"));
        File.WriteAllText(Path.Combine(_root, "AAPL", "BboQuote", "2024-06-03.jsonl"), "{}\n");

        var result = await Service().GetBarsAsync(Chart);

        result.TotalFiles.Should().Be(1);
        _opened.Should().ContainSingle().Which.Should().Contain("Trade");
    }

    private HistoricalDataQueryService Service(
        TimeProvider? clock = null, HistoricalMinuteBarCache? cache = null, Func<string, Stream>? open = null) =>
        new(_root, null, path =>
        {
            _opened.Enqueue(path);
            return (open ?? File.OpenRead)(path);
        }, clock ?? new HistoricalBarsEquivalenceTests.LaterClock(TimeSpan.FromDays(1)), cache);

    private string Write(string day, decimal price)
    {
        var path = Path.Combine(_root, "AAPL", "Trade", day + ".jsonl");
        File.WriteAllText(path, Line(day, price));
        return path;
    }

    private static string Line(string day, decimal price, string source = "IB", int minute = 30) =>
        FormattableString.Invariant($$$"""{"timestamp":"{{{day}}}T14:{{{minute}}}:00Z","symbol":"AAPL","type":3,"source":"{{{source}}}","payload":{"price":{{{price}}},"size":1}}""") + "\n";
}
