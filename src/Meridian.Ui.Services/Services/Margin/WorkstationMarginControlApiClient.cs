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

    /// <summary>Provider-reported financing charges; <paramref name="from"/> and <paramref name="to"/> are inclusive, null for the server default.</summary>
    Task<ApiResponse<FinancingCostCenterDto>> GetFinancingCostsAsync(DateOnly? from, DateOnly? to, CancellationToken ct = default);

    /// <summary>Evaluates hypothetical scenarios against the retained snapshots. The desktop never asks the server to retain the run.</summary>
    Task<ApiResponse<MarginStressRunDto>> RunStressAsync(MarginStressRunRequestDto request, CancellationToken ct = default);

    Task<ApiResponse<List<MarginStressRunSummaryDto>>> ListStressRunsAsync(CancellationToken ct = default);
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

    public Task<ApiResponse<FinancingCostCenterDto>> GetFinancingCostsAsync(DateOnly? from, DateOnly? to, CancellationToken ct = default)
        => apiClient.GetWithResponseAsync<FinancingCostCenterDto>(FinancingCostsRoute(from, to), ct);

    public Task<ApiResponse<MarginStressRunDto>> RunStressAsync(MarginStressRunRequestDto request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return apiClient.PostWithResponseAsync<MarginStressRunDto>(UiApiRoutes.ReconciliationMarginStressRuns, request, ct);
    }

    public Task<ApiResponse<List<MarginStressRunSummaryDto>>> ListStressRunsAsync(CancellationToken ct = default)
        => apiClient.GetWithResponseAsync<List<MarginStressRunSummaryDto>>(UiApiRoutes.ReconciliationMarginStressRuns, ct);

    /// <summary>The financing-costs route with its inclusive yyyy-MM-dd bounds, as the server parses them.</summary>
    public static string FinancingCostsRoute(DateOnly? from, DateOnly? to)
    {
        var query = new List<string>(2);
        if (from is { } start)
            query.Add("from=" + start.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        if (to is { } end)
            query.Add("to=" + end.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        return query.Count == 0
            ? UiApiRoutes.ReconciliationFinancingCosts
            : UiApiRoutes.ReconciliationFinancingCosts + "?" + string.Join('&', query);
    }
}
