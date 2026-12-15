using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Meridian.Ui.Services;
using Meridian.Wpf.ViewModels;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.Views;

/// <summary>
/// Retention assurance page for managing retention policies, guardrails,
/// legal holds, and cleanup operations with full audit trail.
/// </summary>
public partial class RetentionAssurancePage : Page
{
    private readonly WpfServices.RetentionAssuranceService _retentionService;
    private readonly WpfServices.LoggingService _loggingService;
    private readonly RetentionAssuranceViewModel _viewModel;
    private readonly MarketDataLifecycleWorkspace _hostLifecycle;
    private readonly ObservableCollection<LegalHoldItem> _legalHolds = new();
    private readonly ObservableCollection<AuditReportItem> _auditReports = new();

    public RetentionAssurancePage()
    {
        InitializeComponent();

        _retentionService = WpfServices.RetentionAssuranceService.Instance;
        _loggingService = WpfServices.LoggingService.Instance;
        _viewModel = new RetentionAssuranceViewModel(new RetentionAssuranceClient(_retentionService));
        _viewModel.CleanupCompleted += (_, _) => LoadAuditReports();
        DataContext = _viewModel;

        // The host lifecycle card binds to the shared workspace, which reads the same
        // /api/storage/lifecycle endpoints as the browser's Market-data retention safety panel.
        _hostLifecycle = new MarketDataLifecycleWorkspace(new MarketDataLifecycleClient());
        HostLifecycleCard.DataContext = _hostLifecycle;

        LegalHoldsList.ItemsSource = _legalHolds;
        AuditReportsList.ItemsSource = _auditReports;
    }

    private const string HostHoldPrefix = "host:";
    private const string LocalHoldPrefix = "local:";

