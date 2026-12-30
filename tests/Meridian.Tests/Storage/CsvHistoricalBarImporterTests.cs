using FluentAssertions;
using Meridian.Contracts.Domain.Enums;
using Meridian.Contracts.Domain.Models;
using Meridian.Storage.Backfill;
using Meridian.Storage.Replay;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class CsvHistoricalBarImporterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-csv-bars-{Guid.NewGuid():N}");

    public CsvHistoricalBarImporterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Parse_SortsByDate_AndMapsColumnsByName()
    {
        const string csv = """
            Volume,Adj Close,Close,Low,High,Open,Date
            1200,20.1,21.50,21.40,21.75,21.60,2018-03-02
            0,20.0,21.55,21.55,21.55,21.55,3/1/2018
            """;

        var bars = CsvHistoricalBarImporter.Parse(new StringReader(csv), "pcg-pa", priceBasis: HistoricalPriceBasis.Raw);

        bars.Select(bar => bar.SessionDate).Should().Equal(new DateOnly(2018, 3, 1), new DateOnly(2018, 3, 2));
        bars[0].Volume.Should().Be(0, "zero-volume sessions are kept");
        bars[1].Should().BeEquivalentTo(new
        {
            Symbol = "PCG-PA",
            Open = 21.60m,
            High = 21.75m,
            Low = 21.40m,
            Close = 21.50m,
            Volume = 1200L,
            Source = "csv-import",
            PriceBasis = HistoricalPriceBasis.Raw,
            SequenceNumber = 2L
        });
    }

    [Fact]
    public void Parse_CloseOnlyFile_UsesCloseForMissingPrices()
    {
        var bars = CsvHistoricalBarImporter.Parse(new StringReader("date;close\n2018-03-01;21.5\n"), "X");

        bars.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { Open = 21.5m, High = 21.5m, Low = 21.5m, Close = 21.5m, Volume = 0L, PriceBasis = HistoricalPriceBasis.Unknown });
    }

    [Theory]
    [InlineData("date,close\n", "no data rows")]
    [InlineData("day,close\n2018-03-01,21.5\n", "no 'date' column")]
    [InlineData("date,open\n2018-03-01,21.5\n", "no 'close' column")]
    [InlineData("date,close\nyesterday,21.5\n", "Line 2")]
    [InlineData("date,close\n2018-03-01,abc\n", "Line 2")]
    [InlineData("date,close,volume\n2018-03-01,21.5,-3\n", "Line 2")]
    [InlineData("date,close,volume\n2018-03-01,21.5,12.000000000000000000000000000001\n", "Line 2")]
    [InlineData("date,close,volume\n2018-03-01,21.5,9223372036854775808\n", "Line 2")]
    [InlineData("date,close\n2018-03-01,21.5\n2018-03-01,21.6\n", "duplicate date")]
    [InlineData("date,open,high,low,close\n2018-03-01,21.5,21.0,21.2,21.4\n", "Line 2")]
    public void Parse_InvalidFile_ThrowsWithLocation(string csv, string expectedMessagePart)
    {
        var act = () => CsvHistoricalBarImporter.Parse(new StringReader(csv), "X");

        act.Should().Throw<FormatException>().WithMessage($"*{expectedMessagePart}*");
    }

    [Fact]
    public async Task ImportAsync_WritesBarsTheReplayerReadsBack()
    {
        var csvPath = WriteCsv("date,open,high,low,close,volume\n2018-03-01,21.5,21.8,21.4,21.6,900\n2018-03-02,21.6,21.7,21.5,21.5,0\n");

        var result = await CsvHistoricalBarImporter.ImportAsync(csvPath, _root, "PCG-PA", priceBasis: HistoricalPriceBasis.Raw);

        result.Should().BeEquivalentTo(new
        {
            Symbol = "PCG-PA",
            BarCount = 2,
            FirstSession = new DateOnly(2018, 3, 1),
            LastSession = new DateOnly(2018, 3, 2),
            ZeroVolumeDays = 1
        });
        result.Path.Should().StartWith(Path.Combine(_root, "PCG-PA"));

        var replayed = new List<HistoricalBar>();
        await foreach (var evt in new JsonlReplayer(Path.Combine(_root, "PCG-PA")).ReadEventsAsync())
        {
            evt.Type.Should().Be(MarketEventType.HistoricalBar);
            replayed.Add((HistoricalBar)evt.Payload!);
        }

        replayed.Select(bar => (bar.SessionDate, bar.Close, bar.Volume, bar.PriceBasis)).Should().Equal(
            (new DateOnly(2018, 3, 1), 21.6m, 900L, HistoricalPriceBasis.Raw),
            (new DateOnly(2018, 3, 2), 21.5m, 0L, HistoricalPriceBasis.Raw));
    }

    [Fact]
    public async Task ImportAsync_WhenBarsAlreadyExist_RefusesInsteadOfDuplicating()
    {
        var csvPath = WriteCsv("date,close\n2018-03-01,21.5\n");
        await CsvHistoricalBarImporter.ImportAsync(csvPath, _root, "PCG-PA");

        var act = () => CsvHistoricalBarImporter.ImportAsync(csvPath, _root, "PCG-PA");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already exist*");
    }

    [Fact]
    public async Task ImportAsync_InvalidFile_WritesNothing()
    {
        var csvPath = WriteCsv("date,close\n2018-03-01,21.5\n2018-03-02,oops\n");

        var act = () => CsvHistoricalBarImporter.ImportAsync(csvPath, _root, "PCG-PA");

        await act.Should().ThrowAsync<FormatException>();
        Directory.Exists(Path.Combine(_root, "PCG-PA")).Should().BeFalse();
    }

    private string WriteCsv(string content)
    {
        var path = Path.Combine(_root, $"{Guid.NewGuid():N}.csv");
        File.WriteAllText(path, content);
        return path;
    }
}
