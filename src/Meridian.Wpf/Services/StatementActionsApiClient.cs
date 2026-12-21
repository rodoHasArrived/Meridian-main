using System.Text.Json;
using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

internal sealed record StatementUpload(
    string FileName, byte[] Content, Guid AccountId, string ExternalAccountId,
    string Institution, string SourceKind, DateOnly Start, DateOnly End,
    string? MappingProfileId, string? StatementSelector, string? RetryReviewId);

/// <summary>Desktop transport for the same authenticated, reviewed submissions used by the browser.</summary>
public sealed class StatementActionsApiClient(ApiClientService api)
{
    internal Task<StatementImportAccountDto[]> AccountsAsync(CancellationToken ct) =>
        ReadAsync<StatementImportAccountDto[]>(UiApiRoutes.ReconciliationStatementImportAccounts, ct);

    internal Task<StatementMappingProfileDto[]> ProfilesAsync(CancellationToken ct) =>
        ReadAsync<StatementMappingProfileDto[]>(UiApiRoutes.ReconciliationStatementMappingProfiles, ct);

    internal Task<StatementImportReviewRowsPageDto> MoreRowsAsync(string reviewId, int offset, CancellationToken ct) =>
        ReadAsync<StatementImportReviewRowsPageDto>(UiApiRoutes.WithParam(
            UiApiRoutes.ReconciliationStatementImportReviewRows, "reviewId", reviewId) + $"?offset={offset}&limit=100", ct);

    internal Task<StatementImportRowOutcomesPageDto> MoreOutcomesAsync(string reviewId, int offset, CancellationToken ct) =>
        ReadAsync<StatementImportRowOutcomesPageDto>(UiApiRoutes.WithParam(
            UiApiRoutes.ReconciliationStatementImportReviewOutcomes, "reviewId", reviewId) + $"?offset={offset}&limit=100", ct);

    internal async Task<StatementImportPreviewDto> PreviewAsync(StatementUpload upload, CancellationToken ct)
    {
        using var form = CreateForm(upload);
        return Require(await api.PostMultipartWithResponseAsync<StatementImportPreviewDto>(
            UiApiRoutes.ReconciliationStatementImportPreview, form, ct).ConfigureAwait(false));
    }

    internal async Task<StatementImportCommitResultDto> CommitAsync(
        StatementUpload upload, string reviewId, StatementImportRowDispositionDto[] decisions,
        string? quarantineToken, CancellationToken ct)
    {
        using var form = CreateForm(upload);
        form.Add(new StringContent(reviewId), "reviewId");
        if (decisions.Length != 0)
            form.Add(new StringContent(JsonSerializer.Serialize(decisions, JsonSerializerOptions.Web)), "rowDispositions");
        if (!string.IsNullOrWhiteSpace(quarantineToken))
            form.Add(new StringContent(quarantineToken), "quarantineToken");
        return Require(await api.PostMultipartWithResponseAsync<StatementImportCommitResultDto>(
            UiApiRoutes.ReconciliationStatementImportCommit, form, ct).ConfigureAwait(false));
    }

    internal Task<StatementPublicationRun[]> PublicationsAsync(Guid account, int offset, CancellationToken ct) =>
        ReadAsync<StatementPublicationRun[]>(UiApiRoutes.WithParam(UiApiRoutes.WorkstationBankStatementPublications,
            "accountId", account.ToString("D")) + FormattableString.Invariant($"?offset={offset}&limit=10"), ct);

    internal async Task<StatementPublicationRun> RetryPublicationAsync(StatementPublicationRun run, string reason, CancellationToken ct) =>
        Require(await api.PostWithResponseAsync<StatementPublicationRun>(UiApiRoutes.WithParam(
            UiApiRoutes.WithParam(UiApiRoutes.WorkstationBankStatementRetry, "accountId", run.AccountId.ToString("D")),
            "runId", run.RunId.ToString("D")), new RetryStatementPublicationRequest(run.Version, reason), ct)
            .ConfigureAwait(false));

