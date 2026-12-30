using System.IO.Compression;
using FluentAssertions;
using Meridian.Contracts.Catalog;
using Meridian.Storage;
using Meridian.Storage.Interfaces;
using Meridian.Storage.Policies;
using Meridian.Storage.Query;
using Meridian.Storage.Services;
using Meridian.Testing;
using Xunit;

namespace Meridian.Tests.Storage;

public sealed class SqlStatementGuardTests
{
    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("select symbol from meridian_files")]
    [InlineData("WITH x AS (SELECT 1 AS v) SELECT * FROM x")]
    [InlineData("FROM meridian_files SELECT symbol")]
    [InlineData("DESCRIBE meridian_files")]
    [InlineData("SHOW TABLES")]
    [InlineData("EXPLAIN SELECT 1")]
    [InlineData("SUMMARIZE meridian_files")]
    [InlineData("-- leading comment\nSELECT 1")]
    [InlineData("/* block comment */ SELECT 1")]
    [InlineData("SELECT 1;")]
    public void Validate_AllowsReadOnlyQueries(string sql)
    {
        SqlStatementGuard.Validate(sql, maxSqlLength: 20_000).Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("-- only a comment\n")]
    public void Validate_RejectsEmptyStatements(string? sql)
    {
        SqlStatementGuard.Validate(sql, maxSqlLength: 20_000).Should().NotBeNull();
    }

    [Theory]
    [InlineData("DROP TABLE meridian_files")]
    [InlineData("INSERT INTO meridian_files VALUES ('x')")]
    [InlineData("UPDATE meridian_files SET symbol = 'x'")]
    [InlineData("DELETE FROM meridian_files")]
    [InlineData("CREATE TABLE t (a INT)")]
    [InlineData("PRAGMA memory_limit='1GB'")]
    [InlineData("SET threads=64")]
    [InlineData("INSTALL httpfs")]
    [InlineData("ATTACH 'other.db'")]
    [InlineData("CALL pragma_version()")]
    public void Validate_RejectsWriteAndConfigStatements(string sql)
    {
        SqlStatementGuard.Validate(sql, maxSqlLength: 20_000).Should().NotBeNull();
    }

    [Theory]
    [InlineData("SELECT * FROM x; DROP TABLE x")]
    [InlineData("SELECT 1; SELECT 2")]
    public void Validate_RejectsMultipleStatements(string sql)
    {
        SqlStatementGuard.Validate(sql, maxSqlLength: 20_000).Should().Contain("single statement");
    }

    [Fact]
    public void Validate_RejectsBlockedKeywordsInsideQueries()
    {
        SqlStatementGuard.Validate("SELECT * FROM read_csv('x') COPY something", 20_000)
            .Should().Contain("COPY");
    }

    [Fact]
    public void Validate_RejectsOverlongStatements()
    {
        var sql = "SELECT " + new string('1', 100);

        SqlStatementGuard.Validate(sql, maxSqlLength: 50).Should().Contain("limit");
    }
}

public sealed class DuckDbQueryServiceTests
{
    private sealed class StubCatalogService : IStorageCatalogService
    {
        public List<IndexedFileEntry> Files { get; } = [];
        public Exception? SearchError { get; set; }

