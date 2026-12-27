using System.Windows;
using System.Windows.Media;
using BrushRegistry = Meridian.Wpf.Services.BrushRegistry;

namespace Meridian.Wpf.Models;

/// <summary>
/// Activity item for the recent activity list on the settings page.
/// </summary>
public sealed class SettingsActivityItem
{
    public string Icon { get; set; } = string.Empty;
    public SolidColorBrush IconColor { get; set; } = BrushRegistry.MutedText;
    public string Message { get; set; } = string.Empty;
    public string Time { get; set; } = string.Empty;
}

/// <summary>
/// View model for credential vault list items showing per-provider credential status.
/// </summary>
public sealed class CredentialVaultItem
{
    public string ProviderId { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string StatusMessage { get; set; } = string.Empty;
    public SolidColorBrush StatusBrush { get; set; } = BrushRegistry.MutedText;
    public Visibility ConfigureVisibility { get; set; } = Visibility.Collapsed;
}
