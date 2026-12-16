using Meridian.Contracts.Api;
using Meridian.Contracts.Workstation;

namespace Meridian.Ui.Services.Services.Margin;

/// <summary>
/// Reads the Margin Control Center and submits end-of-day certifications over the shared
/// workstation routes the browser uses, so the desktop never recomputes provider margin, shadow
/// estimates or certification readiness.
/// </summary>
/// <remarks>
/// Returns the whole <see cref="ApiResponse{T}"/> because the status code decides what the operator
/// sees: 403 is a permission statement, 409 is a refused certification that needs a reload, and 400
/// is a note the server rejected.
/// </remarks>
public interface IWorkstationMarginControlApiClient
{
    Task<ApiResponse<MarginControlCenterDto>> GetCenterAsync(CancellationToken ct = default);

    Task<ApiResponse<MarginCertificationResultDto>> CertifyAsync(
        MarginCertificationRequestDto request,
        CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class WorkstationMarginControlApiClient(ApiClientService apiClient) : IWorkstationMarginControlApiClient
{
    public Task<ApiResponse<MarginControlCenterDto>> GetCenterAsync(CancellationToken ct = default)
        => apiClient.GetWithResponseAsync<MarginControlCenterDto>(UiApiRoutes.ReconciliationMarginControl, ct);

    public Task<ApiResponse<MarginCertificationResultDto>> CertifyAsync(
        MarginCertificationRequestDto request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return apiClient.PostWithResponseAsync<MarginCertificationResultDto>(
            UiApiRoutes.ReconciliationMarginCertifications, request, ct);
    }
}
