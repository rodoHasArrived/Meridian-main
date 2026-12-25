using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using Meridian.Ui.Services;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// Lists the host's stored market-data files with type, source, date, sort and selection filters.
/// </summary>
public sealed class DataBrowserViewModel : BindableBase, IDataErrorInfo
{
    private readonly IStoredFileCatalogClient _catalog;
    private List<DataBrowserRecord> _allRecords = [];
    private bool _isLoading;
    private bool _hasLoaded;
    private bool _isTruncated;
    private string? _loadError;
    private int _loadVersion;
    private readonly ObservableCollection<DataBrowserRecord> _pagedRecords = new();
    // The full filtered and sorted result behind the current page; export uses this rather than
    // the visible page so it matches the record count the browser reports.
    private List<DataBrowserRecord> _filteredRecords = new();
    private string _symbolFilter = string.Empty;
    private string _selectedDataType = "All";
    private string _selectedSource = "All";
    private DateTime? _fromDate;
    private DateTime? _toDate;
    private int _pageSize = 25;
    private int _currentPage = 1;
    private string _validationSummary = string.Empty;
    private string _sortField = "TimestampDesc";
    private string _filteredCountText = "Not loaded";
    private string _selectedTimePeriodKey = DataBrowserTimePeriodOption.AllTimeKey;
    private DataBrowserRecord? _selectedRecord;
    private bool _allRowsSelected;
    private bool _suppressFilterRefresh;
    private bool _isApplyingTimePeriod;
    private readonly Action<string> _copyToClipboard;

    public DataBrowserViewModel()
        : this(new StoredFileCatalogClient(), Clipboard.SetText)
    {
    }

