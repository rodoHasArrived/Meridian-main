using System.IO.Compression;
using System.Text;
using FluentAssertions;
using Meridian.DataIntegration.Historical;
using Xunit;

namespace Meridian.Tests.DataIntegration.Historical;

/// <summary>Pages of raw records must join up to the full list, over file boundaries.</summary>
public sealed class HistoricalDataQueryPagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "meridian-query-paging-" + Guid.NewGuid().ToString("N"));
    private readonly HistoricalDataQueryService _service;

    public HistoricalDataQueryPagingTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "AAPL", "Trade"));
        _service = new HistoricalDataQueryService(_root);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(12)]
    [InlineData(100)]
    public async Task Pages_JoinUpToTheFullListAcrossFiles(int limit)
    {
        // Lines of another symbol, blank lines and damaged lines do not count towards a page.
        for (var day = 1; day <= 3; day++)
            Write($"2024-06-0{day}", [Line(day, 0), Line(day, 1, "MSFT"), "", Line(day, 2), "not json", Line(day, 3), Line(day, 4)]);
        var all = await _service.QueryAsync(new HistoricalDataQuery("AAPL"));
        all.TotalRecords.Should().Be(12);
        all.HasMore.Should().BeFalse();

        var joined = new List<string?>();
        HistoricalDataQueryResult page;
        do
        {
            page = await _service.QueryAsync(new HistoricalDataQuery("AAPL", Skip: joined.Count, Limit: limit));
            page.Success.Should().BeTrue();
            page.TotalRecords.Should().Be(page.Records.Count).And.BeLessThanOrEqualTo(limit);
            joined.AddRange(page.Records.Select(record => record.RawJson));
            page.HasMore.Should().Be(joined.Count < 12);
        }
        while (page.HasMore);

        joined.Should().Equal(all.Records.Select(record => record.RawJson));
    }

    [Fact]
    public async Task FullPage_IsNotFailedByADamagedFileAfterIt()
    {
        Write("2024-06-01", [Line(1, 0), Line(1, 1)]);
        await File.WriteAllTextAsync(Path.Combine(_root, "AAPL", "Trade", "2024-06-02.jsonl.gz"), "not a gzip stream");

        var first = await _service.QueryAsync(new HistoricalDataQuery("AAPL", Limit: 2));
        var second = await _service.QueryAsync(new HistoricalDataQuery("AAPL", Skip: 2, Limit: 2));

        first.Success.Should().BeTrue();
        first.TotalRecords.Should().Be(2);
        first.FilesProcessed.Should().Be(1);
        first.HasMore.Should().BeTrue("the damaged file may hold more");
        second.Success.Should().BeFalse();
        second.HasMore.Should().BeFalse();
        second.FileFailures.Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullPage_DoesNotOpenTheFilesAfterIt(bool lastFileHoldsOne)
    {
        // In the flat layout, a search for A finds every file with an A in its name.
        await File.WriteAllTextAsync(Path.Combine(_root, "A_Trade_2024-06-03.jsonl"), Line(3, 0, "A"));
        for (var index = 0; index < 20; index++)
            await File.WriteAllTextAsync(Path.Combine(_root, $"BA{index:00}_Trade_2024-06-03.jsonl"), Line(3, 1, $"BA{index:00}"));
        // A file is named for the canonical symbol, while its records keep the provider's symbol.
        await File.WriteAllTextAsync(Path.Combine(_root, "ZA_Trade_2024-06-03.jsonl"), Line(3, 2, lastFileHoldsOne ? "A" : "ZA"));
        var opened = 0;
        var service = new HistoricalDataQueryService(_root, null, path =>
        {
            opened++;
            return File.OpenRead(path);
        });

        var first = await service.QueryAsync(new HistoricalDataQuery("A", Limit: 1));
        var openedByFirst = opened;
        var second = await service.QueryAsync(new HistoricalDataQuery("A", Skip: 1, Limit: 1));

        openedByFirst.Should().Be(1);
        first.TotalRecords.Should().Be(1);
        first.FilesProcessed.Should().Be(1);
        first.HasMore.Should().BeTrue("the files after it were not read");
        second.Success.Should().BeTrue();
        second.TotalRecords.Should().Be(lastFileHoldsOne ? 1 : 0);
        second.HasMore.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, 3)]
    [InlineData(false, 10)]
    [InlineData(false, 25)]
    [InlineData(false, 40)]
    [InlineData(true, 10)]
    [InlineData(true, 40)]
    public async Task Pages_JoinUpToTheFullListWhenAnEarlierFileFailsPartway(bool cutOffArchive, int limit)
    {
        var folder = Path.Combine(_root, "AAPL", "Trade");
        if (cutOffArchive)
        {
            // Names that do not repeat, so that the archive does not shrink to a few bytes.
            Write("2024-06-01", [.. Enumerable.Range(0, 400).Select(index => Line(1, index % 10, note: Guid.NewGuid().ToString()))]);
            var archive = Path.Combine(folder, "2024-06-01.jsonl.gz");
            await File.WriteAllBytesAsync(archive, (await File.ReadAllBytesAsync(archive))[..^2000]);
        }
        else
        {
            // A line that is JSON but not an object ends the read of its file.
            await File.WriteAllLinesAsync(Path.Combine(folder, "2024-06-01.jsonl"),
                [.. Enumerable.Range(0, 25).Select(index => Line(1, index % 10, note: $"a{index}")), "[1]", Line(1, 9)]);
        }

        Write("2024-06-02", [.. Enumerable.Range(0, 30).Select(index => Line(2, index % 10, note: $"b{index}"))]);
        var all = await _service.QueryAsync(new HistoricalDataQuery("AAPL"));
        all.Success.Should().BeFalse();
        all.IsPartial.Should().BeTrue();
        all.FilesProcessed.Should().Be(1);
        all.Records.Count(record => record.SourceFile!.StartsWith("2024-06-02", StringComparison.Ordinal)).Should().Be(30);
        if (cutOffArchive)
            all.TotalRecords.Should().BeInRange(31, 429);
        else
            all.TotalRecords.Should().Be(55, "the records before the damage are kept");

        var joined = new List<string?>();
        HistoricalDataQueryResult page;
        do
        {
            page = await _service.QueryAsync(new HistoricalDataQuery("AAPL", Skip: joined.Count, Limit: limit));
            joined.AddRange(page.Records.Select(record => record.RawJson));
        }
        while (page.HasMore);

        joined.Should().Equal(all.Records.Select(record => record.RawJson));
        page.Success.Should().BeFalse("a page after the damage says that the list has a gap");
    }

    [Fact]
    public async Task Records_ComeInOrderOfFilePath_OneEventTypeAfterAnother()
    {
        Write("2024-06-01", [Line(1, 0)]);
        Write("2024-06-02", [Line(2, 0)]);
        Directory.CreateDirectory(Path.Combine(_root, "AAPL", "BboQuote"));
        await File.WriteAllTextAsync(Path.Combine(_root, "AAPL", "BboQuote", "2024-06-09.jsonl"), Line(9, 0));

        var result = await _service.QueryAsync(new HistoricalDataQuery("AAPL"));

        result.Records.Select(record => record.Timestamp.Day).Should().Equal(9, 1, 2);
    }

    private void Write(string day, string[] lines)
    {
        using var file = File.Create(Path.Combine(_root, "AAPL", "Trade", day + ".jsonl.gz"));
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        gzip.Write(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
    }

    private static string Line(int day, int second, string symbol = "AAPL", string note = "") =>
        $$$"""{"timestamp":"2024-06-0{{{day}}}T14:30:0{{{second}}}Z","symbol":"{{{symbol}}}","type":3,"payload":{"price":1,"size":1},"note":"{{{note}}}"}""";
}
