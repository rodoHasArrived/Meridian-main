using Meridian.Contracts.Api;
using Meridian.Contracts.Reconciliation;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

/// <summary>
/// Reads the host's statement reconciliation tolerance profiles from the same shared endpoint the
/// browser Settings screen uses. Read-only: the desktop does not create, revise, approve or withdraw.
/// </summary>
public interface IStatementToleranceProfilesApiClient
{
    /// <summary>
    /// Returns the full response so a failed or refused read stays distinguishable from an empty
    /// catalog. Callers must never substitute a default catalog when the read fails.
    /// </summary>
    Task<ApiResponse<StatementToleranceProfileCatalogDto>> GetCatalogAsync(CancellationToken ct = default);
}

/// <summary>Reads <see cref="UiApiRoutes.ReconciliationToleranceProfiles"/> over <see cref="ApiClientService"/>.</summary>
public sealed class StatementToleranceProfilesApiClient : IStatementToleranceProfilesApiClient
{
    private readonly ApiClientService _apiClient;

    public StatementToleranceProfilesApiClient(ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
    }

    public Task<ApiResponse<StatementToleranceProfileCatalogDto>> GetCatalogAsync(CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<StatementToleranceProfileCatalogDto>(UiApiRoutes.ReconciliationToleranceProfiles, ct);
}
