using Meridian.FSharp.Pricing;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>Selects retained source prices using the hierarchy in force at the requested date.</summary>
public sealed partial class SecurityMasterPricingService : ISecurityMasterPricingService
{
    private readonly ISecurityMasterPricingStore _store;
    private readonly ISecurityMasterQueryService _queryService;
    private readonly ILogger<SecurityMasterPricingService> _logger;

    public SecurityMasterPricingService(ISecurityMasterPricingStore store,
        ISecurityMasterQueryService queryService, ILogger<SecurityMasterPricingService> logger)
        => (_store, _queryService, _logger) = (store, queryService, logger);

    public Task<SecurityPricingHierarchyDto?> GetPricingHierarchyAsync(
        Guid securityId, string? accountId, CancellationToken ct = default)
        => _store.GetHierarchyAsync(securityId, accountId, ct);

    public Task UpsertPricingHierarchyAsync(SecurityPricingHierarchyDto hierarchy, CancellationToken ct = default)
    {
        if (hierarchy.SecurityId == Guid.Empty || string.IsNullOrWhiteSpace(hierarchy.UpdatedBy)
            || hierarchy.Entries.Any(e => string.IsNullOrWhiteSpace(e.SourceId) || e.MaxDaysStale < 0)
            || hierarchy.Entries.Select(e => e.SourceId.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() != hierarchy.Entries.Count
            || hierarchy.Entries.Select(e => e.Priority).Distinct().Count() != hierarchy.Entries.Count)
            throw new ArgumentException("A pricing hierarchy requires a security, actor, distinct priorities and sources, and nonnegative staleness limits.");
        return _store.UpsertHierarchyAsync(hierarchy, ct);
    }

    public Task RecordRawPriceAsync(RecordRawPriceRequest request, CancellationToken ct = default)
    {
        if (request.SecurityId == Guid.Empty || string.IsNullOrWhiteSpace(request.SourceId)
            || string.IsNullOrWhiteSpace(request.RecordedBy) || request.PriceAsOf == default
            || request.Unit == SecurityPriceUnit.Unspecified || !Enum.IsDefined(request.Unit))
            throw new ArgumentException("A price requires a security, source, observation date, actor, and explicit quote unit.");
        if (request.Quotation is { } quote &&
            (quote.Basis == SecurityPriceBasis.Unspecified || !Enum.IsDefined(quote.Basis)
            || quote.Convention == SecurityQuotationConvention.Unspecified || !Enum.IsDefined(quote.Convention)
            || quote.Status == SecurityQuoteStatus.Unspecified || !Enum.IsDefined(quote.Status)
            || quote.SettlementDate == default || string.IsNullOrWhiteSpace(quote.SettlementBasis)
            || (quote.Convention == SecurityQuotationConvention.Per100Face) != (request.Unit == SecurityPriceUnit.PercentOfPar)))
            throw new ArgumentException("Quotation evidence requires explicit basis, convention, status and settlement facts consistent with quote units.");
        return _store.RecordRawPriceAsync(request with
        {
            SourceId = request.SourceId.Trim(),
            QuoteCurrency = SecurityPriceCurrency.ToRetainedCode(request.QuoteCurrency)
        }, ct);
    }

    public Task<SecurityPriceGoldenCopyDto?> GetGoldenCopyPriceAsync(
        Guid securityId, string? accountId, CancellationToken ct = default)
        => GetGoldenCopyPriceAsOfAsync(securityId, accountId, DateTimeOffset.UtcNow, ct);

    public async Task<SecurityPriceGoldenCopyDto?> GetGoldenCopyPriceAsOfAsync(
        Guid securityId, string? accountId, DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null)
    {
        var preview = await EvaluatePriceAsync(securityId, accountId, asOf, knownAt ?? DateTimeOffset.UtcNow, ct)
            .ConfigureAwait(false);
        if (preview is null)
            return null;

        var selection = preview with { SelectionReceiptId = Guid.NewGuid() };
        // Timestamp predicates are eligibility filters, not a PostgreSQL commit snapshot. A writer
        // can commit later with an earlier recorded timestamp; retain the exact evaluated result
        // and inputs so receipt replay remains stable even in that case.
        await _store.RetainPriceSelectionAsync(selection, accountId, ct).ConfigureAwait(false);
        return selection;
    }

    public Task<SecurityPriceGoldenCopyDto?> PreviewGoldenCopyPriceAsync(
        Guid securityId, string? accountId, DateTimeOffset asOf, CancellationToken ct = default)
        => EvaluatePriceAsync(securityId, accountId, asOf, asOf, ct);

    private async Task<SecurityPriceGoldenCopyDto?> EvaluatePriceAsync(Guid securityId, string? accountId,
        DateTimeOffset asOf, DateTimeOffset knowledgeAsOf, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (await _queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false) is null)
            return null;
        var securityCurrency = await SecurityCurrencyAsync(securityId, asOf, ct).ConfigureAwait(false);
        return await EvaluateHierarchyAsync(securityId, accountId, asOf, knowledgeAsOf, securityCurrency, ct).ConfigureAwait(false);
    }

    public Task<SecurityPriceGoldenCopyDto?> PreviewGoldenCopyPriceAsync(SecurityDetailDto security, string? accountId,
        DateTimeOffset asOf, DateTimeOffset knownAt, CancellationToken ct = default)
        => EvaluateHierarchyAsync(security.SecurityId, accountId, asOf, knownAt, ProviderCurrencyCodes.Canonicalize(security.Currency), ct);

