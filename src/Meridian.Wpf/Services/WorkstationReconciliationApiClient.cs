using System.Net;
using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Contracts.Operations;
using Meridian.Ui.Services;
using Meridian.Contracts.Reconciliation;
using Meridian.Strategies.Services;

namespace Meridian.Wpf.Services;

public sealed record WorkstationReconciliationActionResult(
    bool Success,
    string? ErrorMessage,
    ReconciliationBreakQueueItem? Item)
{
    public VerifiedOperationOutcome? Outcome { get; init; }

    /// <summary>
    /// Operator-facing terminal status that supplements a successful result when the verified
    /// outcome contains warnings. This is separate from <see cref="ErrorMessage"/> because a
    /// completed-with-warnings action still satisfied enough postconditions to refresh its item.
    /// </summary>
    public string? OperatorMessage { get; init; }

    public bool CompletedWithWarnings =>
        Outcome?.State == OperationTerminalState.CompletedWithWarnings;
}

/// <summary>
/// Defines reconciliation queue, statement-run, case, detail, and operator-action calls for the desktop workstation.
/// </summary>
public interface IWorkstationReconciliationApiClient
{
    Task<ReconciliationCalibrationSummaryDto?> GetCalibrationSummaryAsync(CancellationToken ct = default);

    /// <summary>
    /// The shared calibration summary for one fund profile, so the desktop shows the server's auto-match
    /// measurement for that fund rather than computing its own (reconciliation-011).
    /// </summary>
    Task<ReconciliationCalibrationSummaryDto?> GetCalibrationSummaryAsync(string? fundProfileId, CancellationToken ct = default)
        => GetCalibrationSummaryAsync(ct);

    /// <summary>
    /// Returns the break queue, or <see langword="null"/> when the workstation API call failed —
    /// callers that surface queue state must not render an outage as an empty queue.
    /// </summary>
    Task<IReadOnlyList<ReconciliationBreakQueueItem>?> GetBreakQueueAsync(CancellationToken ct = default);

    Task<ReconciliationBreakQueueItem?> GetCaseAsync(string breakId, CancellationToken ct = default)
        => Task.FromResult<ReconciliationBreakQueueItem?>(null);

    Task<IReadOnlyList<StatementRunSummaryDto>> GetStatementRunsAsync(CancellationToken ct = default);

    Task<StatementRunSummaryDto?> GetStatementRunAsync(string runId, CancellationToken ct = default);

    Task<IReadOnlyList<StatementRunExceptionDto>> GetStatementExceptionsAsync(CancellationToken ct = default);

