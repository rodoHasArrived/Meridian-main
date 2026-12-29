using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services.PanelWorkspaces;

/// <summary>The host's personal workspace exchange, as the desktop uses it.</summary>
public interface IPanelWorkspaceHost
{
    Task<ApiResponse<HostIdentityDto>> GetIdentityAsync(CancellationToken ct);

    Task<ApiResponse<PersonalWorkspaceSnapshotDto>> ListAsync(CancellationToken ct);

    Task<ApiResponse<PersonalWorkspaceChangeResultDto>> PutAsync(string itemId, PersonalWorkspaceChangeRequest change, CancellationToken ct);
}

public sealed class PanelWorkspaceHostClient(ApiClientService apiClient) : IPanelWorkspaceHost
{
    private readonly ApiClientService _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));

    public Task<ApiResponse<HostIdentityDto>> GetIdentityAsync(CancellationToken ct)
        => _apiClient.GetWithResponseAsync<HostIdentityDto>(UiApiRoutes.WorkstationHostIdentity, ct);

    public Task<ApiResponse<PersonalWorkspaceSnapshotDto>> ListAsync(CancellationToken ct)
        => _apiClient.GetWithResponseAsync<PersonalWorkspaceSnapshotDto>(UiApiRoutes.WorkstationOperatorWorkspace, ct);

    public Task<ApiResponse<PersonalWorkspaceChangeResultDto>> PutAsync(string itemId, PersonalWorkspaceChangeRequest change, CancellationToken ct)
        => _apiClient.PutWithResponseAsync<PersonalWorkspaceChangeResultDto>(
            UiApiRoutes.WorkstationOperatorWorkspaceItem.Replace("{itemId}", Uri.EscapeDataString(itemId), StringComparison.Ordinal), change, ct);
}