    private async void OnPageLoaded(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(OnPageLoadedCoreAsync, nameof(OnPageLoaded)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task OnPageLoadedCoreAsync()
    {
        await _retentionService.InitialSettings;
        LoadConfiguration();
        LoadAuditReports();
        await RefreshLegalHoldsAsync();
        await _hostLifecycle.RefreshAsync();
    }

    private async System.Threading.Tasks.Task RefreshLegalHoldsAsync()
    {
        await _retentionService.RefreshHostHoldsAsync();
        LoadLegalHolds();
    }

    private void LoadConfiguration()
    {
        _viewModel.LoadConfiguration(_retentionService.Configuration);
    }

    private void LoadLegalHolds()
    {
        _legalHolds.Clear();

        var host = _retentionService.HostHolds;
        foreach (var hold in host.ActiveHolds)
        {
            _legalHolds.Add(new LegalHoldItem
            {
                Id = HostHoldPrefix + hold.HoldId,
                Name = hold.Reason,
                Reason = $"Host hold · placed by {hold.PlacedBy} · {hold.DescribeScope()}",
                SymbolsText = hold.Symbols.Count > 0 ? string.Join(", ", hold.Symbols) : "All symbols",
                CreatedText = FormatTimestamp(hold.PlacedAtUtc.UtcDateTime)
            });
        }

        // Holds created before holds moved to the host. They still protect local cleanup, but
        // the host retention sweep never saw them.
        foreach (var hold in _retentionService.LegalHolds.Where(h => h.IsActive))
        {
            _legalHolds.Add(new LegalHoldItem
            {
                Id = LocalHoldPrefix + hold.Id,
                Name = $"{hold.Name} (this desktop only)",
                Reason = "Not seen by the host retention sweep. Place it again here to protect the data on the host, then release this copy.",
                SymbolsText = string.Join(", ", hold.Symbols),
                CreatedText = FormatTimestamp(hold.CreatedAt)
            });
        }

        HostHoldStatusText.Text = host.State switch
        {
            HostHoldRegisterState.Available => $"Host register revision {host.Register?.Revision} · {host.ActiveHolds.Count} active host hold(s).",
            HostHoldRegisterState.NotOffered => "The host does not offer preservation holds or could not be reached. New holds cannot be placed until it does.",
            _ => host.BlocksAllCleanup ?? "The host's holds could not be read."
        };
        NoHoldsPanel.Visibility = _legalHolds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LoadAuditReports()
    {
        _auditReports.Clear();

        foreach (var report in _retentionService.AuditReports)
        {
            _auditReports.Add(new AuditReportItem
            {
                StatusText = report.Status.ToString(),
                StatusColor = GetStatusBrush(report.Status),
                Summary = $"{report.DeletedFiles.Count} files deleted",
                SizeText = FormatHelpers.FormatBytes(report.ActualBytesDeleted),
                TimeText = FormatTimestamp(report.ExecutedAt)
            });
        }

        NoAuditsPanel.Visibility = _auditReports.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void CreateHold_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => CreateHold_ClickCoreAsync(sender, e), nameof(CreateHold_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task CreateHold_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        var name = HoldNameBox.Text?.Trim();
        var reason = HoldReasonBox.Text?.Trim();
        var symbolsText = HoldSymbolsBox.Text?.Trim();

        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(symbolsText))
        {
            MessageBox.Show("Please enter a hold name and at least one symbol.", "Validation", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var symbols = symbolsText.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => !string.IsNullOrWhiteSpace(s));

        try
        {
            await _retentionService.CreateLegalHoldAsync(name, reason ?? "", symbols);
            HoldNameBox.Text = "";
            HoldReasonBox.Text = "";
            HoldSymbolsBox.Text = "";
            LoadLegalHolds();
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show($"The hold was not placed. {ex.Message}", "Hold not placed", MessageBoxButton.OK, MessageBoxImage.Warning);
            await RefreshLegalHoldsAsync();
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to create legal hold", ex);
            MessageBox.Show($"Failed to create legal hold: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ReleaseHold_Click(object sender, RoutedEventArgs e)
        => await global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(() => ReleaseHold_ClickCoreAsync(sender, e), nameof(ReleaseHold_Click)).ConfigureAwait(true);

    private async System.Threading.Tasks.Task ReleaseHold_ClickCoreAsync(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
            return;

        if (tag.StartsWith(LocalHoldPrefix, StringComparison.Ordinal))
        {
            var confirmLocal = MessageBox.Show(
                "Release this desktop-only hold? Protected symbols become eligible for cleanup on this desktop.",
                "Confirm Release",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirmLocal == MessageBoxResult.Yes)
            {
                await _retentionService.ReleaseLegalHoldAsync(tag[LocalHoldPrefix.Length..]);
                LoadLegalHolds();
            }

            return;
        }

        var holdId = tag.StartsWith(HostHoldPrefix, StringComparison.Ordinal) ? tag[HostHoldPrefix.Length..] : tag;
        var releaseReason = HoldReasonBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(releaseReason))
        {
            MessageBox.Show(
                "Type the reason for releasing this hold in the Reason box, then click Release. The host keeps the reason with the released record.",
                "Release reason needed",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            HoldReasonBox.Focus();
            return;
        }

        var confirm = MessageBox.Show(
            $"Release this host hold with the reason \"{releaseReason}\"? Data it covers becomes subject to the host's other retention checks.",
            "Confirm Release",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
            return;

        try
        {
            await _retentionService.ReleaseHostHoldAsync(holdId, releaseReason);
            HoldReasonBox.Text = "";
            LoadLegalHolds();
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show($"The hold was not released. {ex.Message}", "Hold not released", MessageBoxButton.OK, MessageBoxImage.Warning);
            await RefreshLegalHoldsAsync();
        }
        catch (Exception ex)
        {
            _loggingService.LogError("Failed to release legal hold", ex);
        }
    }

    private Brush GetStatusBrush(CleanupStatus status)
    {
        return status switch
        {
            CleanupStatus.Success => (Brush)FindResource("SuccessColorBrush"),
            CleanupStatus.PartialSuccess => (Brush)FindResource("WarningColorBrush"),
            CleanupStatus.Failed or CleanupStatus.FailedVerification => (Brush)FindResource("ErrorColorBrush"),
            CleanupStatus.Cancelled => (Brush)FindResource("ConsoleTextMutedBrush"),
            _ => (Brush)FindResource("InfoColorBrush")
        };
    }

    private static string FormatTimestamp(DateTime timestamp)
    {
        var elapsed = DateTime.UtcNow - timestamp;
        return elapsed.TotalSeconds switch
        {
            < 60 => "Just now",
            < 3600 => $"{(int)elapsed.TotalMinutes}m ago",
            < 86400 => $"{(int)elapsed.TotalHours}h ago",
            _ => timestamp.ToString("MMM dd, HH:mm")
        };
    }

    /// <summary>
    /// Presents a legal hold's identity, reason, covered symbols, and creation date.
    /// </summary>
    public sealed class LegalHoldItem
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        public string SymbolsText { get; set; } = string.Empty;
        public string CreatedText { get; set; } = string.Empty;
    }

    /// <summary>
    /// Presents a retention audit report's outcome, summary, retained size, and timestamp.
    /// </summary>
    public sealed class AuditReportItem
    {
        public string StatusText { get; set; } = string.Empty;
        public Brush StatusColor { get; set; } = Brushes.Gray;
        public string Summary { get; set; } = string.Empty;
        public string SizeText { get; set; } = string.Empty;
        public string TimeText { get; set; } = string.Empty;
    }

    private sealed class RetentionAssuranceClient : IRetentionAssuranceClient
    {
        private readonly WpfServices.RetentionAssuranceService _retentionService;

        public RetentionAssuranceClient(WpfServices.RetentionAssuranceService retentionService)
        {
            _retentionService = retentionService;
        }

        public RetentionConfiguration Configuration => _retentionService.Configuration;

        public Task SaveConfigurationAsync(CancellationToken ct = default) =>
            _retentionService.SaveConfigurationAsync(ct);

        public RetentionValidationResult ValidateRetentionPolicy(RetentionPolicy policy) =>
            _retentionService.ValidateRetentionPolicy(policy);

        public async Task<RetentionDryRunResult> PerformDryRunAsync(
            RetentionPolicy policy,
            CancellationToken ct = default)
        {
            var config = await WpfServices.ConfigService.Instance.LoadConfigAsync();
            var dataRoot = WpfServices.ConfigService.Instance.ResolveDataRoot(config);
            return await _retentionService.PerformDryRunAsync(policy, dataRoot, ct);
        }

        public async Task<RetentionAuditReport> ExecuteRetentionCleanupAsync(
            RetentionDryRunResult dryRun,
            bool verifyChecksums,
            CancellationToken ct = default)
        {
            var config = await WpfServices.ConfigService.Instance.LoadConfigAsync();
            var root = WpfServices.ConfigService.Instance.ResolveDataRoot(config);
            return await _retentionService.ExecuteRetentionCleanupAsync(dryRun, verifyChecksums, ct, root);
        }
    }
}
