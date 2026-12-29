using System.Text.Json;
using Meridian.Backtesting.Sdk.Strategies.Composed;
using Meridian.Backtesting.StrategyBuilder;
using Meridian.Contracts.Api;
using Meridian.Wpf.Contracts;

namespace Meridian.Wpf.Views;

/// <summary>Native full-schema authoring and research execution over the same scoped endpoints as the browser.
/// No local data-root shortcut, alternate evaluator, or promoted execution path.</summary>
public partial class ComposedStrategyResearchDialog : Window
{
    private readonly IRemoteWorkstationClient _client;
    private CancellationTokenSource? _operation;
    private string? _savedId;
    private string? _revision;
    private string? _savedJson;
    private bool _initialized;
    private bool _closed;

    public ComposedStrategyResearchDialog(IRemoteWorkstationClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        InitializeComponent();
        SetDefinition(new StrategyDefinition { Name = "Economic research strategy" }, null, null);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        AssumptionsInput.Text = JsonSerializer.Serialize(new StrategyBuilderBacktestRequest(
            null, today.AddYears(-1), today.AddDays(-1), IncludeDailySeries: true),
            StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest);
        _initialized = true;
        Loaded += (_, _) => _ = RefreshLibraryAsync();
        Closed += (_, _) => { _closed = true; _operation?.Cancel(); };
        StatusText.Text = "Edit or open a composed strategy. Research only.";
    }

    private void DefinitionChanged(object sender, TextChangedEventArgs e)
    {
        if (!_initialized)
            return;
        ClearResults();
        StatusText.Text = "Inputs changed. Validate and rerun; previous output is cleared.";
    }

    private void ClearResults()
    {
        SummaryText.Clear();
        DiagnosticsText.Clear();
        JournalText.Clear();
        EquityRows.ItemsSource = FillRows.ItemsSource = EconomicRows.ItemsSource = null;
    }

