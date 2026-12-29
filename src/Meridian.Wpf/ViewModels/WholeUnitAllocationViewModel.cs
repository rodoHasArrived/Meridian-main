using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.Input;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;
using Meridian.Wpf.Workstation.Models;

namespace Meridian.Wpf.ViewModels;

/// <summary>One asset of the proposed quantities, formatted for display.</summary>
public sealed record WholeUnitAllocationRow(string Asset, string Trade, string HeldNow, string HeldAfter, string ValueAfter, string Target, string Reached, string Costs);

/// <summary>One method compared, formatted for display.</summary>
public sealed record WholeUnitMethodRow(string Method, string Distance, string CashLeft, string Limits);

/// <summary>
/// Portfolio → Whole quantities on the desktop. It posts the same asset table as the browser to the shared
/// <c>/api/portfolio/whole-unit-allocation/preview</c> contract. The host reads the table, checks price age and solves;
/// the desktop only presents the answer and offers no order action.
/// </summary>
public sealed partial class WholeUnitAllocationViewModel : BindableBase
{
    [GeneratedRegex(@"^(\d{1,3}(,\d{3})+|\d+)(\.\d+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    private const string TimeFormat = "yyyy-MM-dd HH:mm";

    private readonly ApiClientService _apiClient;
    private WorkstationTableModel<WholeUnitAllocationRow>? _table;
    private WorkstationTableModel<WholeUnitMethodRow>? _methodTable;
    private string _currency = "USD";
    private string _availableCash = string.Empty;
    private string _minimumCash = string.Empty;
    private string _assetTable = "asset, weight, price, held\n";
    private string _pricesAsOf = string.Empty;
    private string _priceSource = string.Empty;
    private string _maximumPriceAgeHours = "24";
    private string _shortMarginPercent = "150";
    private string _grossExposurePercent = "100";
    private bool _acceptUncheckedPrices;
    private bool _allowSales;
    private bool _saleProceedsFundPurchases;
    private bool _allowShortPositions;
    private bool _isBusy;
    private int _inputRevision;
    private string _statusText = "Enter target weights, prices and settled cash, then find quantities. No order is created.";
    private string _detailText = string.Empty;
    private string _assumptionsText = string.Empty;

    public WholeUnitAllocationViewModel(ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
        FindCommand = new AsyncRelayCommand(FindAsync, () => !IsBusy);
    }

    public IAsyncRelayCommand FindCommand { get; }
    public ObservableCollection<WholeUnitAllocationRow> Rows { get; } = [];
    public ObservableCollection<WholeUnitMethodRow> Methods { get; } = [];

    public WorkstationTableModel<WholeUnitAllocationRow> Table => _table ??= new(
        Rows,
        [
            new("Asset", nameof(WholeUnitAllocationRow.Asset), 140),
            new("Trade", nameof(WholeUnitAllocationRow.Trade), 130),
            new("Held now", nameof(WholeUnitAllocationRow.HeldNow), 110),
            new("Held after", nameof(WholeUnitAllocationRow.HeldAfter), 110),
            new("Value after", nameof(WholeUnitAllocationRow.ValueAfter), 130),
            new("Target", nameof(WholeUnitAllocationRow.Target), 90),
            new("Reached", nameof(WholeUnitAllocationRow.Reached), 90),
            new("Fee, spread, tax", nameof(WholeUnitAllocationRow.Costs), 130)
        ],
        "Proposed quantities by asset",
        "No quantities to show",
        "Quantities appear here only when an answer meets every limit. The reason for a refusal is shown above.");

    public WorkstationTableModel<WholeUnitMethodRow> MethodTable => _methodTable ??= new(
        Methods,
        [
            new("Method", nameof(WholeUnitMethodRow.Method), 180),
            new("Distance from target", nameof(WholeUnitMethodRow.Distance), 160),
            new("Cash left", nameof(WholeUnitMethodRow.CashLeft), 130),
            new("Limits", nameof(WholeUnitMethodRow.Limits), 460)
        ],
        "Methods compared",
        "No methods to compare",
        "Distance from target is the total gap across every asset and cash, plus costs. Lower is closer.");

    public string Currency { get => _currency; set => SetInput(ref _currency, value); }
    public string AvailableCash { get => _availableCash; set => SetInput(ref _availableCash, value); }
    public string MinimumCash { get => _minimumCash; set => SetInput(ref _minimumCash, value); }
    public string AssetTable { get => _assetTable; set => SetInput(ref _assetTable, value); }

    /// <summary>UTC, as <c>2026-12-22 21:00</c>.</summary>
    public string PricesAsOf { get => _pricesAsOf; set => SetInput(ref _pricesAsOf, value); }
    public string PriceSource { get => _priceSource; set => SetInput(ref _priceSource, value); }
    public string MaximumPriceAgeHours { get => _maximumPriceAgeHours; set => SetInput(ref _maximumPriceAgeHours, value); }
    public string ShortMarginPercent { get => _shortMarginPercent; set => SetInput(ref _shortMarginPercent, value); }
    public string GrossExposurePercent { get => _grossExposurePercent; set => SetInput(ref _grossExposurePercent, value); }
    public bool AcceptUncheckedPrices { get => _acceptUncheckedPrices; set => SetInput(ref _acceptUncheckedPrices, value); }
    public bool SaleProceedsFundPurchases { get => _saleProceedsFundPurchases; set => SetInput(ref _saleProceedsFundPurchases, value); }

    public bool AllowSales
    {
        get => _allowSales;
        set
        {
            SetInput(ref _allowSales, value);
            RaisePropertyChanged(nameof(ShowShortLimits));
        }
    }

    public bool AllowShortPositions
    {
        get => _allowShortPositions;
        set
        {
            SetInput(ref _allowShortPositions, value);
            RaisePropertyChanged(nameof(ShowShortLimits));
        }
    }

    public bool ShowShortLimits => AllowSales && AllowShortPositions;

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                FindCommand.NotifyCanExecuteChanged();
        }
    }

