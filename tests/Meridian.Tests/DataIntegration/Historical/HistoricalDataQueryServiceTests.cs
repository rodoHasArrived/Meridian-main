using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Meridian.DataIntegration.Historical;
using Xunit;

namespace Meridian.Tests.DataIntegration.Historical;

public sealed class HistoricalDataQueryServiceTests : IDisposable
{
    private readonly string _root;
    private readonly HistoricalDataQueryService _service;

    public HistoricalDataQueryServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "meridian-historical-query-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _service = new HistoricalDataQueryService(_root);
    }

    [Fact]
    public async Task QueryAsync_ReadsCurrentCompressedHistoricalBarLayoutWithNumericEventType()
    {
        var symbol = "INDI";
        var path = Path.Combine(_root, symbol, "HistoricalBar", "2026-05-15.jsonl.gz");
        WriteGzipJsonl(path, BuildHistoricalBarJson(symbol, "2026-05-15"));

        var result = await _service.QueryAsync(new HistoricalDataQuery(
            Symbol: symbol,
            From: new DateOnly(2026, 5, 15),
            To: new DateOnly(2026, 5, 15)));

        result.Success.Should().BeTrue();
        result.TotalFiles.Should().Be(1);
        result.FilesProcessed.Should().Be(1);
        result.TotalRecords.Should().Be(1);
        result.Records[0].Symbol.Should().Be(symbol);
        result.Records[0].EventType.Should().Be("HistoricalBar");
    }

    [Theory]
    [InlineData("2026-09-23")]
    [InlineData("20260923")]
    public async Task QueryAndDateRange_IgnoreDateInConfiguredDataRoot(string rootDate)
    {
        var dataRoot = Path.Combine(_root, rootDate, "archive");
        WriteGzipJsonl(
            Path.Combine(dataRoot, "INDI", "HistoricalBar", "2026-05-15.jsonl.gz"),
            BuildHistoricalBarJson("INDI", "2026-05-15"));
        WriteGzipJsonl(
            Path.Combine(dataRoot, "INDI", "HistoricalBar", "2026-05-16.jsonl.gz"),
            BuildHistoricalBarJson("INDI", "2026-05-16"));
        var service = new HistoricalDataQueryService(dataRoot);

        var result = await service.QueryAsync(new HistoricalDataQuery(
            Symbol: "INDI", From: new DateOnly(2026, 5, 15), To: new DateOnly(2026, 5, 15)));

        result.Success.Should().BeTrue();
        result.TotalFiles.Should().Be(1);
        result.TotalRecords.Should().Be(1);
        result.Records.Single().Timestamp.Date.Should().Be(new DateTime(2026, 5, 15));
        var range = service.GetDateRange("INDI");
        range.EarliestDate.Should().Be(new DateOnly(2026, 5, 15));
        range.LatestDate.Should().Be(new DateOnly(2026, 5, 16));
    }

    [Fact]
    public void GetAvailableSymbols_ReturnsSymbolRootsAndTopLevelFlatFilesOnly()
    {
        WriteGzipJsonl(
            Path.Combine(_root, "INDI", "HistoricalBar", "2026-05-15.jsonl.gz"),
            BuildHistoricalBarJson("INDI", "2026-05-15"));
        WriteGzipJsonl(
            Path.Combine(_root, "workstation", "activity", "2026-05-15.jsonl.gz"),
            BuildHistoricalBarJson("WORKSTATION", "2026-05-15"));
        File.WriteAllText(
            Path.Combine(_root, "SPY_2026-05-15.jsonl"),
            BuildHistoricalBarJson("SPY", "2026-05-15"));

        var symbols = _service.GetAvailableSymbols();

        symbols.Should().Contain(["INDI", "SPY"]);
        symbols.Should().NotContain(["2026-05-15", "WORKSTATION", "workstation"]);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("../outside")]
    [InlineData("A/B")]
    [InlineData("A\\B")]
    [InlineData("*")]
    [InlineData("SP?")]
    [InlineData("C:SPY")]
    public async Task UnsafeSymbol_IsRejectedBeforeAnyFileDiscovery(string symbol)
    {
        var query = () => _service.QueryAsync(new HistoricalDataQuery(symbol));
        var bars = () => _service.GetBarsAsync(new HistoricalBarsQuery(symbol, 1));
        var range = () => _service.GetDateRange(symbol);

        await query.Should().ThrowAsync<ArgumentException>();
        await bars.Should().ThrowAsync<ArgumentException>();
        range.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueryAsync_DoesNotReadADirectoryOutsideTheDataRoot(bool absolutePath)
    {
        // Data that sits next to the data root, reachable only by leaving it: through a parent
        // segment, or through a rooted path that makes Path.Combine discard the root.
        var outside = _root + "-outside";
        WriteGzipJsonl(Path.Combine(outside, "HistoricalBar", "2026-05-15.jsonl.gz"), BuildHistoricalBarJson("LEAK", "2026-05-15"));
        try
        {
            var symbol = absolutePath ? outside : Path.Combine("..", Path.GetFileName(outside));

            var query = () => _service.QueryAsync(new HistoricalDataQuery(symbol));

            await query.Should().ThrowAsync<ArgumentException>();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public async Task SymbolDirectoryLinkedOutsideTheDataRoot_IsRefused()
    {
        var outside = _root + "-linked";
        WriteGzipJsonl(Path.Combine(outside, "HistoricalBar", "2026-05-15.jsonl.gz"), BuildHistoricalBarJson("LINK", "2026-05-15"));
        try
        {
            try
            {
                Directory.CreateSymbolicLink(Path.Combine(_root, "LINK"), outside);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return; // This host cannot create directory links (unprivileged Windows).
            }

            var query = () => _service.QueryAsync(new HistoricalDataQuery("LINK"));
            var range = () => _service.GetDateRange("LINK");

            await query.Should().ThrowAsync<UnauthorizedAccessException>();
            range.Should().Throw<UnauthorizedAccessException>();
        }
        finally
        {
            Directory.Delete(outside, recursive: true);
        }
    }

    [Fact]
    public void IsInsideDataRoot_AcceptsFilesBelowAFilesystemRootDataRoot()
    {
        // A dedicated data drive or a container whose data root is "/" keeps its trailing separator.
        var filesystemRoot = Path.GetPathRoot(Path.GetFullPath(_root))!;
        var file = Path.Combine(filesystemRoot, "SPY", "2026-05-15.jsonl");

        HistoricalDataQueryService.IsInsideDataRoot(filesystemRoot, file).Should().BeTrue();
    }

    [Fact]
    public void IsInsideDataRoot_RefusesASiblingThatOnlySharesThePrefix()
    {
        var root = Path.GetFullPath(_root);

        HistoricalDataQueryService.IsInsideDataRoot(root, Path.Combine(root, "SPY", "a.jsonl")).Should().BeTrue();
        HistoricalDataQueryService.IsInsideDataRoot(root, root + "-outside" + Path.DirectorySeparatorChar + "a.jsonl").Should().BeFalse();
        HistoricalDataQueryService.IsInsideDataRoot(root, root).Should().BeFalse();
    }

    [Theory]
    [InlineData("BRK.B")]
    [InlineData("ES=F")]
    [InlineData("EUR_USD")]
    [InlineData("^VIX")]
    public async Task SymbolWithPunctuationThatIsNotPathSyntax_StillQueries(string symbol)
    {
        WriteGzipJsonl(Path.Combine(_root, symbol, "HistoricalBar", "2026-05-15.jsonl.gz"), BuildHistoricalBarJson(symbol, "2026-05-15"));

        var result = await _service.QueryAsync(new HistoricalDataQuery(symbol));

        result.Success.Should().BeTrue();
        result.TotalRecords.Should().Be(1);
    }

    private static void WriteGzipJsonl(string path, string line)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = File.Create(path);
        using var gz = new GZipStream(fs, CompressionLevel.Fastest);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        gz.Write(bytes, 0, bytes.Length);
    }

    [Fact]
    public async Task Queries_ReadAFileThatItsWriterStillHasOpen()
    {
        // Only Windows enforces this. There, a reader that does not allow writers is refused.
        var directory = Path.Combine(_root, "AAPL");
        Directory.CreateDirectory(directory);
        await using var writer = new FileStream(
            Path.Combine(directory, "2026-01-02.jsonl"), FileMode.Append, FileAccess.Write, FileShare.Read);
        writer.Write("{\"timestamp\":\"2026-01-02T00:00:00Z\",\"symbol\":\"AAPL\",\"type\":\"Trade\",\"payload\":{\"price\":100,\"size\":2}}\n"u8);
        await writer.FlushAsync();

        (await _service.QueryAsync(new HistoricalDataQuery("AAPL"))).TotalRecords.Should().Be(1);
        (await _service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 5))).TotalBars.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Queries_ReportCorruptGzipAndRetainedPartialData(bool includeValidFile)
    {
        var directory = Path.Combine(_root, "AAPL");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, "2026-01-01.jsonl.gz"), "not a gzip stream");
        if (includeValidFile)
            await File.WriteAllTextAsync(Path.Combine(directory, "2026-01-02.jsonl"),
                "{\"timestamp\":\"2026-01-02T00:00:00Z\",\"symbol\":\"AAPL\",\"type\":\"Trade\",\"payload\":{\"price\":100,\"size\":2}}");

        var records = await _service.QueryAsync(new HistoricalDataQuery("AAPL"));
        var bars = await _service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 5));

        records.Success.Should().BeFalse();
        bars.Success.Should().BeFalse();
        records.IsPartial.Should().Be(includeValidFile);
        bars.IsPartial.Should().Be(includeValidFile);
        records.FileFailures.Should().ContainSingle().Which.SourceFile.Should().Be(Path.Combine("AAPL", "2026-01-01.jsonl.gz"));
        bars.FileFailures.Should().ContainSingle().Which.Error.Should().NotBeNullOrWhiteSpace();
        records.FilesProcessed.Should().Be(includeValidFile ? 1 : 0);
        bars.FilesProcessed.Should().Be(includeValidFile ? 1 : 0);
        records.TotalRecords.Should().Be(includeValidFile ? 1 : 0);
        bars.TotalBars.Should().Be(includeValidFile ? 1 : 0);
        records.Message.Should().Contain("incomplete");
        bars.Message.Should().Contain("incomplete");
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Queries_PropagateCancellationDuringOnlyOrFinalFile(bool aggregateBars, bool includeEarlierFile)
    {
        var directory = Path.Combine(_root, "AAPL");
        Directory.CreateDirectory(directory);
        if (includeEarlierFile)
            await File.WriteAllTextAsync(Path.Combine(directory, "2026-01-01.jsonl"), "");
        var finalPath = Path.Combine(directory, "2026-01-02.jsonl");
        await File.WriteAllTextAsync(finalPath, "");
        using var cts = new CancellationTokenSource();
        var service = new HistoricalDataQueryService(_root, null, path => path == finalPath
            ? new CancelOnReadStream(cts)
            : File.OpenRead(path));

        Func<Task> query = aggregateBars
            ? async () => { await service.GetBarsAsync(new HistoricalBarsQuery("AAPL", 5), cts.Token); }
        : async () => { await service.QueryAsync(new HistoricalDataQuery("AAPL"), cts.Token); };

        await query.Should().ThrowAsync<OperationCanceledException>();
    }

    private sealed class CancelOnReadStream(CancellationTokenSource cts) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(0);
        }
    }

    private static string BuildHistoricalBarJson(string symbol, string sessionDate)
    {
        return $$"""
            {"timestamp":"{{sessionDate}}T00:00:00+00:00","symbol":"{{symbol}}","type":8,"payload":{"kind":"historical_bar","symbol":"{{symbol}}","sessionDate":"{{sessionDate}}","open":4.19,"high":4.3,"low":4.08,"close":4.19,"volume":217691,"source":"alpaca","sequenceNumber":739750},"sequence":739750,"source":"alpaca","schemaVersion":1,"effectiveSymbol":"{{symbol}}"}
            """;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // best effort
        }
    }
}
