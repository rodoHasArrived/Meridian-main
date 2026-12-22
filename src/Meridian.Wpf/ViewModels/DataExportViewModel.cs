using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Export;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for the Data Export page. An export runs on the connected Meridian host, which applies the
/// providers' declared usage rights; this page reports only what the host returned.
/// </summary>
/// <remarks>
/// Database sync, webhooks and scheduled exports have no service behind them, so the page says they are
/// unavailable instead of offering controls. The local batch scheduler is not a substitute: it copies
/// files directly and does not apply usage rights.
/// </remarks>
public sealed class DataExportViewModel : BindableBase
{
    internal const string UnavailableDeliveryDetail =
        "Database sync, webhooks and scheduled exports are not available in Meridian yet. Nothing is sent or scheduled from this page.";

    internal const string HostFilesNotice =
        "The host keeps export files for about 24 hours. Copy them from the host folder shown in the history.";

    private readonly Func<AnalysisExportOptions, CancellationToken, Task<AnalysisExportResult>> _export;
    private DateTime? _exportFromDate = DateTime.Today.AddDays(-7);
    private DateTime? _exportToDate = DateTime.Today;
    private string _symbolSearchText = string.Empty;
    private string _symbolsValidationError = string.Empty;
    private string? _selectedSymbol;
    private string _selectedExportFormat = "csv";
    private bool _isExporting;
    private string _exportReadinessTitle = string.Empty;
    private string _exportReadinessDetail = string.Empty;
    private string _exportScopeText = string.Empty;
    private string _selectedSymbolCountText = string.Empty;
    private string _actionInfoText = string.Empty;
    private bool _isActionInfoError;

