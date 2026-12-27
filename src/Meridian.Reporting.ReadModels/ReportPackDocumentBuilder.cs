using Meridian.Contracts.Workstation;
using Meridian.Storage.Export;

namespace Meridian.Reporting.ReadModels;

/// <summary>Presentation data for one compatibility artifact. Only the chosen format builds its worksheets.</summary>
public sealed record ReportPackDocument(
    IReadOnlyList<KeyValuePair<string, string>> Rows,
    ReportBrandingThemeDto? Branding,
    Func<IReadOnlyList<XlsxWorksheet>> CreateWorksheets);

/// <summary>File identity and media type chosen by the delivery adapter.</summary>
public sealed record ReportPackFile(
    string PackageId, string DistributionId, string ArtifactName, GovernanceReportArtifactFormatDto Format,
    string RetainedPath, string VersionStamp, string ContentType);

/// <summary>Projects a publication, released run or retained delivery into one document before format selection.</summary>
public static class ReportPackDocumentBuilder
{
    private sealed record Publication(
        Guid ReportId,
        string? PublicationEvidenceHash,
        string? PublicationManifestId,
        string? PublicationRetainedManifestPath,
        string? PublicationSignedOffBy,
        string? PublicationSignedOffRole,
        string? PublicationSignOffReason,
        string? PublicationSignOffContext,
        DateTimeOffset? PublicationSignedOffAtUtc,
        IReadOnlyList<ReportPackEvidenceLinkDto> PublicationEvidenceLinks,
        IReadOnlyList<ReportPackLineProvenanceDto> LineProvenance,
        string? RestatementReasonCode,
        Guid? RestatementPriorVersionReportId,
        string? RestatementApprover,
        IReadOnlyList<ReportPackChangedLineDto> RestatementChangedLines,
        IReadOnlyList<ReportPackEvidenceLinkDto> RestatementEvidenceLinks,
        ReportBrandingThemeDto? BrandingTheme);

    private sealed record ReleasedRun(
        string ReportingRunId,
        string TemplateId,
        string? ScheduleId,
        IReadOnlyList<string> SourceArtifacts,
        string? AsOfDate,
        string? Status,
        string? Trigger,
        int? AttemptCount,
        int? SectionCount,
        int? LineageLinkedSections,
        IReadOnlyList<WorkstationGeneratedReportWriterGridPayload> GeneratedReportWriterGrids,
        IReadOnlyList<ReportWriterGridRenderDto> RenderedReportWriterGrids,
        ReportBrandingThemeDto? BrandingTheme,
        string? BrandingThemeId);

    public static ReportPackDocument FromPublication(ReportPackFile file, ReportPackWorkflowRecordDto record) =>
        ForPublication(file, new Publication(
            record.ReportId,
            record.Publication?.EvidenceHash,
            record.Publication?.ManifestId,
            record.Publication?.RetainedManifestPath,
            record.Publication?.SignedOffBy,
            record.Publication?.SignedOffRole,
            record.Publication?.SignOffReason,
            record.Publication?.SignOffContext,
            record.Publication?.SignedOffAt,
            record.Publication?.EvidenceLinks ?? [],
            record.LineProvenance ?? [],
            record.Restatement?.ReasonCode,
            record.Restatement?.PriorVersionReportId,
            record.Restatement?.Approver,
            record.Restatement?.ChangedLines ?? [],
            record.Restatement?.EvidenceLinks ?? [],
            record.Publication?.BrandingTheme));

    public static ReportPackDocument FromRun(ReportPackFile file, ReportingOutputManifest manifest) =>
        ForRun(file, new ReleasedRun(
            manifest.RunId,
            manifest.TemplateId,
            manifest.ScheduleId,
            manifest.Artifacts.IsDefault ? [] : manifest.Artifacts,
            manifest.AsOfDate.ToString("yyyy-MM-dd"),
            manifest.Status.ToString(),
            manifest.Trigger.ToString(),
            manifest.AttemptCount,
            manifest.Sections.IsDefault ? 0 : manifest.Sections.Length,
            CountLineageLinkedSections(manifest.Sections),
            ProjectGeneratedReportWriterGrids(manifest.ReportWriterGrids, manifest.RenderedReportWriterGrids),
            manifest.RenderedReportWriterGrids.IsDefault ? [] : manifest.RenderedReportWriterGrids,
            manifest.BrandingTheme,
            manifest.BrandingThemeId));

