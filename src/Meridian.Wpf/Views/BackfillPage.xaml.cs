using System;
using System.Globalization;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Meridian.Wpf.Models;
using Meridian.Wpf.ViewModels;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.Views;

/// <summary>
/// Historical data backfill page with provider selection, date ranges, and scheduling.
/// Wired to real BackfillApiService for live execution and progress tracking.
/// Supports job resumability via BackfillCheckpointService.
/// Timer management and service orchestration are delegated to BackfillViewModel.
/// </summary>
public partial class BackfillPage : Page
{
    private readonly WpfServices.WorkspaceService _workspaceService;
    private readonly BackfillViewModel _viewModel;

    public BackfillPage(
        WpfServices.WorkspaceService workspaceService,
        BackfillViewModel viewModel)
    {
        _workspaceService = workspaceService;
        _viewModel = viewModel;

        InitializeComponent();
        DataContext = _viewModel;
    }

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            _viewModel.FocusDraft = FocusDraft;
            _viewModel.ConfirmStopWaiting = ConfirmStopWaiting;
            // Set default dates first; RestorePageFilterState will override with saved values
            ToDatePicker.SelectedDate = DateTime.Today;
            FromDatePicker.SelectedDate = DateTime.Today.AddDays(-30);

            RestorePageFilterState();
            UpdateGranularityHint();
            RefreshStartSetupState();