    public string StatusText { get => _statusText; private set => SetProperty(ref _statusText, value); }
    public string DetailText { get => _detailText; private set => SetProperty(ref _detailText, value); }
    public string AssumptionsText { get => _assumptionsText; private set => SetProperty(ref _assumptionsText, value); }

    internal async Task FindAsync(CancellationToken ct = default)
    {
        Clear();
        if (!TryBuildRequest(out var request, out var problems))
        {
            StatusText = "Fix the inputs before finding quantities.";
            DetailText = string.Join(Environment.NewLine, problems);
            return;
        }

        IsBusy = true;
        var revision = _inputRevision;
        StatusText = "Finding quantities.";
        try
        {
            var response = await _apiClient.PostWithResponseAsync<WholeUnitAllocationPreviewResult>(
                UiApiRoutes.PortfolioWholeUnitAllocationPreview, request, ct).ConfigureAwait(true);
            // The form stays editable while the host works; an answer to earlier inputs must not appear beside new ones.
            if (revision != _inputRevision)
                return;
            if (response.Success && response.Data is { } result)
                Apply(result);
            else
                StatusText = response.StatusCode == 403
                    ? "Your role cannot preview allocations. No quantities were calculated."
                    : response.ErrorMessage ?? "The host could not be reached. No quantities were calculated.";
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled. No quantities were calculated.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal bool TryBuildRequest(out WholeUnitAllocationPreviewRequest request, out IReadOnlyList<string> problems)
    {
        var issues = new List<string>();
        decimal Amount(string text, string label, decimal? fallback = null)
        {
            var cleaned = text.Trim().TrimEnd('%').TrimEnd();
            if (cleaned.Length == 0 && fallback is { } value)
                return value;
            // A comma is accepted only between groups of three digits, so a decimal comma is refused instead of read as thousands.
            if (NumberPattern().IsMatch(cleaned)
                && decimal.TryParse(cleaned.Replace(",", string.Empty), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value))
                return value;
            issues.Add($"{label} must be a number of zero or more.");
            return 0m;
        }

        string? pricesAsOf = null;
        if (PricesAsOf.Trim().Length > 0)
        {
            if (DateTimeOffset.TryParseExact(PricesAsOf.Trim(), TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var observed))
                pricesAsOf = observed.ToString("O", CultureInfo.InvariantCulture);
            else
                issues.Add("Prices observed at must be a UTC date and time such as 2026-12-22 21:00.");
        }
        if (string.IsNullOrWhiteSpace(AssetTable))
            issues.Add("Add the asset table: a header line, then one line per asset.");
        request = new(Currency.Trim().ToUpperInvariant(), Amount(AvailableCash, "Settled cash"), AssetTable)
        {
            MinimumCash = Amount(MinimumCash, "Cash to keep", 0m),
            AllowSales = AllowSales,
            SaleProceedsFundPurchases = AllowSales && SaleProceedsFundPurchases,
            AllowShortPositions = ShowShortLimits,
            ShortMarginRate = ShowShortLimits ? Amount(ShortMarginPercent, "Short margin") / 100m : null,
            MaximumGrossExposure = ShowShortLimits ? Amount(GrossExposurePercent, "Largest gross exposure") / 100m : null,
            PricesAsOf = pricesAsOf,
            PriceSource = string.IsNullOrWhiteSpace(PriceSource) ? null : PriceSource.Trim(),
            MaximumPriceAgeHours = AcceptUncheckedPrices ? null : Amount(MaximumPriceAgeHours, "Oldest price accepted"),
            AcceptUncheckedPrices = AcceptUncheckedPrices,
        };
        problems = issues;
        return issues.Count == 0;
    }

    internal void Apply(WholeUnitAllocationPreviewResult result)
    {
        Rows.Clear();
        Methods.Clear();
        foreach (var line in result.Plan?.Lines ?? [])
            Rows.Add(new(line.AssetId, Trade(line.TradeQuantity), Units(line.CurrentQuantity), Units(line.FinalQuantity), Money(line.FinalValue),
                Percent(line.TargetWeight), Percent(line.FinalWeight), Money(line.Fee + line.SpreadCost + line.Tax)));
        foreach (var plan in result.Plan is { } proposed ? result.Comparison.Prepend(proposed) : result.Comparison)
            Methods.Add(new(MethodName(plan.Method), Money(plan.TrackingCost), Money(plan.EndingCash),
                plan.Breaches.Count == 0 ? "All met" : string.Join(" ", plan.Breaches)));

        StatusText = Outcome(result.Status);
        DetailText = result.Plan is not { } answer
            ? string.Join(Environment.NewLine, result.Diagnostics.Prepend("No quantities are proposed."))
            : $"{Money(answer.EndingCash)} {result.Currency} is left. Purchases take {Money(answer.PurchaseCash)} and sales bring in {Money(answer.SaleCash)}, "
                + $"including fees of {Money(answer.Fees)}, spread of {Money(answer.SpreadCost)} and tax of {Money(answer.Taxes)}."
                + (answer.ShortMargin > 0m
                    ? $" {Money(answer.ShortMargin)} of that cash is held against short positions. Gross exposure is {Percent(answer.GrossExposure)}." : string.Empty);
        AssumptionsText = string.Join(Environment.NewLine, result.Assumptions);
    }

    private static string Outcome(string status) => status switch
    {
        "Optimal" => "Quantities found. This is a proposal; no order was created.",
        "Infeasible" => "The limits cannot all hold.",
        "InvalidProblem" => "Fix the inputs.",
        "SolverUnavailable" => "The solver is not available on this host.",
        "SolverFailed" => "No proven answer was found in time.",
        "VerificationFailed" => "The answer failed its check and is withheld.",
        _ => $"No answer ({status}).",
    };

    private static string MethodName(string method) => method switch
    {
        "RoundDown" => "Round down",
        "Greedy" => "Round down, then fill",
        _ => method,
    };

    private static string Trade(decimal quantity) => quantity == 0m ? "No trade" : (quantity > 0m ? "Buy " : "Sell ") + Units(Math.Abs(quantity));
    private static string Units(decimal value) => value.ToString("#,##0.########", CultureInfo.InvariantCulture);
    private static string Money(decimal value) => value.ToString("#,##0.00", CultureInfo.InvariantCulture);
    private static string Percent(decimal value) => (value * 100m).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    /// <summary>An answer belongs to the inputs it was calculated from, so any edit removes it.</summary>
    private void SetInput<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (!SetProperty(ref field, value, name))
            return;
        _inputRevision++;
        Clear();
    }

    private void Clear()
    {
        Rows.Clear();
        Methods.Clear();
        StatusText = "Inputs changed. Find quantities to see an answer.";
        DetailText = string.Empty;
        AssumptionsText = string.Empty;
    }
}
