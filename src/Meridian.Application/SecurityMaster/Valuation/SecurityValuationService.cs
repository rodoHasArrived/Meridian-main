using System.Globalization;
using Meridian.Contracts.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster.Valuation;

/// <summary>
/// Dispatches a valuation request to the registered <see cref="ISecurityValuationModel"/> whose kind
/// the request names, or failing that the kind the asset class declares as its
/// <see cref="SecurityAssetClassDescriptor.DefaultValuationModel"/>. The dispatch reads the catalog
/// fact, never the class name.
/// </summary>
public sealed class SecurityValuationService : ISecurityValuationService
{
    private const string NoModelKey = "none";

    private readonly ISecurityMasterQueryService _queryService;
    private readonly IReadOnlyDictionary<SecurityValuationModelKind, ISecurityValuationModel> _models;
    private readonly ISecurityTermsValidTimeReader? _validTime;
    private readonly ILogger<SecurityValuationService> _logger;

    public SecurityValuationService(
        ISecurityMasterQueryService queryService,
        IEnumerable<ISecurityValuationModel> models,
        ILogger<SecurityValuationService> logger,
        ISecurityTermsValidTimeReader? validTime = null)
    {
        _queryService = queryService ?? throw new ArgumentNullException(nameof(queryService));
        _validTime = validTime;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        ArgumentNullException.ThrowIfNull(models);

        var byKind = new Dictionary<SecurityValuationModelKind, ISecurityValuationModel>();
        foreach (var model in models)
        {
            if (!byKind.TryAdd(model.Kind, model))
            {
                throw new InvalidOperationException(
                    $"Two valuation models are registered for {model.Kind}: '{byKind[model.Kind].ModelKey}' and '{model.ModelKey}'. Register one model per kind.");
            }
        }

        _models = byKind;
    }

    public async Task<SecurityValuationResult?> ValueAsync(SecurityValuationRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.KnownAt is { } cutoff)
        {
            IReadOnlyList<SecurityTermsValidTimeSegment> periods = _validTime is null
                ? []
                : await _validTime.GetTimelineAsync(request.SecurityId, cutoff, ct).ConfigureAwait(false);
            var segment = periods.SingleOrDefault(period => period.Covers(request.AsOf));
            if (segment is null)
            {
                var identity = await _queryService.GetByIdAsync(request.SecurityId, ct).ConfigureAwait(false);
                if (identity is null)
                    return null;
                return SecurityValuationResult.Blocked(request, identity,
                    request.Model ?? SecurityAssetClassCatalog.GetOrDefault(identity.AssetClass).DefaultValuationModel,
                    "unavailable-history", "v1", cutoff,
                    [new SecurityValuationBlockerDto("HistoricalTermsUnavailable", _validTime is null
                        ? "The valid-time Security Master reader is unavailable for historical valuation."
                        : "No retained security terms governed the valuation instant as known at the knowledge cutoff.")]);
            }

            if (segment.SecurityId != request.SecurityId || segment.Definition.SecurityId != segment.SecurityId
                || segment.Definition.Version != segment.StreamVersion || segment.RecordedAt > cutoff)
            {
                throw new InvalidOperationException(
                    $"The retained terms for security '{request.SecurityId:D}' at stream version {segment.StreamVersion} do not match the requested identity, revision or knowledge cutoff.");
            }

            var detail = SecurityMasterValidTimeQuery.ToDetail(segment.Definition);
            var termsInput = new SecurityValuationInputDto(
                "SecurityTerms", segment.StreamVersion.ToString(CultureInfo.InvariantCulture), segment.SecurityId,
                segment.StreamVersion, AsOf: segment.ValidFrom, RecordedAt: segment.RecordedAt);
            var kind = request.Model ?? SecurityAssetClassCatalog.GetOrDefault(detail.AssetClass).DefaultValuationModel;
            if (detail.EffectiveFrom > request.AsOf || detail.EffectiveTo <= request.AsOf)
                return SecurityValuationResult.Blocked(request, detail, kind, NoModelKey, NoModelKey, cutoff,
                    [new SecurityValuationBlockerDto("TermsNotEffective", "The selected security revision is outside its effective lifetime at the valuation instant.")],
                    [termsInput]);

            // The receipt-backed DCF model projects from one snapshot. Earlier periods can affect
            // opening principal or accrual; later periods can change future cash flows.
            if (kind == SecurityValuationModelKind.DiscountedCashFlow && periods.Count > 1)
                return SecurityValuationResult.Blocked(request, detail, kind, NoModelKey, NoModelKey, cutoff,
                    [new SecurityValuationBlockerDto("HistoricalProjectionSpansTerms", "The retained timeline contains multiple terms periods. Historical discounted cash flow requires a projection that accounts for their boundaries.")],
                    [termsInput]);

            return await DispatchAsync(request, detail, kind, termsInput, ct).ConfigureAwait(false);
        }

        var security = await _queryService.GetByIdAsync(request.SecurityId, ct).ConfigureAwait(false);
        if (security is null)
        {
            _logger.LogDebug("Security {SecurityId} not found when valuing.", request.SecurityId);
            return null;
        }

        return await DispatchAsync(request, security,
            request.Model ?? SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).DefaultValuationModel,
            null, ct).ConfigureAwait(false);
    }

    private async Task<SecurityValuationResult> DispatchAsync(SecurityValuationRequest request, SecurityDetailDto security,
        SecurityValuationModelKind kind, SecurityValuationInputDto? termsInput, CancellationToken ct)
    {
        if (!_models.TryGetValue(kind, out var model))
        {
            _logger.LogWarning("No valuation model is registered for {ModelKind}; security {SecurityId} is blocked.", kind, request.SecurityId);
            return SecurityValuationResult.Blocked(
                request,
                security,
                kind,
                NoModelKey,
                NoModelKey,
                request.KnownAt ?? DateTimeOffset.UtcNow,
                [new SecurityValuationBlockerDto("NoModel", $"No valuation model is registered for {kind}.")],
                termsInput is null ? [] : [termsInput]);
        }

        var result = await model.ValueAsync(request, security, ct).ConfigureAwait(false);
        if (termsInput is null)
            return result;

        // DCF may also retain the content digest of the exact projection operands.
        // Enrich that input in place so a result has one unambiguous terms dependency.
        var inputs = result.Inputs.Any(input => input.Kind == "SecurityTerms")
            ? result.Inputs.Select(input => input.Kind == "SecurityTerms"
                ? termsInput with { ContentSha256 = input.ContentSha256 }
                : input).ToArray()
            : [.. result.Inputs, termsInput];
        return result with { Inputs = inputs };
    }
}
