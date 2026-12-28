using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using K4os.Compression.LZ4.Streams;
using Meridian.Storage;
using Meridian.Storage.Columnar;
using Meridian.Storage.Services;
using Parquet;
using Parquet.Schema;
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
    public async Task Conversion_KeepsPricesExact_AndMissingValuesEmpty()
    {
        // DL-09: numbers became doubles, and a value that was absent or null became zero, false or "".
        var name = $"SPY.Trade.{DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}";
        await File.WriteAllLinesAsync(Path.Combine(_testDataRoot, name + ".jsonl"),
        [
            """{"Price":0.1234567890123456789,"Exact":1234567890.123456789012345678,"Size":5,"Open":true,"Venue":"XNAS","Never":null}""",
            """{"Price":2,"Exact":3,"Size":null,"Open":null,"Venue":null,"Never":null}""",
            """{"Exact":-0.5}"""
        ]);

        (await _service.ConvertCompletedDaysAsync()).FilesConverted.Should().Be(1);

        await using var stream = File.OpenRead(Path.Combine(_testDataRoot, "_parquet", name + ".parquet"));
        await using var reader = await ParquetReader.CreateAsync(stream);
        using var rowGroup = reader.OpenRowGroupReader(0);
        async Task<Array> ReadAsync(string column) =>
            (await rowGroup.ReadColumnAsync(reader.Schema.GetDataFields().Single(field => field.Name == column))).Data;
        (await ReadAsync("Exact")).Should().BeEquivalentTo(
            new decimal?[] { 1234567890.123456789012345678m, 3m, -0.5m }, options => options.WithStrictOrdering());
        (await ReadAsync("Price")).Should().BeEquivalentTo(
            new double?[] { 0.1234567890123456789, 2, null }, options => options.WithStrictOrdering(),
            "19 decimals do not fit the column, and cutting one off silently is worse than a double");
        (await ReadAsync("Size")).Should().BeEquivalentTo(new long?[] { 5, null, null }, options => options.WithStrictOrdering());
        (await ReadAsync("Open")).Should().BeEquivalentTo(new bool?[] { true, null, null }, options => options.WithStrictOrdering());
        (await ReadAsync("Venue")).Should().BeEquivalentTo(new[] { "XNAS", null, null }, options => options.WithStrictOrdering());
        (await ReadAsync("Never")).Should().BeEquivalentTo(new string?[] { null, null, null }, options => options.WithStrictOrdering());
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
    public async Task SameLengthCorrectionWithOriginalTimestamp_RefreshesCopyAndThenReusesIt()
    {
        var source = Path.Combine(_testDataRoot, Yesterday("IBM") + ".jsonl");
        var oldTime = DateTime.UtcNow.AddDays(-1);
        await File.WriteAllTextAsync(source, """{"Price":1.123456789012345678}""");
        File.SetLastWriteTimeUtc(source, oldTime);
        (await _service.ConvertCompletedDaysAsync()).FilesConverted.Should().Be(1);

        await File.WriteAllTextAsync(source, """{"Price":2.123456789012345678}""");
        File.SetLastWriteTimeUtc(source, oldTime);

        var refreshed = await _service.ConvertCompletedDaysAsync();
        refreshed.StaleCopiesRefreshed.Should().Be(1);
        (await _service.ConvertCompletedDaysAsync()).SkippedAlreadyConverted.Should().Be(1);
        await using var stream = File.OpenRead(SingleParquet());
        await using var reader = await ParquetReader.CreateAsync(stream);
        using var group = reader.OpenRowGroupReader(0);
        var prices = await group.ReadColumnAsync(reader.Schema.GetDataFields().Single());
        prices.Data.Should().BeEquivalentTo(new decimal?[] { 2.123456789012345678m });
    }

    [Fact]
    public async Task ArchiveChangesBetweenPasses_KeepsPriorOutputAndRecoversOnRetry()
    {
        var name = Yesterday("IBM") + ".jsonl";
        await WriteArchiveAsync(name, 1);
        (await _service.ConvertCompletedDaysAsync()).FilesConverted.Should().Be(1);
        var prior = await File.ReadAllBytesAsync(SingleParquet());

        await WriteArchiveAsync(name, 2);
        _service.Checkpoint = phase =>
        {
            if (phase == "discovered")
                File.AppendAllText(Path.Combine(_testDataRoot, name), "{\"Size\":3,\"Venue\":\"XNAS\"}\n");
        };

        var interrupted = await _service.ConvertCompletedDaysAsync();
        interrupted.Errors.Should().Be(1);
        interrupted.FilesConverted.Should().Be(0);
        (await File.ReadAllBytesAsync(SingleParquet())).Should().Equal(prior);

        var restarted = new ParquetConversionService(new StorageOptions { RootPath = _testDataRoot });
        (await restarted.ConvertCompletedDaysAsync()).RecordsConverted.Should().Be(3);
        (await RowCountAsync(SingleParquet())).Should().Be(3);
        await using var stream = File.OpenRead(SingleParquet());
        await using var reader = await ParquetReader.CreateAsync(stream);
        reader.Schema.GetDataFields().Select(f => f.Name).Should().Contain("Venue");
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
    [InlineData(".JSONL")]
    [InlineData(".jsonl")]
    [InlineData(".jsonl.gz")]
    [InlineData(".jsonl.gzip")]
    [InlineData(".jsonl.zst")]
    [InlineData(".jsonl.lz4")]
    [InlineData(".jsonl.br")]
    public async Task ConvertCompletedDaysAsync_EveryStoredFormat_ConvertsEveryRow(string suffix)
    {
        await WriteArchiveAsync(Yesterday("MSFT") + suffix, 3);

        var result = await _service.ConvertCompletedDaysAsync();

        result.Errors.Should().Be(0);
        result.FilesConverted.Should().Be(1);
        (await RowCountAsync(SingleParquet())).Should().Be(3);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_EqualPlainAndCompressedCopies_AreOneConversion()
    {
        var name = Yesterday("MSFT");
        await WriteArchiveAsync(name + ".jsonl", 3);
        await WriteArchiveAsync(name + ".jsonl.gz", 3);

        var result = await _service.ConvertCompletedDaysAsync();

        result.FilesConverted.Should().Be(1);
        result.SkippedAlreadyConverted.Should().Be(0, "both files are the same archive");
        result.Errors.Should().Be(0);
        (await RowCountAsync(SingleParquet())).Should().Be(3);

        // Compression finishing its cleanup leaves the same records behind.
        File.Delete(Path.Combine(_testDataRoot, name + ".jsonl"));
        (await _service.ConvertCompletedDaysAsync()).SkippedAlreadyConverted.Should().Be(1);
    }

    [Theory]
    [InlineData(".jsonl.gz")]
    [InlineData(".jsonl.GZ")]
    public async Task ConvertCompletedDaysAsync_UnequalPlainAndCompressedCopies_AreReportedNotHalfConverted(string suffix)
    {
        var name = Yesterday("MSFT");
        await WriteArchiveAsync(name + ".jsonl", 1);
        await WriteArchiveAsync(name + suffix, 3);

        var result = await _service.ConvertCompletedDaysAsync();

        result.Errors.Should().Be(1);
        result.FilesConverted.Should().Be(0);
        Directory.GetFiles(Path.Combine(_testDataRoot, "_parquet"), "*.parquet", SearchOption.AllDirectories)
            .Should().BeEmpty("a copy of one half would hide the other half's rows");
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_CopyFromAnEarlierConverter_IsConvertedAgain()
    {
        // An earlier converter wrote the plain half of a pair and called it done. The pair was
        // since resolved to the complete archive, whose timestamp is older than that copy.
        var name = Yesterday("MSFT");
        await WriteArchiveAsync(name + ".jsonl.gz", 3);
        File.SetLastWriteTimeUtc(Path.Combine(_testDataRoot, name + ".jsonl.gz"), DateTime.UtcNow.AddHours(-2));
        var field = new DataField<string>("Symbol");
        var parquetPath = Path.Combine(_testDataRoot, "_parquet", name + ".parquet");
        Directory.CreateDirectory(Path.GetDirectoryName(parquetPath)!);
        await using (var stream = File.Create(parquetPath))
        await using (var writer = await ParquetWriter.CreateAsync(new ParquetSchema(field), stream))
        {
            using var group = writer.CreateRowGroup();
            await group.WriteColumnAsync(new ParquetDataColumn(field, new[] { "MSFT" }));
        }

        var result = await _service.ConvertCompletedDaysAsync();

        result.FilesConverted.Should().Be(1);
        result.StaleCopiesRefreshed.Should().Be(1);
        (await RowCountAsync(parquetPath)).Should().Be(3);
        (await _service.ConvertCompletedDaysAsync()).SkippedAlreadyConverted.Should().Be(1);
    }

    [Fact]
    public async Task ConvertCompletedDaysAsync_ExcludesOnlySystemFoldersBelowTheRoot()
    {
        var root = Path.Combine(_testDataRoot, "my_archive", "old_wal");
        foreach (var folder in new[] { "", "_wal", "_archive", "_lifecycle", "_temp" })
            Directory.CreateDirectory(Path.Combine(root, folder));
        var row = "{\"Symbol\":\"A\",\"Price\":1.5}\n";
        var kept = Yesterday("A_wallet");
        await File.WriteAllTextAsync(Path.Combine(root, kept + ".jsonl"), row);
        foreach (var folder in new[] { "_wal", "_archive", "_lifecycle", "_temp" })
            await File.WriteAllTextAsync(Path.Combine(root, folder, Yesterday("B") + ".jsonl"), row);

        var result = await new ParquetConversionService(new StorageOptions { RootPath = root }).ConvertCompletedDaysAsync();

        result.FilesConverted.Should().Be(1);
        File.Exists(Path.Combine(root, "_parquet", kept + ".parquet")).Should().BeTrue();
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

    private static string Yesterday(string symbol) => $"{symbol}.Trade.{DateTime.UtcNow.AddDays(-1):yyyy-MM-dd}";

    private string SingleParquet() =>
        Directory.GetFiles(Path.Combine(_testDataRoot, "_parquet"), "*.parquet", SearchOption.AllDirectories).Single();

    private static async Task<long> RowCountAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        await using var reader = await ParquetReader.CreateAsync(stream);
        long rows = 0;
        for (var i = 0; i < reader.RowGroupCount; i++)
        {
            using var group = reader.OpenRowGroupReader(i);
            rows += group.RowCount;
        }
        return rows;
    }

    private async Task WriteArchiveAsync(string name, int rows)
    {
        var text = string.Concat(Enumerable.Range(1, rows).Select(i => $"{{\"Symbol\":\"MSFT\",\"Size\":{i}}}\n"));
        await using var file = File.Create(Path.Combine(_testDataRoot, name));
        await using Stream encoder = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".gz" or ".gzip" => new GZipStream(file, CompressionLevel.Fastest),
            ".zst" => new ZstdSharp.CompressionStream(file),
            ".lz4" => LZ4Stream.Encode(file),
            ".br" => new BrotliStream(file, CompressionLevel.Fastest),
            _ => file
        };
        await encoder.WriteAsync(Encoding.UTF8.GetBytes(text));
    }
}
