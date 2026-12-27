using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.CashFlows.Arrangements;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;

namespace Meridian.Instruments.FixedIncome;

/// <summary>
/// Account-scoped ALM analysis over accepted bond holdings. Asset value, DV01 and scenario values come
/// from <see cref="IBondPortfolioRiskService"/>; scheduled receipts come from the same retained bond
/// calculation request; the liability discount basis is an explicitly selected retained Discount curve
/// version or a stated flat-rate assumption. Read-only: it writes no holdings, journals or orders.
/// </summary>
public sealed class AssetLiabilityAnalysisService(IBondPortfolioRiskService risk, IBondWorkflowService bonds,
    ISecurityCurveStore? curves = null, TimeProvider? clock = null) : IAssetLiabilityAnalysisService
{
    public const int MaxAdditionalDiscounts = 10;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<AssetLiabilityAnalysisResult> AnalyzeAsync(AccountCashForecastScopeDto scope,
        AssetLiabilityAnalysisRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        var now = _clock.GetUtcNow();
        if (request.Context is null || request.Context.SettlementDate is not { } start || request.Context.KnownAt is not { } knownAt
            || request.Context.AsOf == default || request.Context.AsOf.Offset != TimeSpan.Zero || knownAt.Offset != TimeSpan.Zero
            || knownAt > now || request.Context.AsOf > now)
            throw new ArgumentException("Explicit UTC economic, settlement and knowledge cutoffs that are not in the future are required.", nameof(request));
        if (request.HorizonEnd < start || request.HorizonEnd.DayNumber - start.DayNumber > 366 * 50)
            throw new ArgumentException("The horizon must end on or after the analysis start and within 50 years.", nameof(request));
        if (!Enum.IsDefined(request.Buckets) || request.ParallelShiftBps is <= 0m or > 1000m
            || request.Dv01MatchTolerancePercent is < 0m or > 100m || request.OpeningLiquidity is null
            || request.OpeningLiquidity.Any(o => o is null || o.Currency is not { Length: 3 } || string.IsNullOrWhiteSpace(o.Source) || o.MinimumReserve < 0m))
            throw new ArgumentException("Bucket frequency, a 0–1000bp parallel shock, a 0–100% DV01 tolerance and sourced opening liquidity rows are required.", nameof(request));
        if ((request.Liabilities is null) == (request.ArrangementDefinition is null))
            throw new ArgumentException("Supply exactly one liability source: a manual profile or a hypothetical arrangement.", nameof(request));
        var arrangement = request.ArrangementDefinition is { } definition
            ? ProjectBorrowerLiabilities(definition, start, knownAt)
            : null;
        var profile = arrangement?.Profile ?? request.Liabilities!;
        var profileErrors = AssetLiabilityEngine.ValidateProfile(profile);
        if (profileErrors.Count > 0)
            throw new ArgumentException(string.Join(" ", profileErrors), nameof(request));
        var asOfDate = DateOnly.FromDateTime(request.Context.AsOf.UtcDateTime);
        var pillars = request.SteepeningPillars ?? BondPortfolioRiskService.DefaultSteepeningPillars(asOfDate);
        if (pillars.Count > 50 || pillars.Any(p => p is null || p.ShiftBps is < -1000m or > 1000m))
            throw new ArgumentException("At most 50 steepening pillars within ±1000bp are supported.", nameof(request));

        var tenors = request.KeyRateTenorsYears ?? AlmKeyRateDefaults.TenorsYears;
        if (tenors.Count > 10 || tenors.Any(t => t is < 1 or > 50) || tenors.Distinct().Count() != tenors.Count)
            throw new ArgumentException("At most 10 distinct key-rate tenors between 1 and 50 years are supported.", nameof(request));
        var keyRates = AlmEconomics.KeyRates(start, tenors);
        var reinvestment = request.Reinvestment ?? [];
        if (reinvestment.Any(r => r is null || r.Currency is not { Length: 3 } || !r.Currency.All(char.IsAsciiLetterUpper)
                || r.AnnualEffectiveRate is <= -1m or > 1m || string.IsNullOrWhiteSpace(r.Label))
            || reinvestment.GroupBy(r => r.Currency, StringComparer.Ordinal).Any(g => g.Count() > 1))
            throw new ArgumentException("Each reinvestment assumption needs an ISO currency, a rate above -100% and at most 100%, a stated label and at most one row per currency.", nameof(request));

        var stressErrors = AssetLiabilityEngine.ValidateFundingStresses(request.FundingStresses);
        if (stressErrors.Count > 0)
            throw new ArgumentException(string.Join(" ", stressErrors), nameof(request));

        if (request.AssetSpreadWideningBps is <= 0m or > 1000m)
            throw new ArgumentException("Asset spread widening must be above 0bp and at most 1000bp; omit it to skip the scenario.", nameof(request));

        var issues = new List<string>();
        var discount = await ResolveDiscountAsync(curves, request.LiabilityDiscount, start, knownAt, issues, ct).ConfigureAwait(false);

        var additional = await ResolveAdditionalDiscountsAsync(curves, request, discount, start, knownAt, issues, ct).ConfigureAwait(false);

        var portfolio = await risk.CalculateAsync(scope, new BondPortfolioRiskRequest(request.Context, request.ParallelShiftBps,
                request.AssetSpreadWideningBps ?? 0m, pillars), ct)
            .ConfigureAwait(false);
        issues.AddRange(portfolio.Issues);
        var assets = new List<AlmAssetPositionDto>();
        foreach (var position in portfolio.Positions)
        {
            ct.ThrowIfCancellationRequested();
            var asset = await BuildAssetAsync(bonds, position, start, keyRates, ct).ConfigureAwait(false);
            if (asset.CashFlowsUnavailable)
                issues.Add($"Security {position.SecurityId}: scheduled receipts are unavailable; its currency ladder is incomplete.");
            assets.Add(asset);
        }

        var runId = string.IsNullOrWhiteSpace(request.RunId) ? Guid.NewGuid().ToString("D") : request.RunId.Trim();
        var result = AssetLiabilityEngine.Build(new(runId, scope, request.Context, start, request.HorizonEnd, portfolio.HoldingsBatchId,
            portfolio.HoldingsContentHash, profile, discount, assets, request.OpeningLiquidity, request.Buckets,
            request.ParallelShiftBps, pillars, request.Dv01MatchTolerancePercent, issues, now)
        {
            // Portfolio-level issues identify excluded or unreconciled holdings; position-level
            // pricing and scenario warnings alone do not invalidate an otherwise known schedule.
            HoldingsPopulationIncomplete = portfolio.HoldingsBatchId is null || portfolio.Issues.Count > 0,
            KeyRates = keyRates,
            Reinvestment = reinvestment,
            FundingStresses = request.FundingStresses ?? [],
            AdditionalDiscounts = additional,
            AssetSpreadWideningBps = request.AssetSpreadWideningBps
        });
        return result with { ArrangementLiability = arrangement };
    }

    /// <summary>One held or hypothetical position as engine input: its model values plus the scheduled receipts of the same calculation.</summary>
    internal static async Task<AlmAssetPositionDto> BuildAssetAsync(IBondWorkflowService bonds, BondPortfolioRiskPosition position,
        DateOnly start, IReadOnlyList<AlmKeyRateDto> keyRates, CancellationToken ct)
    {
        var local = new List<string>(position.Issues);
        var flows = new List<AlmAssetCashFlowDto>();
        var cashFlowsUnavailable = true;
        var optional = false;
        var curveDiscounted = false;
        var sign = Math.Sign(position.SignedOriginalFace);
        if (position.HoldingTermsConflict)
            local.Add("The accepted holding conflicts with the modeled terms; its scheduled receipts cannot be established.");
        else if (position.CalculationRequest is null)
            local.Add("No retained calculation request is available for scheduled receipts.");
        else
        {
            var model = await bonds.CalculateAsync(position.CalculationRequest, ct).ConfigureAwait(false);
            if (model is null || model.IsBlocked)
                local.Add("Scheduled receipts are unavailable from the retained bond calculation.");
            else
            {
                cashFlowsUnavailable = false;
                optional = model.ExerciseScenarios.Count > 0;
                curveDiscounted = model.Inputs.Any(i => i.Kind == "Curve:Discount");
                flows.AddRange(model.CashFlows.Where(f => f.PaymentDate > start)
                    .Select(f => new AlmAssetCashFlowDto(position.SecurityId, f.PaymentDate, model.Currency,
                        sign * f.Interest, sign * f.Principal, f.IsForecast)));
                if (optional)
                    local.Add("Embedded exercise rights: receipts are scheduled to final maturity; an exercise would change timing and amount.");
                if (model.CashFlows.Any(f => f.IsForecast))
                    local.Add("Some receipts are projected from forward or index curves and are labelled forecast.");
            }
        }
        var keyRateDv01s = curveDiscounted && position.PresentValue is not null && position.CalculationRequest is { } calculation
            ? await AssetKeyRatesAsync(bonds, calculation, sign, keyRates, local, ct).ConfigureAwait(false)
            : null;
        return new(position.SecurityId, position.Currency, position.SignedOriginalFace, position.PresentValue, position.Dv01,
            position.Scenarios, flows, optional, curveDiscounted, local)
        { CashFlowsUnavailable = cashFlowsUnavailable, KeyRateDv01s = keyRateDv01s };
    }

    public async Task<AssetLiabilityRunComparisonDto> CompareAsync(AssetLiabilityAnalysisResult baseline,
        AssetLiabilityAnalysisResult compare, CancellationToken ct = default)
    {
        var comparison = AssetLiabilityRunHistory.Compare(baseline, compare);
        var factors = new Dictionary<string, AlmRetainedFactor>(StringComparer.Ordinal);
        foreach (var basis in (baseline.AdditionalLiabilityDiscounts ?? []).Append(baseline.LiabilityDiscount).OfType<AlmDiscountBasisDto>())
            factors[basis.Currency] = await RetainedFactorAsync(basis, ct).ConfigureAwait(false);
        return comparison with { SurplusAttribution = AssetLiabilitySurplusAttribution.Build(baseline, compare, factors) };
    }

    /// <summary>
    /// The base run's discount basis at any valuation date, read back by its exact retained identity. A
    /// missing version or changed content is reported rather than replaced by another curve.
    /// </summary>
    private async Task<AlmRetainedFactor> RetainedFactorAsync(AlmDiscountBasisDto basis, CancellationToken ct)
    {
        if (basis.FlatAnnualEffectiveRate is { } rate)
            return new((valuation, payment) => AlmEconomics.FlatDiscountFactor(rate, valuation, payment), null);
        var version = curves is not null && basis.CurveId is { } curveId && basis.CurveVersionId is { } versionId
            ? await curves.GetVersionByIdAsync(curveId, versionId, ct).ConfigureAwait(false)
            : null;
        if (version is null)
            return new(null, "The base run's discount curve version is no longer available.");
        if (!string.Equals(version.ContentSha256, basis.CurveContentSha256, StringComparison.Ordinal))
            return new(null, "The base run's discount curve content no longer matches its retained hash.");
        return new((valuation, payment) => SecurityCurveRules.DiscountFactorAt(version, valuation, payment), null);
    }

    /// <summary>
    /// Fully reprices one holding under ±1bp triangular key-rate bumps with the same retained calculation
    /// request as its baseline. A blocked repricing leaves that key rate unavailable rather than zero.
    /// </summary>
    private static async Task<IReadOnlyList<AlmKeyRateValueDto>?> AssetKeyRatesAsync(IBondWorkflowService bonds, BondWorkflowRequest calculation, int sign,
        IReadOnlyList<AlmKeyRateDto> keyRates, List<string> issues, CancellationToken ct)
    {
        if (keyRates.Count == 0)
            return null;
        var values = new List<AlmKeyRateValueDto>(keyRates.Count);
        for (var index = 0; index < keyRates.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var down = await bonds.CalculateAsync(calculation with
            { RatePillars = AlmEconomics.KeyRatePillars(keyRates, index, -AssetLiabilityEngine.KeyRateBumpBps) }, ct).ConfigureAwait(false);
            var up = await bonds.CalculateAsync(calculation with
            { RatePillars = AlmEconomics.KeyRatePillars(keyRates, index, AssetLiabilityEngine.KeyRateBumpBps) }, ct).ConfigureAwait(false);
            decimal? dv01 = down is { IsBlocked: false, PresentValue: { } downValue } && up is { IsBlocked: false, PresentValue: { } upValue }
                ? sign * (downValue - upValue) / (2m * AssetLiabilityEngine.KeyRateBumpBps) : null;
            if (dv01 is null)
                issues.Add($"Key rate {keyRates[index].Tenor}: complete repricing is unavailable.");
            values.Add(new(keyRates[index].Tenor, dv01));
        }
        return values;
    }

    private static AlmArrangementLiabilityEvidenceDto ProjectBorrowerLiabilities(
        FinancialArrangementDefinition definition, DateOnly start, DateTimeOffset knownAt)
    {
        if (definition.Perspective != ArrangementPerspective.Borrower || definition.Floating is not null
            || definition.Calls is { Count: > 0 })
            throw new ArgumentException("Arrangement liabilities require fixed-rate borrower terms without call provisions.");
        if (definition.Conventions is { } conventions &&
            (conventions.BusinessDayConvention is not (null or "Unadjusted") || conventions.AccrualAdjusted == true
                || conventions.PaymentLagBusinessDays is not (null or 0) || conventions.PaymentCalendars is { Count: > 0 }))
            throw new ArgumentException("Arrangement liabilities require unadjusted dates with no payment lag or payment calendar.");
        if (definition.Fees?.Any(f => f?.Kind == ArrangementFeeKind.AnnualOpeningBalance) == true)
            throw new ArgumentException("Annual opening-balance fees require a full arrangement preview and cannot be projected as a standalone contract.");
        if (definition.StartDate > start)
            throw new ArgumentException("The arrangement must start on or before the analysis date. Opening liquidity is supplied separately.");

        FinancialArrangementPreview preview;
        try
        {
            preview = FinancialArrangementBuilder.Preview(new(definition, start, knownAt));
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("Arrangement payments exceed the supported decimal range.", nameof(definition), ex);
        }
        if (!preview.IsCalculated || preview.EngineResult is not { ResolvedContract: { } contract } projection)
            throw new ArgumentException("Arrangement liabilities could not be calculated. "
                + string.Join(" ", preview.Diagnostics
                    .Where(issue => issue.Severity is ArrangementDiagnosticSeverity.Error or ArrangementDiagnosticSeverity.Unsupported)
                    .Select(issue => issue.Message)));
        if (preview.CashFlows.Any(line => line.Amount > 0m || line.Component is not
                (ArrangementCashFlowComponent.Principal or ArrangementCashFlowComponent.Interest or ArrangementCashFlowComponent.Fee)))
            throw new ArgumentException("Arrangement liabilities support outbound principal, interest and fees only. Borrower receipts cannot be treated as payments.");

        var flows = preview.CashFlows.Select((line, index) => new AlmLiabilityCashFlowDto(
            FormattableString.Invariant($"arrangement-{index + 1}"), line.Date, contract.Currency,
            -line.Amount, AlmLiabilityBasis.Projected, line.Component.ToString(), $"Component {line.ComponentId} ({line.RateBasis})")).ToArray();
        var profile = new AlmLiabilityProfileDto($"arrangement:{preview.DefinitionHash}", definition.Name,
            projection.Evidence.SourceVersion, "Hypothetical borrower arrangement",
            [.. preview.Assumptions,
                "Payments on or after the analysis start are included. Earlier payments are assumed to follow the authored schedule.",
                "Loan proceeds are outside the liability profile. Supply sourced opening cash before any fee the scenario still deducts.",
                "The rate sensitivity shifts discount rates only. It does not change the contractual fixed rates."], flows);
        return new(preview.DefinitionHash, projection.Evidence, profile);
    }

    /// <summary>
    /// Resolves the bases of further liability currencies. An unresolved basis leaves its currency unvalued; two bases
    /// for one currency are refused because the choice between them would be hidden.
    /// </summary>
    internal static async Task<IReadOnlyList<AlmResolvedDiscount>> ResolveAdditionalDiscountsAsync(ISecurityCurveStore? curves,
        AssetLiabilityAnalysisRequest request, AlmResolvedDiscount? primary, DateOnly start, DateTimeOffset knownAt, List<string> issues, CancellationToken ct)
    {
        if (request.AdditionalLiabilityDiscounts is not { Count: > 0 } selections)
            return [];
        if (request.LiabilityDiscount is null || selections.Count > MaxAdditionalDiscounts || selections.Any(s => s is null))
            throw new ArgumentException($"Select the first liability discount basis before adding others; at most {MaxAdditionalDiscounts} more are supported.", nameof(request));
        var resolved = new List<AlmResolvedDiscount>();
        foreach (var selection in selections)
        {
            if (await ResolveDiscountAsync(curves, selection, start, knownAt, issues, ct).ConfigureAwait(false) is not { } discount)
                continue;
            if (resolved.Append(primary).Any(other => other?.Basis.Currency == discount.Basis.Currency))
                throw new ArgumentException($"More than one liability discount basis was selected for {discount.Basis.Currency}.", nameof(request));
            resolved.Add(discount);
        }
        return resolved;
    }

    internal static async Task<AlmResolvedDiscount?> ResolveDiscountAsync(ISecurityCurveStore? curves, AlmLiabilityDiscountDto? selection, DateOnly start,
        DateTimeOffset knownAt, List<string> issues, CancellationToken ct)
    {
        if (selection is null)
        {
            issues.Add("No liability discount basis was selected; liability economic values, surplus and funding ratio are unavailable.");
            return null;
        }
        var usesCurve = selection.CurveId is not null || selection.CurveVersionId is not null;
        if (usesCurve == selection.FlatAnnualEffectiveRate is not null)
            throw new ArgumentException("Select exactly one liability discount basis: a retained curve version or a flat rate assumption.");
        if (!usesCurve)
        {
            var rate = selection.FlatAnnualEffectiveRate!.Value;
            if (rate <= -1m || rate > 1m || selection.Currency is not { Length: 3 } currency || string.IsNullOrWhiteSpace(selection.AssumptionLabel))
                throw new ArgumentException("A flat liability discount assumption needs a rate above -100% and at most 100%, a currency and a stated label.");
            return new(new("FlatAnnualEffectiveAssumption", currency, selection.AssumptionLabel.Trim(), null, null, null, null, rate),
                date => AlmEconomics.FlatDiscountFactor(rate, start, date));
        }
        if (selection.CurveId is not { } curveId || selection.CurveVersionId is not { } versionId)
            throw new ArgumentException("A curve basis must name both the curve and the exact retained version.");
        if (curves is null)
        {
            issues.Add("Retained curves are unavailable in this host; liability economic values are unavailable.");
            return null;
        }
        var definition = await curves.GetDefinitionAsync(curveId, ct).ConfigureAwait(false);
        var version = await curves.GetVersionByIdAsync(curveId, versionId, ct).ConfigureAwait(false);
        if (definition is null || version is null)
        { issues.Add("The selected liability discount curve version is not retained."); return null; }
        if (definition.Kind != SecurityCurveKind.Discount)
        { issues.Add($"Curve {definition.CurveKey} is a {definition.Kind} curve; liabilities are discounted only on a Discount curve."); return null; }
        if (version.RecordedAt > knownAt)
        { issues.Add($"Curve {definition.CurveKey} version {version.Version} was recorded after the knowledge cutoff."); return null; }
        if (version.AsOf > start)
        { issues.Add($"Curve {definition.CurveKey} version {version.Version} describes {version.AsOf:yyyy-MM-dd}, after the analysis start."); return null; }
        return new(new("RetainedDiscountCurve", definition.Currency, $"{definition.CurveKey} v{version.Version} ({definition.Source})",
                curveId, versionId, version.ContentSha256, version.AsOf, null),
            date => SecurityCurveRules.DiscountFactorAt(version, start, date));
    }
}
