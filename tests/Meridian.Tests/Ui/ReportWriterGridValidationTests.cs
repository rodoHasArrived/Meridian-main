using System.Collections.Immutable;
using FluentAssertions;
using Meridian.Contracts.Workstation;
using Meridian.Reporting.ReadModels;

namespace Meridian.Tests.Ui;

/// <summary>
/// Pins the one owner of the fallback report-writer grid checks and of the generated-grid
/// validation summary shown by the reporting schedule, run-command, run-read and pack-delivery
/// read models and the grid artifact export.
/// </summary>
public sealed class ReportWriterGridValidationTests
{
    [Fact]
    public void ResolveChecks_ReturnsTheRetainedChecks_WhenTheGridCarriesAny()
    {
        var retained = new[] { new ReportWriterGridValidationCheckDto("custom", "Warning", "Retained.") };
        var grid = Grid(validationChecks: retained);

        ReportWriterGridValidation.ResolveChecks(grid).Should().BeSameAs(retained);
    }

    [Fact]
    public void ResolveChecks_BuildsTheFallback_WhenTheRetainedChecksAreEmpty()
    {
        var grid = Grid(validationChecks: []);

        ReportWriterGridValidation.ResolveChecks(grid).Select(check => check.CheckId).Should().Equal(
            "row-count", "column-dictionary", "source-field-lineage", "warnings");
    }

    [Fact]
    public void BuildFallbackChecks_WithoutLineageOrDictionary_PassesRowsAndColumnsAndFlagsMissingLineage()
    {
        var checks = ReportWriterGridValidation.BuildFallbackChecks(Grid());

        checks.Should().Equal(
            new ReportWriterGridValidationCheckDto("row-count", "Passed", "Rendered 2 row(s); no lineage row count was retained."),
            new ReportWriterGridValidationCheckDto("column-dictionary", "Passed", "Dictionary covers 3 of 3 rendered column(s)."),
            new ReportWriterGridValidationCheckDto("source-field-lineage", "Warning", "No source field lineage was retained with this grid."),
            new ReportWriterGridValidationCheckDto("warnings", "Passed", "No render warnings were retained."));
    }

    [Fact]
    public void BuildFallbackChecks_FailsRowCountAndKeepsWarnings_WhenLineageDisagreesWithTheRenderedRows()
    {
        var lineage = new ReportWriterGridLineageDto(5, 4, ["nav", "fund"], [], []);
        var grid = Grid(lineage: lineage, warnings: ["stale price", "missing fx"]);

        var checks = ReportWriterGridValidation.BuildFallbackChecks(grid);

        checks.Should().Equal(
            new ReportWriterGridValidationCheckDto("row-count", "Failed", "Rendered 2 row(s); lineage expected 4."),
            new ReportWriterGridValidationCheckDto("column-dictionary", "Passed", "Dictionary covers 3 of 3 rendered column(s)."),
            new ReportWriterGridValidationCheckDto("source-field-lineage", "Passed", "Lineage retains 2 source field(s)."),
            new ReportWriterGridValidationCheckDto("warnings", "Warning", "2 render warning(s) retained: stale price; missing fx"));
    }

    [Fact]
    public void BuildFallbackChecks_FailsTheColumnDictionary_WhenTheRetainedDictionaryDoesNotCoverEveryColumn()
    {
        // Four of the five former copies reported this grid's dictionary as complete
        // ("covers 3 of 3", Passed). The engine and the pack-delivery copy compared the retained
        // dictionary with the rendered columns, which is the rule kept.
        var grid = Grid(dataDictionary: [Field("fund"), Field("nav")]);

        var check = ReportWriterGridValidation.BuildFallbackChecks(grid)
            .Single(candidate => candidate.CheckId == "column-dictionary");

        check.Should().Be(new ReportWriterGridValidationCheckDto(
            "column-dictionary", "Failed", "Dictionary covers 2 of 3 rendered column(s)."));
    }