    private bool ConfirmReplace() => _savedJson == DefinitionInput.Text
        || MessageBox.Show(this, "Discard the unsaved editor changes?", "Replace definition",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private void SetDefinition(StrategyDefinition definition, string? id, string? revision)
    {
        _savedId = id;
        _revision = revision;
        DefinitionIdInput.Text = id ?? "";
        DefinitionIdInput.IsReadOnly = id is not null;
        RevisionText.Text = revision is null ? "Unsaved definition" : "Revision: " + revision;
        DefinitionInput.Text = StrategyDefinitionJson.Serialize(definition);
        _savedJson = DefinitionInput.Text;
    }

    private StrategyDefinition ReadDefinition() => StrategyDefinitionJson.Parse(DefinitionInput.Text);

    private async void RefreshClick(object sender, RoutedEventArgs e) => await RefreshLibraryAsync();

    private Task RefreshLibraryAsync() => WithOperationAsync(async ct =>
    {
        await LoadLibraryAsync(ct);
        StatusText.Text = "Scoped saved definitions and starter examples loaded.";
    });

    private async Task LoadLibraryAsync(CancellationToken ct)
    {
        var saved = await _client.GetWithResponseAsync<StrategyBuilderDefinitionSummary[]>(UiApiRoutes.WorkstationStrategyBuilderDefinitions, ct);
        var examples = await _client.GetWithResponseAsync<StrategyBuilderExample[]>(UiApiRoutes.WorkstationStrategyBuilderExamples, ct);
        if (!saved.Success || saved.Data is null || !examples.Success || examples.Data is null)
            throw new InvalidOperationException("The authenticated Strategy Builder library is unavailable.");
        ct.ThrowIfCancellationRequested();
        SavedInput.ItemsSource = saved.Data;
        ExampleInput.ItemsSource = examples.Data;
    }

    private async void OpenClick(object sender, RoutedEventArgs e)
    {
        if (SavedInput.SelectedItem is not StrategyBuilderDefinitionSummary item || !ConfirmReplace())
            return;
        await WithOperationAsync(async ct =>
        {
            var response = await _client.GetWithResponseAsync<StrategyBuilderSavedDefinition>(
                UiApiRoutes.WorkstationStrategyBuilderDefinitionById.Replace("{definitionId}",
                    Uri.EscapeDataString(item.DefinitionId), StringComparison.Ordinal), ct);
            if (!response.Success || response.Data is not { } saved || saved.DefinitionId != item.DefinitionId)
                throw new InvalidOperationException("The selected definition could not be opened.");
            ct.ThrowIfCancellationRequested();
            SetDefinition(saved.Definition, saved.DefinitionId, saved.Revision);
            StatusText.Text = "Opened the current saved revision.";
        });
    }

    private void ExampleClick(object sender, RoutedEventArgs e)
    {
        if (ExampleInput.SelectedItem is StrategyBuilderExample example && ConfirmReplace())
        {
            SetDefinition(example.Definition, null, null);
            StatusText.Text = "Example loaded as a new unsaved definition.";
        }
    }

    private void NewClick(object sender, RoutedEventArgs e)
    {
        if (!ConfirmReplace())
            return;
        SetDefinition(new StrategyDefinition { Name = "New strategy" }, null, null);
        StatusText.Text = "New unsaved definition.";
    }

    private void FormatClick(object sender, RoutedEventArgs e)
    {
        try
        { DefinitionInput.Text = StrategyDefinitionJson.Serialize(ReadDefinition()); }
        catch (StrategyDefinitionException ex) { StatusText.Text = ex.Message; }
    }

    private void BindClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var definition = ReadDefinition();
            var picker = new FredEconomicResearchDialog(_client, selectForStrategy: true) { Owner = this };
            if (picker.ShowDialog() != true || picker.SelectedSeries is not { } series)
                return;
            if (definition.Series.Any(row => string.Equals(row.Name, series.Name, StringComparison.OrdinalIgnoreCase))
                || definition.Instruments.Any(row => string.Equals(row.Alias, series.Name, StringComparison.OrdinalIgnoreCase))
                || definition.Parameters.Keys.Any(name => string.Equals(name, series.Name, StringComparison.OrdinalIgnoreCase)))
            { StatusText.Text = "The series name conflicts with an existing definition name."; return; }
            definition.Series = [.. definition.Series, series];
            DefinitionInput.Text = StrategyDefinitionJson.Serialize(definition);
            StatusText.Text = "Bound the immutable economic receipt. Save and validate the revised definition.";
        }
        catch (StrategyDefinitionException ex) { StatusText.Text = ex.Message; }
    }

    private async void ValidateClick(object sender, RoutedEventArgs e) => await WithOperationAsync(async ct =>
    {
        var response = await _client.PostWithResponseAsync<StrategyBuilderValidation>(
            UiApiRoutes.WorkstationStrategyBuilderValidate, ReadDefinition(), ct);
        if (!response.Success || response.Data is not { } validation)
            throw new InvalidOperationException("The server did not validate the definition.");
        ct.ThrowIfCancellationRequested();
        ShowValidation(validation);
        StatusText.Text = validation.IsRunnable ? "Definition validated for research." : "Definition is not runnable.";
        ResearchTabs.SelectedIndex = 2;
    });

    private async void SaveClick(object sender, RoutedEventArgs e) => await WithOperationAsync(async ct =>
    {
        var request = new StrategyBuilderSaveRequest(ReadDefinition(),
            _savedId ?? (string.IsNullOrWhiteSpace(DefinitionIdInput.Text) ? null : DefinitionIdInput.Text.Trim()), _revision);
        var response = await _client.PostWithResponseAsync<StrategyBuilderSaveResponse>(
            UiApiRoutes.WorkstationStrategyBuilderDefinitions, request, ct);
        if (response.StatusCode == 409)
            throw new InvalidOperationException("The saved revision changed or the ID is taken. Refresh and reopen, or save under a new identity.");
        if (!response.Success || response.Data is not { } result)
            throw new InvalidOperationException("The revision was not confirmed saved.");
        ct.ThrowIfCancellationRequested();
        SetDefinition(result.Saved.Definition, result.Saved.DefinitionId, result.Saved.Revision);
        ShowValidation(result.Validation);
        StatusText.Text = result.Validation.IsRunnable ? "Saved revision." : "Saved draft with validation findings.";
        try
        { await LoadLibraryAsync(ct); }
        catch (Exception) when (!ct.IsCancellationRequested) { StatusText.Text += " Library refresh failed; the revision was saved."; }
    });

    private async void RunClick(object sender, RoutedEventArgs e) => await WithOperationAsync(async ct =>
    {
        ClearResults();
        var definition = ReadDefinition();
        var assumptions = JsonSerializer.Deserialize(AssumptionsInput.Text, StrategyBuilderJsonContext.Default.StrategyBuilderBacktestRequest)
            ?? throw new InvalidOperationException("Backtest assumptions are required.");
        if (assumptions.Definition is not null)
            throw new InvalidOperationException("Remove the definition from assumptions; the authoring tab supplies it.");
        var response = await _client.PostWithResponseAsync<StrategyBuilderBacktestResponse>(
            UiApiRoutes.WorkstationStrategyBuilderRunBacktest, assumptions with { Definition = definition, IncludeDailySeries = true }, ct);
        if (!response.Success || response.Data is not { Summary: { } summary } result)
            throw new InvalidOperationException("The research backtest was refused or did not return a result. Validate inputs and inspect server findings.");
        ct.ThrowIfCancellationRequested();
        ShowValidation(result.Validation);
        SummaryText.Text = FormattableString.Invariant($"Final equity: {summary.FinalEquity:N2} | Net P&L: {summary.NetPnl:N2} | Return: {summary.TotalReturn:P2} | Fills: {summary.FillCount} | Trading days: {summary.TradingDays}\n")
            + string.Join("\n", result.Warnings ?? []);
        EquityRows.ItemsSource = result.Equity;
        FillRows.ItemsSource = result.Fills;
        JournalText.Text = string.Join("\n", (result.Journal ?? []).Take(5000)
            .SelectMany(row => row.Events.Select(e => FormattableString.Invariant($"{row.Date:yyyy-MM-dd} | {e.Rule} | {e.Action} | {e.Reason}"))));
        if (result.Daily is { } daily)
        {
            var names = definition.Series.Where(series => series.EconomicInput is not null).Select(series => series.Name);
            EconomicRows.ItemsSource = names.SelectMany(name => daily.Dates.Select((date, index) =>
            {
                double? value = daily.Series.TryGetValue(name, out var values) && index < values.Count ? values[index] : null;
                return new EconomicDisplayRow(date, name, value?.ToString("G17", CultureInfo.InvariantCulture) ?? "Unavailable");
            })).ToArray();
        }
        StatusText.Text = "Research run completed. No paper/live order or promotion was created.";
        ResearchTabs.SelectedIndex = 3;
    });

    private sealed record EconomicDisplayRow(DateOnly Date, string Name, string DisplayValue);

    private void ShowValidation(StrategyBuilderValidation validation) =>
        DiagnosticsText.Text = validation.Diagnostics.Count == 0 ? "No validation findings."
            : string.Join("\n", validation.Diagnostics.Select(row => row.ToString()));

    private async Task WithOperationAsync(Func<CancellationToken, Task> work)
    {
        if (_operation is not null || _closed)
            return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        SetBusy(true);
        try
        { await work(operation.Token); }
        catch (OperationCanceledException) { if (!_closed) StatusText.Text = "Request cancelled. Reload retained state before retrying a write."; }
        catch (Exception ex) when (ex is StrategyDefinitionException or JsonException or InvalidOperationException)
        { if (!_closed) StatusText.Text = ex.Message; }
        catch (Exception) { if (!_closed) StatusText.Text = "The authenticated research request failed."; }
        finally
        {
            _operation = null;
            if (!_closed)
                SetBusy(false);
        }
    }

    private void CancelClick(object sender, RoutedEventArgs e) => _operation?.Cancel();

    private void SetBusy(bool busy)
    {
        RefreshButton.IsEnabled = OpenButton.IsEnabled = ExampleButton.IsEnabled = NewButton.IsEnabled =
            BindButton.IsEnabled = ValidateButton.IsEnabled = SaveButton.IsEnabled = FormatButton.IsEnabled =
            RunButton.IsEnabled = SavedInput.IsEnabled = ExampleInput.IsEnabled = !busy;
        DefinitionInput.IsReadOnly = AssumptionsInput.IsReadOnly = busy;
        DefinitionIdInput.IsReadOnly = busy || _savedId is not null;
        CancelButton.IsEnabled = busy;
    }
}