    internal DataBrowserViewModel(IStoredFileCatalogClient catalog, Action<string> copyToClipboard)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _copyToClipboard = copyToClipboard ?? throw new ArgumentNullException(nameof(copyToClipboard));
        DataTypes = new ObservableCollection<string> { "All" };
        Sources = new ObservableCollection<string> { "All" };
        PageSizes = new ObservableCollection<int> { 25, 50, 100, 250 };
        TimePeriods = new ObservableCollection<DataBrowserTimePeriodOption>
        {
            new(DataBrowserTimePeriodOption.AllTimeKey, "All Time", null),
            new("1D", "1 Day", 1),
            new("1W", "1 Week", 7),
            new("1M", "1 Month", 30),
            new("3M", "3 Months", 90),
            new("1Y", "1 Year", 365),
            new(DataBrowserTimePeriodOption.CustomKey, "Custom Range", null)
        };
        ResetFiltersCommand = new RelayCommand(ResetFilters, () => HasActiveFilters);
        CopySelectedRecordJsonCommand = new RelayCommand(CopySelectedRecordJson, () => CanCopySelectedRecord);
    }

    public ObservableCollection<string> DataTypes { get; }

    public ObservableCollection<string> Sources { get; }

    public ObservableCollection<int> PageSizes { get; }

    public ObservableCollection<DataBrowserTimePeriodOption> TimePeriods { get; }

    public ObservableCollection<DataBrowserRecord> PagedRecords => _pagedRecords;

    public string SortField
    {
        get => _sortField;
        set => SetProperty(ref _sortField, value);
    }

    public string FilteredCountText
    {
        get => _filteredCountText;
        private set => SetProperty(ref _filteredCountText, value);
    }

    /// <summary>Number of active non-default filters (search, DataType, Source, date range).</summary>
    public int ActiveFilterCount
    {
        get
        {
            var count = 0;
            if (!string.IsNullOrWhiteSpace(SymbolFilter))
                count++;
            if (!string.Equals(SelectedDataType, "All", StringComparison.OrdinalIgnoreCase))
                count++;
            if (!string.Equals(SelectedSource, "All", StringComparison.OrdinalIgnoreCase))
                count++;
            if (FromDate.HasValue || ToDate.HasValue)
                count++;
            return count;
        }
    }

    public bool HasRows => _pagedRecords.Count > 0;

    public bool HasActiveFilters => ActiveFilterCount > 0;

    public bool HasFilterRecoveryAction => !HasRows && _allRecords.Count > 0 && HasActiveFilters;

    public string EmptyStateTitle => HasFilterRecoveryAction
        ? "No files match the current filters"
        : IsLoading ? "Loading stored files"
        : _loadError is not null ? "Stored files could not be loaded"
        : !_hasLoaded ? "Stored files have not been loaded"
        : "No stored files yet";

    public string EmptyStateDetail => HasFilterRecoveryAction
        ? "Reset filters to see every stored file."
        : IsLoading ? "Reading the file list from the host."
        : _loadError is not null ? $"{_loadError.TrimEnd('.', ' ')}. Select Refresh to try again."
        : !_hasLoaded ? "Select Refresh to read the file list from the host."
        : "Run a backfill or import a package to store market data.";

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    /// <summary>Whether the current list came from the host.</summary>
    public bool HasLoaded => _hasLoaded;

    /// <summary>Says that the list is incomplete; empty when it is not.</summary>
    public string TruncationText => _isTruncated
        ? $"Showing the newest {_allRecords.Count:N0} files only. Counts and exports cover these files. Use Data query in the browser workstation for the rest."
        : string.Empty;

    public string SelectedTimePeriodKey
    {
        get => _selectedTimePeriodKey;
        set
        {
            var normalized = NormalizeTimePeriodKey(value);
            if (SetProperty(ref _selectedTimePeriodKey, normalized))
            {
                ApplySelectedTimePeriod();
                RaisePropertyChanged(nameof(TimePeriodScopeText));
            }
        }
    }

    public string TimePeriodScopeText => SelectedTimePeriodKey switch
    {
        DataBrowserTimePeriodOption.AllTimeKey => "All stored files",
        DataBrowserTimePeriodOption.CustomKey => FormatCustomDateRange(),
        _ => TimePeriods.FirstOrDefault(period => string.Equals(period.Key, SelectedTimePeriodKey, StringComparison.Ordinal))?.Label
            ?? "All stored files"
    };

    public IRelayCommand ResetFiltersCommand { get; }

    public IRelayCommand CopySelectedRecordJsonCommand { get; }

    public DataBrowserRecord? SelectedRecord
    {
        get => _selectedRecord;
        set
        {
            if (SetProperty(ref _selectedRecord, value))
            {
                RaiseSelectedRecordStateChanged();
            }
        }
    }

    public bool HasSelectedRecord => SelectedRecord is not null;

    public bool CanCopySelectedRecord => SelectedRecord is not null;

    public string SelectedRecordSymbol => SelectedRecord?.Symbol ?? "--";

    public string SelectedRecordSource => SelectedRecord?.Source ?? "--";

    public string SelectedRecordDataType => SelectedRecord?.DataType ?? "--";

    public string SelectedRecordDateText => SelectedRecord?.DateText ?? "--";

    public string SelectedRecordFormatText => SelectedRecord?.Format ?? "--";

    public string SelectedRecordEventCountText => SelectedRecord?.EventCountText ?? "--";

    public string SelectedRecordSizeText => SelectedRecord?.SizeText ?? "--";

    public string SelectedRecordAutomationName => SelectedRecord is null
        ? "No stored file selected"
        : $"{SelectedRecord.Symbol} {SelectedRecord.DataType} file from {SelectedRecord.Source}, {SelectedRecordDateText}";

    /// <summary>Select/deselect all visible rows.</summary>
    public bool AllRowsSelected
    {
        get => _allRowsSelected;
        set
        {
            if (SetProperty(ref _allRowsSelected, value))
            {
                foreach (var record in _pagedRecords)
                {
                    record.IsSelected = value;
                }
            }
        }
    }

    public string SymbolFilter
    {
        get => _symbolFilter;
        set
        {
            if (SetProperty(ref _symbolFilter, value ?? string.Empty))
            {
                RefreshAfterFilterChange();
            }
        }
    }

    public string SelectedDataType
    {
        get => _selectedDataType;
        set
        {
            if (SetProperty(ref _selectedDataType, value ?? "All"))
            {
                RefreshAfterFilterChange();
            }
        }
    }

    public string SelectedSource
    {
        get => _selectedSource;
        set
        {
            if (SetProperty(ref _selectedSource, value ?? "All"))
            {
                RefreshAfterFilterChange();
            }
        }
    }

    public DateTime? FromDate
    {
        get => _fromDate;
        set
        {
            if (SetProperty(ref _fromDate, value))
            {
                MarkCustomTimePeriodIfManual();
                RefreshAfterFilterChange();
            }
        }
    }

    public DateTime? ToDate
    {
        get => _toDate;
        set
        {
            if (SetProperty(ref _toDate, value))
            {
                MarkCustomTimePeriodIfManual();
                RefreshAfterFilterChange();
            }
        }
    }

    public int PageSize
    {
        get => _pageSize;
        set
        {
            if (SetProperty(ref _pageSize, value))
            {
                _currentPage = 1;
                RefreshResults();
            }
        }
    }

    public string PageSummary => $"Page {_currentPage} of {TotalPages} · {FilteredCount:N0} files";

    public bool CanGoPrevious => _currentPage > 1;

    public bool CanGoNext => _currentPage < TotalPages;

    public string ValidationSummary
    {
        get => _validationSummary;
        private set => SetProperty(ref _validationSummary, value);
    }

    private int FilteredCount { get; set; }

    private int TotalPages => PageSize <= 0 ? 1 : Math.Max(1, (int)Math.Ceiling(FilteredCount / (double)PageSize));

    public string Error => string.Empty;

    public string this[string columnName]
    {
        get
        {
            if ((columnName == nameof(FromDate) || columnName == nameof(ToDate)) &&
                FromDate.HasValue && ToDate.HasValue && FromDate > ToDate)
            {
                return "Start date must be before the end date.";
            }

            return string.Empty;
        }
    }

    /// <summary>
    /// Reads the file list from the host. A failed read clears the list and says why, so an earlier
    /// list never stands in for the current one.
    /// </summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        var version = ++_loadVersion;
        IsLoading = true;
        RaiseFilterStateChanged();
        try
        {
            var result = await _catalog.LoadAsync(ct).ConfigureAwait(true);
            if (version != _loadVersion)
                return;

            _loadError = result.Error;
            _hasLoaded = result.Error is null;
            _isTruncated = result.Truncated;
            _allRecords = result.Files.Select(file => new DataBrowserRecord(file)).ToList();
            AddMissing(DataTypes, _allRecords.Select(record => record.DataType));
            AddMissing(Sources, _allRecords.Select(record => record.Source));
            _currentPage = 1;
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsLoading = false;
                RaisePropertyChanged(nameof(TruncationText));
                RefreshResults();
            }
        }
    }

    /// <summary>Adds choices without clearing the list, which would drop the operator's current selection.</summary>
    private static void AddMissing(ObservableCollection<string> choices, IEnumerable<string> values)
    {
        foreach (var value in values.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(value) && !choices.Contains(value, StringComparer.OrdinalIgnoreCase))
                choices.Add(value);
        }
    }

    public void RefreshResults()
    {
        var query = _allRecords.AsEnumerable();

        if (!string.IsNullOrWhiteSpace(SymbolFilter))
        {
            query = query.Where(record => record.Symbol.Contains(SymbolFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(SelectedDataType, "All", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(record => record.DataType.Equals(SelectedDataType, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.Equals(SelectedSource, "All", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(record => record.Source.Equals(SelectedSource, StringComparison.OrdinalIgnoreCase));
        }

        if (FromDate.HasValue)
        {
            var from = DateOnly.FromDateTime(FromDate.Value);
            query = query.Where(record => record.Date >= from);
        }

        if (ToDate.HasValue)
        {
            var to = DateOnly.FromDateTime(ToDate.Value);
            query = query.Where(record => record.Date <= to);
        }

        // An unknown date or count sorts last in either direction rather than as the lowest value.
        var sorted = SortField switch
        {
            "TimestampAsc" => query.OrderBy(r => r.Date is null).ThenBy(r => r.Date).ThenBy(r => r.Symbol),
            "SymbolAsc" => query.OrderBy(r => r.Symbol).ThenByDescending(r => r.Date),
            "SymbolDesc" => query.OrderByDescending(r => r.Symbol).ThenByDescending(r => r.Date),
            "EventsDesc" => query.OrderBy(r => r.EventCount is null).ThenByDescending(r => r.EventCount),
            "EventsAsc" => query.OrderBy(r => r.EventCount is null).ThenBy(r => r.EventCount),
            "SizeDesc" => query.OrderBy(r => r.SizeBytes is null).ThenByDescending(r => r.SizeBytes),
            _ => query.OrderBy(r => r.Date is null).ThenByDescending(r => r.Date).ThenBy(r => r.Symbol), // newest first
        };

        var filtered = sorted.ToList();
        _filteredRecords = filtered;
        FilteredCount = filtered.Count;
        FilteredCountText = _hasLoaded ? $"{FilteredCount:N0} files" : "Not loaded";

        var paged = filtered.Skip((_currentPage - 1) * PageSize).Take(PageSize).ToList();
        _pagedRecords.Clear();
        foreach (var record in paged)
        {
            _pagedRecords.Add(record);
        }

        if (SelectedRecord is not null && !_pagedRecords.Contains(SelectedRecord))
        {
            SelectedRecord = null;
        }

        RaisePropertyChanged(nameof(PageSummary));
        RaisePropertyChanged(nameof(CanGoPrevious));
        RaisePropertyChanged(nameof(CanGoNext));
        UpdateValidationSummary();
        RaiseFilterStateChanged();
    }

    public void GoToPreviousPage()
    {
        if (!CanGoPrevious)
        {
            return;
        }

        _currentPage--;
        RefreshResults();
    }

    public void GoToNextPage()
    {
        if (!CanGoNext)
        {
            return;
        }

        _currentPage++;
        RefreshResults();
    }

    public void ResetFilters()
    {
        _suppressFilterRefresh = true;
        try
        {
            SymbolFilter = string.Empty;
            SelectedDataType = "All";
            SelectedSource = "All";
            SetSelectedTimePeriodKeySilently(DataBrowserTimePeriodOption.AllTimeKey);
            FromDate = null;
            ToDate = null;
            _currentPage = 1;
        }
        finally
        {
            _suppressFilterRefresh = false;
        }

        RefreshResults();
    }

    public void ExportToCsv()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV files (*.csv)|*.csv",
            FileName = $"data-browser-export-{DateTime.Now:yyyyMMdd-HHmmss}.csv"
        };

        if (dialog.ShowDialog() != true)
            return;

        // Export the whole filtered result, not only the visible page.
        File.WriteAllText(dialog.FileName, BuildCsv(_filteredRecords));
    }

    /// <summary>
    /// Builds RFC 4180 CSV: fields containing commas, quotes or line breaks are quoted with inner
    /// quotes doubled, and dates and numbers use the invariant culture. An unknown value is an empty
    /// field, not a zero.
    /// </summary>
    internal static string BuildCsv(IEnumerable<DataBrowserRecord> records)
    {
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        sb.AppendLine("Date,Symbol,DataType,Source,Format,EventCount,SizeBytes");
        foreach (var record in records)
        {
            sb.Append(record.Date?.ToString("yyyy-MM-dd", culture)).Append(',')
              .Append(EscapeCsv(record.Symbol)).Append(',')
              .Append(EscapeCsv(record.DataType)).Append(',')
              .Append(EscapeCsv(record.Source)).Append(',')
              .Append(EscapeCsv(record.Format)).Append(',')
              .Append(record.EventCount?.ToString(culture)).Append(',')
              .Append(record.SizeBytes?.ToString(culture))
              .AppendLine();
        }

        return sb.ToString();
    }

    private static string EscapeCsv(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0
            ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : value;
    }

    public string BuildSelectedRecordJson()
    {
        if (SelectedRecord is not { } record)
        {
            return string.Empty;
        }

        return JsonSerializer.Serialize(new
        {
            record.Symbol,
            record.DataType,
            record.Source,
            Date = record.Date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            record.Format,
            record.EventCount,
            record.SizeBytes
        }, new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = true
        });
    }

    private void CopySelectedRecordJson()
    {
        var json = BuildSelectedRecordJson();
        if (!string.IsNullOrWhiteSpace(json))
        {
            _copyToClipboard(json);
        }
    }

    private void UpdateValidationSummary()
    {
        ValidationSummary = this[nameof(FromDate)];
    }

    private void RefreshAfterFilterChange()
    {
        _currentPage = 1;

        if (_suppressFilterRefresh)
        {
            RaiseFilterStateChanged();
            return;
        }

        RefreshResults();
    }

    private void RaiseFilterStateChanged()
    {
        RaisePropertyChanged(nameof(ActiveFilterCount));
        RaisePropertyChanged(nameof(HasRows));
        RaisePropertyChanged(nameof(HasActiveFilters));
        RaisePropertyChanged(nameof(HasFilterRecoveryAction));
        RaisePropertyChanged(nameof(EmptyStateTitle));
        RaisePropertyChanged(nameof(EmptyStateDetail));
        RaisePropertyChanged(nameof(TimePeriodScopeText));
        ResetFiltersCommand.NotifyCanExecuteChanged();
    }

    private void RaiseSelectedRecordStateChanged()
    {
        RaisePropertyChanged(nameof(HasSelectedRecord));
        RaisePropertyChanged(nameof(CanCopySelectedRecord));
        RaisePropertyChanged(nameof(SelectedRecordSymbol));
        RaisePropertyChanged(nameof(SelectedRecordSource));
        RaisePropertyChanged(nameof(SelectedRecordDataType));
        RaisePropertyChanged(nameof(SelectedRecordDateText));
        RaisePropertyChanged(nameof(SelectedRecordFormatText));
        RaisePropertyChanged(nameof(SelectedRecordEventCountText));
        RaisePropertyChanged(nameof(SelectedRecordSizeText));
        RaisePropertyChanged(nameof(SelectedRecordAutomationName));
        CopySelectedRecordJsonCommand.NotifyCanExecuteChanged();
    }

    private void ApplySelectedTimePeriod()
    {
        if (string.Equals(SelectedTimePeriodKey, DataBrowserTimePeriodOption.CustomKey, StringComparison.Ordinal))
        {
            RefreshResults();
            return;
        }

        var selected = TimePeriods.FirstOrDefault(period =>
            string.Equals(period.Key, SelectedTimePeriodKey, StringComparison.Ordinal));

        _isApplyingTimePeriod = true;
        _suppressFilterRefresh = true;
        try
        {
            FromDate = selected?.Days is int days ? DateTime.Today.AddDays(-days) : null;
            ToDate = null;
            _currentPage = 1;
        }
        finally
        {
            _suppressFilterRefresh = false;
            _isApplyingTimePeriod = false;
        }

        RefreshResults();
    }

    private void MarkCustomTimePeriodIfManual()
    {
        if (_isApplyingTimePeriod || _suppressFilterRefresh)
        {
            return;
        }

        SetSelectedTimePeriodKeySilently(FromDate.HasValue || ToDate.HasValue
            ? DataBrowserTimePeriodOption.CustomKey
            : DataBrowserTimePeriodOption.AllTimeKey);
    }

    private void SetSelectedTimePeriodKeySilently(string key)
    {
        var normalized = NormalizeTimePeriodKey(key);
        if (string.Equals(_selectedTimePeriodKey, normalized, StringComparison.Ordinal))
        {
            return;
        }

        _selectedTimePeriodKey = normalized;
        RaisePropertyChanged(nameof(SelectedTimePeriodKey));
        RaisePropertyChanged(nameof(TimePeriodScopeText));
    }

    private string FormatCustomDateRange()
    {
        if (FromDate.HasValue && ToDate.HasValue)
        {
            return $"{FromDate.Value:MMM d} to {ToDate.Value:MMM d}";
        }

        if (FromDate.HasValue)
        {
            return $"From {FromDate.Value:MMM d}";
        }

        return ToDate.HasValue ? $"Through {ToDate.Value:MMM d}" : "Custom date range";
    }

    private string NormalizeTimePeriodKey(string? key) =>
        TimePeriods.Any(period => string.Equals(period.Key, key, StringComparison.Ordinal))
            ? key!
            : DataBrowserTimePeriodOption.AllTimeKey;
}

/// <summary>Presents one selectable stored file.</summary>
public sealed class DataBrowserRecord(StoredFileEntry file)
{
    private const string Unknown = "Unknown";

    public DateOnly? Date => file.Date;

    public string Symbol => file.Symbol;

    public string DataType => file.DataType;

    public string Source => file.Source;

    public string Format => file.Format;

    public long? EventCount => file.EventCount;

    public long? SizeBytes => file.SizeBytes;

    public string DateText => file.Date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? Unknown;

    public string EventCountText => file.EventCount?.ToString("N0") ?? "Not counted";

    public string SizeText => file.SizeBytes is { } bytes ? FormatHelpers.FormatBytes(bytes) : Unknown;

    /// <summary>Tracks row selection for bulk-export operations.</summary>
    public bool IsSelected { get; set; }

    public SolidColorBrush DataTypeColor =>
        DataType.Contains("Trade", StringComparison.OrdinalIgnoreCase) ? BrushRegistry.Success
        : DataType.Contains("Depth", StringComparison.OrdinalIgnoreCase)
            || DataType.StartsWith("L2", StringComparison.OrdinalIgnoreCase) ? BrushRegistry.ChartTertiary
        : BrushRegistry.Info;
}

public sealed record DataBrowserTimePeriodOption(string Key, string Label, int? Days)
{
    public const string AllTimeKey = "AllTime";
    public const string CustomKey = "Custom";
}
