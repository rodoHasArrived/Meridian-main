using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Meridian.Contracts.Configuration;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.ViewModels;

/// <summary>
/// View model for provider settings rows in the backfill provider settings panel.
/// </summary>
public sealed class ProviderSettingsViewModel : INotifyPropertyChanged
{
    private static readonly SolidColorBrush ConfigUserBrush = BrushRegistry.InfoBackground;
    private static readonly SolidColorBrush ConfigEnvBrush = BrushRegistry.SuccessBackground;
    private static readonly SolidColorBrush ConfigDefaultBrush = BrushRegistry.NeutralBackground;

    private bool _isEnabled;
    private int _priority;
    private string _rateLimitPerMinute = "";
    private string _rateLimitPerHour = "";
    private string? _inlineWarning;
    private string _activationState = "Unavailable";
    private string _activationDetail = "The host has no activation evidence for this provider.";

    public string ProviderId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string DataTypes { get; set; } = string.Empty;
    public string ConfigSource { get; set; } = "default";
    public string HealthStatus { get; set; } = "unknown";
    public bool RequiresApiKey { get; set; }
    public bool FreeTier { get; set; }
    public string TierId { get; set; } = "free";
    public int DefaultPriority { get; init; }

    public string ActivationState
    {
        get => _activationState;
        private set { _activationState = value; OnPropertyChanged(); }
    }

    public string ActivationDetail
    {
        get => _activationDetail;
        private set { _activationDetail = value; OnPropertyChanged(); }
    }

    internal void UpdateActivation(ProviderActivationEntry? entry)
    {
        ActivationState = ProviderActivationViewModel.DescribeState(entry);
        ActivationDetail = ProviderActivationViewModel.DescribeDetail(entry);
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set { _isEnabled = value; OnPropertyChanged(); OnPropertyChanged(nameof(EnabledText)); }
    }

    public int Priority
    {
        get => _priority;
        set { _priority = value; OnPropertyChanged(); }
    }

    public string RateLimitPerMinute
    {
        get => _rateLimitPerMinute;
        set { _rateLimitPerMinute = value; OnPropertyChanged(); }
    }

    public string RateLimitPerHour
    {
        get => _rateLimitPerHour;
        set { _rateLimitPerHour = value; OnPropertyChanged(); }
    }

    public string? InlineWarning
    {
        get => _inlineWarning;
        set { _inlineWarning = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasInlineWarning)); }
    }

    public bool HasInlineWarning => !string.IsNullOrEmpty(_inlineWarning);

    public string EnabledText => IsEnabled ? "Enabled" : "Disabled";

    public string CredentialText => RequiresApiKey ? "API key required" : "No API key";

    public string FreeTierText => FreeTier ? "Free tier" : "Standard";

    public Brush ConfigSourceBrush => ConfigSource switch
    {
        "user" => ConfigUserBrush,
        "env" => ConfigEnvBrush,
        _ => ConfigDefaultBrush,
    };

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// View model for fallback chain preview items.
/// </summary>
public sealed class FallbackChainViewModel
{
    private static readonly SolidColorBrush HealthyBrush = BrushRegistry.Success;
    private static readonly SolidColorBrush DegradedBrush = BrushRegistry.Warning;
    private static readonly SolidColorBrush UnhealthyBrush = BrushRegistry.Error;
    private static readonly SolidColorBrush UnknownHealthBrush = BrushRegistry.MutedText;
    private static readonly SolidColorBrush ConfigUserBrush = BrushRegistry.InfoBackground;
    private static readonly SolidColorBrush ConfigEnvBrush = BrushRegistry.SuccessBackground;
    private static readonly SolidColorBrush ConfigDefaultBrush = BrushRegistry.NeutralBackground;

    public string Priority { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string DataTypes { get; set; } = string.Empty;
    public string HealthStatus { get; set; } = "unknown";
    public string RateLimitUsage { get; set; } = string.Empty;
    public string ConfigSource { get; set; } = "default";

    public Brush HealthBrush => HealthStatus switch
    {
        "healthy" => HealthyBrush,
        "degraded" => DegradedBrush,
        "unhealthy" => UnhealthyBrush,
        _ => UnknownHealthBrush,
    };

    public Brush ConfigSourceBrush => ConfigSource switch
    {
        "user" => ConfigUserBrush,
        "env" => ConfigEnvBrush,
        _ => ConfigDefaultBrush,
    };
}

/// <summary>
/// View model for dry-run backfill plan result items.
/// </summary>
public sealed class DryRunResultViewModel
{
    public string Symbol { get; set; } = string.Empty;
    public string SelectedProvider { get; set; } = string.Empty;
    public string FallbackSequence { get; set; } = string.Empty;
}

/// <summary>
/// View model for audit trail log items.
/// </summary>
public sealed class AuditLogViewModel
{
    public string Timestamp { get; set; } = string.Empty;
    public string ProviderId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
}
