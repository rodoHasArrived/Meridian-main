using Meridian.Contracts.Api;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.Workstation;
using Meridian.Ui.Services;

namespace Meridian.Wpf.Services;

/// <summary>
/// Desktop read model for <see cref="SecurityMasterPublishResultDto"/>. An absent decision
/// means unknown. A missing version must not be mistaken for a valid initial version of zero.
/// </summary>
public sealed record SecurityPublicationReceipt(
    Guid SecurityId,
    Guid RevisionId,
    [property: System.Text.Json.Serialization.JsonRequired] long NewVersion,
    bool? RestatementRequired,
    IReadOnlyList<RestatementCandidateDto>? RestatementCandidates);

/// <summary>
/// Defines security trust and passport queries and governed override, conflict, and field-edit operations.
/// </summary>
public interface IWorkstationSecurityMasterApiClient : ICashDividendAttestationApiClient
{
    // ── Operator overrides (shared-contract parity with the browser workstation) ──────────────
    Task<OperatorOverridesDto?> GetOperatorOverridesAsync(
        Guid securityId, CancellationToken ct = default);

    Task<ApiResponse<OperatorOverridesDto>> RecordOperatorOverrideDecisionAsync(
        Guid securityId, OperatorOverrideDecisionRequest request, CancellationToken ct = default);

    Task<SecurityMasterTrustSnapshotDto?> GetTrustSnapshotAsync(
        Guid securityId,
        string? fundProfileId,
        CancellationToken ct = default);

    Task<InstrumentPassportDto?> GetInstrumentPassportAsync(
        Guid securityId,
        string? fundProfileId,
        CancellationToken ct = default);

    Task<ApiResponse<BulkResolveSecurityMasterConflictsResult>> BulkResolveConflictsAsync(
        BulkResolveSecurityMasterConflictsRequest request,
        CancellationToken ct = default);

    // ── Passport Workbench governed writes (Phase 4) ─────────────────────────
    // The path securityId is authoritative and the acting principal is server-derived; the desktop
    // posts the business fields and the server overwrites identity/scope.

    Task<ApiResponse<SecurityMasterEditResultDto>> UpdateFieldAsync(
        Guid securityId, UpdateSecurityFieldRequest request, CancellationToken ct = default);

    /// <summary>
    /// Stages a governed historical identifier window as a Draft revision. The proposer is
    /// server-derived from the session, recorded on the window, and excluded from reviewing or
    /// approving it; the existing submit/approve/publish calls then govern the draft.
    /// </summary>
    Task<ApiResponse<SecurityMasterEditResultDto>> ProposeHistoricalIdentifierWindowAsync(
        Guid securityId, ProposeHistoricalIdentifierWindowRequest request, CancellationToken ct = default);

    Task<ApiResponse<SecurityMasterConflictResolutionDto>> ResolveConflictAsync(
        Guid securityId, ResolveSourceConflictRequest request, CancellationToken ct = default);

    Task<ApiResponse<SecurityMasterEditResultDto>> SubmitRevisionAsync(
        Guid securityId, SubmitSecurityMasterRevisionRequest request, CancellationToken ct = default);

    Task<ApiResponse<SecurityMasterEditResultDto>> ApproveRevisionAsync(
        Guid securityId, ApproveSecurityMasterRevisionRequest request, CancellationToken ct = default);

    Task<ApiResponse<SecurityPublicationReceipt>> PublishRevisionAsync(
        Guid securityId, PublishSecurityMasterRevisionRequest request, CancellationToken ct = default);

    /// <summary>Retains impact evidence for a revision; the returned receipt goes with its approval.</summary>
    Task<ApiResponse<SecurityMasterImpactPreviewReceipt>> CreateImpactPreviewAsync(
        Guid securityId, Guid revisionId, CreateSecurityMasterImpactPreviewRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<SecurityMasterImpactPreviewReceipt>.Fail("Impact evidence is unavailable in this host.", 501));

    /// <summary>How long a revision's correction would apply before a later recorded change ends it (ADR-034).</summary>
    Task<ApiResponse<SecurityCorrectionWindowDto>> GetCorrectionWindowAsync(
        Guid securityId, Guid revisionId, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<SecurityCorrectionWindowDto>.Fail("The correction window is unavailable in this host.", 501));