    private async Task<SecurityPriceGoldenCopyDto?> EvaluateHierarchyAsync(Guid securityId, string? accountId,
        DateTimeOffset asOf, DateTimeOffset knowledgeAsOf, string? securityCurrency, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // No asset-class shortcuts: par, stable NAV and straight-line accretion require actual
        // economic evidence. They cannot silently override a configured market hierarchy.
        var hierarchy = await _store.GetHierarchyAsOfAsync(securityId, accountId, asOf, ct, knowledgeAsOf).ConfigureAwait(false);
        if (hierarchy is null || hierarchy.AsOf > asOf || !StaleMarkPolicy.HasSourceKeys(hierarchy))
        {
            _logger.LogDebug("No eligible pricing hierarchy for security {SecurityId} at {AsOf}.", securityId, asOf);
            return null;
        }

        var observations = await _store.GetRawPricesAsync(securityId, asOf, ct, knowledgeAsOf).ConfigureAwait(false);
        var decision = PriceSelection.Evaluate(securityId, accountId, securityCurrency, hierarchy, observations, asOf,
            PriceSelection.AdvisoryTolerancePercent);
        if (decision.Selected is not { } selected)
            return null;

        var freshness = StaleMarkPolicy.Evaluate(securityId, accountId, hierarchy, selected.SourceId, selected.PriceAsOf, asOf);
        return new SecurityPriceGoldenCopyDto(securityId, selected.Price, SecurityPriceKind.MarketGoldenCopy,
            selected.SourceId, selected.PriceAsOf, freshness.Outcome == MarkFreshness.Stale, freshness.AgeDays,
            decision.Comparisons, selected.Unit, asOf, hierarchy.AsOf,
            knowledgeAsOf, null, hierarchy)
        { Quotation = selected.Quotation, QuoteCurrency = selected.QuoteCurrency, Freshness = freshness, QualityEvidence = decision.Evidence };
    }

    public Task<SecurityPriceGoldenCopyDto?> GetGoldenCopySelectionAsync(
        Guid securityId, string? accountId, Guid receiptId, CancellationToken ct = default)
        => _store.GetPriceSelectionAsync(securityId, accountId, receiptId, ct);

    public async Task<IReadOnlyList<SecurityPriceGoldenCopyDto>> GetObservationSelectionsAsync(
        Guid securityId, string? accountId, DateTimeOffset asOf, CancellationToken ct = default, DateTimeOffset? knownAt = null)
    {
        if (asOf == default || asOf.Offset != TimeSpan.Zero || knownAt is { Offset: var offset } && offset != TimeSpan.Zero)
            throw new ArgumentException("Observation cutoffs must be explicit UTC timestamps.");
        if (await _queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false) is null)
            return [];
        var knowledgeAsOf = knownAt ?? DateTimeOffset.UtcNow;
        var hierarchy = await _store.GetHierarchyAsOfAsync(securityId, accountId, asOf, ct, knowledgeAsOf).ConfigureAwait(false);
        if (hierarchy is null || hierarchy.AsOf > asOf || !StaleMarkPolicy.HasSourceKeys(hierarchy))
            return [];
        var prices = PriceSelection.LatestEligible(await _store.GetRawPricesAsync(securityId, asOf, ct, knowledgeAsOf).ConfigureAwait(false), asOf);
        var result = new List<SecurityPriceGoldenCopyDto>();
        foreach (var source in hierarchy.Entries.OrderBy(entry => entry.Priority))
        {
            if (!prices.TryGetValue(source.SourceId.Trim(), out var price)
                || price.Unit == SecurityPriceUnit.Unspecified || !Enum.IsDefined(price.Unit))
                continue;
            var assessment = StaleMarkPolicy.Evaluate(securityId, accountId, hierarchy, price.SourceId, price.PriceAsOf, asOf);
            if (assessment.Outcome == MarkFreshness.Blocked)
                continue;
            // Raw denotes an explicit operator choice, rather than hierarchy golden-copy approval.
            var selection = new SecurityPriceGoldenCopyDto(securityId, price.Price, SecurityPriceKind.Raw,
                price.SourceId, price.PriceAsOf, assessment.Outcome == MarkFreshness.Stale, assessment.AgeDays, [], price.Unit,
                asOf, hierarchy.AsOf, knowledgeAsOf, Guid.NewGuid(), hierarchy)
            { Quotation = price.Quotation, QuoteCurrency = price.QuoteCurrency, Freshness = assessment };
            await _store.RetainPriceSelectionAsync(selection, accountId, ct).ConfigureAwait(false);
            result.Add(selection);
        }
        return result;
    }

    /// <summary>The currency a price that states none is read in: the security's own, as recorded at the cutoff.</summary>
    private async Task<string?> SecurityCurrencyAsync(Guid securityId, DateTimeOffset asOf, CancellationToken ct)
        => ProviderCurrencyCodes.Canonicalize((await _queryService.GetByIdAsOfAsync(securityId, asOf, ct).ConfigureAwait(false)
            ?? await _queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false))?.Currency);

    public async Task<IReadOnlyList<SecurityComparisonPriceDto>> GetComparisonPricesAsync(
        Guid securityId, CancellationToken ct = default)
    {
        var asOf = DateTimeOffset.UtcNow;
        var prices = PriceSelection.LatestEligible(await _store.GetRawPricesAsync(securityId, asOf, ct).ConfigureAwait(false), asOf);
        return prices.Values.OrderBy(p => p.SourceId, StringComparer.Ordinal)
            .Select(p => new SecurityComparisonPriceDto(p.SourceId, p.Price, p.PriceAsOf, null, p.Unit) { Quotation = p.Quotation, QuoteCurrency = p.QuoteCurrency }).ToArray();
    }
}