    [Fact]
    public void BuildFallbackChecks_PassesTheColumnDictionary_WhenTheRetainedDictionaryCoversEveryColumn()
    {
        var grid = Grid(dataDictionary: [Field("fund"), Field("nav"), Field("asOf")]);

        ReportWriterGridValidation.BuildFallbackChecks(grid)
            .Single(candidate => candidate.CheckId == "column-dictionary")
            .Status.Should().Be("Passed");
    }

    [Fact]
    public void Summarize_CountsPassedWarningAndFailedChecks_ForTheMatchingGridIgnoringCase()
    {
        var lineage = new ReportWriterGridLineageDto(2, 3, [], [], []);
        var grids = ImmutableArray.Create(Grid("other"), Grid("NAV-Grid", lineage: lineage, warnings: ["late"]));

        var summary = ReportWriterGridValidation.Summarize("nav-grid", grids);

        // row-count failed, column-dictionary passed, lineage and warnings need review.
        summary.Should().Be(("1 passed / 4 checks, 1 failed", 1, 2, 1));
    }

    [Fact]
    public void Summarize_ReportsReview_WhenNothingFailedButAWarningRemains()
    {
        var summary = ReportWriterGridValidation.Summarize("grid", [Grid()]);

        summary.Should().Be(("3 passed / 4 checks, 1 review", 3, 1, 0));
    }

    [Fact]
    public void Summarize_ReportsOnlyPassed_WhenEveryRetainedCheckPassed()
    {
        var grid = Grid(validationChecks: [new ReportWriterGridValidationCheckDto("row-count", "passed", "ok")]);

        ReportWriterGridValidation.Summarize("grid", [grid]).Should().Be(("1 passed / 1 checks", 1, 0, 0));
    }

    [Fact]
    public void Summarize_ReturnsNulls_WhenNoRenderedGridMatches()
    {
        ReportWriterGridValidation.Summarize("grid", default).Should().Be(((string?)null, (int?)null, (int?)null, (int?)null));
        ReportWriterGridValidation.Summarize("grid", []).Should().Be(((string?)null, (int?)null, (int?)null, (int?)null));
        ReportWriterGridValidation.Summarize("missing", [Grid()]).Should().Be(((string?)null, (int?)null, (int?)null, (int?)null));
    }

    [Theory]
    [InlineData("reporting-run://run-1/grids/nav-grid", "nav-grid")]
    [InlineData("reporting-run://run-1/GRIDS/ nav-grid ", "nav-grid")]
    [InlineData("reporting-run://run-1/grids/", null)]
    [InlineData("reporting-run://run-1/grids/   ", null)]
    [InlineData("reporting-run://run-1/manifest", null)]
    public void ExtractGridId_ReadsTheTextAfterTheFirstGridsMarker(string artifact, string? expected)
    {
        ReportWriterGridValidation.ExtractGridId(artifact).Should().Be(expected);
    }

    private static ReportWriterGridRenderDto Grid(
        string gridId = "grid",
        ReportWriterGridLineageDto? lineage = null,
        IReadOnlyList<string>? warnings = null,
        IReadOnlyList<ReportWriterGridDataDictionaryFieldDto>? dataDictionary = null,
        IReadOnlyList<ReportWriterGridValidationCheckDto>? validationChecks = null) =>
        new(
            gridId,
            "NAV by fund",
            ReportWriterGridKindDto.Detail,
            [new("fund", "Fund", "dimension"), new("nav", "NAV", "metric"), new("asOf", "As of", "dimension")],
            [
                new("r1", new Dictionary<string, string> { ["fund"] = "Fund A", ["nav"] = "100.00", ["asOf"] = "2026-12-18" }),
                new("r2", new Dictionary<string, string> { ["fund"] = "Fund B", ["nav"] = "250.50", ["asOf"] = "2026-12-18" })
            ],
            warnings ?? [],
            lineage,
            dataDictionary,
            validationChecks);

    private static ReportWriterGridDataDictionaryFieldDto Field(string key) =>
        new(key, key, "dimension", key, "string", false, key);
}
