using Meridian.Contracts.Workstation;
using Meridian.Reporting;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.Ui.Shared.Services;

internal sealed record PreparedScheduleRun(
    ReportingOutputManifest Manifest, CertifiedReportingRunContext? Certification, ReportingRunReadinessDto Readiness);

/// <summary>Builds an assessed run or recovers its certified manifest before the governance handoff.</summary>
internal sealed class ReportingSchedulePreparation(
    IReportingOrchestrationService orchestrationService,
    GovernedReportingTemplateCatalog? governedTemplateCatalog,
    ReportWriterDatasetSourceService? datasetSourceService,
    ReportingRunReadinessService? readinessService,
    ReportingRunCertificationService? certificationService)
{
    internal async Task<PreparedScheduleRun> PrepareAsync(
        ReportingScheduleRecordDto schedule, ReportingRunParametersDto? scheduledParameters,
        ReportAccessQueryContext effectiveAccessContext, string actor, string reason,
        DateTimeOffset requestedAtUtc, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var runRequest = new ReportingRunRequestDto(
            schedule.TemplateId,
            schedule.NextAsOfDate,
            schedule.MaxRetries,
            schedule.ScheduleId,
            actor,
            schedule.DatasetRows,
            schedule.DatasetSourceId,
            RetryReason: reason,
            AllowRestatement: false,
            Template: schedule.Template,
            Parameters: scheduledParameters);
        var readiness = readinessService is null
            ? throw new InvalidOperationException("Server reporting readiness is unavailable; scheduled execution is blocked.")
            : await readinessService.AssessAsync(runRequest, effectiveAccessContext, ct).ConfigureAwait(false);
        var accessPolicy = schedule.AccessPolicySnapshot;
        CertifiedReportingRunContext? certified = null;
        if (effectiveAccessContext.RequireBoundScope)
        {
            var template = (governedTemplateCatalog
                            ?? throw new InvalidOperationException("The governed reporting template catalog is unavailable."))
                .Get(readiness.ResolvedTemplate, effectiveAccessContext);
            template = template with { AccessPolicy = schedule.AccessPolicySnapshot };
            certified = await (certificationService
                               ?? throw new InvalidOperationException("Reporting snapshot certification is unavailable; scheduled execution is blocked."))
                .CertifyAsync(template, readiness, effectiveAccessContext, ct)
                .ConfigureAwait(false);
        }

        var effectiveReadiness = certified?.Readiness ?? readiness;
        var isFinal = effectiveReadiness.ResolvedParameters.Finality == ReportingFinalityDto.Final;
        if (!effectiveReadiness.CanGenerateDraft || isFinal && !effectiveReadiness.CanGenerateFinal)
        {
            throw new ReportingRunReadinessBlockedException(effectiveReadiness);
        }

        var (datasetRows, datasetWarning) = certified is null
            ? ResolveDatasetRows(schedule, effectiveAccessContext)
            : (certified.DatasetRows, null);
        var datasetSourceEvidence = certified is null
            ? ResolveDatasetSourceEvidence(schedule, effectiveAccessContext)
            : new DatasetSourceEvidence(
                certified.AuthoritativeSource.SourceId,
                certified.AuthoritativeSource.SourceKind);
        var contract = new ReportingJobContract(
            effectiveAccessContext.RequireBoundScope
                ? $"{effectiveAccessContext.TenantId}-{effectiveAccessContext.CompanyId}-{schedule.ScheduleId}"
                : schedule.ScheduleId,
            schedule.TemplateId,
            schedule.NextAsOfDate,
            ReportingRunTrigger.Scheduled,
            schedule.MaxRetries,
            actor,
            requestedAtUtc,
            schedule.CronExpression,
            schedule.ScheduleId,
            datasetRows,
            datasetSourceEvidence.SourceId,
            datasetSourceEvidence.Label,
            BrandingThemeId: ResolveBrandingThemeId(schedule),
            BrandingTheme: schedule.BrandingThemeOverride,
            AccessPolicy: accessPolicy,
            RetryReason: reason,
            ResolvedTemplate: effectiveReadiness.ResolvedTemplate,
            ResolvedParameters: effectiveReadiness.ResolvedParameters,
            Readiness: effectiveReadiness,
            OperationalScope: certified?.OperationalScope,
            ImmutableAccessScope: certified?.AccessScope,
            CertifiedSnapshot: certified?.Snapshot,
            AuthoritativeSource: certified?.AuthoritativeSource)
        {
            DatasetWarning = datasetWarning
        };
        var manifest = certified is null
            ? await orchestrationService.ExecuteAsync(contract, ct).ConfigureAwait(false)
            : ResolveReusableScheduledManifest(contract, certified)
              ?? await orchestrationService.ExecuteAsync(contract, ct).ConfigureAwait(false);
        if (manifest is { Status: ReportingRunStatus.Failed, FailureCode: ReportWriterMetricValidationException.FailureCode })
        {
            throw new ReportWriterMetricValidationException(manifest.FailureReason ?? "A metric source field is absent from the dataset.");
        }
        return new PreparedScheduleRun(manifest, certified, effectiveReadiness);
    }

    private ReportingOutputManifest? ResolveReusableScheduledManifest(
        ReportingJobContract contract,
        CertifiedReportingRunContext certified)
    {
        var runSeriesId = $"{contract.JobId}-{contract.AsOfDate:yyyyMMdd}";
        ReportingOutputManifest? reusable = null;
        const int maximumProbeCount = 10_000;
        for (var ordinal = 1; ordinal <= maximumProbeCount; ordinal++)
        {
            var runId = ordinal == 1 ? runSeriesId : $"{runSeriesId}-v{ordinal}";
            var existing = orchestrationService.GetManifest(certified.OperationalScope.TenantId, runId);
            if (existing is null)
            {
                return reusable;
            }

            if (IsReusableScheduledManifest(existing, contract, certified))
            {
                ReportingCertifiedManifestValidation.Validate(existing);
                reusable = existing;
            }
        }

        throw new InvalidDataException(
            $"Scheduled reporting series '{runSeriesId}' exceeds the safe restart-idempotency probe limit.");
    }

    internal static bool MatchesScheduleDefinition(ReportingOutputManifest existing, ReportingJobContract contract) =>
        existing.Trigger == ReportingRunTrigger.Scheduled
        && existing.AsOfDate == contract.AsOfDate
        && existing.TemplateId == contract.TemplateId
        && existing.ResolvedTemplate == contract.ResolvedTemplate
        && existing.ScheduleId == contract.ScheduleId
        && existing.BrandingThemeId == contract.BrandingThemeId
        && existing.BrandingTheme == contract.BrandingTheme
        && existing.ResolvedParameters is { } retained
        && contract.ResolvedParameters is { } requested
        && ReportingCanonicalParameterSerializer.Serialize(retained) == ReportingCanonicalParameterSerializer.Serialize(requested);

    private static bool IsReusableScheduledManifest(
        ReportingOutputManifest existing,
        ReportingJobContract contract,
        CertifiedReportingRunContext certified) =>
        (existing.Status == ReportingRunStatus.Draft
            || existing is { Status: ReportingRunStatus.Failed, FailureCode: ReportWriterMetricValidationException.FailureCode })
            && MatchesScheduleDefinition(existing, contract)
            && existing.OperationalScope is not null
            && existing.ImmutableAccessScope is not null
            && existing.CertifiedSnapshot is not null
            && existing.AuthoritativeSource is not null
            && string.Equals(existing.OperationalScope.TenantId, certified.OperationalScope.TenantId, StringComparison.Ordinal)
            && string.Equals(existing.OperationalScope.CompanyId, certified.OperationalScope.CompanyId, StringComparison.Ordinal)
            && string.Equals(existing.ImmutableAccessScope.PolicyHash, certified.AccessScope.PolicyHash, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.CertifiedSnapshot.SnapshotId, certified.Snapshot.SnapshotId, StringComparison.Ordinal)
            && string.Equals(existing.CertifiedSnapshot.SnapshotHash, certified.Snapshot.SnapshotHash, StringComparison.OrdinalIgnoreCase)
            && string.Equals(existing.AuthoritativeSource.CheckpointId, certified.AuthoritativeSource.CheckpointId, StringComparison.Ordinal)
            && string.Equals(existing.AuthoritativeSource.CheckpointHash, certified.AuthoritativeSource.CheckpointHash, StringComparison.OrdinalIgnoreCase);

    private (IReadOnlyList<IReadOnlyDictionary<string, string>>? Rows, string? Warning) ResolveDatasetRows(
        ReportingScheduleRecordDto schedule,
        ReportAccessQueryContext? accessContext)
    {
        if (schedule.DatasetRows is { Count: > 0 })
        {
            return (schedule.DatasetRows, null);
        }

        var template = governedTemplateCatalog?.Get(schedule.TemplateId, accessContext);
        if (datasetSourceService is null || template?.ReportWriterGrids is not { Count: > 0 })
        {
            return (schedule.DatasetRows, null);
        }

        var dataset = datasetSourceService.ResolveDataset(
            schedule.DatasetSourceId,
            accessContext);
        return (dataset.Rows.Count == 0 ? schedule.DatasetRows : dataset.Rows, dataset.LimitWarning);
    }

    private DatasetSourceEvidence ResolveDatasetSourceEvidence(
        ReportingScheduleRecordDto schedule,
        ReportAccessQueryContext? accessContext)
    {
        var template = governedTemplateCatalog?.Get(schedule.TemplateId, accessContext);
        if (template?.ReportWriterGrids is not { Count: > 0 })
        {
            return new DatasetSourceEvidence(null, null);
        }

        if (schedule.DatasetRows is { Count: > 0 })
        {
            return new DatasetSourceEvidence("custom-schedule-dataset", "Custom schedule dataset");
        }

        if (datasetSourceService is null)
        {
            return new DatasetSourceEvidence(null, null);
        }

        var sourceId = string.IsNullOrWhiteSpace(schedule.DatasetSourceId)
            ? "retained-reporting-rows"
            : schedule.DatasetSourceId.Trim();
        return new DatasetSourceEvidence(
            sourceId,
            ReportWriterDatasetSourceService.GetKnownDatasetSourceLabel(sourceId) ?? sourceId);
    }

    private sealed record DatasetSourceEvidence(string? SourceId, string? Label);

    private static string? ResolveBrandingThemeId(ReportingScheduleRecordDto schedule) =>
        NormalizeOptional(schedule.BrandingThemeOverride?.ThemeId) ?? NormalizeOptional(schedule.BrandingThemeId);
}