            await _viewModel.ActivateAsync();
        }
        catch (System.OperationCanceledException)
        {
            // Navigation cancelled the in-flight load before it completed; benign during teardown.
            global::Meridian.Wpf.Services.LoggingService.Instance.LogDebug(
                "Page load cancelled during navigation.",
                ("page", GetType().Name));
        }
        catch (System.Exception ex)
        {
            global::Meridian.Wpf.Services.LoggingService.Instance.LogError("Backfill page failed to load.", ex);
        }
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        _viewModel.FocusDraft = null;
        _viewModel.ConfirmStopWaiting = null;
        _viewModel.Deactivate();
        SavePageFilterState();
        _draftPageTag = null;
    }

    private void FocusDraft()
    {
        SymbolsBox.BringIntoView();
        SymbolsBox.Focus();
    }

    // ── Resume / dismiss ─────────────────────────────────────────────────────

    private async void ResumeJob_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => ResumeJob_ClickCoreAsync(sender, e), nameof(ResumeJob_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task ResumeJob_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ResumableJobInfo job)
            return;

        await _viewModel.ResumeJobAsync(job);
    }

    private void DismissJob_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not ResumableJobInfo job)
            return;

        _viewModel.DismissJob(job);
    }

    // ── Symbol helpers ───────────────────────────────────────────────────────

    private void SymbolsBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        var symbols = SymbolsBox.Text?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? Array.Empty<string>();
        // M1: delegate text update to the ViewModel instead of writing to a named element directly.
        _viewModel.UpdateSymbolCount(symbols.Length);
        RefreshStartSetupState();
    }

    private void ProviderCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        RefreshStartSetupState();
    }

    private async void RefreshProviders_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(
            () => _viewModel.LoadProvidersAsync(_viewModel.ActivationToken), nameof(RefreshProviders_Click)).ConfigureAwait(true);

    private void GranularityCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (GranularityCombo is null)
            return;

        UpdateGranularityHint();
        RefreshStartSetupState();
    }

    private void ApplySmartRange_Click(object sender, RoutedEventArgs e)
    {
        var granularity = (GranularityCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Daily";
        var symbolCount = SymbolsBox.Text?
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Length ?? 0;

        var (fromDate, toDate) = BackfillViewModel.ComputeSmartRange(granularity, symbolCount);
        ToDatePicker.SelectedDate = toDate;
        FromDatePicker.SelectedDate = fromDate;

        // M1: delegate hint text update to the ViewModel instead of writing to a named element.
        var lookbackDays = (int)(toDate - fromDate).TotalDays;
        _viewModel.UpdateDateRangeHint(lookbackDays, symbolCount, BackfillViewModel.GetGranularityDisplay(granularity));
        RefreshStartSetupState();
    }

    private void UpdateGranularityHint()
    {
        var granularity = (GranularityCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Daily";
        _viewModel.UpdateGranularityHint(granularity);
    }

    private static string? GetComboSelectedTag(ComboBox combo)
    {
        return (combo.SelectedItem as ComboBoxItem)?.Tag?.ToString();
    }

    private void RefreshStartSetupState()
    {
        if (SymbolsBox is null || FromDatePicker is null || ToDatePicker is null || ProviderCombo is null || GranularityCombo is null)
            return;

        var choice = ProviderCombo.SelectedItem as BackfillViewModel.ProviderChoice;
        var granularity = GetComboSelectedTag(GranularityCombo) ?? "Daily";

        _viewModel.UpdateStartSetupState(
            SymbolsBox.Text,
            FromDatePicker.SelectedDate,
            ToDatePicker.SelectedDate,
            choice?.Label,
            choice?.Name,
            granularity);
    }

    private static void SelectComboItemByTag(ComboBox combo, string tag)
    {
        foreach (var item in combo.Items)
        {
            if (item is ComboBoxItem cbi && cbi.Tag?.ToString() == tag)
            {
                combo.SelectedItem = item;
                return;
            }
        }
    }

    // ── Filter state persistence ─────────────────────────────────────────────

    // A journal-restored page can unload after the next operator has signed in.
    // Never write an earlier operator's controls into the new operator's workspace.
    private string? _draftPageTag;

    private void SavePageFilterState()
    {
        if (_draftPageTag is not { } tag || tag != _viewModel.DraftPageTag)
            return;
        _workspaceService.UpdatePageFilterState(tag, "Symbols", SymbolsBox.Text);
        _workspaceService.UpdatePageFilterState(tag, "ProviderCombo", _viewModel.PreferredProvider);
        _workspaceService.UpdatePageFilterState(tag, "Granularity", GetComboSelectedTag(GranularityCombo));
        _workspaceService.UpdatePageFilterState(tag, "ResumeFromRetainedCoverage", _viewModel.ResumeFromRetainedCoverage.ToString());
        _workspaceService.UpdatePageFilterState(tag, "FromDate", FromDatePicker.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        _workspaceService.UpdatePageFilterState(tag, "ToDate", ToDatePicker.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
    }

    private void RestorePageFilterState()
    {
        var tag = _viewModel.DraftPageTag;
        string? Read(string name) => tag is null ? null : _workspaceService.GetPageFilterState(tag, name);
        SymbolsBox.Text = Read("Symbols") ?? string.Empty;
        _viewModel.PreferredProvider = Read("ProviderCombo") ?? "composite";
        SelectComboItemByTag(GranularityCombo, Read("Granularity") ?? "Daily");
        _viewModel.ResumeFromRetainedCoverage = bool.TryParse(Read("ResumeFromRetainedCoverage"), out var resume) && resume;

        if (DateTime.TryParseExact(Read("FromDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fromDate))
            FromDatePicker.SelectedDate = fromDate;

        if (DateTime.TryParseExact(Read("ToDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var toDate))
            ToDatePicker.SelectedDate = toDate;
        _draftPageTag = tag;
    }

    // ── Date helpers ─────────────────────────────────────────────────────────

    private void DatePicker_SelectedDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        RefreshStartSetupState();
    }

    private void Last30Days_Click(object sender, RoutedEventArgs e)
    {
        FromDatePicker.SelectedDate = DateTime.Today.AddDays(-30);
        ToDatePicker.SelectedDate = DateTime.Today;
        RefreshStartSetupState();
    }

    private void Last90Days_Click(object sender, RoutedEventArgs e)
    {
        FromDatePicker.SelectedDate = DateTime.Today.AddDays(-90);
        ToDatePicker.SelectedDate = DateTime.Today;
        RefreshStartSetupState();
    }

    private void YearToDate_Click(object sender, RoutedEventArgs e)
    {
        FromDatePicker.SelectedDate = new DateTime(DateTime.Today.Year, 1, 1);
        ToDatePicker.SelectedDate = DateTime.Today;
        RefreshStartSetupState();
    }

    private void LastYear_Click(object sender, RoutedEventArgs e)
    {
        FromDatePicker.SelectedDate = DateTime.Today.AddYears(-1);
        ToDatePicker.SelectedDate = DateTime.Today;
        RefreshStartSetupState();
    }

    private void Last5Years_Click(object sender, RoutedEventArgs e)
    {
        FromDatePicker.SelectedDate = DateTime.Today.AddYears(-5);
        ToDatePicker.SelectedDate = DateTime.Today;
        RefreshStartSetupState();
    }

    // ── Symbol quick-add ─────────────────────────────────────────────────────

    private async void AddAllSubscribed_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => AddAllSubscribed_ClickCoreAsync(sender, e), nameof(AddAllSubscribed_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task AddAllSubscribed_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var ct = _viewModel.ActivationToken;
        var symbols = SymbolsBox.Text;
        var configured = await _viewModel.ReadConfiguredSymbolsAsync(ct);
        if (ct.IsCancellationRequested || configured.Length == 0 || _draftPageTag is null || _draftPageTag != _viewModel.DraftPageTag ||
            SymbolsBox.Text != symbols)
            return;
        SymbolsBox.Text = BackfillViewModel.AppendSymbols(symbols, configured);
        RefreshStartSetupState();
    }

    private void AddMajorETFs_Click(object sender, RoutedEventArgs e)
    {
        SymbolsBox.Text = BackfillViewModel.AppendSymbols(SymbolsBox.Text, "SPY", "QQQ", "IWM");
        RefreshStartSetupState();
    }

    private async void UpdateLatest_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => UpdateLatest_ClickCoreAsync(sender, e), nameof(UpdateLatest_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task UpdateLatest_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var symbols = SymbolsBox.Text;
        if (string.IsNullOrWhiteSpace(symbols))
        {
            var ct = _viewModel.ActivationToken;
            var from = FromDatePicker.SelectedDate;
            var to = ToDatePicker.SelectedDate;
            var configured = await _viewModel.ReadConfiguredSymbolsAsync(ct);
            if (ct.IsCancellationRequested || configured.Length == 0 || _draftPageTag is null || _draftPageTag != _viewModel.DraftPageTag ||
                SymbolsBox.Text != symbols || FromDatePicker.SelectedDate != from || ToDatePicker.SelectedDate != to)
                return;
            symbols = BackfillViewModel.AppendSymbols(null, configured);
        }
        var preset = _viewModel.BuildLatestUpdatePreset(symbols);
        FromDatePicker.SelectedDate = preset.From;
        ToDatePicker.SelectedDate = preset.To;
        SymbolsBox.Text = preset.SymbolsText;
        RefreshStartSetupState();

        _viewModel.HandleUpdateToLatest();
    }

    // ── Backfill control ─────────────────────────────────────────────────────

    private async void StartBackfill_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => StartBackfill_ClickCoreAsync(sender, e), nameof(StartBackfill_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task StartBackfill_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        RefreshStartSetupState();
        if (!_viewModel.CanStartBackfill)
            return;

        var provider = (ProviderCombo?.SelectedItem as BackfillViewModel.ProviderChoice)?.Name;
        var granularity = (GranularityCombo?.SelectedItem as ComboBoxItem)?.Tag?.ToString();

        if (!_viewModel.TryCreateStartRequest(
                SymbolsBox.Text,
                FromDatePicker.SelectedDate,
                ToDatePicker.SelectedDate,
                provider,
                granularity,
                out var request,
                out _,
                out _,
                out _))
        {
            return;
        }

        await _viewModel.StartBackfillAsync(
            request.Symbols,
            request.Provider,
            request.FromDate,
            request.ToDate,
            request.Granularity);
    }

    private void PauseBackfill_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.PauseOrResumeBackfill();
    }

    private void CancelBackfill_Click(object sender, RoutedEventArgs e) => _viewModel.CancelBackfill();

    private static bool ConfirmStopWaiting() =>
        MessageBox.Show(
            "Stop waiting for this request? The host may already have written data. Check coverage before resuming.",
            "Stop waiting for backfill",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void RefreshStatus_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => RefreshStatus_ClickCoreAsync(sender, e), nameof(RefreshStatus_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task RefreshStatus_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        await _viewModel.RefreshHostAsync();
    }

    // ── Validation / data ops ────────────────────────────────────────────────

    private void ValidateData_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.HandleValidateData();
    }

    private void OpenWizard_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.NavigateToWizard();
    }

    private void ViewSchedules_Click(object sender, RoutedEventArgs e) =>
        _viewModel.NavigateToSchedules();

    private void BrowseData_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.NavigateToBrowser();
    }

    private void ManageOwnedCredentials_Click(object sender, RoutedEventArgs e)
        => _viewModel.NavigateToOwnedCredentials();

    private async void PreviewRequest_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(PreviewRequestAsync, nameof(PreviewRequest_Click)).ConfigureAwait(true);

    private async Task PreviewRequestAsync()
    {
        RefreshStartSetupState();
        if (!_viewModel.TryCreateStartRequest(
                SymbolsBox.Text, FromDatePicker.SelectedDate, ToDatePicker.SelectedDate,
                (ProviderCombo.SelectedItem as BackfillViewModel.ProviderChoice)?.Name, GetComboSelectedTag(GranularityCombo),
                out var request, out _, out _, out _))
        {
            SymbolsBox.Focus();
            return;
        }

        var preview = _viewModel.PreviewRequestAsync(request);
        GapAnalysisCard.BringIntoView();
        await preview;
    }
}