    Task<IReadOnlyList<StatementBreakDto>> GetOpenStatementBreaksAsync(CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationCaseSummaryDto>> GetOpenReconciliationCasesAsync(CancellationToken ct = default);

    Task<IReadOnlyList<ReconciliationQueueAccountStatusDto>> GetReconciliationQueueStatusAsync(CancellationToken ct = default);

    Task<ReconciliationRunDetail?> GetLatestRunDetailAsync(string runId, CancellationToken ct = default);

    Task<ReconciliationRunDetail?> GetRunDetailAsync(string reconciliationRunId, CancellationToken ct = default);

    Task<WorkstationReconciliationActionResult> ReviewBreakAsync(
        string breakId,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct = default);

    Task<WorkstationReconciliationActionResult> ResolveBreakAsync(
        string breakId,
        ResolveReconciliationBreakRequest request,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the governed root-cause and resolution-code taxonomy, or <see langword="null"/> when the
    /// server did not supply one. Resolve stays unavailable without it.
    /// </summary>
    Task<ReconciliationTaxonomySnapshot?> GetCaseTaxonomyAsync(CancellationToken ct = default);

    /// <summary>Posts a governed casework command to the dedicated route for its action.</summary>
    Task<WorkstationReconciliationActionResult> ApplyCaseworkAsync(
        string breakId,
        string routeTemplate,
        ReconciliationCaseworkCommand command,
        CancellationToken ct = default);

    /// <summary>Returns the case's retained audit history, or <see langword="null"/> when the case has none.</summary>
    Task<IReadOnlyList<ReconciliationBreakQueueAuditEvent>?> GetAuditHistoryAsync(string breakId, CancellationToken ct = default);
}

/// <summary>
/// Adapts shared reconciliation queries and operator actions for desktop queue and detail views.
/// </summary>
public sealed class WorkstationReconciliationApiClient : IWorkstationReconciliationApiClient
{
    private readonly Meridian.Ui.Services.ApiClientService _apiClient;

    public WorkstationReconciliationApiClient(Meridian.Ui.Services.ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
    }

    public Task<ReconciliationCalibrationSummaryDto?> GetCalibrationSummaryAsync(CancellationToken ct = default)
        => GetCalibrationSummaryAsync(null, ct);

    public async Task<ReconciliationCalibrationSummaryDto?> GetCalibrationSummaryAsync(string? fundProfileId, CancellationToken ct = default)
        => DataOrThrow(
            await _apiClient.GetWithResponseAsync<ReconciliationCalibrationSummaryDto>(
                string.IsNullOrWhiteSpace(fundProfileId)
                    ? UiApiRoutes.ReconciliationCalibrationSummary
                    : $"{UiApiRoutes.ReconciliationCalibrationSummary}?fundProfileId={Uri.EscapeDataString(fundProfileId.Trim())}",
                ct).ConfigureAwait(false),
            "Get reconciliation calibration summary");

    public async Task<IReadOnlyList<ReconciliationBreakQueueItem>?> GetBreakQueueAsync(CancellationToken ct = default)
        => DataOrThrow(
            await _apiClient.GetWithResponseAsync<List<ReconciliationBreakQueueItem>>(
                UiApiRoutes.ReconciliationBreakQueue,
                ct).ConfigureAwait(false),
            "Get reconciliation break queue");

    public async Task<ReconciliationBreakQueueItem?> GetCaseAsync(string breakId, CancellationToken ct = default)
    {
        var route = UiApiRoutes.WithParam(UiApiRoutes.ReconciliationBreakQueueById, "breakId", breakId);
        var response = await _apiClient.GetWithResponseAsync<ReconciliationBreakQueueItem>(route, ct).ConfigureAwait(false);
        return DataOrNotFoundOrThrow(response, "Get reconciliation case");
    }

    public async Task<IReadOnlyList<StatementRunSummaryDto>> GetStatementRunsAsync(CancellationToken ct = default)
        => (await _apiClient.GetWithResponseAsync<List<StatementRunSummaryDto>>(Meridian.Contracts.Api.UiApiRoutes.ReconciliationStatementRuns, ct).ConfigureAwait(false)).DataOrLoggedNull("Get statement runs") ?? [];

    public async Task<StatementRunSummaryDto?> GetStatementRunAsync(string runId, CancellationToken ct = default)
        => (await _apiClient.GetWithResponseAsync<StatementRunSummaryDto>(
            Meridian.Contracts.Api.UiApiRoutes.WithParam(Meridian.Contracts.Api.UiApiRoutes.ReconciliationStatementRunById, "runId", runId),
            ct).ConfigureAwait(false)).DataOrLoggedNull("Get statement run");

    public async Task<IReadOnlyList<StatementRunExceptionDto>> GetStatementExceptionsAsync(CancellationToken ct = default)
        => (await _apiClient.GetWithResponseAsync<List<StatementRunExceptionDto>>(Meridian.Contracts.Api.UiApiRoutes.ReconciliationStatementExceptions, ct).ConfigureAwait(false)).DataOrLoggedNull("Get statement exceptions") ?? [];

    public async Task<IReadOnlyList<StatementBreakDto>> GetOpenStatementBreaksAsync(CancellationToken ct = default)
        => (await _apiClient.GetWithResponseAsync<List<StatementBreakDto>>(Meridian.Contracts.Api.UiApiRoutes.ReconciliationStatementBreaks, ct).ConfigureAwait(false)).DataOrLoggedNull("Get open statement breaks") ?? [];

    public async Task<IReadOnlyList<ReconciliationCaseSummaryDto>> GetOpenReconciliationCasesAsync(CancellationToken ct = default)
        => (await _apiClient.GetWithResponseAsync<List<ReconciliationCaseSummaryDto>>(Meridian.Contracts.Api.UiApiRoutes.ReconciliationOpenCases, ct).ConfigureAwait(false)).DataOrLoggedNull("Get open reconciliation cases") ?? [];

    public async Task<IReadOnlyList<ReconciliationQueueAccountStatusDto>> GetReconciliationQueueStatusAsync(CancellationToken ct = default)
        => (await _apiClient.GetWithResponseAsync<List<ReconciliationQueueAccountStatusDto>>(Meridian.Contracts.Api.UiApiRoutes.ReconciliationQueueStatus, ct).ConfigureAwait(false)).DataOrLoggedNull("Get reconciliation queue status") ?? [];

    public async Task<ReconciliationRunDetail?> GetLatestRunDetailAsync(string runId, CancellationToken ct = default)
    {
        var route = UiApiRoutes.WithParam(UiApiRoutes.RunsReconciliation, "runId", runId);
        var response = await _apiClient
            .GetWithResponseAsync<ReconciliationRunDetail>(route, ct)
            .ConfigureAwait(false);
        return DataOrNotFoundOrThrow(response, "Get latest run reconciliation");
    }

    public async Task<ReconciliationRunDetail?> GetRunDetailAsync(string reconciliationRunId, CancellationToken ct = default)
    {
        var route = UiApiRoutes.WithParam(
            UiApiRoutes.ReconciliationRunById,
            "reconciliationRunId",
            reconciliationRunId);
        var response = await _apiClient
            .GetWithResponseAsync<ReconciliationRunDetail>(route, ct)
            .ConfigureAwait(false);
        return DataOrNotFoundOrThrow(response, "Get reconciliation run");
    }

    public async Task<WorkstationReconciliationActionResult> ReviewBreakAsync(
        string breakId,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct = default)
    {
        return await ReviewBreakCoreAsync(breakId, request, ct).ConfigureAwait(false);
    }

    public async Task<WorkstationReconciliationActionResult> ResolveBreakAsync(
        string breakId,
        ResolveReconciliationBreakRequest request,
        CancellationToken ct = default)
    {
        return await ResolveBreakCoreAsync(breakId, request, ct).ConfigureAwait(false);
    }

    public Task<ReconciliationTaxonomySnapshot?> GetCaseTaxonomyAsync(CancellationToken ct = default)
        => _apiClient.UiApi.GetReconciliationCaseTaxonomyAsync(ct);

    public Task<WorkstationReconciliationActionResult> ApplyCaseworkAsync(
        string breakId,
        string routeTemplate,
        ReconciliationCaseworkCommand command,
        CancellationToken ct = default)
        => ToActionResultAsync(_apiClient.UiApi.ApplyReconciliationCaseworkAsync(breakId, routeTemplate, command, ct));

    public async Task<IReadOnlyList<ReconciliationBreakQueueAuditEvent>?> GetAuditHistoryAsync(string breakId, CancellationToken ct = default)
    {
        var route = Meridian.Contracts.Api.UiApiRoutes.WithParam(
            Meridian.Contracts.Api.UiApiRoutes.ReconciliationBreakAudit, "breakId", breakId);
        var response = await _apiClient
            .GetWithResponseAsync<List<ReconciliationBreakQueueAuditEvent>>(route, ct)
            .ConfigureAwait(false);
        return DataOrNotFoundOrThrow(response, "Get reconciliation case audit history");
    }

    private Task<WorkstationReconciliationActionResult> ReviewBreakCoreAsync(
        string breakId,
        ReviewReconciliationBreakRequest request,
        CancellationToken ct = default)
        => ToActionResultAsync(_apiClient.UiApi.ReviewReconciliationBreakAsync(breakId, request, ct));

    private Task<WorkstationReconciliationActionResult> ResolveBreakCoreAsync(
        string breakId,
        ResolveReconciliationBreakRequest request,
        CancellationToken ct = default)
        => ToActionResultAsync(_apiClient.UiApi.ResolveReconciliationBreakAsync(breakId, request, ct));

    private static async Task<WorkstationReconciliationActionResult> ToActionResultAsync(
        Task<Meridian.Contracts.Api.ApiResponse<ReconciliationCaseworkOperationResult>> responseTask)
        => ToActionResult(await responseTask.ConfigureAwait(false));

    internal static WorkstationReconciliationActionResult ToActionResult(
        Meridian.Contracts.Api.ApiResponse<ReconciliationCaseworkOperationResult> response)
    {
        if (!response.Success || response.Data is null)
        {
            return new WorkstationReconciliationActionResult(false, response.ErrorMessage, null);
        }

        var operation = response.Data;
        var succeeded = operation.Outcome.State is
            OperationTerminalState.Succeeded or OperationTerminalState.CompletedWithWarnings;
        var failureMessage = operation.Error
            ?? operation.Outcome.Issues.FirstOrDefault()?.Message
            ?? $"Reconciliation operation ended in {operation.Outcome.State}.";
        return new WorkstationReconciliationActionResult(
            succeeded,
            succeeded ? null : failureMessage,
            operation.Item)
        {
            Outcome = operation.Outcome,
            OperatorMessage = succeeded
                ? BuildOutcomeOperatorMessage(operation.Outcome)
                : failureMessage
        };
    }

    private static T? DataOrNotFoundOrThrow<T>(ApiResponse<T> response, string operation)
        where T : class
    {
        if (response.Success)
        {
            return response.Data
                ?? throw new HttpRequestException($"{operation} returned a successful response without data.");
        }

        if (response.StatusCode == (int)HttpStatusCode.NotFound)
        {
            return null;
        }

        var statusCode = Enum.IsDefined(typeof(HttpStatusCode), response.StatusCode)
            ? (HttpStatusCode)response.StatusCode
            : (HttpStatusCode?)null;
        var failure = response.IsConnectionError
            ? $"{operation} failed because the workstation API connection was unavailable."
            : response.StatusCode > 0
                ? $"{operation} failed with HTTP {response.StatusCode}."
                : $"{operation} failed before an HTTP response was received.";
        throw new HttpRequestException(failure, inner: null, statusCode: statusCode);
    }

    private static T DataOrThrow<T>(ApiResponse<T> response, string operation)
        where T : class
    {
        if (response.Success)
        {
            return response.Data
                ?? throw new HttpRequestException($"{operation} returned a successful response without data.");
        }

        var statusCode = Enum.IsDefined(typeof(HttpStatusCode), response.StatusCode)
            ? (HttpStatusCode)response.StatusCode
            : (HttpStatusCode?)null;
        var failure = response.IsConnectionError
            ? $"{operation} failed because the workstation API connection was unavailable."
            : response.StatusCode > 0
                ? $"{operation} failed with HTTP {response.StatusCode}."
                : $"{operation} failed before an HTTP response was received.";
        throw new HttpRequestException(failure, inner: null, statusCode: statusCode);
    }

    internal static string? BuildOutcomeOperatorMessage(VerifiedOperationOutcome outcome)
    {
        if (outcome.State != OperationTerminalState.CompletedWithWarnings)
        {
            return null;
        }

        var parts = new List<string>
        {
            "Reconciliation action completed with warnings."
        };
        var issues = (outcome.Issues ?? [])
            .Where(static issue => !string.IsNullOrWhiteSpace(issue.Message))
            .Select(static issue => $"{issue.Code}: {TrimSentence(issue.Message)}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (issues.Length > 0)
        {
            parts.Add($"Issues: {string.Join("; ", issues)}.");
        }

        var recovery = (outcome.Recovery ?? [])
            .Where(static action =>
                !string.IsNullOrWhiteSpace(action.Label) ||
                !string.IsNullOrWhiteSpace(action.Guidance))
            .Select(static action =>
                $"{TrimSentence(action.Label)}: {TrimSentence(action.Guidance)}")
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (recovery.Length > 0)
        {
            parts.Add($"Recovery: {string.Join("; ", recovery)}.");
        }

        return string.Join(" ", parts);
    }

    private static string TrimSentence(string? value)
        => value?.Trim().TrimEnd('.') ?? string.Empty;
}
