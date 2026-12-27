using Meridian.Contracts.Api;
using Meridian.Contracts.Integrations;
using Meridian.Contracts.Plaid;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

/// <summary>Desktop access to operator-safe financial evidence. Tenant, account scope and actor come from the session.</summary>
public interface IWorkstationFinancialSyncApiClient
{
    Task<ApiResponse<FinancialConnectionSummary[]>> ConnectionsAsync(CancellationToken ct);
    Task<ApiResponse<FinancialSyncRun[]>> RunsAsync(string itemId, int offset, int limit, CancellationToken ct);
    Task<ApiResponse<FinancialSyncRunView>> DetailAsync(string itemId, Guid runId, CancellationToken ct);
    Task<ApiResponse<PlaidSyncResult>> SyncAsync(string itemId, Guid commandId, CancellationToken ct);
    Task<ApiResponse<FinancialSyncRunView>> RecoverAsync(Guid runId, bool revalidate, FinancialRecoveryRequest request, CancellationToken ct);
    Task<ApiResponse<FinancialSyncRunView>> DecideAsync(Guid issueId, FinancialResolutionRequest request, CancellationToken ct);
}

public sealed class WorkstationFinancialSyncApiClient(ApiClientService api) : IWorkstationFinancialSyncApiClient
{
    public Task<ApiResponse<FinancialConnectionSummary[]>> ConnectionsAsync(CancellationToken ct)
        => api.GetWithResponseAsync<FinancialConnectionSummary[]>(UiApiRoutes.FinancialSyncConnections, ct);

    public Task<ApiResponse<FinancialSyncRun[]>> RunsAsync(string itemId, int offset, int limit, CancellationToken ct)
        => api.GetWithResponseAsync<FinancialSyncRun[]>(UiApiRoutes.FinancialSyncRuns +
            FormattableString.Invariant($"?itemId={Uri.EscapeDataString(itemId)}&offset={offset}&limit={limit}"), ct);

    public Task<ApiResponse<FinancialSyncRunView>> DetailAsync(string itemId, Guid runId, CancellationToken ct)
        => api.GetWithResponseAsync<FinancialSyncRunView>(RunRoute(UiApiRoutes.FinancialSyncRun, runId) +
            "?itemId=" + Uri.EscapeDataString(itemId), ct);

    public Task<ApiResponse<PlaidSyncResult>> SyncAsync(string itemId, Guid commandId, CancellationToken ct)
        => api.PostWithResponseAsync<PlaidSyncResult>(
            UiApiRoutes.PlaidItemSync.Replace("{itemId}", Uri.EscapeDataString(itemId), StringComparison.Ordinal),
            new PlaidSyncRequest(itemId, SyncInvestments: false, SyncIdentity: false) { CommandId = commandId }, ct);

    public Task<ApiResponse<FinancialSyncRunView>> RecoverAsync(Guid runId, bool revalidate, FinancialRecoveryRequest request, CancellationToken ct)
        => api.PostWithResponseAsync<FinancialSyncRunView>(
            RunRoute(revalidate ? UiApiRoutes.FinancialSyncRevalidate : UiApiRoutes.FinancialSyncRetry, runId), request, ct);

    public Task<ApiResponse<FinancialSyncRunView>> DecideAsync(Guid issueId, FinancialResolutionRequest request, CancellationToken ct)
        => api.PostWithResponseAsync<FinancialSyncRunView>(
            UiApiRoutes.FinancialSyncResolve.Replace("{exceptionId:guid}", issueId.ToString("D"), StringComparison.Ordinal), request, ct);

    private static string RunRoute(string route, Guid runId) =>
        route.Replace("{runId:guid}", runId.ToString("D"), StringComparison.Ordinal);
}