    public static ReportPackDocument FromRetained(ReportPackFile file, ReportPackDeliveryPackageDto package) =>
        string.IsNullOrWhiteSpace(package.ReportingRunId)
            ? ForPublication(file, new Publication(
                package.ReportId,
                package.PublicationEvidenceHash,
                package.PublicationManifestId,
                package.PublicationRetainedManifestPath,
                package.PublicationSignedOffBy,
                package.PublicationSignedOffRole,
                package.PublicationSignOffReason,
                package.PublicationSignOffContext,
                package.PublicationSignedOffAtUtc,
                package.PublicationEvidenceLinks ?? [],
                package.LineProvenance ?? [],
                package.RestatementReasonCode,
                package.RestatementPriorVersionReportId,
                package.RestatementApprover,
                package.RestatementChangedLines ?? [],
                package.RestatementEvidenceLinks ?? [],
                package.BrandingTheme))
            : ForRun(file, new ReleasedRun(
                package.ReportingRunId!,
                package.ReportingTemplateId ?? string.Empty,
                package.ReportingScheduleId,
                package.SourceArtifacts ?? [],
                package.ReportingRunAsOfDate,
                package.ReportingRunStatus,
                package.ReportingRunTrigger,
                package.ReportingRunAttemptCount,
                package.ReportingRunSectionCount,
                package.ReportingRunLineageLinkedSections,
                package.GeneratedReportWriterGrids ?? [],
                package.RenderedReportWriterGrids ?? [],
                package.BrandingTheme, null));

