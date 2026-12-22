using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

/// <summary>
/// Reads which setup capabilities a workstation page needs and what the host still lacks for them.
/// </summary>
public interface IWorkstationPageReadinessApiClient
{
    /// <summary>Returns null when the host could not answer.</summary>
    Task<SetupPageReadinessDto?> GetAsync(string page, CancellationToken ct = default);
}

/// <summary>
/// Reads page readiness from the same endpoint the browser workstation uses.
/// </summary>
public sealed class WorkstationPageReadinessApiClient : IWorkstationPageReadinessApiClient
{
    private readonly ApiClientService _apiClient;

    public WorkstationPageReadinessApiClient(ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
    }

    public async Task<SetupPageReadinessDto?> GetAsync(string page, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(page);
        var route = UiApiRoutes.WithQuery(UiApiRoutes.SetupAssistantPageReadiness, $"page={Uri.EscapeDataString(page)}");
        return (await _apiClient.GetWithResponseAsync<SetupPageReadinessDto>(route, ct).ConfigureAwait(false))
            .DataOrLoggedNull("Get page readiness");
    }
}