    internal async Task<StatementReconciliationReportWorkflowDto> ResumeBankReportAsync(
        string workflowId, string selectedRunId, CancellationToken ct)
    {
        StatementReconciliationReportWorkflowDto Verify(StatementReconciliationReportWorkflowDto response) =>
            response.WorkflowId == workflowId && !string.IsNullOrWhiteSpace(response.StatementRunId)
                ? response
                : throw new InvalidOperationException("The statement workflow could not be verified. Refresh statements.");

        var latest = Verify(await ReadAsync<StatementReconciliationReportWorkflowDto>(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementReconciliationReportById, "workflowId", workflowId), ct)
            .ConfigureAwait(false));
        if (latest.StatementRunId != selectedRunId)
            return latest;
        return Verify(Require(await api.PostWithResponseAsync<StatementReconciliationReportWorkflowDto>(
            UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementReconciliationReportResume, "workflowId", workflowId),
            new { }, ct).ConfigureAwait(false)));
    }

    internal async Task<StatementRunDto> ReconcileAsync(string runId, CancellationToken ct) =>
        Require(await api.PostWithResponseAsync<StatementRunDto>(UiApiRoutes.WithParam(
            UiApiRoutes.ReconciliationStatementRunReconcile, "runId", runId),
            new StatementRunReconcileRequestDto(Reason: "Operator requested matching from Fund Ledger.", Force: true), ct)
            .ConfigureAwait(false));

    internal Task<StatementManualMatchWorkspaceDto> CandidatesAsync(string runId, CancellationToken ct) =>
        ReadAsync<StatementManualMatchWorkspaceDto>(MatchRoute(runId), ct);

    internal async Task<StatementManualMatchWorkspaceDto> MatchAsync(
        string runId, StatementManualMatchRequestDto request, CancellationToken ct) =>
        Require(await api.PostWithResponseAsync<StatementManualMatchWorkspaceDto>(
            MatchRoute(runId), request, ct).ConfigureAwait(false));

    private static string MatchRoute(string runId) =>
        UiApiRoutes.WithParam(UiApiRoutes.ReconciliationStatementRunManualMatch, "runId", runId);

    private async Task<T> ReadAsync<T>(string route, CancellationToken ct) where T : class =>
        Require(await api.GetWithResponseAsync<T>(route, ct).ConfigureAwait(false));

    private static MultipartFormDataContent CreateForm(StatementUpload upload)
    {
        var form = new MultipartFormDataContent
        {
            { new ByteArrayContent(upload.Content), "file", upload.FileName },
            { new StringContent(upload.AccountId.ToString("D")), "fundAccountId" },
            { new StringContent(upload.ExternalAccountId), "externalAccountId" },
            { new StringContent(upload.Institution), "sourceInstitution" },
            { new StringContent(upload.SourceKind), "sourceKind" },
            { new StringContent(upload.Start.ToString("O", CultureInfo.InvariantCulture)), "periodStart" },
            { new StringContent(upload.End.ToString("O", CultureInfo.InvariantCulture)), "periodEnd" }
        };
        if (!string.IsNullOrWhiteSpace(upload.MappingProfileId))
            form.Add(new StringContent(upload.MappingProfileId), "mappingProfileId");
        if (!string.IsNullOrWhiteSpace(upload.StatementSelector))
            form.Add(new StringContent(upload.StatementSelector), "statementSelector");
        if (!string.IsNullOrWhiteSpace(upload.RetryReviewId))
            form.Add(new StringContent(upload.RetryReviewId), "retryReviewId");
        return form;
    }

    private static T Require<T>(ApiResponse<T> response) where T : class
    {
        if (response.Success && response.Data is not null)
            return response.Data;
        throw new InvalidOperationException(response.StatusCode switch
        {
            401 or 403 => "Check your signed-in permissions and account access.",
            404 => "The selected review or run is unavailable. Refresh the list.",
            409 => "The source, mapping or selected breaks changed. Refresh and review the selection again.",
            400 or 422 => "Check the source, scope, dates, mapping or selected rows before retrying.",
            _ => "The workstation could not confirm the request. Check retained results before retrying."
        });
    }
}