    private static ReportPackDocument ForPublication(ReportPackFile file, Publication source)
    {
        var rows = new List<KeyValuePair<string, string>>
        {
            new("packageId", file.PackageId),
            new("reportId", source.ReportId.ToString("D")),
            new("distributionId", file.DistributionId),
            new("artifactName", file.ArtifactName),
            new("format", file.Format.ToString()),
            new("contentType", file.ContentType),
            new("retainedPath", file.RetainedPath),
            new("publicationEvidenceHash", string.IsNullOrWhiteSpace(source.PublicationEvidenceHash) ? "" : source.PublicationEvidenceHash.Trim()),
            new("publicationManifestId", source.PublicationManifestId ?? ""),
            new("publicationRetainedManifestPath", source.PublicationRetainedManifestPath ?? ""),
            new("publicationSignedOffBy", source.PublicationSignedOffBy ?? ""),
            new("publicationSignedOffRole", source.PublicationSignedOffRole ?? ""),
            new("publicationSignOffReason", source.PublicationSignOffReason ?? ""),
            new("publicationSignOffContext", source.PublicationSignOffContext ?? ""),
            new("publicationSignedOffAtUtc", source.PublicationSignedOffAtUtc?.ToString("O") ?? ""),
            new("publicationEvidenceLinkCount", source.PublicationEvidenceLinks.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("lineProvenanceCount", source.LineProvenance.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("restatementReasonCode", source.RestatementReasonCode ?? ""),
            new("restatementPriorVersionReportId", source.RestatementPriorVersionReportId?.ToString("D") ?? ""),
            new("restatementApprover", source.RestatementApprover ?? ""),
            new("restatementChangedLineCount", source.RestatementChangedLines.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("restatementEvidenceLinkCount", source.RestatementEvidenceLinks.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new("brandingThemeId", source.BrandingTheme?.ThemeId ?? ""),
            new("brandingThemeName", source.BrandingTheme?.Name ?? ""),
            new("brandingFirmName", source.BrandingTheme?.FirmName ?? ""),
            new("brandingPrimaryColor", source.BrandingTheme?.PrimaryColor ?? ""),
            new("brandingAccentColor", source.BrandingTheme?.AccentColor ?? ""),
            new("brandingLogoUri", source.BrandingTheme?.LogoUri ?? ""),
            new("brandingFooterText", source.BrandingTheme?.FooterText ?? ""),
            new("brandingDisclaimer", source.BrandingTheme?.Disclaimer ?? ""),
            new("versionStamp", file.VersionStamp)
        };

        for (var index = 0; index < source.PublicationEvidenceLinks.Count; index++)
        {
            var link = source.PublicationEvidenceLinks[index];
            var prefix = $"publicationEvidenceLinks[{index}]";
            rows.Add(new($"{prefix}.evidenceId", link.EvidenceId));
            rows.Add(new($"{prefix}.label", link.Label));
            rows.Add(new($"{prefix}.route", link.Route ?? ""));
            rows.Add(new($"{prefix}.source", link.Source));
            rows.Add(new($"{prefix}.capturedAtUtc", link.CapturedAtUtc?.ToString("O") ?? ""));
        }

        for (var index = 0; index < source.LineProvenance.Count; index++)
        {
            var line = source.LineProvenance[index];
            var prefix = $"lineProvenance[{index}]";
            rows.Add(new($"{prefix}.lineKey", line.LineKey));
            rows.Add(new($"{prefix}.sourceKind", line.SourceKind));
            rows.Add(new($"{prefix}.sourceId", line.SourceId));
            rows.Add(new($"{prefix}.evidenceId", line.EvidenceId));
            rows.Add(new($"{prefix}.reportValue", line.ReportValue ?? ""));
            rows.Add(new($"{prefix}.runId", line.RunId ?? ""));
            rows.Add(new($"{prefix}.ledgerEntryId", line.LedgerEntryId ?? ""));
            rows.Add(new($"{prefix}.reconciliationCaseId", line.ReconciliationCaseId ?? ""));
            rows.Add(new($"{prefix}.sourceSessionId", line.SourceSessionId ?? ""));
            rows.Add(new($"{prefix}.reconciliationRunId", line.ReconciliationRunId ?? ""));
            rows.Add(new($"{prefix}.providerEventId", line.ProviderEventId ?? ""));
            rows.Add(new($"{prefix}.securityMasterId", line.SecurityMasterId ?? ""));
            rows.Add(new($"{prefix}.securityDefinitionId", line.SecurityDefinitionId ?? ""));
            rows.Add(new($"{prefix}.reconciliationOutcome", line.ReconciliationOutcome ?? ""));
            rows.Add(new($"{prefix}.approvalId", line.ApprovalId ?? ""));
            rows.Add(new($"{prefix}.financialRecordExplorerId", line.FinancialRecordExplorerId ?? ""));
            rows.Add(new($"{prefix}.financialRecordHref", line.FinancialRecordHref ?? ""));
        }

        for (var index = 0; index < source.RestatementChangedLines.Count; index++)
        {
            var line = source.RestatementChangedLines[index];
            var prefix = $"restatementChangedLines[{index}]";
            var evidenceLinks = line.EvidenceLinks ?? [];
            rows.Add(new($"{prefix}.lineKey", line.LineKey));
            rows.Add(new($"{prefix}.previousValue", line.PreviousValue));
            rows.Add(new($"{prefix}.currentValue", line.CurrentValue));
            rows.Add(new($"{prefix}.evidenceLinkCount", evidenceLinks.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));

            for (var evidenceIndex = 0; evidenceIndex < evidenceLinks.Count; evidenceIndex++)
            {
                var link = evidenceLinks[evidenceIndex];
                var evidencePrefix = $"{prefix}.evidenceLinks[{evidenceIndex}]";
                rows.Add(new($"{evidencePrefix}.evidenceId", link.EvidenceId));
                rows.Add(new($"{evidencePrefix}.label", link.Label));
                rows.Add(new($"{evidencePrefix}.route", link.Route ?? ""));
                rows.Add(new($"{evidencePrefix}.source", link.Source));
                rows.Add(new($"{evidencePrefix}.capturedAtUtc", link.CapturedAtUtc?.ToString("O") ?? ""));
            }
        }

        for (var index = 0; index < source.RestatementEvidenceLinks.Count; index++)
        {
            var link = source.RestatementEvidenceLinks[index];
            var prefix = $"restatementEvidenceLinks[{index}]";
            rows.Add(new($"{prefix}.evidenceId", link.EvidenceId));
            rows.Add(new($"{prefix}.label", link.Label));
            rows.Add(new($"{prefix}.route", link.Route ?? ""));
            rows.Add(new($"{prefix}.source", link.Source));
            rows.Add(new($"{prefix}.capturedAtUtc", link.CapturedAtUtc?.ToString("O") ?? ""));
        }

        return new ReportPackDocument(rows, source.BrandingTheme,
            () => BuildDeliveryArtifactWorksheets(rows, source.BrandingTheme));
    }

    private static IReadOnlyList<XlsxWorksheet> BuildDeliveryArtifactWorksheets(
        IReadOnlyList<KeyValuePair<string, string>> rows,
        ReportBrandingThemeDto? brandingTheme)
    {
        var worksheets = new List<XlsxWorksheet>
        {
            new(
                "Delivery",
                ["Field", "Value"],
                rows.Select(static row => (IReadOnlyList<object?>)[row.Key, row.Value]).ToArray())
        };

        if (brandingTheme is not null)
        {
            worksheets.Add(new XlsxWorksheet("Branding", ["Field", "Value"], BuildBrandingWorksheetRows(brandingTheme)));
        }

        return worksheets;
    }

    private static IReadOnlyList<IReadOnlyList<object?>> BuildBrandingWorksheetRows(ReportBrandingThemeDto theme) =>
    [
        ["Theme ID", theme.ThemeId],
        ["Theme name", theme.Name],
        ["Firm name", theme.FirmName],
        ["Primary color", theme.PrimaryColor],
        ["Accent color", theme.AccentColor],
        ["Text color", theme.TextColor],
        ["Background color", theme.BackgroundColor],
        ["Logo URI", theme.LogoUri],
        ["Footer text", theme.FooterText],
        ["Disclaimer", theme.Disclaimer],
        ["Built in", theme.IsBuiltIn]
    ];

    private static ReportPackDocument ForRun(ReportPackFile file, ReleasedRun source)
    {
        IReadOnlyList<KeyValuePair<string, string>> rows =
    [
        new("packageId", file.PackageId),
        new("reportingRunId", source.ReportingRunId),
        new("templateId", source.TemplateId),
        new("scheduleId", source.ScheduleId ?? ""),
        new("asOfDate", source.AsOfDate ?? ""),
        new("status", source.Status ?? ""),
        new("trigger", source.Trigger ?? ""),
        new("attemptCount", source.AttemptCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""),
        new("sectionCount", source.SectionCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""),
        new("lineageLinkedSections", source.LineageLinkedSections?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""),
        // Neutralize each artifact name individually: spreadsheet tools configured with a
        // semicolon list separator can split this cell, promoting a mid-list value to cell start.
        new("sourceArtifacts", string.Join(";", source.SourceArtifacts.Select(SpreadsheetFormulaGuard.Neutralize))),
        new("distributionId", file.DistributionId),
        new("artifactName", file.ArtifactName),
        new("format", file.Format.ToString()),
        new("contentType", file.ContentType),
        new("retainedPath", file.RetainedPath),
        new("brandingThemeId", source.BrandingTheme?.ThemeId ?? source.BrandingThemeId ?? ""),
        new("brandingThemeName", source.BrandingTheme?.Name ?? ""),
        new("brandingFirmName", source.BrandingTheme?.FirmName ?? ""),
        new("brandingPrimaryColor", source.BrandingTheme?.PrimaryColor ?? ""),
        new("brandingAccentColor", source.BrandingTheme?.AccentColor ?? ""),
        new("brandingLogoUri", source.BrandingTheme?.LogoUri ?? ""),
        new("brandingFooterText", source.BrandingTheme?.FooterText ?? ""),
        new("brandingDisclaimer", source.BrandingTheme?.Disclaimer ?? ""),
        new("versionStamp", file.VersionStamp)
    ];

        var gridRows = BuildReportingRunGridArtifactRows(source.GeneratedReportWriterGrids);
        var renderedGridRows = BuildReportingRunRenderedGridArtifactRows(source.RenderedReportWriterGrids);
        var renderedGridDictionaryRows = BuildReportingRunGridDataDictionaryArtifactRows(source.RenderedReportWriterGrids);
        var renderedGridValidationRows = BuildReportingRunGridValidationArtifactRows(source.RenderedReportWriterGrids);
        var allRows = rows
            .Concat(gridRows)
            .Concat(renderedGridRows)
            .Concat(renderedGridDictionaryRows)
            .Concat(renderedGridValidationRows)
            .ToArray();

        return new ReportPackDocument(allRows, source.BrandingTheme, () =>
            [
                new XlsxWorksheet(
                    "ReportingRun",
                    ["Field", "Value"],
                    rows.Select(static row => (IReadOnlyList<object?>)[row.Key, row.Value]).ToArray()),
                new XlsxWorksheet(
                    "ReportWriterGrids",
                    ["Grid ID", "Title", "Kind", "Artifact", "Dimensions", "Metrics", "Formulas", "Validation", "Passed", "Warnings", "Failed"],
                    BuildReportingRunGridWorksheetRows(source.GeneratedReportWriterGrids)),
                new XlsxWorksheet(
                    "ReportWriterGridRows",
                    ["Kind", "Grid ID", "Row Key", "Field", "Value"],
                    BuildReportingRunRenderedGridWorksheetRows(source.RenderedReportWriterGrids)),
                new XlsxWorksheet(
                    "ReportWriterDictionary",
                    ["Grid ID", "Key", "Label", "Role", "Source field", "Data type", "Generated", "Description"],
                    BuildReportingRunGridDataDictionaryWorksheetRows(source.RenderedReportWriterGrids)),
                new XlsxWorksheet(
                    "ReportWriterValidation",
                    ["Grid ID", "Check", "Status", "Detail"],
                    BuildReportingRunGridValidationWorksheetRows(source.RenderedReportWriterGrids))
            ]);
    }

    private static IReadOnlyList<KeyValuePair<string, string>> BuildReportingRunGridArtifactRows(
        IReadOnlyList<WorkstationGeneratedReportWriterGridPayload> grids)
    {
        if (grids.Count == 0)
        {
            return [];
        }

        var rows = new List<KeyValuePair<string, string>>(grids.Count * 11 + 1)
        {
            new("generatedReportWriterGridCount", grids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
        };
        for (var index = 0; index < grids.Count; index++)
        {
            var grid = grids[index];
            var prefix = $"generatedReportWriterGrids[{index}]";
            rows.Add(new($"{prefix}.gridId", grid.GridId));
            rows.Add(new($"{prefix}.title", grid.Title));
            rows.Add(new($"{prefix}.kind", grid.Kind));
            rows.Add(new($"{prefix}.artifact", grid.Artifact));
            rows.Add(new($"{prefix}.dimensionCount", grid.DimensionCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            rows.Add(new($"{prefix}.metricCount", grid.MetricCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            rows.Add(new($"{prefix}.formulaCount", grid.FormulaCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            rows.Add(new($"{prefix}.validationSummary", grid.ValidationSummary ?? ""));
            rows.Add(new($"{prefix}.validationPassedCount", grid.ValidationPassedCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""));
            rows.Add(new($"{prefix}.validationWarningCount", grid.ValidationWarningCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""));
            rows.Add(new($"{prefix}.validationFailedCount", grid.ValidationFailedCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""));
        }

        return rows;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> BuildReportingRunRenderedGridArtifactRows(
        IReadOnlyList<ReportWriterGridRenderDto> grids)
    {
        if (grids.Count == 0)
        {
            return [];
        }

        var rows = new List<KeyValuePair<string, string>>
        {
            new("renderedReportWriterGridCount", grids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))
        };

        for (var gridIndex = 0; gridIndex < grids.Count; gridIndex++)
        {
            var grid = grids[gridIndex];
            var prefix = $"renderedReportWriterGrids[{gridIndex}]";
            rows.Add(new($"{prefix}.gridId", grid.GridId));
            rows.Add(new($"{prefix}.title", grid.Title));
            rows.Add(new($"{prefix}.kind", grid.Kind.ToString()));
            rows.Add(new($"{prefix}.columnCount", grid.Columns.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            rows.Add(new($"{prefix}.rowCount", grid.Rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            rows.Add(new($"{prefix}.warningCount", grid.Warnings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));

            if (grid.Lineage is not null)
            {
                rows.Add(new($"{prefix}.lineage.inputRowCount", grid.Lineage.InputRowCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                rows.Add(new($"{prefix}.lineage.filteredInputRowCount", grid.Lineage.FilteredInputRowCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? ""));
                rows.Add(new($"{prefix}.lineage.outputRowCount", grid.Lineage.OutputRowCount.ToString(System.Globalization.CultureInfo.InvariantCulture)));
                rows.Add(new($"{prefix}.lineage.sourceFields", string.Join(";", grid.Lineage.SourceFields)));
            }

            for (var columnIndex = 0; columnIndex < grid.Columns.Count; columnIndex++)
            {
                var column = grid.Columns[columnIndex];
                var columnPrefix = $"{prefix}.columns[{columnIndex}]";
                rows.Add(new($"{columnPrefix}.key", column.Key));
                rows.Add(new($"{columnPrefix}.label", column.Label));
                rows.Add(new($"{columnPrefix}.role", column.Role));
            }

            for (var warningIndex = 0; warningIndex < grid.Warnings.Count; warningIndex++)
            {
                rows.Add(new($"{prefix}.warnings[{warningIndex}]", grid.Warnings[warningIndex]));
            }

            for (var rowIndex = 0; rowIndex < grid.Rows.Count; rowIndex++)
            {
                var renderedRow = grid.Rows[rowIndex];
                var rowPrefix = $"{prefix}.rows[{rowIndex}]";
                rows.Add(new($"{rowPrefix}.rowKey", renderedRow.RowKey));
                foreach (var value in renderedRow.Values.OrderBy(static value => value.Key, StringComparer.OrdinalIgnoreCase))
                {
                    rows.Add(new($"{rowPrefix}.values.{value.Key}", value.Value));
                }
            }
        }

        return rows;
    }

    private static IReadOnlyList<IReadOnlyList<object?>> BuildReportingRunGridWorksheetRows(
        IReadOnlyList<WorkstationGeneratedReportWriterGridPayload> grids)
    {
        if (grids.Count == 0)
        {
            return [];
        }

        return grids
            .Select(static grid => (IReadOnlyList<object?>)
            [
                grid.GridId,
                grid.Title,
                grid.Kind,
                grid.Artifact,
                grid.DimensionCount,
                grid.MetricCount,
                grid.FormulaCount,
                grid.ValidationSummary,
                grid.ValidationPassedCount,
                grid.ValidationWarningCount,
                grid.ValidationFailedCount
            ])
            .ToArray();
    }

    private static IReadOnlyList<IReadOnlyList<object?>> BuildReportingRunRenderedGridWorksheetRows(
        IReadOnlyList<ReportWriterGridRenderDto> grids)
    {
        if (grids.Count == 0)
        {
            return [];
        }

        var rows = new List<IReadOnlyList<object?>>();
        foreach (var grid in grids)
        {
            rows.Add(["grid", grid.GridId, "", "title", grid.Title]);
            rows.Add(["grid", grid.GridId, "", "kind", grid.Kind.ToString()]);
            if (grid.Lineage is not null)
            {
                rows.Add(["lineage", grid.GridId, "", "inputRowCount", grid.Lineage.InputRowCount]);
                rows.Add(["lineage", grid.GridId, "", "filteredInputRowCount", grid.Lineage.FilteredInputRowCount]);
                rows.Add(["lineage", grid.GridId, "", "outputRowCount", grid.Lineage.OutputRowCount]);
                rows.Add(["lineage", grid.GridId, "", "sourceFields", string.Join(";", grid.Lineage.SourceFields)]);
            }

            foreach (var column in grid.Columns)
            {
                rows.Add(["column", grid.GridId, "", column.Key, $"{column.Label} ({column.Role})"]);
            }

            foreach (var warning in grid.Warnings)
            {
                rows.Add(["warning", grid.GridId, "", "warning", warning]);
            }

            foreach (var renderedRow in grid.Rows)
            {
                foreach (var value in renderedRow.Values.OrderBy(static value => value.Key, StringComparer.OrdinalIgnoreCase))
                {
                    rows.Add(["row", grid.GridId, renderedRow.RowKey, value.Key, value.Value]);
                }
            }
        }

        return rows;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> BuildReportingRunGridDataDictionaryArtifactRows(
        IReadOnlyList<ReportWriterGridRenderDto> grids)
    {
        if (grids.Count == 0)
        {
            return [];
        }

        var rows = new List<KeyValuePair<string, string>>();
        for (var gridIndex = 0; gridIndex < grids.Count; gridIndex++)
        {
            var grid = grids[gridIndex];
            var dictionary = ResolveReportWriterGridDataDictionary(grid);
            var prefix = $"renderedReportWriterGrids[{gridIndex}].dataDictionary";
            rows.Add(new($"{prefix}.fieldCount", dictionary.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));

            for (var fieldIndex = 0; fieldIndex < dictionary.Count; fieldIndex++)
            {
                var field = dictionary[fieldIndex];
                var fieldPrefix = $"{prefix}[{fieldIndex}]";
                rows.Add(new($"{fieldPrefix}.gridId", grid.GridId));
                rows.Add(new($"{fieldPrefix}.key", field.Key));
                rows.Add(new($"{fieldPrefix}.label", field.Label));
                rows.Add(new($"{fieldPrefix}.role", field.Role));
                rows.Add(new($"{fieldPrefix}.sourceField", field.SourceField));
                rows.Add(new($"{fieldPrefix}.dataType", field.DataType));
                rows.Add(new($"{fieldPrefix}.isGenerated", field.IsGenerated ? "true" : "false"));
                rows.Add(new($"{fieldPrefix}.description", field.Description));
            }
        }

        return rows;
    }

    private static IReadOnlyList<KeyValuePair<string, string>> BuildReportingRunGridValidationArtifactRows(
        IReadOnlyList<ReportWriterGridRenderDto> grids)
    {
        if (grids.Count == 0)
        {
            return [];
        }

        var rows = new List<KeyValuePair<string, string>>();
        for (var gridIndex = 0; gridIndex < grids.Count; gridIndex++)
        {
            var grid = grids[gridIndex];
            var checks = ReportWriterGridValidation.ResolveChecks(grid);
            var prefix = $"renderedReportWriterGrids[{gridIndex}].validationChecks";
            rows.Add(new($"{prefix}.checkCount", checks.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));

            for (var checkIndex = 0; checkIndex < checks.Count; checkIndex++)
            {
                var check = checks[checkIndex];
                var checkPrefix = $"{prefix}[{checkIndex}]";
                rows.Add(new($"{checkPrefix}.gridId", grid.GridId));
                rows.Add(new($"{checkPrefix}.checkId", check.CheckId));
                rows.Add(new($"{checkPrefix}.status", check.Status));
                rows.Add(new($"{checkPrefix}.detail", check.Detail));
            }
        }

        return rows;
    }

    private static IReadOnlyList<IReadOnlyList<object?>> BuildReportingRunGridDataDictionaryWorksheetRows(
        IReadOnlyList<ReportWriterGridRenderDto> grids)
    {
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var grid in grids)
        {
            foreach (var field in ResolveReportWriterGridDataDictionary(grid))
            {
                rows.Add([
                    grid.GridId,
                    field.Key,
                    field.Label,
                    field.Role,
                    field.SourceField,
                    field.DataType,
                    field.IsGenerated ? "true" : "false",
                    field.Description
                ]);
            }
        }

        return rows;
    }

    private static IReadOnlyList<IReadOnlyList<object?>> BuildReportingRunGridValidationWorksheetRows(
        IReadOnlyList<ReportWriterGridRenderDto> grids)
    {
        var rows = new List<IReadOnlyList<object?>>();
        foreach (var grid in grids)
        {
            foreach (var check in ReportWriterGridValidation.ResolveChecks(grid))
            {
                rows.Add([
                    grid.GridId,
                    check.CheckId,
                    check.Status,
                    check.Detail
                ]);
            }
        }

        return rows;
    }

    private static IReadOnlyList<ReportWriterGridDataDictionaryFieldDto> ResolveReportWriterGridDataDictionary(
        ReportWriterGridRenderDto grid) =>
        grid.DataDictionary is { Count: > 0 }
            ? grid.DataDictionary
            : grid.Columns.Select(column => BuildReportWriterGridDataDictionaryField(grid, column)).ToArray();

    public static ReportWriterGridRenderDto EnrichReportWriterGridRender(ReportWriterGridRenderDto grid) =>
        grid with
        {
            DataDictionary = ResolveReportWriterGridDataDictionary(grid),
            ValidationChecks = ReportWriterGridValidation.ResolveChecks(grid)
        };

    private static ReportWriterGridDataDictionaryFieldDto BuildReportWriterGridDataDictionaryField(
        ReportWriterGridRenderDto grid,
        ReportWriterGridColumnDto column)
    {
        var sourceFields = grid.Lineage?.SourceFields ?? [];
        var sourceField = ResolveReportWriterGridSourceField(grid, column);
        var isFormula = string.Equals(column.Role, "formula", StringComparison.OrdinalIgnoreCase);
        var isGenerated = isFormula
            || string.IsNullOrWhiteSpace(sourceField)
            || !sourceFields.Contains(sourceField, StringComparer.OrdinalIgnoreCase);
        var dataType = InferReportWriterGridDataType(grid, column.Key);
        return new ReportWriterGridDataDictionaryFieldDto(
            column.Key,
            column.Label,
            column.Role,
            isGenerated ? "" : sourceField,
            dataType,
            isGenerated,
            isGenerated
                ? $"{column.Label} is generated by the retained report-writer grid as a {column.Role} column."
                : $"{column.Label} maps to source field {sourceField} and exports as {dataType}.");
    }

    private static string ResolveReportWriterGridSourceField(
        ReportWriterGridRenderDto grid,
        ReportWriterGridColumnDto column)
    {
        if (grid.Lineage?.Metrics.FirstOrDefault(metric =>
                string.Equals(metric.Name, column.Key, StringComparison.OrdinalIgnoreCase)) is { } metric)
        {
            return metric.SourceField;
        }

        if (grid.Lineage?.Formulas.FirstOrDefault(formula =>
                string.Equals(formula.Name, column.Key, StringComparison.OrdinalIgnoreCase)) is { } formula)
        {
            return string.Join(";", formula.SourceFields);
        }

        return grid.Lineage?.SourceFields.FirstOrDefault(field =>
            string.Equals(field, column.Key, StringComparison.OrdinalIgnoreCase)) ?? column.Key;
    }

    private static string InferReportWriterGridDataType(ReportWriterGridRenderDto grid, string columnKey)
    {
        var values = grid.Rows
            .Select(row => row.Values.TryGetValue(columnKey, out var value) ? value : null)
            .Where(static value => !string.IsNullOrWhiteSpace(value))
            .Take(25)
            .ToArray();

        return values.Length > 0 && values.All(static value =>
            decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out _))
                ? "decimal"
                : "string";
    }

    public static IReadOnlyList<WorkstationGeneratedReportWriterGridPayload> ProjectGeneratedReportWriterGrids(
        System.Collections.Immutable.ImmutableArray<ReportingRunReportWriterGridArtifact> grids,
        System.Collections.Immutable.ImmutableArray<ReportWriterGridRenderDto> renderedGrids)
    {
        if (grids.IsDefaultOrEmpty)
        {
            return [];
        }

        return grids
            .Select(grid =>
            {
                var validation = ReportWriterGridValidation.Summarize(grid.GridId, renderedGrids);
                return new WorkstationGeneratedReportWriterGridPayload(
                    grid.GridId,
                    grid.Title,
                    grid.Kind,
                    grid.Artifact,
                    grid.DimensionCount,
                    grid.MetricCount,
                    grid.FormulaCount,
                    validation.Summary,
                    validation.Passed,
                    validation.Warning,
                    validation.Failed);
            })
            .ToArray();
    }

    // Lineage is a non-nullable reference, so only
    // populated snapshot/checkpoint ids prove a section's retained lineage binding.
    public static int CountLineageLinkedSections(
        System.Collections.Immutable.ImmutableArray<ReportingSectionManifest> sections) =>
        sections.IsDefaultOrEmpty ? 0 : sections.Count(static section =>
            !string.IsNullOrWhiteSpace(section.DatasetSnapshotId) && !string.IsNullOrWhiteSpace(section.ReconciliationCheckpointId));
}