    /// <summary>
    /// Withdraws a Draft or Submitted revision so its staged value stops blocking the field. The
    /// discarded revision comes back Rejected.
    /// </summary>
    Task<ApiResponse<SecurityMasterEditResultDto>> DiscardRevisionAsync(
        Guid securityId, DiscardSecurityMasterRevisionRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<SecurityMasterEditResultDto>.Fail("Discarding a revision is unavailable in this host.", 501));

    // ── Asset-class registry (schema-driven term editors) ─────────────────────
    /// <summary>
    /// The asset-class registry definition the passport editor builds its term picker from. Null
    /// when unavailable; the editor then keeps the free-text field path.
    /// </summary>
    Task<SecurityAssetClassDefinitionDto?> GetAssetClassDefinitionAsync(string assetClass, CancellationToken ct = default)
        => Task.FromResult<SecurityAssetClassDefinitionDto?>(null);

    // ── Bond analytics and convention migration (shared-contract parity with the browser panels) ──
    // Read-only, explicitly dated analysis over retained terms; no result grants posting authority.

    Task<ApiResponse<BondAnalyticsResult>> GetBondAnalyticsAsync(BondAnalyticsRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<BondAnalyticsResult>.Fail("Bond analytics is unavailable in this host.", 501));

    Task<ApiResponse<AssetOperationsDetailDto>> GetAssetOperationsAsync(Guid securityId, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<AssetOperationsDetailDto>.Fail("Retained book positions are unavailable in this host.", 501));

    Task<ApiResponse<AssetPositionMarketValuationDto>> GetAssetMarketValuationAsync(AssetPositionMarketValuationRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<AssetPositionMarketValuationDto>.Fail("Position valuation is unavailable in this host.", 501));

    Task<ApiResponse<RetainedAssetPositionValuationDto>> RetainAssetMarketValuationAsync(RetainAssetPositionValuationRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<RetainedAssetPositionValuationDto>.Fail("Valuation retention is unavailable in this host.", 501));

    Task<ApiResponse<IReadOnlyList<RetainedAssetPositionValuationDto>>> ListRetainedAssetMarketValuationsAsync(AssetPositionMarketValuationRequest scope, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<IReadOnlyList<RetainedAssetPositionValuationDto>>.Fail("Valuation history is unavailable in this host.", 501));

    Task<ApiResponse<RetainedAssetPositionValuationDto>> GetRetainedAssetMarketValuationAsync(AssetPositionMarketValuationRequest scope, string calculationId, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<RetainedAssetPositionValuationDto>.Fail("Retained valuation is unavailable in this host.", 501));

    /// <summary>Hash-bound economic preview; staging goes through the ordinary Security Master draft workflow.</summary>
    Task<ApiResponse<BondMigrationPreviewDto>> PreviewBondMigrationAsync(BondMigrationPreviewRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<BondMigrationPreviewDto>.Fail("Bond migration preview is unavailable in this host.", 501));

    Task<ApiResponse<SecurityMasterEditResultDto>> StageBondMigrationAsync(BondMigrationSubmitRequest request, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<SecurityMasterEditResultDto>.Fail("Bond migration staging is unavailable in this host.", 501));

    /// <summary>Bounded keyset page of one issuer's bonds; the cursor is opaque and bound to its query.</summary>
    Task<ApiResponse<BondReferencePageDto>> GetBondIssuerLadderPageAsync(string issuerName, int pageSize, string? cursor, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<BondReferencePageDto>.Fail("Bond reference paging is unavailable in this host.", 501));

    Task<ApiResponse<BondReferencePageDto>> GetBondMaturityLadderPageAsync(DateOnly from, DateOnly to, int pageSize, string? cursor, CancellationToken ct = default)
        => Task.FromResult(ApiResponse<BondReferencePageDto>.Fail("Bond reference paging is unavailable in this host.", 501));
}

/// <summary>
/// Adapts shared security-master trust, passport, override, conflict, and field-edit APIs for desktop workflows.
/// </summary>
public sealed partial class WorkstationSecurityMasterApiClient : IWorkstationSecurityMasterApiClient
{
    private readonly ApiClientService _apiClient;

    public WorkstationSecurityMasterApiClient(ApiClientService apiClient)
    {
        _apiClient = apiClient ?? throw new ArgumentNullException(nameof(apiClient));
    }

