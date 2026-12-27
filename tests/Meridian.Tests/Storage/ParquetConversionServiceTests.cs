using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meridian.Storage;
using Meridian.Storage.Services;
using Xunit;

namespace Meridian.Tests.Storage;

public class ParquetConversionServiceTests : IDisposable
{
    private readonly string _testDataRoot;
    private readonly ParquetConversionService _service;

    public ParquetConversionServiceTests()
    {
        _testDataRoot = Path.Combine(Path.GetTempPath(), $"mdc_pq_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDataRoot);

        var options = new StorageOptions { RootPath = _testDataRoot };
        _service = new ParquetConversionService(options);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testDataRoot))
            Directory.Delete(_testDataRoot, recursive: true);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_WithNoFiles_ShouldReturnZeroCounts()
    {
        // Act
        var result = await _service.ConvertCompletedDaysAsync();

        // Assert
        result.FilesConverted.Should().Be(0);
        result.RecordsConverted.Should().Be(0);
        result.Errors.Should().Be(0);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_ShouldSkipTodaysFiles()
    {
        // Arrange - create a file with today's date in the name
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var fileName = $"AAPL.Trade.{today:yyyy-MM-dd}.jsonl";
        await CreateTestJsonlFileAsync(fileName, new[]
        {
            new { Timestamp = DateTime.UtcNow.ToString("o"), Symbol = "AAPL", Price = 185.5, Size = 100 }
        });

        // Act
        var result = await _service.ConvertCompletedDaysAsync();

        // Assert - should not convert today's files
        result.FilesConverted.Should().Be(0);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_WithYesterdaysFiles_ShouldConvert()
    {
        // Arrange - create a file with yesterday's date in the name
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var fileName = $"AAPL.Trade.{yesterday:yyyy-MM-dd}.jsonl";
        await CreateTestJsonlFileAsync(fileName, new[]
        {
            new { Timestamp = DateTime.UtcNow.AddDays(-1).ToString("o"), Symbol = "AAPL", Price = 185.5, Size = 100 },
            new { Timestamp = DateTime.UtcNow.AddDays(-1).ToString("o"), Symbol = "AAPL", Price = 185.6, Size = 200 }
        });

        // Act
        var result = await _service.ConvertCompletedDaysAsync();

        // Assert
        result.FilesConverted.Should().Be(1);
        result.RecordsConverted.Should().Be(2);
        result.Errors.Should().Be(0);

        // Verify Parquet file was created
        var parquetDir = Path.Combine(_testDataRoot, "_parquet");
        Directory.Exists(parquetDir).Should().BeTrue();
        Directory.GetFiles(parquetDir, "*.parquet", SearchOption.AllDirectories)
            .Should().HaveCount(1);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_ShouldSkipAlreadyConvertedFiles()
    {
        // Arrange - create a JSONL file and run conversion once
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var fileName = $"SPY.Trade.{yesterday:yyyy-MM-dd}.jsonl";
        await CreateTestJsonlFileAsync(fileName, new[]
        {
            new { Timestamp = DateTime.UtcNow.AddDays(-1).ToString("o"), Symbol = "SPY", Price = 450.0, Size = 100 }
        });

        // First conversion
        await _service.ConvertCompletedDaysAsync();

        // Act - run again
        var result = await _service.ConvertCompletedDaysAsync();

        // Assert - should skip already converted
        result.FilesConverted.Should().Be(0);
        result.SkippedAlreadyConverted.Should().Be(1);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ConvertCompletedDaysAsync_WithDateAboveDataRoot_UsesArchiveDate(int rootDateOffset)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var yesterday = today.AddDays(-1);
        var dataRoot = Path.Combine(_testDataRoot, today.AddDays(rootDateOffset).ToString("yyyy-MM-dd"), "data");
        Directory.CreateDirectory(dataRoot);
        var fileName = $"AAPL.Trade.{yesterday:yyyy-MM-dd}.jsonl";
        await File.WriteAllTextAsync(Path.Combine(dataRoot, fileName),
            JsonSerializer.Serialize(new { Symbol = "AAPL", Price = 185.5, Size = 100 }));
        var service = new ParquetConversionService(new StorageOptions { RootPath = dataRoot });

        var result = await service.ConvertCompletedDaysAsync();

        result.FilesConverted.Should().Be(1);
        result.RecordsConverted.Should().Be(1);
        result.Errors.Should().Be(0);
        File.Exists(Path.Combine(dataRoot, "_parquet", Path.ChangeExtension(fileName, ".parquet")))
            .Should().BeTrue();
        var replay = await service.ConvertCompletedDaysAsync();
        replay.FilesConverted.Should().Be(0);
        replay.SkippedAlreadyConverted.Should().Be(1);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_WithLargeArchive_ConvertsInRowGroups()
    {
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var fileName = $"QQQ.Trade.{yesterday:yyyy-MM-dd}.jsonl";

        var records = Enumerable.Range(0, 25_000)
            .Select(i => new
            {
                Timestamp = DateTime.UtcNow.AddDays(-1).AddMilliseconds(i).ToString("o"),
                Symbol = "QQQ",
                Price = 500.0 + (i * 0.01),
                Size = 100 + i,
                Venue = i % 2 == 0 ? "XNAS" : "ARCX"
            })
            .ToArray();

        await CreateTestJsonlFileAsync(fileName, records);

        var result = await _service.ConvertCompletedDaysAsync();

        result.FilesConverted.Should().Be(1);
        result.RecordsConverted.Should().Be(25_000);
        result.Errors.Should().Be(0);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_WithMalformedLines_SkipsBadRowsAndConvertsValidRows()
    {
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var filePath = Path.Combine(_testDataRoot, $"MSFT.Trade.{yesterday:yyyy-MM-dd}.jsonl");
        var content = """
{"Timestamp":"2026-03-19T12:00:00Z","Symbol":"MSFT","Price":380.25,"Size":100}
{ not valid json
{"Timestamp":"2026-03-19T12:00:01Z","Symbol":"MSFT","Price":380.30,"Size":200}
""";
        await File.WriteAllTextAsync(filePath, content);

        var result = await _service.ConvertCompletedDaysAsync();

        result.FilesConverted.Should().Be(1);
        result.RecordsConverted.Should().Be(2);
        result.Errors.Should().Be(0);
        result.UnparseableLinesSkipped.Should().Be(1, "a dropped source line must be reported, not silent");
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_SourceAppendedAfterConversion_RefreshesTheStaleCopy()
    {
        // data-pipeline-015: an existing Parquet copy used to be skipped forever, even after a
        // late append to its completed-day source.
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var filePath = Path.Combine(_testDataRoot, $"QQQ.Trade.{yesterday:yyyy-MM-dd}.jsonl");
        await File.WriteAllTextAsync(filePath, "{\"Symbol\":\"QQQ\",\"Price\":400.5,\"Size\":100}\n");
        File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow.AddHours(-2));
        (await _service.ConvertCompletedDaysAsync()).FilesConverted.Should().Be(1);
        var parquetPath = Directory.GetFiles(Path.Combine(_testDataRoot, "_parquet"), "*.parquet", SearchOption.AllDirectories).Single();
        File.SetLastWriteTimeUtc(parquetPath, DateTime.UtcNow.AddHours(-1));

        await File.AppendAllTextAsync(filePath, "{\"Symbol\":\"QQQ\",\"Price\":400.6,\"Size\":50}\n");
        File.SetLastWriteTimeUtc(filePath, DateTime.UtcNow.AddMinutes(-30));

        var refreshed = await _service.ConvertCompletedDaysAsync();

        refreshed.SkippedAlreadyConverted.Should().Be(0);
        refreshed.StaleCopiesRefreshed.Should().Be(1);
        refreshed.RecordsConverted.Should().Be(2, "the refreshed copy holds the appended row too");

        var unchanged = await _service.ConvertCompletedDaysAsync();
        unchanged.SkippedAlreadyConverted.Should().Be(1, "a copy newer than its source is current");
    }

    [Theory]
    [InlineData("discover")]
    [InlineData("row-group")]
    public async Task ConvertCompletedDaysAsync_CancelledMidFile_PublishesNothingAndRetryConvertsAllRows(string phase)
    {
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        var records = Enumerable.Range(0, 25_000)
            .Select(i => new { Timestamp = DateTime.UtcNow.AddDays(-1).AddMilliseconds(i).ToString("o"), Symbol = "QQQ", Price = 500.0 + i, Size = i })
            .ToArray();
        await CreateTestJsonlFileAsync($"QQQ.Trade.{yesterday:yyyy-MM-dd}.jsonl", records);

        using var cts = new CancellationTokenSource();
        var service = new ParquetConversionService(new StorageOptions { RootPath = _testDataRoot })
        {
            // Cancel at the first checkpoint of the chosen phase: mid-discovery, or after the
            // first of three row groups has been written.
            Checkpoint = reached => { if (reached == phase) cts.Cancel(); }
        };

        var act = () => service.ConvertCompletedDaysAsync(ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var parquetDir = Path.Combine(_testDataRoot, "_parquet");
        (Directory.Exists(parquetDir) ? Directory.EnumerateFiles(parquetDir, "*", SearchOption.AllDirectories) : [])
            .Should().BeEmpty("a cancelled conversion must leave neither a partial output nor a temp file");

        // The next run must not treat the cancelled file as already converted.
        service.Checkpoint = null;
        var retry = await service.ConvertCompletedDaysAsync();

        retry.SkippedAlreadyConverted.Should().Be(0);
        retry.FilesConverted.Should().Be(1);
        retry.RecordsConverted.Should().Be(25_000);
    }

    private async Task CreateTestJsonlFileAsync<T>(string fileName, T[] records)
    {
        var filePath = Path.Combine(_testDataRoot, fileName);
        var sb = new StringBuilder();
        foreach (var record in records)
        {
            sb.AppendLine(JsonSerializer.Serialize(record));
        }
        await File.WriteAllTextAsync(filePath, sb.ToString());
    }
}
