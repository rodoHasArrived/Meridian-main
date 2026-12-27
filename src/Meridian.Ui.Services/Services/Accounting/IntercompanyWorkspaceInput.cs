using System.Globalization;

namespace Meridian.Ui.Services.Services.Accounting;

/// <summary>
/// Shared operator-input parsing for the intercompany desktop workspaces. Values are trimmed before
/// parsing; failures raise <see cref="InvalidOperationException"/> with a field-labelled message that
/// the workspaces surface as their status text.
/// </summary>
internal static class IntercompanyWorkspaceInput
{
    /// <summary>Parses a required nonempty identifier.</summary>
    public static Guid ParseId(string value, string label) =>
        Guid.TryParse(value?.Trim(), out var id) && id != Guid.Empty
            ? id
            : throw new InvalidOperationException($"{label} must be a valid nonempty ID.");

    /// <summary>Parses a required ISO calendar date (<c>yyyy-MM-dd</c>).</summary>
    public static DateOnly Date(string value, string label) =>
        DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date
            : throw new InvalidOperationException($"{label} must use yyyy-MM-dd.");
}
