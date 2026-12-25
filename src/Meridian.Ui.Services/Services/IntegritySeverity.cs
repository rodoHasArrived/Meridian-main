namespace Meridian.Ui.Services;

/// <summary>
/// Display severity for integrity findings, mapped to colors by <see cref="Services.ColorPalette"/>.
/// The market-data event severity is <c>Meridian.Contracts.Domain.Enums.IntegritySeverity</c>.
/// </summary>
public enum IntegritySeverity : byte
{
    Info,
    Warning,
    Critical
}
