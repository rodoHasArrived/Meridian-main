using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.Input;
using Meridian.Core.Config;
using Meridian.Contracts.Api;
using Meridian.Contracts.Configuration;
using Meridian.Ui.Services.Services;
using Meridian.Wpf.Features;
using Meridian.Wpf.Models;
using WpfServices = Meridian.Wpf.Services;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// ViewModel for the Settings page.
/// Holds all state, collections, and commands so the code-behind can be
/// thinned to lifecycle wiring only.
/// </summary>
public sealed partial class SettingsViewModel : BindableBase
{
    private readonly WpfServices.ConfigService _configService;
    private readonly WpfServices.NotificationService _notificationService;
    private readonly WpfServices.StatusService _statusService;
    private readonly SettingsConfigurationService _settingsConfigService;
    private readonly WpfServices.ISecurityAssetProfileWorkflowClient? _assetProfileClient;
    private readonly WpfServices.IOperationsControlCenterClient? _operationsControlClient;
    private readonly WpfServices.DemoTourService _demoTourService;

    private string _configPath = string.Empty;
    private string _configStatusText = "Valid";
    private SolidColorBrush _configStatusDot = new(Color.FromRgb(63, 185, 80));
    private string _collectorStatusText = "Checking…";
    private SolidColorBrush _collectorStatusDot = new(Color.FromRgb(139, 148, 158));
    private string _credentialsStatusText = string.Empty;
    private SolidColorBrush _credentialsStatusDot = new(Color.FromRgb(63, 185, 80));
    private string _lastAuthText = "Never";
    private string _lastSyncText = "Checking…";
    private string _storagePreviewText = string.Empty;
    private string _storageSizeEstimateText = string.Empty;
    private string _connectionTestResult = string.Empty;
    private SolidColorBrush _connectionTestBrush = new(Color.FromRgb(139, 148, 158));
    private bool _loadingDesktopPreferences;
    private bool _isConfigValid = true;
    private bool _hasUnsavedChanges;
    private string _configValidationErrors = string.Empty;
    private bool _isPopulatingConfig;

    // ── Appearance / notification / performance settings (bindable defaults) ──
    private int _themeIndex;
    private int _accentColorIndex;
    private ShellDensityMode _selectedShellDensityMode = ShellDensityMode.Standard;
    private bool _isNotificationsEnabled = true;
    private string _maxConcurrentDownloads = "4";
    private string _writeBufferSize = "64";
    private bool _isMetricsEnabled = true;
    private bool _isDebugLoggingEnabled;
    private string _apiBaseUrl = ApiEndpointDefaults.LocalApiBaseUrl;
    private string _statusRefreshInterval = "2";