    public DataExportViewModel(
        Func<AnalysisExportOptions, CancellationToken, Task<AnalysisExportResult>> export,
        Action<string> navigate)
    {
        ArgumentNullException.ThrowIfNull(export);
        ArgumentNullException.ThrowIfNull(navigate);
        _export = export;

        SetTodayCommand = new RelayCommand(() => SetRange(DateTime.Today));
        SetWeekCommand = new RelayCommand(() => SetRange(DateTime.Today.AddDays(-7)));
        SetMonthCommand = new RelayCommand(() => SetRange(DateTime.Today.AddMonths(-1)));
        AddSymbolCommand = new RelayCommand(AddSymbol);
        RemoveSymbolCommand = new RelayCommand(RemoveSymbol, () => SelectedSymbol is not null && !IsExporting);
        ExportDataCommand = new AsyncRelayCommand(ExportDataAsync, CanRunExportData);
        CancelExportCommand = new RelayCommand(ExportDataCommand.Cancel, () => IsExporting);
        OpenLeanIntegrationCommand = new RelayCommand(() => navigate("LeanIntegration"));

        SelectedSymbols.CollectionChanged += (_, _) => RefreshExportReadiness();
        ExportHistory.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(IsNoExportHistoryVisible));
        RefreshExportReadiness();
    }

    /// <summary>Only formats a host export profile produces.</summary>
    public DataExportOption[] ExportFormatOptions { get; } =
    [
        new("CSV (comma-separated)", "csv"),
        new("Parquet (columnar)", "parquet"),
        new("Excel workbook", "xlsx"),
        new("Apache Arrow", "arrow")
    ];

    public ObservableCollection<string> SelectedSymbols { get; } = new();

    /// <summary>Exports attempted since this page was opened. The host keeps no export history to load.</summary>
    public ObservableCollection<ExportHistoryItem> ExportHistory { get; } = new();

    public IRelayCommand SetTodayCommand { get; }
    public IRelayCommand SetWeekCommand { get; }
    public IRelayCommand SetMonthCommand { get; }
    public IRelayCommand AddSymbolCommand { get; }
    public IRelayCommand RemoveSymbolCommand { get; }
    public IAsyncRelayCommand ExportDataCommand { get; }
    public IRelayCommand CancelExportCommand { get; }
    public IRelayCommand OpenLeanIntegrationCommand { get; }

    public string DeliveryUnavailableText => UnavailableDeliveryDetail;
    public string HostFilesText => HostFilesNotice;

    public DateTime? ExportFromDate
    {
        get => _exportFromDate;
        set
        {
            if (SetProperty(ref _exportFromDate, value))
                RefreshExportReadiness();
        }
    }

    public DateTime? ExportToDate
    {
        get => _exportToDate;
        set
        {
            if (SetProperty(ref _exportToDate, value))
                RefreshExportReadiness();
        }
    }

    public string SymbolSearchText
    {
        get => _symbolSearchText;
        set => SetProperty(ref _symbolSearchText, value);
    }

    public string SymbolsValidationError
    {
        get => _symbolsValidationError;
        private set
        {
            if (SetProperty(ref _symbolsValidationError, value))
                RaisePropertyChanged(nameof(IsSymbolsValidationErrorVisible));
        }
    }

    public bool IsSymbolsValidationErrorVisible => SymbolsValidationError.Length > 0;

    public string? SelectedSymbol
    {
        get => _selectedSymbol;
        set
        {
            if (SetProperty(ref _selectedSymbol, value))
                RemoveSymbolCommand.NotifyCanExecuteChanged();
        }
    }

    public string SelectedExportFormat
    {
        get => _selectedExportFormat;
        set
        {
            var key = ExportFormatOptions.FirstOrDefault(option =>
                string.Equals(option.Key, value, StringComparison.OrdinalIgnoreCase))?.Key ?? "csv";
            if (SetProperty(ref _selectedExportFormat, key))
                RefreshExportReadiness();
        }
    }

    public bool IsExporting
    {
        get => _isExporting;
        private set
        {
            if (!SetProperty(ref _isExporting, value))
                return;
            RefreshExportReadiness();
            RemoveSymbolCommand.NotifyCanExecuteChanged();
            CancelExportCommand.NotifyCanExecuteChanged();
        }
    }

    public string ExportReadinessTitle
    {
        get => _exportReadinessTitle;
        private set => SetProperty(ref _exportReadinessTitle, value);
    }

    public string ExportReadinessDetail
    {
        get => _exportReadinessDetail;
        private set => SetProperty(ref _exportReadinessDetail, value);
    }

    public string ExportScopeText
    {
        get => _exportScopeText;
        private set => SetProperty(ref _exportScopeText, value);
    }

    public string SelectedSymbolCountText
    {
        get => _selectedSymbolCountText;
        private set => SetProperty(ref _selectedSymbolCountText, value);
    }

    public bool IsNoExportHistoryVisible => ExportHistory.Count == 0;

    public string ActionInfoText
    {
        get => _actionInfoText;
        private set
        {
            if (SetProperty(ref _actionInfoText, value))
                RaisePropertyChanged(nameof(IsActionInfoVisible));
        }
    }

    public bool IsActionInfoError
    {
        get => _isActionInfoError;
        private set => SetProperty(ref _isActionInfoError, value);
    }

    public bool IsActionInfoVisible => ActionInfoText.Length > 0;

    public bool CanRunExportData() => !IsExporting && GetReadinessIssue() is null;

    private void SetRange(DateTime from)
    {
        ExportFromDate = from;
        ExportToDate = DateTime.Today;
    }

    private void AddSymbol()
    {
        var symbol = SymbolSearchText.Trim().ToUpperInvariant();
        if (symbol.Length == 0)
        {
            SymbolsValidationError = "Enter a symbol to add.";
            return;
        }

        SymbolsValidationError = string.Empty;
        if (!SelectedSymbols.Contains(symbol))
            SelectedSymbols.Add(symbol);
        SymbolSearchText = string.Empty;
    }

    private void RemoveSymbol()
    {
        if (SelectedSymbol is { } symbol)
            SelectedSymbols.Remove(symbol);
    }

    private async Task ExportDataAsync(CancellationToken ct)
    {
        if (!CanRunExportData())
            return;

        // The request is fixed here; edits made while it runs belong to the next export.
        var symbols = SelectedSymbols.ToArray();
        var format = SelectedExportFormat;
        var options = new AnalysisExportOptions
        {
            Symbols = [.. symbols],
            FromDate = DateOnly.FromDateTime(ExportFromDate!.Value),
            ToDate = DateOnly.FromDateTime(ExportToDate!.Value),
            Format = format switch
            {
                "parquet" => AnalysisExportFormat.Parquet,
                "xlsx" => AnalysisExportFormat.Excel,
                "arrow" => AnalysisExportFormat.Feather,
                _ => AnalysisExportFormat.CSV
            }
        };

        IsExporting = true;
        ShowInfo(string.Empty);
        try
        {
            var result = await _export(options, ct);
            if (result.Success)
            {
                var warnings = result.Warnings is { Count: > 0 } ? $" Warnings: {string.Join(" ", result.Warnings)}" : string.Empty;
                Record(format, symbols, "Completed", FormatBytes(result.BytesWritten), result.OutputPath ?? "Host did not report a folder");
                ShowInfo($"Exported {result.RowsExported:N0} records to {result.FilesCreated?.Count ?? 0} file(s) in {result.OutputPath}.{warnings}");
            }
            else
            {
                var error = string.IsNullOrWhiteSpace(result.Error) ? "The host did not say why." : result.Error;
                Record(format, symbols, "Failed", "None", error);
                ShowInfo($"Export failed. {error}", isError: true);
            }
        }
        catch (OperationCanceledException)
        {
            Record(format, symbols, "Cancelled", "None", "Stopped waiting for the host");
            ShowInfo("Export cancelled. The host may already have written some files.", isError: true);
        }
        catch (Exception ex)
        {
            Record(format, symbols, "Failed", "None", ex.Message);
            ShowInfo($"Export failed. {ex.Message}", isError: true);
        }
        finally
        {
            IsExporting = false;
        }
    }

    private void Record(string format, string[] symbols, string status, string size, string destination)
        => ExportHistory.Insert(0, new ExportHistoryItem(
            DateTimeOffset.Now.ToString("g", CultureInfo.CurrentCulture),
            FormatName(format),
            string.Join(", ", symbols),
            status,
            size,
            destination));

    private void RefreshExportReadiness()
    {
        SelectedSymbolCountText = SelectedSymbols.Count switch
        {
            0 => "No symbols selected",
            1 => "1 symbol selected",
            var count => $"{count} symbols selected"
        };
        var dates = ExportFromDate is { } from && ExportToDate is { } to
            ? $"{from:MMM d, yyyy} to {to:MMM d, yyyy}"
            : "date range incomplete";
        ExportScopeText = $"{SelectedSymbolCountText} • {dates}";

        if (IsExporting)
        {
            ExportReadinessTitle = "Export running";
            ExportReadinessDetail = "Waiting for the host to finish. It does not report progress.";
        }
        else if (GetReadinessIssue() is { } issue)
        {
            ExportReadinessTitle = "Export setup incomplete";
            ExportReadinessDetail = issue;
        }
        else
        {
            ExportReadinessTitle = "Export ready";
            ExportReadinessDetail = $"Exports recorded trades and best bid/offer quotes as {FormatName(SelectedExportFormat)} for {dates}. The host checks data usage rights first.";
        }

        ExportDataCommand.NotifyCanExecuteChanged();
    }

    private string? GetReadinessIssue()
    {
        var issues = new List<string>();
        if (SelectedSymbols.Count == 0)
            issues.Add("Add at least one symbol.");
        if (ExportFromDate is null || ExportToDate is null)
            issues.Add("Select both start and end dates.");
        else if (ExportFromDate > ExportToDate)
            issues.Add("Start date must be before end date.");
        return issues.Count == 0 ? null : string.Join(" ", issues);
    }

    private static string FormatName(string format) => format switch
    {
        "parquet" => "Parquet",
        "xlsx" => "Excel",
        "arrow" => "Apache Arrow",
        _ => "CSV"
    };

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 => $"{bytes / (1024d * 1024d):N1} MB",
        >= 1024 => $"{bytes / 1024d:N1} KB",
        _ => $"{bytes:N0} bytes"
    };

    private void ShowInfo(string message, bool isError = false)
    {
        IsActionInfoError = isError;
        ActionInfoText = message;
    }
}

/// <summary>One export attempted from this page, as the host reported it.</summary>
public sealed record ExportHistoryItem(
    string Timestamp,
    string Format,
    string Symbols,
    string Status,
    string Size,
    string Destination);

public sealed record DataExportOption(string Label, string Key);