        public StorageCatalog GetCatalog() => new();
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<CatalogRebuildResult> RebuildCatalogAsync(CatalogRebuildOptions? options = null, IProgress<CatalogRebuildProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(new CatalogRebuildResult());
        public Task UpdateFileEntryAsync(IndexedFileEntry entry, CancellationToken ct = default) => Task.CompletedTask;
        public Task RemoveFileEntryAsync(string relativePath, CancellationToken ct = default) => Task.CompletedTask;
        public Task<DirectoryIndex?> GetDirectoryIndexAsync(string relativePath, CancellationToken ct = default) => Task.FromResult<DirectoryIndex?>(null);
        public Task UpdateDirectoryIndexAsync(DirectoryIndex index, CancellationToken ct = default) => Task.CompletedTask;
        public Task<DirectoryScanResult> ScanDirectoryAsync(string path, bool recursive = false, CancellationToken ct = default) => Task.FromResult(new DirectoryScanResult());
        public CatalogStatistics GetStatistics() => new();
        public Task<CatalogVerificationResult> VerifyIntegrityAsync(CatalogVerificationOptions? options = null, IProgress<CatalogVerificationProgress>? progress = null, CancellationToken ct = default) => Task.FromResult(new CatalogVerificationResult());
        public IEnumerable<IndexedFileEntry> GetFilesForSymbol(string symbol) => Files;
        public IEnumerable<IndexedFileEntry> GetFilesForDateRange(DateTime start, DateTime end) => Files;
        public IEnumerable<IndexedFileEntry> GetFilesForEventType(string eventType) => Files;
        public IEnumerable<IndexedFileEntry> SearchFiles(CatalogSearchCriteria criteria) =>
            SearchError is null ? Files : throw SearchError;
        public Task SaveCatalogAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task ExportCatalogAsync(string outputPath, CatalogExportFormat format = CatalogExportFormat.Json, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static DuckDbQueryService MakeService(StubCatalogService? catalog = null, string? rootPath = null) => new(
        catalog ?? new StubCatalogService(),
        new StorageOptions { RootPath = rootPath ?? Path.GetTempPath() });

    private static async Task<string> RecipeAsync(string recipe)
    {
        var catalog = await MakeService().ExecuteAsync(
            $"SELECT example_sql FROM meridian_recipes WHERE recipe = '{recipe}'", new DataQueryOptions());
        catalog.Success.Should().BeTrue(catalog.Error);
        return catalog.Rows.Single().Single()!;
    }

    [Theory]
    [InlineData("unit_cost", "3.333333")]
    [InlineData("average_price", "100.00000000")]
    [InlineData("vwap", "100.005000")]
    public async Task Recipe_ReturnsExactNativeDecimal(string recipe, string expected)
    {
        var result = await MakeService().ExecuteAsync(await RecipeAsync(recipe), new DataQueryOptions());
        result.Success.Should().BeTrue(result.Error);
        result.ColumnTypes.Last().Should().StartWithEquivalentOf("DECIMAL");
        result.Rows.Single().Last().Should().Be(expected);
    }

    [Theory]
    [InlineData("10.00, 3", "1.00000050, 1", "1.000000")]
    [InlineData("10.00, 3", "-1.00000150, 1", "-1.000002")]
    [InlineData("10.00, 3", "9007199254740993.01, 1", "9007199254740993.010000")]
    public async Task Recipe_HalfEvenAtSixPlaces(string original, string value, string expected)
    {
        var sql = (await RecipeAsync("unit_cost")).Replace(original, value);
        var result = await MakeService().ExecuteAsync(sql, new DataQueryOptions());
        result.Success.Should().BeTrue(result.Error);
        result.Rows.Single().Last().Should().Be(expected);
    }

    [Theory]
    [InlineData("unit_cost", "10.00, 3", "10.00, 0")]
    [InlineData("unit_cost", "10.00, 3", "10.00, 1.5")]
    [InlineData("unit_cost", "10.00, 3", "10.00::DOUBLE, 1")]
    [InlineData("unit_cost", "10.00, 3", "10.000000001, 1")]
    [InlineData("vwap", "VALUES (2)", "VALUES (3)")]
    [InlineData("vwap", "T2", "T1")]
    [InlineData("vwap", "VALUES (2)", "VALUES (NULL)")]
    [InlineData("vwap", "99.99", "99.99::DECIMAL(38,12) + 0.000000000001")]
    [InlineData("vwap", ",300)", ",1000000000000)")]
    [InlineData("vwap", "'T2','ABC'", "'T2','XYZ'")]
    [InlineData("vwap", "Trade", "BboQuote")]
    [InlineData("vwap", "'USD','share','Raw',99", "'EUR','share','Raw',99")]
    [InlineData("average_price", "share", "lot")]
    [InlineData("average_price", "Raw", "Adjusted")]
    [InlineData("average_price", "99.99", "NULL")]
    [InlineData("vwap", "99.99", "99.990000001")]
    [InlineData("vwap", "99.99", "10000000000.00")]
    [InlineData("vwap", "99.99", "99.99::DOUBLE")]
    [InlineData("vwap", ",300)", ",0)")]
    [InlineData("vwap", ",300)", ",0.5)")]
    public async Task Recipe_RefusesInvalidInputs(string recipe, string original, string invalid)
    {
        var sql = await RecipeAsync(recipe);
        var boundary = sql.IndexOf("), checked AS", StringComparison.Ordinal);
        var inputs = sql[..boundary];
        inputs.Should().Contain(original);
        var result = await MakeService().ExecuteAsync(inputs.Replace(original, invalid) + sql[boundary..], new DataQueryOptions());
        result.Success.Should().BeFalse();
        result.Error.Should().ContainEquivalentOf("exact");
        result.Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_RunsSimpleSelect()
    {
        var result = await MakeService().ExecuteAsync("SELECT 1 AS answer, 'x' AS label", new DataQueryOptions());

        result.Success.Should().BeTrue();
        result.Columns.Should().Equal("answer", "label");
        result.RowCount.Should().Be(1);
        result.Rows[0][0].Should().Be("1");
        result.Rows[0][1].Should().Be("x");
    }

    private static void MaterializeCatalogEntries(string root, StubCatalogService catalog)
    {
        foreach (var entry in catalog.Files)
        {
            var file = new FileInfo(Path.Combine(root, entry.RelativePath));
            file.Directory!.Create();
            File.WriteAllBytes(file.FullName, new byte[entry.SizeBytes]);
            entry.LastModified = file.LastWriteTimeUtc;
        }
    }

    [Fact]
    public async Task ExecuteAsync_ReadsIndexedParquetWithAnApostropheInItsPath()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_ReadsIndexedParquetWithAnApostropheInItsPath));
        var root = Directory.CreateDirectory(Path.Combine(artifacts.RootPath, "desk's data")).FullName;
        var path = Path.Combine(root, "SPY_Trade_2026-06-15.parquet").Replace("'", "''", StringComparison.Ordinal);
        using (var connection = new DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"COPY (SELECT 'SPY' AS symbol, 400 AS price) TO '{path}' (FORMAT PARQUET)";
            await command.ExecuteNonQueryAsync();
        }

        var storage = new StorageOptions { RootPath = root };
        var catalog = new StorageCatalogService(root, storage);
        await catalog.InitializeAsync();
        (await catalog.ScanDirectoryAsync(root)).Success.Should().BeTrue();
        var result = await new DuckDbQueryService(catalog, storage).ExecuteAsync(
            $"SELECT symbol, price FROM read_parquet('{path}')", new());
        result.Success.Should().BeTrue(result.Error);
        result.Rows.Single().Should().Equal("SPY", "400");
    }