    public SettingsViewModel(
        WpfServices.ConfigService configService,
        WpfServices.NotificationService notificationService,
        WpfServices.StatusService statusService,
        IFeatureCapabilityGate? capabilityGate = null,
        IEnumerable<FeatureCapabilityDescriptor>? capabilityDescriptors = null,
        WpfServices.ISecurityAssetProfileWorkflowClient? assetProfileClient = null,
        WpfServices.IOperationsControlCenterClient? operationsControlClient = null,
        WpfServices.DemoTourService? demoTourService = null)
    {
        _configService = configService;
        _notificationService = notificationService;
        _statusService = statusService;
        _settingsConfigService = SettingsConfigurationService.Instance;
        _assetProfileClient = assetProfileClient;
        _operationsControlClient = operationsControlClient;
        _demoTourService = demoTourService ?? WpfServices.DemoTourService.Instance;
        RecentActivity = new ObservableCollection<SettingsActivityItem>();
        AssetProfileRows = new ObservableCollection<SettingsAssetProfileRow>();
        AssetProfileFieldInputs = new ObservableCollection<SettingsAssetProfileFieldInput>();
        AssetProfileLineageEvents = new ObservableCollection<string>();
        OperationsApprovalPolicyRows = new ObservableCollection<SettingsOperationsApprovalPolicyRow>();
        OperationsCloseCalendarRows = new ObservableCollection<SettingsOperationsCloseCalendarRow>();
        CapabilityToggles = new ObservableCollection<FeatureCapabilityToggleViewModel>(
            BuildCapabilityToggles(capabilityGate, capabilityDescriptors));
        ShellDensityModes =
        [
            ShellDensityMode.Standard,
            ShellDensityMode.Compact
        ];

        if (capabilityGate is not null)
        {
            capabilityGate.Changes.Subscribe(new CapabilityChangeObserver(this));
        }

        // Navigation commands
        AddProviderCommand = new RelayCommand(() => WpfServices.NavigationService.Instance.NavigateTo("AddProviderWizard"));
        ConfigureStorageCommand = new RelayCommand(() => WpfServices.NavigationService.Instance.NavigateTo("Storage"));
        ManageCredentialsCommand = new RelayCommand(() => WpfServices.NavigationService.Instance.NavigateTo("CredentialManagement"));
        RunSetupWizardCommand = new RelayCommand(() => WpfServices.NavigationService.Instance.NavigateTo("SetupWizard"));
        ConfigureProviderCredentialCommand = new RelayCommand(() => WpfServices.NavigationService.Instance.NavigateTo("AddProviderWizard"));
        StartDemoTourCommand = new RelayCommand(StartDemoTour);

        // Configuration commands
        OpenConfigFolderCommand = new RelayCommand(OpenConfigFolder);
        ReloadConfigCommand = new AsyncRelayCommand(ReloadConfigAsync);
        ResetToDefaultsCommand = new AsyncRelayCommand(ResetToDefaultsAsync);
        SaveConfigCommand = new AsyncRelayCommand(SaveConfigAsync, CanSaveConfig);
        ApplyConfigCommand = new AsyncRelayCommand(ApplyConfigAsync, CanSaveConfig);

        // Test / support commands
        SendTestNotificationCommand = new RelayCommand(SendTestNotification);
        TestConnectionCommand = new AsyncRelayCommand(TestConnectionAsync);
        CheckForUpdatesCommand = new RelayCommand(CheckForUpdates);
        OpenDocumentationCommand = new RelayCommand(() => OpenUrl("https://github.com/example/meridian"));
        OpenIssuesCommand = new RelayCommand(() => OpenUrl("https://github.com/example/meridian/issues"));

        // Security Master asset-profile governance commands
        RefreshAssetProfilesCommand = new AsyncRelayCommand(RefreshAssetProfilesAsync, CanUseAssetProfileWorkflow);
        DraftAssetProfileCommand = new AsyncRelayCommand(DraftAssetProfileAsync, CanDraftAssetProfile);
        ApproveAssetProfileCommand = new AsyncRelayCommand(ApproveAssetProfileAsync, CanApproveAssetProfile);
        LoadAssetProfileLineageCommand = new AsyncRelayCommand(LoadAssetProfileLineageAsync, CanLoadAssetProfileLineage);
        RollbackAssetProfileCommand = new AsyncRelayCommand(RollbackAssetProfileAsync, CanRollbackAssetProfile);
        CreateProfileBackedSecurityCommand = new AsyncRelayCommand(CreateProfileBackedSecurityAsync, CanCreateProfileBackedSecurity);
        RefreshOperationsControlCommand = new AsyncRelayCommand(RefreshOperationsControlAsync, CanUseOperationsControl);
        if (_operationsControlClient is null)
        {
            SetOperationsControlUnavailableState();
        }
    }

    // ── Collections ───────────────────────────────────────────────────────────

    /// <summary>
    /// Operator-visible activity feed. Intentionally empty until a real activity source is
    /// wired up — never populate this with fabricated entries.
    /// </summary>
    public ObservableCollection<SettingsActivityItem> RecentActivity { get; }
    public ObservableCollection<SettingsAssetProfileRow> AssetProfileRows { get; }
    public ObservableCollection<SettingsAssetProfileFieldInput> AssetProfileFieldInputs { get; }
    public ObservableCollection<string> AssetProfileLineageEvents { get; }
    public ObservableCollection<SettingsOperationsApprovalPolicyRow> OperationsApprovalPolicyRows { get; }
    public ObservableCollection<SettingsOperationsCloseCalendarRow> OperationsCloseCalendarRows { get; }
    public ObservableCollection<FeatureCapabilityToggleViewModel> CapabilityToggles { get; }
    public IReadOnlyList<ShellDensityMode> ShellDensityModes { get; }

    public IRelayCommand StartDemoTourCommand { get; }

    /// <summary>
    /// Displayed application version, sourced from the shared assembly-derived
    /// <see cref="DiagnosticsPageViewModel.AppVersion"/> so every surface shows the same value.
    /// </summary>
    public string AppVersionText => $"Version {DiagnosticsPageViewModel.AppVersion}";

    public string DemoModeStatusText => FixtureModeDetector.Instance.IsFixtureMode
        ? "Demo/sample mode is active. All tour records are sample data and remain separate from provider-backed operational data."
        : "Demo/sample mode is off. Start the tour to load safe sample data and visibly distinguish it from live provider records.";

    private void StartDemoTour()
    {
        _demoTourService.StartTour();
        RaisePropertyChanged(nameof(DemoModeStatusText));
        _notificationService.ShowNotification(
            "Demo / sample tour",
            "Sample data is now active for the guided workflow. Live provider-backed operational data is not modified.",
            NotificationType.Info,
            6000);
    }

    // ── Bindable Properties ───────────────────────────────────────────────────

    public string ConfigPath
    {
        get => _configPath;
        private set => SetProperty(ref _configPath, value);
    }

    public string ConfigStatusText
    {
        get => _configStatusText;
        private set => SetProperty(ref _configStatusText, value);
    }

    public SolidColorBrush ConfigStatusDot
    {
        get => _configStatusDot;
        private set => SetProperty(ref _configStatusDot, value);
    }

