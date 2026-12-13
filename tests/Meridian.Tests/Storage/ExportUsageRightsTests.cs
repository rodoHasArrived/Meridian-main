using System.Text.Json;
using FluentAssertions;
using Meridian.ProviderSdk;
using Meridian.Storage;
using Meridian.Storage.Export;
using Xunit;

namespace Meridian.Tests.Storage;

/// <summary>
/// Entitlement-aware export of retained market data. Every provider, declaration and record here is
/// synthetic; nothing contacts a provider. Expected outcomes are stated from the rules, not computed by
/// the code under test.
/// </summary>
public sealed class ExportUsageRightsTests : IDisposable
{
    private readonly string _dataRoot = Path.Combine(Path.GetTempPath(), $"mdc_rights_{Guid.NewGuid():N}");
    private readonly string _outputDir = Path.Combine(Path.GetTempPath(), $"mdc_rights_out_{Guid.NewGuid():N}");

    public ExportUsageRightsTests()
    {
        Directory.CreateDirectory(_dataRoot);
    }

    public void Dispose()
    {
        foreach (var dir in new[] { _dataRoot, _outputDir })
        {
            try
            {
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    // ---- Evaluator ----------------------------------------------------------------------------

    [Fact]
    public void Evaluate_UndeclaredSourceForRedistribution_RequiresReviewAndNeverAssumesPermission()
    {
        // Fixture F: the retained dataset's redistribution rights have not been established.
        var assessment = ExportUsageRightsEvaluator.Evaluate(
            HistoricalDataUse.Redistribution,
            new Dictionary<string, int> { ["vendor-a"] = 2 },
            unattributedFiles: 0,
            declarations: null);

        assessment.IsPermitted.Should().BeFalse();
        assessment.Status.Should().Be("review-required");
        assessment.IntendedUse.Should().Be("redistribution");
        assessment.Remediation.Should().Contain("Backfill.SourceDeclarations");
        var source = assessment.Sources.Should().ContainSingle().Subject;
        source.SourceId.Should().Be("vendor-a");
        source.Outcome.Should().Be("rights-not-established");
        source.DeclarationBasis.Should().Be("undeclared");
        source.Blocking.Should().BeTrue();
        source.FileCount.Should().Be(2);
    }

    [Fact]
    public void Evaluate_UndeclaredSourceForResearch_ProceedsOnTheInternalUseDefaultAndSaysSo()
    {
        var assessment = ExportUsageRightsEvaluator.Evaluate(
            HistoricalDataUse.Research,
            new Dictionary<string, int> { ["vendor-a"] = 1 },
            0,
            null);

        assessment.IsPermitted.Should().BeTrue();
        assessment.Status.Should().Be("permitted-with-assumptions");
        assessment.Remediation.Should().BeNull();
        assessment.Sources.Single().Outcome.Should().Be("assumed-internal");
    }

    [Fact]
    public void Evaluate_DeclarationThatExcludesTheUse_BlocksEvenForAnInternalUse()
    {
        // An explicit declaration replaces the internal-use default: valuation-only data is not research data.
        var declarations = Declarations(("vendor-a", [HistoricalDataUse.Valuation]));

        var assessment = ExportUsageRightsEvaluator.Evaluate(
            HistoricalDataUse.Research, new Dictionary<string, int> { ["VENDOR-A"] = 1 }, 0, declarations);

        assessment.IsPermitted.Should().BeFalse();
        var source = assessment.Sources.Single();
        source.Outcome.Should().Be("not-entitled");
        source.PermittedUses.Should().Equal("valuation");
        source.Detail.Should().Contain("not research");
    }

    [Fact]
    public void Evaluate_MixedSources_BlocksOnTheUndeclaredOneAndListsItFirst()
    {
        var declarations = Declarations(("vendor-a", [HistoricalDataUse.Research, HistoricalDataUse.Redistribution]));

        var assessment = ExportUsageRightsEvaluator.Evaluate(
            HistoricalDataUse.Redistribution,
            new Dictionary<string, int> { ["vendor-a"] = 3, ["vendor-b"] = 1 },
            0,
            declarations);

        assessment.IsPermitted.Should().BeFalse();
        assessment.Summary.Should().Contain("1 of 2");
        assessment.Sources.Select(static s => (s.SourceId, s.Outcome)).Should().Equal(
            ("vendor-b", "rights-not-established"),
            ("vendor-a", "entitled"));
    }

    [Fact]
    public void Evaluate_EverySourceDeclared_IsPermittedWithoutAssumptions()
    {
        var declarations = Declarations(("vendor-a", [HistoricalDataUse.Redistribution]));

        var assessment = ExportUsageRightsEvaluator.Evaluate(
            HistoricalDataUse.Redistribution, new Dictionary<string, int> { ["vendor-a"] = 1 }, 0, declarations);

        assessment.IsPermitted.Should().BeTrue();
        assessment.Status.Should().Be("permitted");
        assessment.Sources.Single().DeclarationBasis.Should().Be("source-declaration");
    }

    [Theory]
    [InlineData(HistoricalDataUse.Redistribution, false)]
    [InlineData(HistoricalDataUse.Valuation, false)]
    [InlineData(HistoricalDataUse.Backtest, true)]
    public void Evaluate_UnattributedRecords_OnlyEverSatisfyInternalUses(HistoricalDataUse use, bool permitted)
    {
        // Even when every attributed source is declared, records with no provider identity cannot be.
        var declarations = Declarations(("vendor-a", Enum.GetValues<HistoricalDataUse>()));

        var assessment = ExportUsageRightsEvaluator.Evaluate(
            use, new Dictionary<string, int> { ["vendor-a"] = 1 }, unattributedFiles: 1, declarations);

        assessment.IsPermitted.Should().Be(permitted);
        assessment.Sources.Should().Contain(s => s.Outcome == "unattributed" && s.Blocking == !permitted);
    }

    [Fact]
    public void Evaluate_EmptyDeclaration_PermitsNothing()
    {
        var declarations = Declarations(("vendor-a", []));

        var assessment = ExportUsageRightsEvaluator.Evaluate(
            HistoricalDataUse.Display, new Dictionary<string, int> { ["vendor-a"] = 1 }, 0, declarations);

        assessment.IsPermitted.Should().BeFalse();
        assessment.Sources.Single().Detail.Should().Contain("permits no use");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("UNKNOWN", true)]
    [InlineData(" unknown ", true)]
    [InlineData("stooq", false)]
    public void IsUnattributed_RecognisesSourcesWithoutIdentity(string? source, bool expected)
        => ExportUsageRightsEvaluator.IsUnattributed(source).Should().Be(expected);

    // ---- Export boundary ----------------------------------------------------------------------

    [Fact]
    public async Task ExportAsync_RedistributionOfUndeclaredSource_IsRefusedBeforeAnythingIsWritten()
    {
        await WriteRecordsAsync("SPY.Trade.jsonl", ("vendor-a", 450.25m), ("vendor-a", 450.50m));
        var service = new AnalysisExportService(new StorageOptions { RootPath = _dataRoot }, entitlements: null);

        var result = await service.ExportAsync(Request("redistribution"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("needs review").And.Contain("Nothing was written");
        result.UsageRights.Should().NotBeNull();
        result.UsageRights!.Status.Should().Be("review-required");
        result.Files.Should().BeEmpty();
        Directory.Exists(_outputDir).Should().BeFalse("a refused export creates no output directory");
    }

    [Fact]
    public async Task ExportAsync_DeclaredRedistribution_WritesAndRecordsRightsInTheLineageManifest()
    {
        await WriteRecordsAsync("SPY.Trade.jsonl", ("vendor-a", 450.25m), ("vendor-a", 450.50m));
        var catalog = new StaticCatalog(Declarations(("vendor-a", [HistoricalDataUse.Redistribution])));
        var service = new AnalysisExportService(new StorageOptions { RootPath = _dataRoot }, catalog);

        var result = await service.ExportAsync(Request("redistribution", includeManifest: true));

        result.Success.Should().BeTrue(result.Error);
        result.TotalRecords.Should().Be(2);
        result.UsageRights!.Status.Should().Be("permitted");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(result.LineageManifestPath!));
        var rights = manifest.RootElement.GetProperty("usageRights");
        rights.GetProperty("intendedUse").GetString().Should().Be("redistribution");
        rights.GetProperty("sources")[0].GetProperty("sourceId").GetString().Should().Be("vendor-a");
        manifest.RootElement.GetProperty("request").GetProperty("intendedUse").GetString().Should().Be("redistribution");
    }

    [Fact]
    public async Task ExportAsync_OneFileHoldingTwoProviders_IsJudgedPerRecordSource()
    {
        // A symbol file accumulates records from every provider; only one of them is declared.
        await WriteRecordsAsync("SPY.Trade.jsonl", ("vendor-a", 450.25m), ("vendor-b", 450.30m));
        var catalog = new StaticCatalog(Declarations(("vendor-a", [HistoricalDataUse.Redistribution])));
        var service = new AnalysisExportService(new StorageOptions { RootPath = _dataRoot }, catalog);

        var result = await service.ExportAsync(Request("redistribution"));

        result.Success.Should().BeFalse();
        result.UsageRights!.Sources.Should().ContainSingle(static s => s.Blocking)
            .Which.SourceId.Should().Be("vendor-b");
    }

    [Fact]
    public async Task ExportAsync_WithoutIntendedUse_KeepsTheExistingBehaviour()
    {
        await WriteRecordsAsync("SPY.Trade.jsonl", ("vendor-a", 450.25m));
        var service = new AnalysisExportService(new StorageOptions { RootPath = _dataRoot }, entitlements: null);

        var result = await service.ExportAsync(Request(intendedUse: null, includeManifest: true));

        result.Success.Should().BeTrue(result.Error);
        result.UsageRights.Should().BeNull();
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(result.LineageManifestPath!));
        manifest.RootElement.GetProperty("usageRights").GetProperty("status").GetString().Should().Be("not-evaluated");
    }

    [Theory]
    [InlineData("resale")]
    [InlineData("+3")]
    [InlineData("backtest,display")]
    public async Task ExportAsync_UnknownIntendedUse_FailsWithoutWriting(string use)
    {
        await WriteRecordsAsync("SPY.Trade.jsonl", ("vendor-a", 450.25m));
        var service = new AnalysisExportService(new StorageOptions { RootPath = _dataRoot }, entitlements: null);

        var result = await service.ExportAsync(Request(use));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain($"'{use}' is not a use");
        Directory.Exists(_outputDir).Should().BeFalse();
    }

    [Fact]
    public async Task AssessUsageRightsAsync_BySourceLayout_AttributesFromThePathAndWritesNothing()
    {
        var options = new StorageOptions { RootPath = _dataRoot, NamingConvention = FileNamingConvention.BySource };
        var path = Path.Combine(_dataRoot, "vendor-c", "SPY", "Trade", "2026-01-03.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // The records themselves name no source; the BySource path does.
        await File.WriteAllTextAsync(path, """{"Timestamp":"2026-01-03T10:00:00Z","Symbol":"SPY","Price":450.25,"Size":100}""" + "\n");
        var service = new AnalysisExportService(options, entitlements: null);

        var assessment = await service.AssessUsageRightsAsync(Request("valuation"));

        assessment!.IsPermitted.Should().BeFalse();
        assessment.Sources.Single().SourceId.Should().Be("vendor-c");
        Directory.Exists(_outputDir).Should().BeFalse();
    }

    [Theory]
    [InlineData("\"Source\":\"vendor-b\"")]
    [InlineData("\"Source\":\"vendor-a\",\"source\":\"vendor-b\"")]
    public async Task ExportAsync_PathDeclarationCannotOverrideAnUndeclaredRecordSource(string sourceFields)
    {
        var options = new StorageOptions { RootPath = _dataRoot, NamingConvention = FileNamingConvention.BySource };
        var path = Path.Combine(_dataRoot, "vendor-a", "SPY", "Trade", "2026-01-03.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{" + sourceFields + ",\"Symbol\":\"SPY\",\"Price\":450.25}\n");
        var catalog = new StaticCatalog(Declarations(("vendor-a", [HistoricalDataUse.Redistribution])));
        var service = new AnalysisExportService(options, catalog);

        var result = await service.ExportAsync(Request("redistribution"));

        result.Success.Should().BeFalse();
        result.UsageRights!.Sources.Should().ContainSingle(static item => item.Blocking).Which.SourceId.Should().Be("vendor-b");
        Directory.Exists(_outputDir).Should().BeFalse();
    }

    [Fact]
    public async Task ExportAsync_PartitionChangesAfterScan_ExportsOnlyAssessedRecords()
    {
        const string file = "SPY.Trade.jsonl";
        await WriteRecordsAsync(file, ("vendor-a", 450.25m));
        var path = Path.Combine(_dataRoot, file);
        var catalog = new StaticCatalog(Declarations(("vendor-a", [HistoricalDataUse.Redistribution])),
            () => File.AppendAllText(path, File.ReadAllText(path).Replace("vendor-a", "vendor-b")));
        var service = new AnalysisExportService(new StorageOptions { RootPath = _dataRoot }, catalog);

        var result = await service.ExportAsync(Request("redistribution", includeManifest: true));

        result.Success.Should().BeTrue(result.Error);
        (await File.ReadAllTextAsync(path)).Should().Contain("vendor-b");
        result.TotalRecords.Should().Be(1);
        result.UsageRights!.Sources.Should().ContainSingle().Which.SourceId.Should().Be("vendor-a");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(result.LineageManifestPath!));
        var source = manifest.RootElement.GetProperty("sources")[0];
        source.GetProperty("path").GetString().Should().Be(file);
        source.GetProperty("sizeBytes").GetInt64().Should().Be(new FileInfo(path).Length / 2);
    }

    [Fact]
    public async Task ExportAsync_ConfigurationUnavailable_DoesNotAssumeInternalRights()
    {
        await WriteRecordsAsync("SPY.Trade.jsonl", ("vendor-a", 450.25m));
        var catalog = new Meridian.Application.Backfill.ConfiguredExportEntitlementCatalog(() => throw new IOException("locked"));
        var service = new AnalysisExportService(new StorageOptions { RootPath = _dataRoot }, catalog);

        var result = await service.ExportAsync(Request("research"));

        result.Success.Should().BeFalse();
        result.Error.Should().Contain("usage rights are unavailable").And.NotContain("locked");
        Directory.Exists(_outputDir).Should().BeFalse();
    }

    private ExportRequest Request(string? intendedUse, bool includeManifest = false) => new()
    {
        ProfileId = "r-stats",
        OutputDirectory = _outputDir,
        EventTypes = ["Trade"],
        Symbols = ["SPY"],
        StartDate = new DateTime(2026, 1, 1),
        EndDate = new DateTime(2026, 1, 5),
        ValidateBeforeExport = false,
        IncludeManifest = includeManifest,
        IntendedUse = intendedUse
    };

    private async Task WriteRecordsAsync(string fileName, params (string Source, decimal Price)[] records)
    {
        var lines = records.Select((r, i) => JsonSerializer.Serialize(new
        {
            Timestamp = new DateTimeOffset(2026, 1, 3, 10, 0, i, TimeSpan.Zero),
            Symbol = "SPY",
            Price = r.Price,
            Size = 100,
            Source = r.Source
        }));
        await File.WriteAllLinesAsync(Path.Combine(_dataRoot, fileName), lines);
    }

    private static Dictionary<string, ExportSourceEntitlement> Declarations(
        params (string Source, HistoricalDataUse[] Uses)[] entries)
        => entries.ToDictionary(
            static e => e.Source,
            static e => new ExportSourceEntitlement(e.Source, e.Uses, "source-declaration"),
            StringComparer.OrdinalIgnoreCase);

    private sealed class StaticCatalog(IReadOnlyDictionary<string, ExportSourceEntitlement> snapshot, Action? afterScan = null) : IExportEntitlementCatalog
    {
        public IReadOnlyDictionary<string, ExportSourceEntitlement> GetSnapshot()
        {
            afterScan?.Invoke();
            return snapshot;
        }
    }
}
