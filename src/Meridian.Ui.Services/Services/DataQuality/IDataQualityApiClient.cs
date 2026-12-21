using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Ui.Services.Services;
using Meridian.Contracts.Api;
using Meridian.Contracts.Api.Quality;

namespace Meridian.Ui.Services.DataQuality;

/// <summary>
/// Quality-specific HTTP contract routed through the shared desktop API client infrastructure.
/// This replaces feature-local <see cref="HttpClient"/> usage as the long-term access pattern.
/// </summary>
public interface IDataQualityApiClient
{
    /// <summary>Identifies the service generation that owns a dashboard and its alert IDs.</summary>
    ApiEndpointConfiguration Configuration { get; }
    event EventHandler<ServiceUrlChangedEventArgs>? ServiceUrlChanged;

    Task<QualityDashboardResponse?> GetDashboardAsync(CancellationToken ct = default);
    Task<IReadOnlyList<QualityGapResponse>> GetGapsAsync(int count, CancellationToken ct = default);
    Task<IReadOnlyList<QualityAnomalyResponse>> GetAnomaliesAsync(int count, CancellationToken ct = default);
    Task<QualityLatencyStatisticsResponse?> GetLatencyStatisticsAsync(CancellationToken ct = default);
    /// <summary>
    /// Reads what each streaming provider recorded for <paramref name="symbol"/> on a UTC date and
    /// whether their simultaneous observations differed by more than tolerance.
    /// </summary>
    Task<SourceAgreementResponse?> GetSourceAgreementAsync(
        string symbol,
        DateOnly? utcDate = null,
        string eventType = "Trade",
        CancellationToken ct = default);
    Task<bool> AcknowledgeAnomalyAsync(string anomalyId, CancellationToken ct = default);
    Task<bool> AcknowledgeAnomalyAsync(ApiEndpointConfiguration expectedEndpoint, string anomalyId, CancellationToken ct = default);
    Task<ApiResponse<QualityGapRemediationResponse>> RequestGapRepairAsync(
        ApiEndpointConfiguration expectedEndpoint, string symbol,
        QualityGapRemediationRequest request, CancellationToken ct = default);
    Task<QualityGapRemediationResponse?> RepairGapAsync(
        string symbol,
        QualityGapRemediationRequest request,
        CancellationToken ct = default);
    Task<QualityCheckResult?> RunQualityCheckAsync(string path, CancellationToken ct = default);
}
