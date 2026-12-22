using System.Collections.Immutable;
using System.Globalization;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// The single owner of the validation checks shown for a retained report-writer grid when the
/// grid was retained without its own checks, and of the one-line validation summary that the
/// reporting schedule, run-command, run-read and pack-delivery read models show for a generated grid.
/// </summary>
/// <remarks>
/// Before 2026-12-21 the same fallback checks were written five times in this project and the
/// copies had drifted: the pack-delivery copy compared the retained data dictionary with the
/// rendered columns, while the other four always reported the dictionary as complete. The rule
/// here is the pack-delivery one, which is also the rule <c>ReportWriterGridEngine</c> applies
/// when it renders a grid.
/// </remarks>
internal static class ReportWriterGridValidation
{
    /// <summary>
    /// Returns the checks retained with <paramref name="grid"/>, or the fallback checks when
    /// none were retained.
    /// </summary>
    public static IReadOnlyList<ReportWriterGridValidationCheckDto> ResolveChecks(ReportWriterGridRenderDto grid) =>
        grid.ValidationChecks is { Count: > 0 }
            ? grid.ValidationChecks
            : BuildFallbackChecks(grid);

    /// <summary>
    /// Builds the row-count, column-dictionary, source-field-lineage and warnings checks for a
    /// grid. The column-dictionary check compares the retained data dictionary, or one entry per
    /// rendered column when none was retained, with the rendered column count.
    /// </summary>
    public static IReadOnlyList<ReportWriterGridValidationCheckDto> BuildFallbackChecks(ReportWriterGridRenderDto grid)
    {
        var dictionaryCount = grid.DataDictionary is { Count: > 0 } dictionary
            ? dictionary.Count
            : grid.Columns.Count;
        return
        [
            new ReportWriterGridValidationCheckDto(
                "row-count",
                grid.Lineage is null || grid.Lineage.OutputRowCount == grid.Rows.Count ? "Passed" : "Failed",
                grid.Lineage is null
                    ? $"Rendered {Count(grid.Rows.Count)} row(s); no lineage row count was retained."
                    : $"Rendered {Count(grid.Rows.Count)} row(s); lineage expected {Count(grid.Lineage.OutputRowCount)}."),
            new ReportWriterGridValidationCheckDto(
                "column-dictionary",
                grid.Columns.Count == dictionaryCount ? "Passed" : "Failed",
                $"Dictionary covers {Count(dictionaryCount)} of {Count(grid.Columns.Count)} rendered column(s)."),
            new ReportWriterGridValidationCheckDto(
                "source-field-lineage",
                grid.Lineage is { SourceFields.Count: > 0 } ? "Passed" : "Warning",
                grid.Lineage is { SourceFields.Count: > 0 }
                    ? $"Lineage retains {Count(grid.Lineage.SourceFields.Count)} source field(s)."
                    : "No source field lineage was retained with this grid."),
            new ReportWriterGridValidationCheckDto(
                "warnings",
                grid.Warnings.Count == 0 ? "Passed" : "Warning",
                grid.Warnings.Count == 0
                    ? "No render warnings were retained."
                    : $"{Count(grid.Warnings.Count)} render warning(s) retained: {string.Join("; ", grid.Warnings)}")
        ];
    }

    /// <summary>
    /// Summarises the checks of the rendered grid whose id is <paramref name="gridId"/>. Every
    /// element is null when no rendered grid matches or the grid has no checks.
    /// </summary>
    public static (string? Summary, int? Passed, int? Warning, int? Failed) Summarize(
        string gridId,
        ImmutableArray<ReportWriterGridRenderDto> renderedGrids)
    {
        if (renderedGrids.IsDefaultOrEmpty)
        {
            return (null, null, null, null);
        }

        var renderedGrid = renderedGrids.FirstOrDefault(grid =>
            string.Equals(grid.GridId, gridId, StringComparison.OrdinalIgnoreCase));
        if (renderedGrid is null)
        {
            return (null, null, null, null);
        }

        var checks = ResolveChecks(renderedGrid);
        if (checks.Count == 0)
        {
            return (null, null, null, null);
        }

        var passed = checks.Count(static check => string.Equals(check.Status, "Passed", StringComparison.OrdinalIgnoreCase));
        var warning = checks.Count(static check => string.Equals(check.Status, "Warning", StringComparison.OrdinalIgnoreCase));
        var failed = checks.Count - passed - warning;
        var summary = failed > 0
            ? $"{passed} passed / {checks.Count} checks, {failed} failed"
            : warning > 0
                ? $"{passed} passed / {checks.Count} checks, {warning} review"
                : $"{passed} passed / {checks.Count} checks";
        return (summary, passed, warning, failed);
    }

    /// <summary>
    /// Returns the text after the first <c>/grids/</c> marker in a retained artifact path, or
    /// null when the artifact does not name a grid.
    /// </summary>
    public static string? ExtractGridId(string artifact)
    {
        const string marker = "/grids/";
        var index = artifact.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var gridId = artifact[(index + marker.Length)..].Trim();
        return string.IsNullOrWhiteSpace(gridId) ? null : gridId;
    }

    private static string Count(int value) => value.ToString(CultureInfo.InvariantCulture);
}