    public async Task<OperatorOverridesDto?> GetOperatorOverridesAsync(
        Guid securityId, CancellationToken ct = default)
        => (await _apiClient.GetWithResponseAsync<OperatorOverridesDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterOperatorOverrides, securityId), ct).ConfigureAwait(false)).DataOrLoggedNull("Get operator overrides");

    public Task<ApiResponse<OperatorOverridesDto>> RecordOperatorOverrideDecisionAsync(
        Guid securityId, OperatorOverrideDecisionRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<OperatorOverridesDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterOperatorOverrideDecision, securityId), request, ct);

    public async Task<SecurityMasterTrustSnapshotDto?> GetTrustSnapshotAsync(
        Guid securityId,
        string? fundProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/workstation/security-master/securities/{securityId}/trust-snapshot";
        if (!string.IsNullOrWhiteSpace(fundProfileId))
        {
            endpoint += $"?fundProfileId={Uri.EscapeDataString(fundProfileId.Trim())}";
        }

        return (await _apiClient.GetWithResponseAsync<SecurityMasterTrustSnapshotDto>(endpoint, ct).ConfigureAwait(false)).DataOrLoggedNull("Get security trust snapshot");
    }

    public async Task<InstrumentPassportDto?> GetInstrumentPassportAsync(
        Guid securityId,
        string? fundProfileId,
        CancellationToken ct = default)
    {
        var endpoint = $"/api/workstation/security-master/securities/{securityId}/passport";
        if (!string.IsNullOrWhiteSpace(fundProfileId))
        {
            endpoint += $"?fundProfileId={Uri.EscapeDataString(fundProfileId.Trim())}";
        }

        return (await _apiClient.GetWithResponseAsync<InstrumentPassportDto>(endpoint, ct).ConfigureAwait(false)).DataOrLoggedNull("Get instrument passport");
    }

    public Task<ApiResponse<BulkResolveSecurityMasterConflictsResult>> BulkResolveConflictsAsync(
        BulkResolveSecurityMasterConflictsRequest request,
        CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BulkResolveSecurityMasterConflictsResult>(
            "/api/workstation/security-master/conflicts/bulk-resolve",
            request,
            ct);

    public Task<ApiResponse<SecurityMasterEditResultDto>> UpdateFieldAsync(
        Guid securityId, UpdateSecurityFieldRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterEditResultDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterWorkbenchField, securityId), request, ct);

    public Task<ApiResponse<SecurityMasterEditResultDto>> ProposeHistoricalIdentifierWindowAsync(
        Guid securityId, ProposeHistoricalIdentifierWindowRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterEditResultDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterWorkbenchHistoricalIdentifierWindow, securityId), request, ct);

    public Task<ApiResponse<SecurityMasterConflictResolutionDto>> ResolveConflictAsync(
        Guid securityId, ResolveSourceConflictRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterConflictResolutionDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterWorkbenchResolveConflict, securityId), request, ct);

    public Task<ApiResponse<SecurityMasterEditResultDto>> SubmitRevisionAsync(
        Guid securityId, SubmitSecurityMasterRevisionRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterEditResultDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterWorkbenchSubmit, securityId), request, ct);

    public Task<ApiResponse<SecurityMasterEditResultDto>> ApproveRevisionAsync(
        Guid securityId, ApproveSecurityMasterRevisionRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterEditResultDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterWorkbenchApprove, securityId), request, ct);

    public Task<ApiResponse<SecurityPublicationReceipt>> PublishRevisionAsync(
        Guid securityId, PublishSecurityMasterRevisionRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityPublicationReceipt>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterWorkbenchPublish, securityId), request, ct);

    public Task<ApiResponse<SecurityMasterImpactPreviewReceipt>> CreateImpactPreviewAsync(
        Guid securityId, Guid revisionId, CreateSecurityMasterImpactPreviewRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterImpactPreviewReceipt>(
            RevisionRoute(UiApiRoutes.SecurityMasterRevisionImpactPreview, securityId, revisionId), request, ct);

    public Task<ApiResponse<SecurityCorrectionWindowDto>> GetCorrectionWindowAsync(
        Guid securityId, Guid revisionId, CancellationToken ct = default)
        => _apiClient.GetWithResponseAsync<SecurityCorrectionWindowDto>(
            RevisionRoute(UiApiRoutes.SecurityMasterWorkbenchCorrectionWindow, securityId, revisionId), ct);

    private static string RevisionRoute(string route, Guid securityId, Guid revisionId)
        => SecurityIdRoute(route, securityId).Replace("{revisionId:guid}", revisionId.ToString("D"), StringComparison.Ordinal);

    public Task<ApiResponse<SecurityMasterEditResultDto>> DiscardRevisionAsync(
        Guid securityId, DiscardSecurityMasterRevisionRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterEditResultDto>(
            SecurityIdRoute(UiApiRoutes.SecurityMasterWorkbenchDiscard, securityId), request, ct);

    public async Task<SecurityAssetClassDefinitionDto?> GetAssetClassDefinitionAsync(string assetClass, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(assetClass))
        {
            return null;
        }

        var endpoint = UiApiRoutes.SecurityMasterAssetClassDefinition.Replace(
            "{assetClass}", Uri.EscapeDataString(assetClass.Trim()), StringComparison.Ordinal);
        return (await _apiClient.GetWithResponseAsync<SecurityAssetClassDefinitionDto>(endpoint, ct).ConfigureAwait(false))
            .DataOrLoggedNull("Get asset-class definition");
    }

    public Task<ApiResponse<BondAnalyticsResult>> GetBondAnalyticsAsync(BondAnalyticsRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = new List<string> { "asOf=" + Uri.EscapeDataString(request.Context.AsOf.ToString("O", CultureInfo.InvariantCulture)) };
        if (request.Context.SettlementDate is { } settlement)
            query.Add("settlementDate=" + settlement.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (request.Context.KnownAt is { } knownAt)
            query.Add("knownAt=" + Uri.EscapeDataString(knownAt.ToString("O", CultureInfo.InvariantCulture)));
        if (request.CleanPrice is { } price)
            query.Add("cleanPrice=" + price.ToString(CultureInfo.InvariantCulture));
        if (request.Yield is { } yield)
            query.Add("yield=" + yield.ToString(CultureInfo.InvariantCulture));
        if (request.YieldConvention is { } convention)
            query.Add("yieldConvention=" + convention);
        if (request.CalculationVersion is { } calculationVersion)
            query.Add("calculationVersion=" + Uri.EscapeDataString(calculationVersion));
        return _apiClient.GetWithResponseAsync<BondAnalyticsResult>(
            SecurityIdRoute(UiApiRoutes.ReferenceDataBondAnalytics, request.SecurityId) + "?" + string.Join("&", query), ct);
    }

    public Task<ApiResponse<BondMigrationPreviewDto>> PreviewBondMigrationAsync(BondMigrationPreviewRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<BondMigrationPreviewDto>(UiApiRoutes.ReferenceDataBondMigrationPreview, request, ct);

    public Task<ApiResponse<SecurityMasterEditResultDto>> StageBondMigrationAsync(BondMigrationSubmitRequest request, CancellationToken ct = default)
        => _apiClient.PostWithResponseAsync<SecurityMasterEditResultDto>(UiApiRoutes.ReferenceDataBondMigrationSubmit, request, ct);

    public Task<ApiResponse<BondReferencePageDto>> GetBondIssuerLadderPageAsync(string issuerName, int pageSize, string? cursor, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuerName);
        var query = new List<string> { "issuerName=" + Uri.EscapeDataString(issuerName.Trim()), "pageSize=" + pageSize.ToString(CultureInfo.InvariantCulture) };
        if (!string.IsNullOrWhiteSpace(cursor))
            query.Add("cursor=" + Uri.EscapeDataString(cursor));
        return _apiClient.GetWithResponseAsync<BondReferencePageDto>(UiApiRoutes.ReferenceDataBondIssuerLadderPage + "?" + string.Join("&", query), ct);
    }

    public Task<ApiResponse<BondReferencePageDto>> GetBondMaturityLadderPageAsync(DateOnly from, DateOnly to, int pageSize, string? cursor, CancellationToken ct = default)
    {
        var query = new List<string>
        {
            "from=" + from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "to=" + to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "pageSize=" + pageSize.ToString(CultureInfo.InvariantCulture)
        };
        if (!string.IsNullOrWhiteSpace(cursor))
            query.Add("cursor=" + Uri.EscapeDataString(cursor));
        return _apiClient.GetWithResponseAsync<BondReferencePageDto>(UiApiRoutes.ReferenceDataBondMaturityLadderPage + "?" + string.Join("&", query), ct);
    }

    private static string SecurityIdRoute(string routeTemplate, Guid securityId)
        => routeTemplate.Replace("{securityId:guid}", securityId.ToString("D"), StringComparison.Ordinal);
}
