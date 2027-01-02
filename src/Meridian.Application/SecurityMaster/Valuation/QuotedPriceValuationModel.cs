using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;

namespace Meridian.Application.SecurityMaster.Valuation;

/// <summary>
/// The quoted-price model: the golden-copy price selected through the pricing hierarchy in force at
/// the as-of and knowledge cutoffs. The pricing lane's staleness verdict is reported as a
/// diagnostic, not re-decided, and the selection receipt is the result's input. Every evaluation
/// retains a selection receipt, exactly as the golden-copy read does. The market value follows the
/// price's quote unit: percent of par on the outstanding face after applicable factors and
/// completed contractual principal payments, or currency per unit on units. A contract class is
/// scaled by its multiplier, or refused when that is missing or the contract is margined daily. A
/// price that states another currency is refused; pence on a GBP security is converted exactly.
/// </summary>
public sealed class QuotedPriceValuationModel : ISecurityValuationModel
{
    public const string Key = "quoted-price";
    // V4 combines dated pool factors with V3's contract units and quote currency rules.
    public const string Version = "v4";

    private readonly ISecurityMasterPricingService _pricing;

    private readonly ISecurityFactorObservationStore? _factorObservations;

    public QuotedPriceValuationModel(ISecurityMasterPricingService pricing, ISecurityFactorObservationStore? factorObservations = null)
    {
        _pricing = pricing ?? throw new ArgumentNullException(nameof(pricing));
        _factorObservations = factorObservations;
    }

    public SecurityValuationModelKind Kind => SecurityValuationModelKind.QuotedPrice;

    public string ModelKey => Key;

    public string ModelVersion => Version;

    public async Task<SecurityValuationResult> ValueAsync(SecurityValuationRequest request, SecurityDetailDto security, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(security);
        var knowledgeAsOf = request.KnownAt ?? DateTimeOffset.UtcNow;

        var selection = await _pricing
            .GetGoldenCopyPriceAsOfAsync(security.SecurityId, request.AccountId, request.AsOf, ct, request.KnownAt)
            .ConfigureAwait(false);
        return await EvaluateSelectionAsync(request, security, selection, knowledgeAsOf, ct).ConfigureAwait(false);
    }

    // A passive prerequisite check uses precisely the same price, currency and outstanding-face
    // rules as valuation. Only ValueAsync selects and retains a receipt.
    internal async Task<SecurityValuationResult> EvaluateSelectionAsync(SecurityValuationRequest request,
        SecurityDetailDto security, SecurityPriceGoldenCopyDto? selection, DateTimeOffset knowledgeAsOf, CancellationToken ct)
    {
        if (selection is null)
        {
            return SecurityValuationResult.Blocked(
                request, security, Kind, Key, Version, knowledgeAsOf,
                [new SecurityValuationBlockerDto("NoPriceSelection", "No pricing hierarchy is in force at the as-of date, or no typed price observation is eligible under it.")]);
        }

        if (selection.Quotation is { Basis: SecurityPriceBasis.Dirty })
            return SecurityValuationResult.Blocked(request, security, Kind, Key, Version, knowledgeAsOf,
                [new SecurityValuationBlockerDto("PriceBasisRequiresNormalization",
                    "The retained dirty quote includes accrued interest. Review settlement-aware clean/dirty normalization before quoted-price valuation.")]);

        var diagnostics = new List<string>();
        if (selection.IsStaleFallback)
        {
            diagnostics.Add($"StaleFallback: the selected source '{selection.SelectedSource}' is {selection.DaysStale ?? 0} day(s) old, beyond its hierarchy allowance.");
        }

        var inCurrency = SecurityPriceCurrency.Express(
            selection.GoldenCopyPrice, selection.Unit, selection.QuoteCurrency, security.Currency);
        if (inCurrency.Blocker is { } currencyBlocker)
            return SecurityValuationResult.Blocked(request, security, Kind, Key, Version, knowledgeAsOf, [currencyBlocker]);
        if (inCurrency.Diagnostic is { } currencyDiagnostic)
            diagnostics.Add(currencyDiagnostic);

        if (!SecurityValuationMarketValues.TryScaleToEconomicUnits(
                security, request.Quantity, selection.Unit, diagnostics, out var economicUnits, out var lotBlocker))
            return SecurityValuationResult.Blocked(request, security, Kind, Key, Version, knowledgeAsOf, [lotBlocker]);

        // The market-value function follows the selected price's quote unit; a percent-of-par quote
        // scales the face by the same opening outstanding balance as the cash-flow projection.
        var asOfDate = DateOnly.FromDateTime(request.AsOf.UtcDateTime.Date);
        var inputs = new List<SecurityValuationInputDto>
        {
            new("PriceSelectionReceipt", selection.SelectedSource, selection.SelectionReceiptId,
                AsOf: selection.PriceAsOf, RecordedAt: selection.KnowledgeAsOf)
        };
        decimal? factor = null;
        if (request.Quantity.HasValue && selection.Unit == SecurityPriceUnit.PercentOfPar
            && SecurityAssetClassCatalog.GetOrDefault(security.AssetClass) is
        { CarriesBondCouponStructure: true } or { CashFlowBehavior: SecurityCashFlowBehavior.FactorAmortizing })
        {
            SecurityValuationResult Refuse(string reason) => SecurityValuationResult.Blocked(request, security,
                Kind, Key, Version, selection.KnowledgeAsOf ?? knowledgeAsOf,
                [new SecurityValuationBlockerDto("MissingOpeningPrincipalInput", reason)], inputs, diagnostics);
            StructuredCashFlowTerms terms;
            try
            {
                terms = StructuredCashFlowTermsResolver.Resolve(security);
            }
            catch (SecurityScheduleValidationException invalid)
            {
                return Refuse(invalid.Message);
            }

            StructuredFactorScheduleEntry[]? observations = null;
            if (_factorObservations is not null)
            {
                if (request.KnownAt.HasValue && selection.KnowledgeAsOf.HasValue && request.KnownAt != selection.KnowledgeAsOf)
                    return Refuse("The price and principal require the same knowledge cutoff.");
                var observed = await BondPrincipalEvidence.ReadFactorsAsync(_factorObservations, security.SecurityId,
                    selection.KnowledgeAsOf ?? knowledgeAsOf, ct).ConfigureAwait(false);
                if (observed.Blocker is { } invalid)
                    return Refuse(invalid);
                observations = observed.Entries;
                terms = StructuredCashFlowTermsFactorObservations.Apply(terms, observations);
            }
            if (BondPrincipalEvidence.MissingInput(security, terms, asOfDate) is { } reason)
                return Refuse(reason);
            var opening = BondPrincipalEvidence.Describe(security, terms, asOfDate, observations);
            factor = opening.OutstandingFace / opening.OriginalFace;
            var input = opening.Input;
            inputs.Add(new(input.Kind, input.Key, input.VersionId, input.Version, input.ContentSha256, input.AsOf));
        }

        var marketValue = SecurityValuationMarketValues.Compute(security, economicUnits, inCurrency.Price,
            selection.Unit, asOfDate, diagnostics, factor);
        return new SecurityValuationResult(
            security.SecurityId,
            Kind,
            Key,
            Version,
            request.AsOf,
            selection.KnowledgeAsOf ?? knowledgeAsOf,
            security.Currency,
            inCurrency.Price,
            selection.Unit,
            PresentValue: null,
            request.Quantity,
            marketValue,
            selection.PriceAsOf,
            SecurityValuationObservability.QuotedPrice,
            inputs,
            diagnostics,
            []);
    }
}
