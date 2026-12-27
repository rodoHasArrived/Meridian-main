using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Meridian.Ui.Services.Services;
using Meridian.Contracts.Api;
using Meridian.Contracts.Api.Quality;

namespace Meridian.Ui.Services.DataQuality;

/// <summary>
/// Concrete quality API client built on the shared <see cref="ApiClientService"/> infrastructure.
/// This is the single long-term HTTP pattern for the data-quality feature area.
/// </summary>
public sealed class DataQualityApiClient : DataQualityServiceBase, IDataQualityApiClient
{
    private readonly ApiClientService _apiClient;

    public DataQualityApiClient(ApiClientService apiClient)
    {
        _apiClient = apiClient;
    }

    public ApiEndpointConfiguration Configuration => _apiClient.Configuration;

    public event EventHandler<ServiceUrlChangedEventArgs>? ServiceUrlChanged
    {
        add => _apiClient.ServiceUrlChanged += value;
        remove => _apiClient.ServiceUrlChanged -= value;
    }

    public Task<QualityDashboardResponse?> GetDashboardAsync(CancellationToken ct = default)
        => GetAsync<QualityDashboardResponse>(UiApiRoutes.QualityDashboard, ct);

    public async Task<IReadOnlyList<QualityGapResponse>> GetGapsAsync(int count, CancellationToken ct = default)
        => await GetAsync<List<QualityGapResponse>>(
            UiApiRoutes.WithQuery(UiApiRoutes.QualityGaps, $"count={count}"),
            ct)
           ?? new List<QualityGapResponse>();

    public async Task<IReadOnlyList<QualityAnomalyResponse>> GetAnomaliesAsync(int count, CancellationToken ct = default)
        => await GetAsync<List<QualityAnomalyResponse>>(
            UiApiRoutes.WithQuery(UiApiRoutes.QualityAnomalies, $"count={count}"),
            ct)
           ?? new List<QualityAnomalyResponse>();

    public Task<QualityLatencyStatisticsResponse?> GetLatencyStatisticsAsync(CancellationToken ct = default)
        => GetAsync<QualityLatencyStatisticsResponse>(UiApiRoutes.QualityLatencyStatistics, ct);

    public async Task<SourceAgreementResponse?> GetSourceAgreementAsync(
        string symbol,
        DateOnly? utcDate = null,
        string eventType = "Trade",
        CancellationToken ct = default)
    {
        var query = $"eventType={Uri.EscapeDataString(eventType)}";
        if (utcDate is { } date)
        {
            query += "&date=" + date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        var response = await GetAsync<SourceAgreementResponse>(
            UiApiRoutes.WithQuery(UiApiRoutes.WithParam(UiApiRoutes.QualitySourceAgreement, "symbol", symbol), query),
            ct).ConfigureAwait(false);

        // Never attach evidence for a different request (or an incomplete payload) to this scope.
        return response is { Method: not null, Providers: not null, Disagreements: not null, UtcHour: null }
            && string.Equals(response.Symbol, symbol.Trim(), StringComparison.OrdinalIgnoreCase)
            && string.Equals(response.EventType, eventType, StringComparison.OrdinalIgnoreCase)
            && response.UtcDate != default && (utcDate is null || response.UtcDate == utcDate)
            && response.ComparedAt != default
            && response.DisagreementsReturned == response.Disagreements.Count
            ? response : null;
    }

    public Task<bool> AcknowledgeAnomalyAsync(string anomalyId, CancellationToken ct = default)
        => AcknowledgeAnomalyAsync(Configuration, anomalyId, ct);

    public async Task<bool> AcknowledgeAnomalyAsync(
        ApiEndpointConfiguration expectedEndpoint, string anomalyId, CancellationToken ct = default)
    {
        var response = await _apiClient.PostAtEndpointOnceAsync<QualityAnomalyAcknowledgementResponse>(
            expectedEndpoint,
            UiApiRoutes.WithParam(UiApiRoutes.QualityAnomaliesAcknowledge, "anomalyId", anomalyId),
            null,
            ct).ConfigureAwait(false);
        return response.Success && response.Data is { Acknowledged: true };
    }

    public Task<ApiResponse<QualityGapRemediationResponse>> RequestGapRepairAsync(
        ApiEndpointConfiguration expectedEndpoint, string symbol,
        QualityGapRemediationRequest request, CancellationToken ct = default) =>
        _apiClient.PostAtEndpointOnceAsync<QualityGapRemediationResponse>(
            expectedEndpoint, UiApiRoutes.WithParam(UiApiRoutes.QualityGapsBySymbol, "symbol", symbol), request, ct);

    public async Task<QualityGapRemediationResponse?> RepairGapAsync(
        string symbol,
        QualityGapRemediationRequest request,
        CancellationToken ct = default)
    {
        var response = await RequestGapRepairAsync(Configuration, symbol, request, ct).ConfigureAwait(false);
        return response.Success ? response.Data : null;
    }

    protected override async Task<T?> GetAsync<T>(string endpoint, CancellationToken ct) where T : class
        => (await _apiClient.GetCompleteResponseAsync<T>(endpoint, ct).ConfigureAwait(false)).DataOrLoggedNull("Data quality API GET request");

    protected override async Task<T?> PostAsync<T>(string endpoint, object? body, CancellationToken ct) where T : class
        => (await _apiClient.PostWithResponseAsync<T>(endpoint, body, ct).ConfigureAwait(false)).DataOrLoggedNull("Data quality API POST request");

    protected override async Task<(bool Success, T? Data)> PostWithResponseAsync<T>(string endpoint, object? body, CancellationToken ct)
        where T : class
    {
        var response = await _apiClient.PostWithResponseAsync<T>(endpoint, body, ct).ConfigureAwait(false);
        return (response.Success, response.Data);
    }
}