    public string CollectorStatusText
    {
        get => _collectorStatusText;
        private set => SetProperty(ref _collectorStatusText, value);
    }

    public SolidColorBrush CollectorStatusDot
    {
        get => _collectorStatusDot;
        private set => SetProperty(ref _collectorStatusDot, value);
    }

    public string CredentialsStatusText
    {
        get => _credentialsStatusText;
        private set => SetProperty(ref _credentialsStatusText, value);
    }

    public SolidColorBrush CredentialsStatusDot
    {
        get => _credentialsStatusDot;
        private set => SetProperty(ref _credentialsStatusDot, value);
    }

    public string LastAuthText
    {
        get => _lastAuthText;
        private set => SetProperty(ref _lastAuthText, value);
    }

    public string LastSyncText
    {
        get => _lastSyncText;
        private set => SetProperty(ref _lastSyncText, value);
    }

    public string StoragePreviewText
    {
        get => _storagePreviewText;
        private set => SetProperty(ref _storagePreviewText, value);
    }

    public string StorageSizeEstimateText
    {
        get => _storageSizeEstimateText;
        private set => SetProperty(ref _storageSizeEstimateText, value);
    }

    public string ConnectionTestResult
    {
        get => _connectionTestResult;
        private set => SetProperty(ref _connectionTestResult, value);
    }

    public SolidColorBrush ConnectionTestBrush
    {
        get => _connectionTestBrush;
        private set => SetProperty(ref _connectionTestBrush, value);
    }

    // ── Appearance / notification / performance settings ──────────────────────

    /// <summary>Selected index of the theme ComboBox (0 = system, 1 = light, 2 = dark).</summary>
    public int ThemeIndex
    {
        get => _themeIndex;
        set => SetSettingProperty(ref _themeIndex, value);
    }

    /// <summary>Selected index of the accent-color ComboBox.</summary>
    public int AccentColorIndex
    {
        get => _accentColorIndex;
        set => SetSettingProperty(ref _accentColorIndex, value);
    }

