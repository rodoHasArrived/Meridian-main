using System;
using System.Globalization;
using System.Linq;

namespace Meridian.Wpf.ViewModels;

/// <summary>Remembers the filters between visits to the page.</summary>
public sealed partial class DataBrowserViewModel
{
    private const string DateFormat = "yyyy-MM-dd";
    private bool _filtersRestored;
    // The type and source choices come from the loaded files, so these wait for the first list.
    private string? _pendingDataType;
    private string? _pendingSource;

    /// <summary>
    /// Restores the saved filters once. Call it before the first load, so that nothing the operator
    /// changes while the list is loading is overwritten.
    /// </summary>
    internal void RestoreFilters(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        if (_filtersRestored)
            return;
        _filtersRestored = true;

        _pendingDataType = read(nameof(SelectedDataType));
        _pendingSource = read(nameof(SelectedSource));
        SymbolFilter = read(nameof(SymbolFilter)) ?? SymbolFilter;
        SortField = read(nameof(SortField)) ?? SortField;
        if (int.TryParse(read(nameof(PageSize)), NumberStyles.None, CultureInfo.InvariantCulture, out var pageSize) && pageSize > 0)
            PageSize = pageSize;

        var period = read(nameof(SelectedTimePeriodKey));
        if (!string.IsNullOrWhiteSpace(period) &&
            !string.Equals(period, DataBrowserTimePeriodOption.CustomKey, StringComparison.Ordinal))
        {
            SelectedTimePeriodKey = period;
            return;
        }

        if (ReadDate(read(nameof(FromDate))) is { } from)
            FromDate = from;
        if (ReadDate(read(nameof(ToDate))) is { } to)
            ToDate = to;
        if (string.Equals(period, DataBrowserTimePeriodOption.CustomKey, StringComparison.Ordinal))
            SelectedTimePeriodKey = DataBrowserTimePeriodOption.CustomKey;
    }

    /// <summary>Saves the filters. A choice still waiting for the first list is saved unchanged.</summary>
    internal void SaveFilters(Action<string, string?> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        if (!_filtersRestored)
            return;

        write(nameof(SymbolFilter), SymbolFilter);
        write(nameof(SelectedDataType), _pendingDataType ?? SelectedDataType);
        write(nameof(SelectedSource), _pendingSource ?? SelectedSource);
        write(nameof(SortField), SortField);
        write(nameof(PageSize), PageSize.ToString(CultureInfo.InvariantCulture));
        write(nameof(SelectedTimePeriodKey), SelectedTimePeriodKey);
        write(nameof(FromDate), FromDate?.ToString(DateFormat, CultureInfo.InvariantCulture));
        write(nameof(ToDate), ToDate?.ToString(DateFormat, CultureInfo.InvariantCulture));
    }

    /// <summary>Applies the waiting choices the first list offers. One it does not offer is dropped.</summary>
    private void ApplyPendingChoices()
    {
        if (_pendingDataType is { } dataType && DataTypes.Contains(dataType))
            SelectedDataType = dataType;
        if (_pendingSource is { } source && Sources.Contains(source))
            SelectedSource = source;
        ClearPendingChoices();
    }

    private void ClearPendingChoices() => _pendingDataType = _pendingSource = null;

    private static DateTime? ReadDate(string? value) =>
        DateTime.TryParseExact(value, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;
}
