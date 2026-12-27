using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.Models;

/// <summary>
/// Represents a single trade/position row in the Position Blotter grid.
/// </summary>
public sealed class BlotterEntry : INotifyPropertyChanged
{
    private static readonly SolidColorBrush PnlPositiveBrush =
        BrushRegistry.Success;

    private static readonly SolidColorBrush PnlNegativeBrush =
        BrushRegistry.Error;
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _isSelected;
    private string _group = string.Empty;
    private string _productDescription = string.Empty;
    private string _tradeId = string.Empty;
    private decimal _unitPrice;
    private decimal? _marketValue;
    private decimal _quantity;
    private string _side = string.Empty;
    private string _status = string.Empty;
    private DateOnly? _expiry;
    private decimal _unrealisedPnl;

    /// <summary>
    /// Identifies this position from one poll to the next. Unlike <see cref="PositionKey"/>, it does
    /// not change when the broker is read again.
    /// </summary>
    public string RowKey { get; init; } = string.Empty;

    /// <summary>Underlying asset group (e.g., "AAPL", "SPY").</summary>
    public string Group
    {
        get => _group;
        set => SetValue(ref _group, value);
    }

    /// <summary>Human-readable product description (e.g., "AAPL 150 Call 17Sep25").</summary>
    public string ProductDescription
    {
        get => _productDescription;
        set => SetValue(ref _productDescription, value);
    }

    /// <summary>Unique trade/order identifier.</summary>
    public string TradeId
    {
        get => _tradeId;
        set => SetValue(ref _tradeId, value);
    }

    /// <summary>
    /// Key sent with broker-aware position actions. For a brokerage book it names one observation of
    /// the position, so every refresh must replace it. The row does not display it.
    /// </summary>
    public string PositionKey { get; set; } = string.Empty;

    /// <summary>Average cost per unit of the position, as reported by the execution source.</summary>
    public decimal UnitPrice
    {
        get => _unitPrice;
        set => SetValue(ref _unitPrice, value, nameof(UnitPriceText));
    }

    /// <summary>Formatted average cost for display.</summary>
    public string UnitPriceText => UnitPrice > 0 ? UnitPrice.ToString("N4") : "—";

    /// <summary>
    /// Market value reported by the execution source, or null when it supplied none. The row shows
    /// this value so it can be reconciled with the account's exposure totals.
    /// </summary>
    public decimal? MarketValue
    {
        get => _marketValue;
        set => SetValue(ref _marketValue, value, nameof(MarketValueText));
    }

    /// <summary>Formatted market value; a dash when the source supplied no value.</summary>
    public string MarketValueText => MarketValue is { } value ? value.ToString("#,0.00;-#,0.00;0.00") : "—";

    /// <summary>Signed quantity (positive = long, negative = short).</summary>
    public decimal Quantity
    {
        get => _quantity;
        set => SetValue(ref _quantity, value, nameof(QuantityText));
    }

    /// <summary>Formatted quantity for display.</summary>
    public string QuantityText => Quantity.ToString("+#,0.####;-#,0.####;0");

    /// <summary>Side of the trade ("Buy" or "Sell").</summary>
    public string Side
    {
        get => _side;
        set => SetValue(ref _side, value);
    }

    /// <summary>Current order/position status.</summary>
    public string Status
    {
        get => _status;
        set => SetValue(ref _status, value);
    }

    /// <summary>Expiry date for options positions.</summary>
    public DateOnly? Expiry
    {
        get => _expiry;
        set => SetValue(ref _expiry, value, nameof(ExpiryText));
    }

    /// <summary>Asset class reported by the execution source.</summary>
    public string AssetClass { get; set; } = "equity";

    /// <summary>Provider-specific metadata required for broker-side actions.</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; set; }

    /// <summary>Whether the entry supports close / flatten actions.</summary>
    public bool SupportsClose { get; set; } = true;

    /// <summary>Whether the entry supports add / upsize actions.</summary>
    public bool SupportsUpsize { get; set; } = true;

    /// <summary>Formatted expiry for display (e.g., "17Sep25").</summary>
    public string ExpiryText => Expiry.HasValue ? Expiry.Value.ToString("dMMMyyy") : string.Empty;

    /// <summary>Market time of last update.</summary>
    public TimeOnly? MarketTime { get; set; }

    /// <summary>Unrealised P&amp;L for this position.</summary>
    public decimal UnrealisedPnl
    {
        get => _unrealisedPnl;
        set
        {
            var previousBrush = PnlBrush;
            if (SetValue(ref _unrealisedPnl, value, nameof(UnrealisedPnlText))
                && !ReferenceEquals(previousBrush, PnlBrush))
            {
                Raise(nameof(PnlBrush));
            }
        }
    }

    /// <summary>Formatted unrealised P&amp;L for display.</summary>
    public string UnrealisedPnlText => UnrealisedPnl.ToString("+#,0.00;-#,0.00;0.00");

    /// <summary>Brush applied to the unrealised P&amp;L cell.</summary>
    public SolidColorBrush PnlBrush => UnrealisedPnl >= 0 ? PnlPositiveBrush : PnlNegativeBrush;

