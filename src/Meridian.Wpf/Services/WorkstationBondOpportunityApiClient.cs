using Meridian.Contracts.Api;
using Meridian.Contracts.FixedIncome;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

/// <summary>
/// Priced bond screens, saved studies, their schedules and holdings overlap over the routes the
/// browser uses. The server selects quotes, calculates, orders and compares.
/// </summary>
public interface IWorkstationBondOpportunityApiClient
{
    Task<ApiResponse<BondOpportunityResult>> ScreenAsync(BondOpportunityRequest request, CancellationToken ct = default);
    Task<ApiResponse<BondOpportunityStudyList>> ListStudiesAsync(CancellationToken ct = default);
    Task<ApiResponse<BondOpportunityStudy>> GetStudyAsync(Guid studyId, CancellationToken ct = default);
    Task<ApiResponse<BondOpportunityStudy>> SaveStudyAsync(BondOpportunityStudySaveRequest request, CancellationToken ct = default);
    Task<ApiResponse<BondOpportunityRecheck>> RecheckAsync(Guid studyId, BondOpportunityRecheckRequest request, CancellationToken ct = default);
    Task<ApiResponse<BondOpportunityMonitor>> GetMonitorAsync(Guid studyId, CancellationToken ct = default);
    Task<ApiResponse<BondOpportunityMonitor>> SetMonitorAsync(Guid studyId, bool enabled, CancellationToken ct = default);
    Task<ApiResponse<BondOpportunityMonitor>> MarkReviewedAsync(Guid studyId, DateTimeOffset throughUtc, CancellationToken ct = default);
    Task<ApiResponse<BondHoldingsOverlapResult>> CompareHoldingsAsync(Guid ledgerBookId, Guid accountId, BondHoldingsOverlapRequest request, CancellationToken ct = default);
}

public sealed class WorkstationBondOpportunityApiClient(ApiClientService apiClient) : IWorkstationBondOpportunityApiClient
{
    private readonly ApiClientService _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));

    public Task<ApiResponse<BondOpportunityResult>> ScreenAsync(BondOpportunityRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BondOpportunityResult>(UiApiRoutes.ReferenceDataBondOpportunityScreen, request, ct);

    public Task<ApiResponse<BondOpportunityStudyList>> ListStudiesAsync(CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<BondOpportunityStudyList>(UiApiRoutes.ReferenceDataBondOpportunityStudies, ct);

    public Task<ApiResponse<BondOpportunityStudy>> GetStudyAsync(Guid studyId, CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<BondOpportunityStudy>(Study(UiApiRoutes.ReferenceDataBondOpportunityStudy, studyId), ct);

    public Task<ApiResponse<BondOpportunityStudy>> SaveStudyAsync(BondOpportunityStudySaveRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BondOpportunityStudy>(UiApiRoutes.ReferenceDataBondOpportunityStudies, request, ct);

    public Task<ApiResponse<BondOpportunityRecheck>> RecheckAsync(Guid studyId, BondOpportunityRecheckRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BondOpportunityRecheck>(Study(UiApiRoutes.ReferenceDataBondOpportunityStudyRecheck, studyId), request, ct);

    public Task<ApiResponse<BondOpportunityMonitor>> GetMonitorAsync(Guid studyId, CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<BondOpportunityMonitor>(Study(UiApiRoutes.ReferenceDataBondOpportunityStudyMonitor, studyId), ct);

    public Task<ApiResponse<BondOpportunityMonitor>> SetMonitorAsync(Guid studyId, bool enabled, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BondOpportunityMonitor>(Study(UiApiRoutes.ReferenceDataBondOpportunityStudyMonitor, studyId),
            new BondOpportunityMonitorRequest(enabled), ct);

    public Task<ApiResponse<BondOpportunityMonitor>> MarkReviewedAsync(Guid studyId, DateTimeOffset throughUtc, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BondOpportunityMonitor>(Study(UiApiRoutes.ReferenceDataBondOpportunityStudyMonitorReview, studyId),
            new BondOpportunityMonitorReviewRequest(throughUtc), ct);

    public Task<ApiResponse<BondHoldingsOverlapResult>> CompareHoldingsAsync(Guid ledgerBookId, Guid accountId,
        BondHoldingsOverlapRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BondHoldingsOverlapResult>(UiApiRoutes.LedgerAccountBondHoldingsOverlap
            .Replace("{ledgerBookId:guid}", ledgerBookId.ToString("D"), StringComparison.Ordinal)
            .Replace("{accountId:guid}", accountId.ToString("D"), StringComparison.Ordinal), request, ct);

    private static string Study(string route, Guid studyId)
        => route.Replace("{studyId:guid}", studyId.ToString("D"), StringComparison.Ordinal);
}
