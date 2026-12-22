using FluentAssertions;
using Meridian.Contracts.Export;
using Meridian.Wpf.ViewModels;

namespace Meridian.Tests.Ui;

/// <summary>Desktop Data Export behaviour: it reports only what the host returned.</summary>
public sealed class DataExportViewModelTests
{
    [Fact]
    public void NewPage_StartsEmpty_AndCannotExport()
    {
        var viewModel = Create((_, _) => throw new InvalidOperationException("No export was requested."));

        viewModel.SelectedSymbols.Should().BeEmpty("no symbols are chosen for the operator");
        viewModel.ExportHistory.Should().BeEmpty("history lists only exports that were attempted");
        viewModel.IsNoExportHistoryVisible.Should().BeTrue();
        viewModel.ExportDataCommand.CanExecute(null).Should().BeFalse();
        viewModel.ExportReadinessDetail.Should().Be("Add at least one symbol.");
        viewModel.ExportFormatOptions.Select(option => option.Key).Should().Equal("csv", "parquet", "xlsx", "arrow");
    }

    [Theory]
    [InlineData("csv", AnalysisExportFormat.CSV)]
    [InlineData("parquet", AnalysisExportFormat.Parquet)]
    [InlineData("xlsx", AnalysisExportFormat.Excel)]
    [InlineData("arrow", AnalysisExportFormat.Feather)]
    public async Task Export_SendsTheSelectedScope_AndRecordsTheHostResult(string format, AnalysisExportFormat expected)
    {
        AnalysisExportOptions? sent = null;
        var viewModel = Create((options, _) =>
        {
            sent = options;
            return Task.FromResult(new AnalysisExportResult
            {
                Success = true,
                OutputPath = "/exports/run-1",
                FilesCreated = ["/exports/run-1/SPY"],
                RowsExported = 1_234,
                BytesWritten = 2_048,
                Warnings = ["Two days had no quotes."]
            });
        });
        Add(viewModel, " spy ");
        Add(viewModel, "SPY");
        viewModel.ExportFromDate = new DateTime(2026, 3, 2);
        viewModel.ExportToDate = new DateTime(2026, 3, 6);
        viewModel.SelectedExportFormat = format;

        await viewModel.ExportDataCommand.ExecuteAsync(null);

        sent!.Symbols.Should().Equal("SPY");
        sent.FromDate.Should().Be(new DateOnly(2026, 3, 2));
        sent.ToDate.Should().Be(new DateOnly(2026, 3, 6));
        sent.Format.Should().Be(expected);
        sent.Compression.Should().BeNull("the host cannot apply a compression choice");
        var entry = viewModel.ExportHistory.Should().ContainSingle().Subject;
        entry.Status.Should().Be("Completed");
        entry.Size.Should().Be(string.Create(System.Globalization.CultureInfo.CurrentCulture, $"{2d:N1} KB"));
        entry.Destination.Should().Be("/exports/run-1");
        viewModel.IsActionInfoError.Should().BeFalse();
        viewModel.ActionInfoText.Should().Contain("/exports/run-1").And.Contain("Two days had no quotes.");
        viewModel.IsExporting.Should().BeFalse();
    }

    [Fact]
    public async Task RefusedExport_ShowsTheHostReason_AndKeepsTheScope()
    {
        var viewModel = Create((_, _) => Task.FromResult(new AnalysisExportResult { Success = false, Error = "Usage rights do not cover this use." }));
        Add(viewModel, "SPY");

        await viewModel.ExportDataCommand.ExecuteAsync(null);

        viewModel.IsActionInfoError.Should().BeTrue();
        viewModel.ActionInfoText.Should().Contain("Usage rights do not cover this use.");
        viewModel.ExportHistory.Should().ContainSingle(item => item.Status == "Failed" && item.Size == "None");
        viewModel.SelectedSymbols.Should().Equal("SPY");
        viewModel.ExportDataCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task UnreachableHost_IsAFailure_NotASuccess()
    {
        var viewModel = Create((_, _) => throw new HttpRequestException("Connection refused"));
        Add(viewModel, "SPY");

        await viewModel.ExportDataCommand.ExecuteAsync(null);

        viewModel.ActionInfoText.Should().Be("Export failed. Connection refused");
        viewModel.ExportHistory.Should().ContainSingle(item => item.Status == "Failed");
    }

    [Fact]
    public async Task Cancel_StopsWaiting_AndSaysFilesMayExist()
    {
        var viewModel = Create(async (_, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return new AnalysisExportResult { Success = true };
        });
        Add(viewModel, "SPY");

        var export = viewModel.ExportDataCommand.ExecuteAsync(null);
        viewModel.IsExporting.Should().BeTrue();
        viewModel.ExportDataCommand.CanExecute(null).Should().BeFalse("one export runs at a time");
        viewModel.CancelExportCommand.Execute(null);
        await export;

        viewModel.ExportHistory.Should().ContainSingle(item => item.Status == "Cancelled");
        viewModel.ActionInfoText.Should().Contain("may already have written some files");
    }

    [Fact]
    public void ScopeEdits_UpdateReadiness()
    {
        var viewModel = Create((_, _) => Task.FromResult(new AnalysisExportResult()));
        Add(viewModel, "SPY");
        viewModel.ExportDataCommand.CanExecute(null).Should().BeTrue();

        viewModel.ExportFromDate = DateTime.Today;
        viewModel.ExportToDate = DateTime.Today.AddDays(-1);
        viewModel.ExportReadinessDetail.Should().Be("Start date must be before end date.");
        viewModel.ExportDataCommand.CanExecute(null).Should().BeFalse();

        viewModel.SetWeekCommand.Execute(null);
        viewModel.SelectedSymbol = "SPY";
        viewModel.RemoveSymbolCommand.Execute(null);
        viewModel.SelectedSymbols.Should().BeEmpty();

        viewModel.AddSymbolCommand.Execute(null);
        viewModel.SymbolsValidationError.Should().Be("Enter a symbol to add.");
    }

    [Fact]
    public void LeanExport_OpensItsOwnPage()
    {
        string? target = null;
        var viewModel = new DataExportViewModel((_, _) => Task.FromResult(new AnalysisExportResult()), tag => target = tag);
        viewModel.OpenLeanIntegrationCommand.Execute(null);
        target.Should().Be("LeanIntegration");
    }

    private static DataExportViewModel Create(Func<AnalysisExportOptions, CancellationToken, Task<AnalysisExportResult>> export)
        => new(export, _ => { });

    private static void Add(DataExportViewModel viewModel, string symbol)
    {
        viewModel.SymbolSearchText = symbol;
        viewModel.AddSymbolCommand.Execute(null);
    }
}