    public ShellDensityMode SelectedShellDensityMode
    {
        get => _selectedShellDensityMode;
        set
        {
            if (!SetProperty(ref _selectedShellDensityMode, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(ShellDensityDescriptionText));

            if (_loadingDesktopPreferences)
            {
                return;
            }

            _settingsConfigService.SetShellDensityMode(value);
            MarkDirty();
        }
    }

    public string ShellDensityDescriptionText => SelectedShellDensityMode == ShellDensityMode.Compact
        ? "Compact trims duplicate chrome and above-fold padding in shared workstation shells."
        : "Standard keeps the full shell summary and spacing for review-heavy sessions.";

    /// <summary>
    /// Whether pop-up notifications are shown. Applied to the live notification settings at once and
    /// saved with the operator's preferences, not with the host configuration file.
    /// The XAML NotificationSettingsPanel binds its Opacity to
    /// <see cref="NotificationsPanelOpacity"/> which is derived from this flag.
    /// </summary>
    public bool IsNotificationsEnabled
    {
        get => _isNotificationsEnabled;
        set
        {
            if (SetNotificationChoice(ref _isNotificationsEnabled, value, (settings, on) => settings.Enabled = on))
            {
                RaisePropertyChanged(nameof(NotificationsPanelOpacity));
            }
        }
    }

    /// <summary>1.0 when notifications are enabled, 0.5 when disabled.</summary>
    public double NotificationsPanelOpacity => _isNotificationsEnabled ? 1.0 : 0.5;

    public string MaxConcurrentDownloads
    {
        get => _maxConcurrentDownloads;
        set => SetSettingProperty(ref _maxConcurrentDownloads, value);
    }

    public string WriteBufferSize
    {
        get => _writeBufferSize;
        set => SetSettingProperty(ref _writeBufferSize, value);
    }

    public bool IsMetricsEnabled
    {
        get => _isMetricsEnabled;
        set => SetSettingProperty(ref _isMetricsEnabled, value);
    }

    public bool IsDebugLoggingEnabled
    {
        get => _isDebugLoggingEnabled;
        set => SetSettingProperty(ref _isDebugLoggingEnabled, value);
    }

    public string ApiBaseUrl
    {
        get => _apiBaseUrl;
        set => SetSettingProperty(ref _apiBaseUrl, value);
    }

    public string StatusRefreshInterval
    {
        get => _statusRefreshInterval;
        set => SetSettingProperty(ref _statusRefreshInterval, value);
    }

    // ── Commands ──────────────────────────────────────────────────────────────

    public IRelayCommand AddProviderCommand { get; }
    public IRelayCommand ConfigureStorageCommand { get; }
    public IRelayCommand ManageCredentialsCommand { get; }
    public IRelayCommand RunSetupWizardCommand { get; }
    public IRelayCommand ConfigureProviderCredentialCommand { get; }
    public IRelayCommand OpenConfigFolderCommand { get; }
    public IAsyncRelayCommand ReloadConfigCommand { get; }
    public IAsyncRelayCommand ResetToDefaultsCommand { get; }
    public IAsyncRelayCommand SaveConfigCommand { get; }
    public IAsyncRelayCommand ApplyConfigCommand { get; }
    public IRelayCommand SendTestNotificationCommand { get; }
    public IAsyncRelayCommand TestConnectionCommand { get; }
    public IRelayCommand CheckForUpdatesCommand { get; }
    public IRelayCommand OpenDocumentationCommand { get; }
    public IRelayCommand OpenIssuesCommand { get; }
    public IAsyncRelayCommand RefreshAssetProfilesCommand { get; }
    public IAsyncRelayCommand DraftAssetProfileCommand { get; }
    public IAsyncRelayCommand ApproveAssetProfileCommand { get; }
    public IAsyncRelayCommand LoadAssetProfileLineageCommand { get; }
    public IAsyncRelayCommand RollbackAssetProfileCommand { get; }
    public IAsyncRelayCommand CreateProfileBackedSecurityCommand { get; }
    public IAsyncRelayCommand RefreshOperationsControlCommand { get; }

    // ── Lifecycle ─────────────────────────────────────────────────────────────

    public void Initialize()
    {
        LoadDesktopPreferences();
        LoadNotificationPreferences();
        _ = LoadConfigAsync();
        RefreshCapabilityToggles();
        ConfigPath = _configService.ConfigPath;
        _ = RefreshCredentialVaultAsync();
        RefreshStoragePreview("BySymbol", "gzip");
        _ = RefreshAssetProfilesAsync();
        _ = RefreshOperationsControlAsync();
        _ = RefreshSystemStatusAsync();
    }

    private void LoadDesktopPreferences()
    {
        _loadingDesktopPreferences = true;
        try
        {
            SelectedShellDensityMode = _settingsConfigService.GetShellDensityMode();
        }
        finally
        {
            _loadingDesktopPreferences = false;
        }
    }

    private static IEnumerable<FeatureCapabilityToggleViewModel> BuildCapabilityToggles(
        IFeatureCapabilityGate? capabilityGate,
        IEnumerable<FeatureCapabilityDescriptor>? descriptors)
    {
        if (capabilityGate is null || descriptors is null)
        {
            return [];
        }

        return descriptors
            .OrderBy(static descriptor => descriptor.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(descriptor => new FeatureCapabilityToggleViewModel(descriptor, capabilityGate));
    }

    private void RefreshCapabilityToggles()
    {
        foreach (var toggle in CapabilityToggles)
        {
            toggle.Refresh();
        }
    }

    private void OnCapabilityChanged(CapabilityChangedEvent change)
    {
        var toggle = CapabilityToggles.FirstOrDefault(item =>
            string.Equals(item.CapabilityKey, change.CapabilityKey, StringComparison.OrdinalIgnoreCase));
        toggle?.Refresh(change.IsEnabled);
    }

    // ── Credential Vault ──────────────────────────────────────────────────────

    private int _credentialRefreshVersion;

    public async Task RefreshCredentialVaultAsync()
    {
        var version = ++_credentialRefreshVersion;
        var statuses = await _settingsConfigService.GetProviderCredentialStatusesAsync();
        if (version != _credentialRefreshVersion)
            return;
        CredentialVaultItems = statuses.Select(s => new CredentialVaultItem
        {
            ProviderId = s.ProviderId,
            DisplayName = s.DisplayName,
            StatusMessage = DescribeCredentialStatus(s),
            StatusBrush = s.State switch
            {
                CredentialState.Configured => new SolidColorBrush(Color.FromRgb(63, 185, 80)),
                CredentialState.Partial => new SolidColorBrush(Color.FromRgb(210, 153, 34)),
                CredentialState.Missing => new SolidColorBrush(Color.FromRgb(248, 81, 73)),
                CredentialState.NotRequired => new SolidColorBrush(Color.FromRgb(63, 185, 80)),
                _ => new SolidColorBrush(Color.FromRgb(139, 148, 158)),
            },
            ConfigureVisibility = s.State is CredentialState.Missing or CredentialState.Partial
                ? Visibility.Visible
                : Visibility.Collapsed,
        }).ToList();

        var summary = SummarizeCredentialStatuses(statuses);
        CredentialsStatusText = summary.Text;
        CredentialsStatusDot = summary.Tone switch
        {
            CredentialSummaryTone.Healthy => new SolidColorBrush(Color.FromRgb(63, 185, 80)),
            CredentialSummaryTone.Attention => new SolidColorBrush(Color.FromRgb(210, 153, 34)),
            _ => new SolidColorBrush(Color.FromRgb(139, 148, 158)),
        };
        LastAuthText = summary.LastVerifiedAt is { } verifiedAt
            ? verifiedAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)
            : "Never";

        RaisePropertyChanged(nameof(CredentialVaultItems));
    }

    internal enum CredentialSummaryTone
    {
        Unknown,
        Healthy,
        Attention,
    }

    internal readonly record struct CredentialSummary(string Text, CredentialSummaryTone Tone, DateTimeOffset? LastVerifiedAt);

    /// <summary>
    /// Describes one provider row from the credential vault, adding the real verification outcome
    /// reported by the service. Never invents a test time.
    /// </summary>
    internal static string DescribeCredentialStatus(ProviderCredentialStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (status.State is CredentialState.NotRequired or CredentialState.Unavailable)
            return status.StatusMessage;

        var verification = status.VerificationState switch
        {
            ProviderVerificationStateDto.Verified when status.LastVerifiedAt is { } at =>
                $"Verified {at.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}",
            ProviderVerificationStateDto.Verified => "Verified",
            ProviderVerificationStateDto.Failed when status.LastVerifiedAt is { } at =>
                $"Last test failed {at.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)}",
            ProviderVerificationStateDto.Failed => "Last test failed",
            ProviderVerificationStateDto.Stale => "Verification is out of date",
            ProviderVerificationStateDto.NotVerified => "Not tested yet",
            _ => null,
        };

        return string.IsNullOrWhiteSpace(verification)
            ? status.StatusMessage
            : $"{status.StatusMessage} • {verification}";
    }

    /// <summary>
    /// Summarizes the credential vault for the system-status card. Providers whose status the
    /// service could not report are never counted as configured.
    /// </summary>
    internal static CredentialSummary SummarizeCredentialStatuses(IReadOnlyList<ProviderCredentialStatus> statuses)
    {
        ArgumentNullException.ThrowIfNull(statuses);
        var required = statuses
            .Where(static s => s.State is not (CredentialState.NotRequired or CredentialState.Unavailable))
            .ToArray();
        var lastVerifiedAt = statuses
            .Where(static s => s.VerificationState == ProviderVerificationStateDto.Verified && s.LastVerifiedAt.HasValue)
            .Select(static s => s.LastVerifiedAt)
            .Max();

        if (required.Length == 0)
        {
            return statuses.Any(static s => s.State == CredentialState.Unavailable)
                ? new CredentialSummary("Unavailable", CredentialSummaryTone.Unknown, lastVerifiedAt)
                : new CredentialSummary("None required", CredentialSummaryTone.Healthy, lastVerifiedAt);
        }

        var configured = required.Count(static s => s.State == CredentialState.Configured);
        var anyFailed = required.Any(static s => s.VerificationState == ProviderVerificationStateDto.Failed);
        var tone = configured == required.Length && !anyFailed
            ? CredentialSummaryTone.Healthy
            : CredentialSummaryTone.Attention;
        return new CredentialSummary($"{configured} of {required.Length} configured", tone, lastVerifiedAt);
    }

    private System.Collections.Generic.List<CredentialVaultItem> _credentialVaultItems = new();
    public System.Collections.Generic.List<CredentialVaultItem> CredentialVaultItems
    {
        get => _credentialVaultItems;
        private set => SetProperty(ref _credentialVaultItems, value);
    }

    // ── Storage Preview ───────────────────────────────────────────────────────

    public void RefreshStoragePreview(string naming, string compression)
    {
        var symbols = new System.Collections.Generic.List<string> { "SPY", "AAPL" };
        StoragePreviewText = _settingsConfigService.GenerateStoragePreview("data", naming, "daily", compression, symbols);
        var estimate = _settingsConfigService.EstimateDailyStorageSize(symbols.Count, trades: true, quotes: true, depth: false);
        StorageSizeEstimateText = $"Estimated daily size: ~{estimate} for {symbols.Count} symbols";
    }

    // ── System status ─────────────────────────────────────────────────────────

    internal enum SystemStatusTone
    {
        Unknown,
        Healthy,
        Attention,
        Failed,
    }

    internal readonly record struct CollectorStatusDescription(string CollectorText, SystemStatusTone Tone, string LastSyncText);

    /// <summary>
    /// Describes the collector from the host's live status. A null snapshot means the host did not
    /// answer; nothing here is assumed or carried over from an earlier read.
    /// </summary>
    internal static CollectorStatusDescription DescribeCollectorStatus(Meridian.Ui.Services.Services.SimpleStatus? status)
    {
        if (status is null)
            return new("Host unreachable", SystemStatusTone.Failed, "Unknown");

        var provider = status.Provider;
        var lastSync = provider?.LastMessageReceivedAt is { } receivedAt
            ? receivedAt.ToLocalTime().ToString("g", System.Globalization.CultureInfo.CurrentCulture)
            : "Not reported";
        if (provider is null)
            return new("Provider status unavailable", SystemStatusTone.Unknown, lastSync);

        var name = string.IsNullOrWhiteSpace(provider.ActiveProvider) ? null : provider.ActiveProvider;
        if (provider.IsConnected)
            return new(name is null ? "Running" : $"Running · {name}", SystemStatusTone.Healthy, lastSync);
        if (provider.IsReconnecting == true)
            return new(name is null ? "Reconnecting" : $"Reconnecting · {name}", SystemStatusTone.Attention, lastSync);
        return new(name is null ? "Provider disconnected" : $"Disconnected · {name}", SystemStatusTone.Attention, lastSync);
    }

    private int _systemStatusVersion;

    private async Task RefreshSystemStatusAsync()
    {
        var version = ++_systemStatusVersion;
        Meridian.Ui.Services.Services.SimpleStatus? status;
        try
        {
            status = await _statusService.GetStatusAsync();
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException)
        {
            status = null;
        }

        if (version != _systemStatusVersion)
            return;
        ApplyCollectorStatus(DescribeCollectorStatus(status));
    }

    private void ApplyCollectorStatus(CollectorStatusDescription description)
    {
        CollectorStatusText = description.CollectorText;
        CollectorStatusDot = description.Tone switch
        {
            SystemStatusTone.Healthy => new SolidColorBrush(Color.FromRgb(63, 185, 80)),
            SystemStatusTone.Attention => new SolidColorBrush(Color.FromRgb(210, 153, 34)),
            SystemStatusTone.Failed => new SolidColorBrush(Color.FromRgb(248, 81, 73)),
            _ => new SolidColorBrush(Color.FromRgb(139, 148, 158)),
        };
        LastSyncText = description.LastSyncText;
    }

    // ── Config file management ────────────────────────────────────────────────

    private void OpenConfigFolder()
    {
        var folder = Path.GetDirectoryName(_configService.ConfigPath);
        if (!string.IsNullOrEmpty(folder) && Directory.Exists(folder))
        {
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
        }
    }

    private async Task ReloadConfigAsync()
    {
        await LoadConfigAsync(true);
    }

    private async Task ResetToDefaultsAsync()
    {
        var result = MessageBox.Show(
            "This will reset all settings to their default values. Your symbols and credentials will be preserved. Continue?",
            "Reset to Defaults",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.Yes)
            return;

        try
        {
            var existingConfig = await _configService.LoadConfigFromDiskAsync();
            var defaultConfig = new AppConfigDto();
            defaultConfig.Symbols = existingConfig.Symbols;
            defaultConfig.Alpaca = existingConfig.Alpaca;
            defaultConfig.Polygon = existingConfig.Polygon;
            defaultConfig.IB = existingConfig.IB;
            defaultConfig.IBClientPortal = existingConfig.IBClientPortal;
            defaultConfig.Backfill = existingConfig.Backfill;
            defaultConfig.DataSources = existingConfig.DataSources;
            defaultConfig.SymbolGroups = existingConfig.SymbolGroups;
            defaultConfig.Derivatives = existingConfig.Derivatives;

            await _configService.WriteConfigAsync(defaultConfig);
            await LoadConfigAsync(false);
            _notificationService.ShowNotification("Reset Complete", "Settings have been reset to defaults.", NotificationType.Success);
        }
        catch (Exception ex)
        {
            _notificationService.ShowNotification("Reset Failed", ex.Message, NotificationType.Error);
        }
    }

    public bool IsConfigValid
    {
        get => _isConfigValid;
        private set => SetProperty(ref _isConfigValid, value);
    }

    public bool HasUnsavedChanges
    {
        get => _hasUnsavedChanges;
        private set => SetProperty(ref _hasUnsavedChanges, value);
    }

    public string ConfigValidationErrors
    {
        get => _configValidationErrors;
        private set => SetProperty(ref _configValidationErrors, value);
    }

    private async Task LoadConfigAsync(bool showNotification = false)
    {
        try
        {
            var config = await _configService.LoadConfigFromDiskAsync();
            PopulateFromConfig(config);
            await RefreshValidationAsync();
            if (showNotification)
            {
                _notificationService.ShowNotification("Configuration Reloaded", "Configuration has been reloaded successfully.", NotificationType.Success);
            }
        }
        catch (Exception ex)
        {
            ConfigStatusText = "Error";
            ConfigStatusDot = new SolidColorBrush(Color.FromRgb(248, 81, 73));
            _notificationService.ShowNotification("Reload Failed", ex.Message, NotificationType.Error);
        }
    }

    private void PopulateFromConfig(AppConfigDto config)
    {
        _isPopulatingConfig = true;
        try
        {
            var settings = config.Settings ?? new AppSettingsDto();
            ApiBaseUrl = config.IBClientPortal?.BaseUrl ?? ApiEndpointDefaults.LocalApiBaseUrl;
            StatusRefreshInterval = settings.StatusRefreshIntervalSeconds.ToString();
            SelectedShellDensityMode = settings.CompactMode ? ShellDensityMode.Compact : ShellDensityMode.Standard;
            ThemeIndex = string.Equals(settings.Theme, "Dark", StringComparison.OrdinalIgnoreCase) ? 2 : string.Equals(settings.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
            AccentColorIndex = 0;
            MaxConcurrentDownloads = settings.MaxReconnectAttempts.ToString();
            WriteBufferSize = config.Compress ? "64" : "0";
            IsMetricsEnabled = settings.AutoReconnectEnabled;
            IsDebugLoggingEnabled = false;
            HasUnsavedChanges = false;
        }
        finally
        {
            _isPopulatingConfig = false;
        }
    }

    private AppConfigDto BuildConfigDtoFromSettings(AppConfigDto existingConfig)
    {
        ArgumentNullException.ThrowIfNull(existingConfig);

        var interval = int.TryParse(StatusRefreshInterval, out var parsedInterval) ? parsedInterval : 2;
        var maxReconnect = int.TryParse(MaxConcurrentDownloads, out var parsedMaxReconnect) ? parsedMaxReconnect : 10;

        existingConfig.IBClientPortal ??= new IBClientPortalOptionsDto();
        existingConfig.IBClientPortal.BaseUrl = ApiBaseUrl;
        existingConfig.Compress = WriteBufferSize != "0";
        existingConfig.Settings = new AppSettingsDto
        {
            Theme = ThemeIndex switch { 1 => "Light", 2 => "Dark", _ => "System" },
            NotificationsEnabled = IsNotificationsEnabled,
            CompactMode = SelectedShellDensityMode == ShellDensityMode.Compact,
            AutoReconnectEnabled = IsMetricsEnabled,
            MaxReconnectAttempts = maxReconnect,
            StatusRefreshIntervalSeconds = interval
        };

        return existingConfig;
    }

    private async Task SaveConfigAsync() => await SaveOrApplyConfigAsync("Configuration Saved");
    private async Task ApplyConfigAsync() => await SaveOrApplyConfigAsync("Configuration Saved");
    private async Task SaveOrApplyConfigAsync(string messageTitle)
    {
        var validation = await RefreshValidationAsync();
        if (!validation.IsValid)
        {
            _notificationService.ShowNotification("Validation Failed", string.Join(Environment.NewLine, validation.Errors), NotificationType.Error);
            return;
        }

        try
        {
            var existingConfig = await _configService.LoadConfigFromDiskAsync();
            var updatedConfig = BuildConfigDtoFromSettings(existingConfig);
            await _configService.WriteConfigAsync(updatedConfig);
            HasUnsavedChanges = false;
            _notificationService.ShowNotification(messageTitle,
                "Settings have been written to disk. Host activation is not confirmed; inspect the setting activation banner.", NotificationType.Success);
        }
        catch (Meridian.Ui.Shared.Services.UiConfigurationValidationException failure)
        {
            _notificationService.ShowNotification("Configuration not saved",
                string.Join(Environment.NewLine, failure.Errors.SelectMany(entry => entry.Value.Select(message => $"{entry.Key}: {message}"))), NotificationType.Error);
        }
        catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            _notificationService.ShowNotification("Configuration not saved",
                "The source configuration could not be read or validated. Repair or restore it explicitly before retrying. Your edits remain unsaved.", NotificationType.Error);
        }
    }

    private async Task<WpfServices.ConfigServiceValidationResult> RefreshValidationAsync()
    {
        var result = await _configService.ValidateConfigAsync();
        IsConfigValid = result.IsValid;
        ConfigValidationErrors = string.Join(Environment.NewLine, result.Errors);
        ConfigStatusText = result.IsValid ? "Valid" : "Invalid";
        ConfigStatusDot = result.IsValid ? new SolidColorBrush(Color.FromRgb(63, 185, 80)) : new SolidColorBrush(Color.FromRgb(248, 81, 73));
        SaveConfigCommand.NotifyCanExecuteChanged();
        ApplyConfigCommand.NotifyCanExecuteChanged();
        return result;
    }

    private bool CanSaveConfig() => HasUnsavedChanges && IsConfigValid;
    private void MarkDirty()
    {
        if (_isPopulatingConfig)
            return;
        HasUnsavedChanges = true;
        _ = RefreshValidationAsync();
    }
    private bool SetSettingProperty<T>(ref T field, T value, string? propertyName = null)
    {
        if (!SetProperty(ref field, value, propertyName))
            return false;
        MarkDirty();
        return true;
    }

    private void ApplyDefaultsFromConfig(Meridian.Contracts.Configuration.AppConfigDto defaultConfig)
    {
        ThemeIndex = string.Equals(defaultConfig.Settings?.Theme, "Dark", StringComparison.OrdinalIgnoreCase)
            ? 2
            : string.Equals(defaultConfig.Settings?.Theme, "Light", StringComparison.OrdinalIgnoreCase)
                ? 1
                : 0;
        AccentColorIndex = 0;
        SelectedShellDensityMode = defaultConfig.Settings?.CompactMode == true ? ShellDensityMode.Compact : ShellDensityMode.Standard;
        IsNotificationsEnabled = defaultConfig.Settings?.NotificationsEnabled ?? true;
        MaxConcurrentDownloads = "4";
        WriteBufferSize = "64";
        IsMetricsEnabled = true;
        IsDebugLoggingEnabled = false;
        ApiBaseUrl = ApiEndpointDefaults.LocalApiBaseUrl;
        StatusRefreshInterval = (defaultConfig.Settings?.StatusRefreshIntervalSeconds ?? 2).ToString();
    }

    // ── Test / support ────────────────────────────────────────────────────────

    private async Task TestConnectionAsync(CancellationToken ct = default)
    {
        ConnectionTestResult = "Testing...";
        ConnectionTestBrush = new SolidColorBrush(Color.FromRgb(139, 148, 158));

        try
        {
            var status = await _statusService.GetStatusAsync();
            ++_systemStatusVersion;
            ApplyCollectorStatus(DescribeCollectorStatus(status));
            if (status != null)
            {
                ConnectionTestResult = "Connected";
                ConnectionTestBrush = new SolidColorBrush(Color.FromRgb(63, 185, 80));
            }
            else
            {
                ConnectionTestResult = "Failed";
                ConnectionTestBrush = new SolidColorBrush(Color.FromRgb(248, 81, 73));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or TaskCanceledException)
        {
            ConnectionTestResult = "Error";
            ConnectionTestBrush = new SolidColorBrush(Color.FromRgb(248, 81, 73));
        }
    }

    private void CheckForUpdates()
    {
        // No update service exists in this build - state that honestly instead of claiming
        // the installed version is current.
        MessageBox.Show(
            $"Version {DiagnosticsPageViewModel.AppVersion} - automatic update checking is not available in this build.",
            "Check for Updates", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private static void OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private sealed class CapabilityChangeObserver : IObserver<CapabilityChangedEvent>
    {
        private readonly SettingsViewModel _owner;

        public CapabilityChangeObserver(SettingsViewModel owner)
        {
            _owner = owner;
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void OnNext(CapabilityChangedEvent value)
        {
            _owner.OnCapabilityChanged(value);
        }
    }
}

/// <summary>
/// Binds a feature capability descriptor to its current enabled state and toggle availability.
/// </summary>
public sealed class FeatureCapabilityToggleViewModel : BindableBase
{
    private readonly IFeatureCapabilityGate _gate;
    private bool _isEnabled;

    public FeatureCapabilityToggleViewModel(
        FeatureCapabilityDescriptor descriptor,
        IFeatureCapabilityGate gate)
    {
        Descriptor = descriptor ?? throw new ArgumentNullException(nameof(descriptor));
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _isEnabled = _gate.IsEnabled(descriptor.CapabilityKey);
    }

    public FeatureCapabilityDescriptor Descriptor { get; }

    public string CapabilityKey => Descriptor.CapabilityKey;

    public string DisplayName => Descriptor.DisplayName;

    public string Description => Descriptor.Description;

    public bool IsPermanent => Descriptor.IsPermanent;

    public bool CanToggle => !Descriptor.IsPermanent;

    /// <summary>
    /// What switching this capability off would fail to change (for example, no surface reads it
    /// yet), so the checkbox does not read as a control that hides something it does not.
    /// </summary>
    public string? EnforcementGap => FeatureCapabilityResolver.DescribeEnforcementGap(Descriptor);

    public bool HasEnforcementGap => EnforcementGap is not null;

    /// <summary>
    /// The Setup Assistant capability this feature depends on. Switching the feature on does not
    /// configure it; the Setup Assistant says whether it can work here.
    /// </summary>
    public string? SetupDependency => Descriptor.SetupCapabilityId is { } setupId
        ? $"Needs setup: {global::Meridian.Application.Setup.SetupAssistantPlanner.GetCapabilityLabel(setupId) ?? setupId}"
        : null;

    public bool HasSetupDependency => SetupDependency is not null;

    public string StateText => IsPermanent
        ? "Always on"
        : IsEnabled
            ? "Enabled"
            : "Disabled";

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (Descriptor.IsPermanent)
            {
                value = true;
            }

            if (!SetProperty(ref _isEnabled, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(StateText));
            // A property setter cannot await, and persisting the override can wait on the
            // configuration file lock, so the save runs off the UI thread. A failed save is
            // logged and shown to the operator by the guard.
            _ = global::Meridian.Wpf.Services.AsyncHandlerGuard.RunAsync(
                () => _gate.SetEnabledAsync(CapabilityKey, value),
                nameof(IsEnabled));
        }
    }

    public void Refresh()
        => Refresh(_gate.IsEnabled(CapabilityKey));

    public void Refresh(bool isEnabled)
    {
        if (SetProperty(ref _isEnabled, isEnabled, nameof(IsEnabled)))
        {
            RaisePropertyChanged(nameof(StateText));
        }
    }
}
