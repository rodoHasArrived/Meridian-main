using System;
using System.Windows;
using Meridian.Ui.Services.Contracts;
using Meridian.Ui.Services.Services;

namespace Meridian.Wpf.Services;

/// <summary>
/// WPF theme state. The desktop workstation is light-only, so this tracks the selected theme
/// for operator-preference sync and applies no styling.
/// Implements singleton pattern for application-wide theme state.
/// Phase 6C.2: Shared base class extracts state management and toggle logic.
/// </summary>
public sealed class ThemeService : ThemeServiceBase
{
    private static readonly Lazy<ThemeService> _instance = new(() => new ThemeService());

    /// <summary>
    /// Gets the singleton instance of the ThemeService.
    /// </summary>
    public static ThemeService Instance => _instance.Value;

    /// <summary>
    /// Occurs when the theme is changed. Provides detailed event args with previous/new theme.
    /// </summary>
    public event EventHandler<ThemeChangedEventArgs>? ThemeChanged;

    private ThemeService() : base(AppTheme.Light)
    {
    }

    /// <summary>
    /// Kept for startup wiring; with one light palette there is nothing to apply to the window.
    /// </summary>
    /// <param name="window">The main application window.</param>
    /// <exception cref="ArgumentNullException">Thrown when window is null.</exception>
    public void Initialize(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
    }

    /// <summary>
    /// Records the theme without restyling. The desktop ships one light palette
    /// (<c>Styles/ThemeTokens.xaml</c>); there is no dark dictionary to swap in. The value is still
    /// tracked and <see cref="ThemeChanged"/> still fires so operator-preference sync round-trips
    /// the appearance the operator chose in the browser workstation.
    /// </summary>
    protected override void ApplyThemeCore(AppTheme theme)
    {
    }

    /// <inheritdoc />
    protected override void OnThemeChanged(AppTheme previousTheme, AppTheme newTheme)
    {
        ThemeChanged?.Invoke(this, new ThemeChangedEventArgs(previousTheme, newTheme));
    }
}

/// <summary>
/// Event arguments for theme change events.
/// </summary>
public sealed class ThemeChangedEventArgs : EventArgs
{
    /// <summary>Gets the previous theme.</summary>
    public AppTheme PreviousTheme { get; }

    /// <summary>Gets the new theme.</summary>
    public AppTheme NewTheme { get; }

    /// <summary>
    /// Initializes a new instance of the ThemeChangedEventArgs class.
    /// </summary>
    public ThemeChangedEventArgs(AppTheme previousTheme, AppTheme newTheme)
    {
        PreviousTheme = previousTheme;
        NewTheme = newTheme;
    }
}
