using FluentAssertions;
using Meridian.Application.Commands;
using Meridian.Contracts.Domain.Models;
using Meridian.Core.Config;
using Meridian.Platform.Results;
using Meridian.Storage;
using Meridian.Storage.Backfill;
using Meridian.Storage.Services;
using Xunit;

namespace Meridian.Tests.Application.Commands;

public sealed class BarImportCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"meridian-bar-import-cmd-{Guid.NewGuid():N}");

    public BarImportCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private BarImportCommand CreateCommand() =>
        new(new AppConfig { DataRoot = Path.Combine(_root, "data") }, Serilog.Log.Logger);

    [Fact]
    public void CanHandle_OnlyItsOwnFlag()
    {
        var command = CreateCommand();

        command.CanHandle(["--import-bars-csv", "bars.csv"]).Should().BeTrue();
        command.CanHandle(["--import-package", "data.zip"]).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_ValidCsv_ImportsIntoConfiguredDataRoot()
    {
        var csv = Path.Combine(_root, "pa.csv");
        await File.WriteAllTextAsync(csv, "date,close,volume\n2018-03-01,21.5,900\n2018-03-02,21.6,0\n");

        var result = await CreateCommand().ExecuteAsync(
            ["--import-bars-csv", csv, "--import-bars-symbol", "pcg-pa", "--import-bars-price-basis", "raw"]);

        result.Success.Should().BeTrue();
        Directory.EnumerateFiles(Path.Combine(_root, "data", "PCG-PA"), "*.jsonl", SearchOption.AllDirectories)
            .Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_WithCatalog_IndexesImportedSymbol()
    {
        var dataRoot = Path.Combine(_root, "data");
        var csv = Path.Combine(_root, "pb.csv");
        await File.WriteAllTextAsync(csv, "date,close,volume\n2018-03-01,19.5,400\n");
        var options = new StorageOptions { RootPath = dataRoot };
        var catalog = new StorageCatalogService(dataRoot, options);
        var command = new BarImportCommand(new AppConfig { DataRoot = dataRoot }, Serilog.Log.Logger, catalog);

        var result = await command.ExecuteAsync(["--import-bars-csv", csv, "--import-bars-symbol", "PCG-PB"]);

        result.Success.Should().BeTrue();
        catalog.GetCatalog().Symbols.Keys.Should().Contain("PCG-PB");
    }

    [Fact]
    public async Task ExecuteAsync_WithoutSymbol_FailsWithRequiredField()
    {
        var result = await CommandTestConsole.CaptureErrorAsync(() =>
            CreateCommand().ExecuteAsync(["--import-bars-csv", "bars.csv"]));

        result.Error.Should().Be(ErrorCode.RequiredFieldMissing);
    }

    [Fact]
    public async Task ExecuteAsync_MissingFile_FailsWithFileNotFound()
    {
        var result = await CommandTestConsole.CaptureErrorAsync(() =>
            CreateCommand().ExecuteAsync(["--import-bars-csv", Path.Combine(_root, "absent.csv"), "--import-bars-symbol", "X"]));

        result.Error.Should().Be(ErrorCode.FileNotFound);
    }

    [Fact]
    public async Task ExecuteAsync_MalformedCsv_FailsValidationAndWritesNothing()
    {
        var csv = Path.Combine(_root, "bad.csv");
        await File.WriteAllTextAsync(csv, "date,close\n2018-03-01,not-a-price\n");

        var result = await CommandTestConsole.CaptureErrorAsync(() =>
            CreateCommand().ExecuteAsync(["--import-bars-csv", csv, "--import-bars-symbol", "X"]));

        result.Error.Should().Be(ErrorCode.ValidationFailed);
        Directory.Exists(Path.Combine(_root, "data")).Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_PreviewThenAppend_AddsOnlyNewSessions()
    {
        var first = Path.Combine(_root, "jan.csv");
        await File.WriteAllTextAsync(first, "date,close,volume\n2024-01-03,10,900\n2024-01-04,10.5,800\n");
        var command = CreateCommand();
        (await command.ExecuteAsync(
            ["--import-bars-csv", first, "--import-bars-symbol", "XYZ", "--import-bars-price-basis", "raw"])).Success.Should().BeTrue();

        var extension = Path.Combine(_root, "jan-ext.csv");
        await File.WriteAllTextAsync(extension, "date,close,volume\n2024-01-04,10.5,800\n2024-01-05,10.7,700\n");
        var plain = await CommandTestConsole.CaptureErrorAsync(() => command.ExecuteAsync(
            ["--import-bars-csv", extension, "--import-bars-symbol", "XYZ", "--import-bars-price-basis", "raw"]));
        plain.Error.Should().Be(ErrorCode.ValidationFailed, "a plain import still refuses a symbol that already has bars");

        var plan = await HistoricalBarIncrementalImport.PlanAsync(
            extension, Path.Combine(_root, "data"), "XYZ", priceBasis: HistoricalPriceBasis.Raw);
        (await command.ExecuteAsync(
            ["--import-bars-csv", extension, "--import-bars-symbol", "XYZ", "--import-bars-price-basis", "raw", "--import-bars-preview"]))
            .Success.Should().BeTrue();
        var missingHash = await CommandTestConsole.CaptureErrorAsync(() => command.ExecuteAsync(
            ["--import-bars-csv", extension, "--import-bars-symbol", "XYZ", "--import-bars-price-basis", "raw", "--import-bars-append"]));
        missingHash.Error.Should().Be(ErrorCode.RequiredFieldMissing);

        var appended = await command.ExecuteAsync(
            ["--import-bars-csv", extension, "--import-bars-symbol", "XYZ", "--import-bars-price-basis", "raw",
             "--import-bars-append", "--import-bars-plan-hash", plan.PlanHash]);

        appended.Success.Should().BeTrue();
        plan.NewSessions.Should().Be(1);
        Directory.EnumerateFiles(Path.Combine(_root, "data", "XYZ"), "*.jsonl", SearchOption.AllDirectories).Should().HaveCount(2);
        var stale = await CommandTestConsole.CaptureErrorAsync(() => command.ExecuteAsync(
            ["--import-bars-csv", extension, "--import-bars-symbol", "XYZ", "--import-bars-price-basis", "raw",
             "--import-bars-append", "--import-bars-plan-hash", plan.PlanHash]));
        stale.Error.Should().Be(ErrorCode.ValidationFailed, "the store changed, so the earlier preview no longer authorises anything");
    }

    [Theory]
    [InlineData(null, HistoricalPriceBasis.Unknown)]
    [InlineData("raw", HistoricalPriceBasis.Raw)]
    [InlineData("split-adjusted", HistoricalPriceBasis.SplitAdjusted)]
    [InlineData("Fully_Adjusted", HistoricalPriceBasis.FullyAdjusted)]
    public void TryParsePriceBasis_AcceptsNamedBases(string? text, HistoricalPriceBasis expected)
    {
        BarImportCommand.TryParsePriceBasis(text, out var basis).Should().BeTrue();
        basis.Should().Be(expected);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("adjusted-ish")]
    public void TryParsePriceBasis_RejectsNumbersAndUnknownNames(string text)
    {
        BarImportCommand.TryParsePriceBasis(text, out _).Should().BeFalse();
    }
}
