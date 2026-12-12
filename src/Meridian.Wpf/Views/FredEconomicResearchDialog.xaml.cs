using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Contracts.Api;
using Meridian.Contracts.ReferenceRates;
using Meridian.Wpf.Contracts;

namespace Meridian.Wpf.Views;

/// <summary>Desktop client of the same authorized, scoped economic dataset routes as Strategy Builder.</summary>
public partial class FredEconomicResearchDialog : Window
{
    private readonly IRemoteWorkstationClient _client;
    private readonly CancellationTokenSource _lifetime = new();
    private FredEconomicDatasetPreview? _preview;

    public SeriesDefinition? SelectedSeries { get; private set; }
    private readonly bool _selectForStrategy;

    public FredEconomicResearchDialog(IRemoteWorkstationClient client, bool selectForStrategy = false)
    {
        _client = client;
        _selectForStrategy = selectForStrategy;
        InitializeComponent();
        CopyButton.Content = selectForStrategy ? "Bind selected series" : "Copy strategy series JSON";
        ModeInput.ItemsSource = Enum.GetValues<FredEconomicAcquisitionMode>();
        ModeInput.SelectedItem = FredEconomicAcquisitionMode.HistoricalAsOf;
        Closed += (_, _) => _lifetime.Cancel();
    }

    private async void AcquireClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var mode = (FredEconomicAcquisitionMode)ModeInput.SelectedItem;
            var from = ParseDate(FromInput.Text);
            var through = ParseDate(ThroughInput.Text);
            var asOf = mode is FredEconomicAcquisitionMode.LatestAvailable or FredEconomicAcquisitionMode.SelectedVintageDates
                ? (DateOnly?)null : ParseDate(AsOfInput.Text);
            var start = mode == FredEconomicAcquisitionMode.RevisionHistory ? ParseDate(VintageStartInput.Text) : (DateOnly?)null;
            var dates = mode == FredEconomicAcquisitionMode.SelectedVintageDates
                ? VintageDatesInput.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(ParseDate).ToArray()
                : null;
            await RunAsync(ct => _client.PostWithResponseAsync<FredEconomicDatasetPreview>(
                UiApiRoutes.WorkstationStrategyBuilderEconomicDatasets,
                new FredEconomicDatasetRequest(SeriesIdInput.Text.Trim(), from, through, mode, asOf, start, dates), ct));
        }
        catch (FormatException) { ClearPreview(); StatusText.Text = "Enter the required dates in YYYY-MM-DD format."; }
    }

    private async void ReadClick(object sender, RoutedEventArgs e)
    {
        var receipt = ReceiptInput.Text.Trim();
        if (!Regex.IsMatch(receipt, "^[a-f0-9]{64}$"))
        { ClearPreview(); StatusText.Text = "Enter the canonical receipt SHA-256."; return; }
        await RunAsync(ct => _client.GetWithResponseAsync<FredEconomicDatasetPreview>(
            UiApiRoutes.WorkstationStrategyBuilderEconomicDatasetByReceipt.Replace("{receiptSha256}", receipt, StringComparison.Ordinal), ct));
    }

    private async Task RunAsync(Func<CancellationToken, Task<ApiResponse<FredEconomicDatasetPreview>>> operation)
    {
        ClearPreview();
        AcquireButton.IsEnabled = ReadButton.IsEnabled = false;
        StatusText.Text = "Reading retained economic evidence…";
        try
        {
            var response = await operation(_lifetime.Token);
            if (_lifetime.IsCancellationRequested)
                return;
            if (!response.Success || response.Data is not { } data)
            { StatusText.Text = $"No verified receipt returned (status {response.StatusCode}). Check scope, series, vintage and configured provider."; return; }
            _preview = data;
            ReceiptInput.Text = data.ReceiptSha256;
            StatusText.Text = $"Retained {data.ObservationCount} revision rows. Showing up to 100.";
            MetadataText.Text = $"{data.SeriesId} | {data.Mode} | {data.RetrievedAt:O}\nPolicy: {data.AdmissionPolicy} | Connector revision: {data.ConnectorRevision ?? "not captured"}\n"
                + string.Join("\n", data.Windows.Select(window => $"{window.VintageStart:yyyy-MM-dd} through {window.VintageEnd:yyyy-MM-dd}: {window.NativeUnits}, {window.NativeFrequency}, {window.SeasonalAdjustment} ({window.Count} rows)"));
            Rows.ItemsSource = data.Observations;
            if (!data.ConnectorBound)
                StatusText.Text += " Receipt is inspection-only: reacquire through an owned FRED connection.";
            CopyButton.IsEnabled = data.ConnectorBound && data.Mode is not (FredEconomicAcquisitionMode.LatestAvailable or FredEconomicAcquisitionMode.InitialRelease)
                && data.NativeUnits.Count == 1 && data.ObservationCount > 0;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception) { if (!_lifetime.IsCancellationRequested) StatusText.Text = "The economic evidence request failed; no receipt was accepted."; }
        finally { if (!_lifetime.IsCancellationRequested) AcquireButton.IsEnabled = ReadButton.IsEnabled = true; }
    }

    private void ClearPreview()
    {
        _preview = null;
        CopyButton.IsEnabled = false;
        MetadataText.Clear();
        Rows.ItemsSource = null;
    }

    private void CopyClick(object sender, RoutedEventArgs e)
    {
        var name = NameInput.Text.Trim();
        if (_preview is not { } preview || !CopyButton.IsEnabled || !Regex.IsMatch(name, "^[A-Za-z_][A-Za-z0-9_]*$")
            || !int.TryParse(AgeInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var age) || age > 36500)
        { StatusText.Text = "Use a valid series name and an age from 0 to 36500 days."; return; }
        var selected = new SeriesDefinition
        {
            Name = name,
            Expression = "",
            EconomicInput = new(preview.ReceiptSha256, preview.NativeUnits[0], age)
        };
        if (_selectForStrategy)
        {
            SelectedSeries = selected;
            DialogResult = true;
            return;
        }
        try
        {
            Clipboard.SetText(JsonSerializer.Serialize(new
            {
                name,
                expression = "",
                economicInput = new
                { receiptSha256 = preview.ReceiptSha256, nativeUnits = preview.NativeUnits[0], maxObservationAgeDays = age }
            }));
            StatusText.Text = "Copied the receipt-bound series JSON.";
        }
        catch (System.Runtime.InteropServices.ExternalException) { StatusText.Text = "Clipboard unavailable. Retry copying."; }
    }

    private static DateOnly ParseDate(string text) => DateOnly.ParseExact(text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture);
}