    /// <summary>Whether the row is currently selected (checkbox).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => SetValue(ref _isSelected, value);
    }

    /// <summary>
    /// Copies a newer snapshot of the same position into this row, and raises a notification only
    /// for the displayed values that changed. The selection stays as the operator left it.
    /// </summary>
    public void UpdateFrom(BlotterEntry snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        Group = snapshot.Group;
        ProductDescription = snapshot.ProductDescription;
        TradeId = snapshot.TradeId;
        PositionKey = snapshot.PositionKey;
        UnitPrice = snapshot.UnitPrice;
        MarketValue = snapshot.MarketValue;
        Quantity = snapshot.Quantity;
        Side = snapshot.Side;
        Status = snapshot.Status;
        Expiry = snapshot.Expiry;
        AssetClass = snapshot.AssetClass;
        Metadata = snapshot.Metadata;
        SupportsClose = snapshot.SupportsClose;
        SupportsUpsize = snapshot.SupportsUpsize;
        MarketTime = snapshot.MarketTime;
        UnrealisedPnl = snapshot.UnrealisedPnl;
    }

    private bool SetValue<T>(
        ref T field,
        T value,
        string? displayProperty = null,
        [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        Raise(propertyName);
        if (displayProperty is not null)
        {
            Raise(displayProperty);
        }

        return true;
    }

    private void Raise(string? propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// Represents a grouped set of blotter entries under one underlying symbol.
/// </summary>
public sealed class BlotterGroup : INotifyPropertyChanged
{
    private static readonly SolidColorBrush PnlPositiveBrush =
        BrushRegistry.Success;

    private static readonly SolidColorBrush PnlNegativeBrush =
        BrushRegistry.Error;
    public event PropertyChangedEventHandler? PropertyChanged;

    private bool _isExpanded = true;
    private bool _isSelected;
    private string _name = string.Empty;

    // The totals the header last announced, so an unchanged total raises nothing.
    private int _announcedCount;
    private decimal _announcedNetQuantity;
    private decimal _announcedTotalPnl;

    /// <summary>Group name (underlying symbol).</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
                return;
            _name = value;
            Raise(nameof(Name));
        }
    }

    /// <summary>Number of positions in this group.</summary>
    public int Count => Entries.Count;

    /// <summary>Net quantity across all positions in the group.</summary>
    public decimal NetQuantity => Entries.Sum(e => e.Quantity);

    /// <summary>Total unrealised P&amp;L across all positions in the group.</summary>
    public decimal TotalPnl => Entries.Sum(e => e.UnrealisedPnl);

    /// <summary>Formatted total P&amp;L for display.</summary>
    public string TotalPnlText => TotalPnl.ToString("+#,0.00;-#,0.00;0.00");

    /// <summary>Colour brush for the total P&amp;L — green for gains, red for losses.</summary>
    public SolidColorBrush TotalPnlBrush => TotalPnl >= 0 ? PnlPositiveBrush : PnlNegativeBrush;

    /// <summary>Whether the group row is expanded to show child entries.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsExpanded)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ExpandIcon)));
        }
    }

    /// <summary>Icon character to indicate expand/collapse state.</summary>
    public string ExpandIcon => _isExpanded ? "\uE70D" : "\uE76C"; // ChevronDown / ChevronRight

    /// <summary>Whether the group header checkbox is checked (selects all children).</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
                return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            foreach (var entry in Entries)
            {
                entry.IsSelected = value;
            }
        }
    }

    /// <summary>Child entries belonging to this group.</summary>
    public ObservableCollection<BlotterEntry> Entries { get; } = [];

    /// <summary>
    /// Syncs the group checkbox to the current child-row selection state without
    /// reapplying the selection to every child entry.
    /// </summary>
    public void RefreshSelectionFromEntries()
    {
        var shouldBeSelected = Entries.Count > 0 && Entries.All(entry => entry.IsSelected);
        if (_isSelected == shouldBeSelected)
        {
            return;
        }

        _isSelected = shouldBeSelected;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
    }

    /// <summary>
    /// Announces the header totals that differ from the last ones announced. Call it after
    /// <see cref="Entries"/> or the values of its rows change.
    /// </summary>
    public void RefreshTotalsFromEntries()
    {
        if (_announcedCount != Count)
        {
            _announcedCount = Count;
            Raise(nameof(Count));
        }

        var netQuantity = NetQuantity;
        if (_announcedNetQuantity != netQuantity)
        {
            _announcedNetQuantity = netQuantity;
            Raise(nameof(NetQuantity));
        }

        var totalPnl = TotalPnl;
        if (_announcedTotalPnl != totalPnl)
        {
            var signChanged = _announcedTotalPnl >= 0 != totalPnl >= 0;
            _announcedTotalPnl = totalPnl;
            Raise(nameof(TotalPnl));
            Raise(nameof(TotalPnlText));
            if (signChanged)
            {
                Raise(nameof(TotalPnlBrush));
            }
        }
    }

    private void Raise(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

/// <summary>
/// An active filter chip displayed in the filter bar.
/// </summary>
public sealed record BlotterFilterChip(string Label, string Value);

/// <summary>
/// Display-only selection preview shown in the Position Blotter review rail.
/// </summary>
public sealed record BlotterSelectionPreview(
    string Group,
    string ProductDescription,
    string QuantityText,
    string UnrealisedPnlText,
    Brush PnlBrush,
    string EligibilityLabel,
    string EligibilityTone);