    [Fact]
    public async Task ExecuteAsync_ExposesCatalogAsMeridianFilesView()
    {
        var catalog = new StubCatalogService();
        catalog.Files.Add(new IndexedFileEntry
        {
            FileName = "SPY-Trade.parquet",
            RelativePath = "parquet/SPY/SPY-Trade.parquet",
            Format = "parquet",
            Symbol = "SPY",
            EventType = "Trade",
            Source = "alpaca",
            Date = new DateTime(2026, 6, 15),
            SizeBytes = 1_024,
            EventCount = 5_000
        });
        catalog.Files.Add(new IndexedFileEntry
        {
            FileName = "AAPL-Quote.jsonl",
            RelativePath = "jsonl/AAPL/AAPL-Quote.jsonl",
            Format = "jsonl",
            Symbol = "AAPL",
            EventType = "Quote",
            SizeBytes = 2_048,
            EventCount = 9_000
        });

        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_ExposesCatalogAsMeridianFilesView));
        MaterializeCatalogEntries(artifacts.RootPath, catalog);

        var result = await MakeService(catalog, artifacts.RootPath).ExecuteAsync(
            "SELECT symbol, event_type, format, event_count FROM meridian_files ORDER BY symbol",
            new DataQueryOptions());

        result.Success.Should().BeTrue();
        result.RowCount.Should().Be(2);
        result.Rows[0].Should().Equal("AAPL", "Quote", "jsonl", "9000");
        result.Rows[1].Should().Equal("SPY", "Trade", "parquet", "5000");
    }

    [Fact]
    public async Task ExecuteAsync_TruncatesAtMaxRows()
    {
        var result = await MakeService().ExecuteAsync(
            "SELECT * FROM range(100)",
            new DataQueryOptions { MaxRows = 10 });

        result.Success.Should().BeTrue();
        result.RowCount.Should().Be(10);
        result.Truncated.Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsGuardErrorAsFailedResult()
    {
        var result = await MakeService().ExecuteAsync("DROP TABLE meridian_files", new DataQueryOptions());

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("read-only");
    }

    [Fact]
    public async Task ExecuteAsync_ReturnsSqlErrorsAsFailedResult()
    {
        var result = await MakeService().ExecuteAsync("SELECT * FROM does_not_exist", new DataQueryOptions());

        result.Success.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task ExecuteAsync_ProjectsNullsAsNullCells()
    {
        var result = await MakeService().ExecuteAsync("SELECT NULL AS empty", new DataQueryOptions());

        result.Success.Should().BeTrue();
        result.Rows[0][0].Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_BlocksReadingFilesOutsideStorageRoot()
    {
        var root = Directory.CreateTempSubdirectory("meridian-duckdb-root").FullName;
        var outside = Path.Combine(Path.GetTempPath(), $"meridian-outside-{Guid.NewGuid():N}.csv");
        await File.WriteAllTextAsync(outside, "secret\nvalue\n");
        try
        {
            var result = await MakeService(rootPath: root).ExecuteAsync(
                $"SELECT * FROM read_csv_auto('{outside.Replace("'", "''")}')",
                new DataQueryOptions());

            result.Success.Should().BeFalse();
            result.Error.Should().NotBeNullOrWhiteSpace();
        }
        finally
        {
            File.Delete(outside);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(FileNamingConvention.ByAssetClass, "equity/SPY/Trade/2026-06-15.jsonl")]
    [InlineData(FileNamingConvention.Canonical, "2026/06/15/demo/SPY/Trade.jsonl")]
    [InlineData(FileNamingConvention.Canonical, "warm/2026/06/15/demo/SPY/Trade.jsonl.gz")]
    [InlineData(FileNamingConvention.Flat, "SPY_Trade.jsonl")]
    public async Task ExecuteAsync_RecognizesIndexedStorageLayouts(FileNamingConvention convention, string relative)
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_RecognizesIndexedStorageLayouts));
        var storage = new StorageOptions
        {
            RootPath = artifacts.RootPath,
            NamingConvention = convention,
            Tiering = new TieringOptions
            {
                Enabled = true,
                Tiers = [new TierConfig { Name = "Warm", Path = Path.Combine(artifacts.RootPath, "warm") }]
            },
            DatePartition = convention == FileNamingConvention.Flat ? DatePartition.None : DatePartition.Daily
        };
        var catalog = new StorageCatalogService(storage.RootPath, storage);
        await catalog.InitializeAsync();
        var file = WriteFixture(storage.RootPath, relative);
        if (relative.EndsWith(".gz", StringComparison.Ordinal))
        {
            var path = Path.Combine(storage.RootPath, relative);
            var json = await File.ReadAllBytesAsync(path);
            await using var output = new GZipStream(File.Create(path), CompressionLevel.Fastest);
            await output.WriteAsync(json);
        }

        var directory = Path.GetDirectoryName(Path.Combine(storage.RootPath, relative))!;
        (await catalog.ScanDirectoryAsync(directory)).Success.Should().BeTrue();
        var service = new DuckDbQueryService(catalog, storage);
        var listing = await service.ExecuteAsync("SELECT symbol, event_type FROM meridian_files", new());
        listing.Rows.Single().Should().Equal("SPY", "Trade");
        var result = await service.ExecuteAsync($"SELECT price FROM read_json_auto({SqlPath(storage.RootPath, file)})", new());
        result.Success.Should().BeTrue(result.Error);
        result.Rows.Single().Should().Equal("400");
    }

    [Fact]
    public async Task ExecuteAsync_EquityPriceReportsRequireCatalogEvidence()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_EquityPriceReportsRequireCatalogEvidence));
        var root = artifacts.RootPath;
        var catalog = new StubCatalogService();
        var service = MakeService(catalog, root);
        var entry = WriteFixture(root, "SPY/EquityPriceReport/2026-12-07.jsonl", "EquityPriceReport");
        var read = $"SELECT price FROM read_json_auto({SqlPath(root, entry)})";
        (await service.ExecuteAsync(read, new())).Success.Should().BeFalse();
        catalog.Files.Add(entry);
        var result = await service.ExecuteAsync(read, new());
        result.Success.Should().BeTrue(result.Error);
        result.Rows.Single().Should().Equal("400");
    }

    [Fact]
    public async Task ExecuteAsync_AllowsOnlyCurrentCataloguedMarketFiles()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_AllowsOnlyCurrentCataloguedMarketFiles));
        var root = artifacts.RootPath;
        var catalog = new StubCatalogService();
        var service = MakeService(catalog, root);
        var market = WriteFixture(root, "SPY/Trade/2026-06-15.jsonl");
        var sibling = WriteFixture(root, "SPY/Trade/2026-06-16.jsonl");
        var read = $"SELECT price FROM read_json_auto({SqlPath(root, market)})";

        (await service.ExecuteAsync(read, new())).Success.Should().BeFalse();
        catalog.Files.Add(market);
        var allowed = await service.ExecuteAsync(read, new());
        allowed.Success.Should().BeTrue(allowed.Error);
        allowed.Rows.Single().Should().Equal("400");

        var mixed = await service.ExecuteAsync(
            $"SELECT price FROM read_json_auto([{SqlPath(root, market)}, {SqlPath(root, sibling)}])", new());
        mixed.Success.Should().BeFalse();
        mixed.Rows.Should().BeEmpty();
        File.AppendAllText(Path.Combine(root, market.RelativePath), "\n");
        (await service.ExecuteAsync(read, new())).Success.Should().BeFalse();
        (await service.ExecuteAsync("SELECT path FROM meridian_files", new())).Rows.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_RechecksTheCatalogAndDoesNotDiscloseAStorageFailure()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_RechecksTheCatalogAndDoesNotDiscloseAStorageFailure));
        var root = artifacts.RootPath;
        var catalog = new StubCatalogService();
        var service = MakeService(catalog, root);
        var file = WriteFixture(root, "SPY/Trade/2026-06-15.jsonl");
        catalog.Files.Add(file);
        var sql = $"SELECT price FROM read_json_auto({SqlPath(root, file)})";
        (await service.ExecuteAsync(sql, new())).Success.Should().BeTrue();

        catalog.SearchError = new UnauthorizedAccessException(root);
        var unavailable = await service.ExecuteAsync(sql, new());
        unavailable.Success.Should().BeFalse();
        unavailable.Rows.Should().BeEmpty();
        unavailable.Error.Should().Contain("catalog").And.NotContain(root);

        catalog.SearchError = null;
        catalog.Files.Clear();
        (await service.ExecuteAsync(sql, new())).Success.Should().BeFalse();
        (await service.ExecuteAsync("SELECT 42", new())).Rows.Single().Should().Equal("42");
    }

    [Fact]
    public async Task ExecuteAsync_ExcludesProtectedRecordsEvenWhenIndexed()
    {
        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_ExcludesProtectedRecordsEvenWhenIndexed));
        var root = artifacts.RootPath;
        var catalog = new StubCatalogService();
        foreach (var folder in MarketDataRetentionScope.ProtectedTopLevelDirectories.Concat(["_system", ".private"]))
            catalog.Files.Add(WriteFixture(root, $"{folder}/Trade/2026-06-15.jsonl"));
        catalog.Files.Add(WriteFixture(root, "manual-journal-drafts.json"));
        catalog.Files.Add(WriteFixture(root, "reconciliation-break-queue.json"));
        catalog.Files.Add(WriteFixture(root, "SPY/Trade/2026-06-16.jsonl", "Unknown"));
        var service = MakeService(catalog, root);
        var listing = await service.ExecuteAsync("SELECT path FROM meridian_files", new());
        listing.Success.Should().BeTrue(listing.Error);
        listing.Rows.Should().BeEmpty();
        foreach (var file in catalog.Files)
        {
            var denied = await service.ExecuteAsync($"SELECT price FROM read_json_auto({SqlPath(root, file)})", new());
            denied.Success.Should().BeFalse(file.RelativePath);
            denied.Error.Should().Contain("market data").And.NotContain(root);
        }
    }

    [Fact]
    public async Task ExecuteAsync_DoesNotAllowAnIndexedLinkToARecordStore()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links requires an elevated Windows test process.
        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_DoesNotAllowAnIndexedLinkToARecordStore));
        var root = artifacts.RootPath;
        var file = WriteFixture(root, "governance/Trade/2026-06-15.jsonl");
        Directory.CreateSymbolicLink(Path.Combine(root, "SPY"), Path.Combine(root, "governance"));
        file.RelativePath = "SPY/Trade/2026-06-15.jsonl";
        var catalog = new StubCatalogService();
        catalog.Files.Add(file);
        var service = MakeService(catalog, root);
        (await service.ExecuteAsync($"SELECT price FROM read_json_auto({SqlPath(root, file)})", new())).Success.Should().BeFalse();
    }

    private static string SqlPath(string root, IndexedFileEntry file) =>
        "'" + Path.GetFullPath(file.RelativePath, root).Replace("'", "''", StringComparison.Ordinal) + "'";

    private static IndexedFileEntry WriteFixture(string root, string relativePath, string eventType = "Trade")
    {
        var file = new FileInfo(Path.Combine(root, relativePath));
        file.Directory!.Create();
        File.WriteAllText(file.FullName, "{\"price\":400}\n");
        return new IndexedFileEntry
        {
            FileName = file.Name,
            RelativePath = relativePath,
            Format = "jsonl",
            Symbol = "SPY",
            EventType = eventType,
            SizeBytes = file.Length,
            LastModified = file.LastWriteTimeUtc
        };
    }

    [Fact]
    public async Task ExecuteAsync_EscapesQuotesInCatalogValues()
    {
        var catalog = new StubCatalogService();
        catalog.Files.Add(new IndexedFileEntry
        {
            FileName = "odd.parquet",
            RelativePath = "parquet/odd'name.parquet",
            Format = "parquet",
            Symbol = "O'HARE",
            EventType = "Trade",
            SizeBytes = 1,
            EventCount = 1
        });

        using var artifacts = TestArtifactDirectory.Create(nameof(ExecuteAsync_EscapesQuotesInCatalogValues));
        MaterializeCatalogEntries(artifacts.RootPath, catalog);

        var result = await MakeService(catalog, artifacts.RootPath).ExecuteAsync(
            "SELECT symbol FROM meridian_files",
            new DataQueryOptions());

        result.Success.Should().BeTrue();
        result.Rows[0][0].Should().Be("O'HARE");
    }
}
