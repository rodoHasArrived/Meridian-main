using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Microsoft.Extensions.Logging;

namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Reads day-count, factor, and corporate-action reference data from the Security Master and
/// projects it into <see cref="LedgerTaxLotBasisAdjustment"/>s that the ledger relief engine
/// consumes. This is the linkage between tax-lot / cost-basis accounting and Security Master
/// reference data: cost basis is relieved against factor- and corporate-action-restated,
/// day-count-amortized lots instead of their raw recorded quantity and unit cost.
/// </summary>
public interface ISecurityMasterCostBasisAdjustmentService
{
    /// <summary>
    /// Builds the reference-data basis adjustments for <paramref name="securityId"/> effective as
    /// of <paramref name="asOf"/>: forward/reverse splits and return-of-capital from corporate
    /// actions, pool-factor paydown (the dated factor schedule as of <paramref name="asOf"/>,
    /// falling back to the scalar current factor), and per-lot straight-line premium/discount
    /// amortization derived from the master's day-count convention.
    /// </summary>
    /// <param name="priorFactor">
    /// The pool factor already reflected in the lots' recorded face (default <c>1</c> — lots
    /// recorded at original face). A current factor below this produces a paydown adjustment.
    /// </param>
    Task<IReadOnlyList<LedgerTaxLotBasisAdjustment>> BuildAdjustmentsAsync(
        Guid securityId,
        IReadOnlyList<LedgerTaxLot> openLots,
        DateOnly asOf,
        decimal priorFactor = 1m,
        CancellationToken ct = default);

    /// <summary>
    /// Enriches <paramref name="baseInput"/> with the Security Master basis adjustments for
    /// <paramref name="securityId"/> and projects realized-gain relief. Equivalent to calling
    /// <see cref="BuildAdjustmentsAsync"/> and re-running
    /// <see cref="LedgerTaxLotReliefProjector.Project"/> with the adjustments applied.
    /// </summary>
    Task<LedgerTaxLotReliefProjection> ProjectReliefAsync(
        LedgerTaxLotReliefInput baseInput,
        Guid securityId,
        decimal priorFactor = 1m,
        CancellationToken ct = default);
}

/// <inheritdoc />
public sealed class SecurityMasterCostBasisAdjustmentService : ISecurityMasterCostBasisAdjustmentService
{
    private readonly ISecurityMasterQueryService _queryService;
    private readonly ILogger<SecurityMasterCostBasisAdjustmentService> _logger;

    public SecurityMasterCostBasisAdjustmentService(
        ISecurityMasterQueryService queryService,
        ILogger<SecurityMasterCostBasisAdjustmentService> logger)
    {
        _queryService = queryService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<LedgerTaxLotBasisAdjustment>> BuildAdjustmentsAsync(
        Guid securityId,
        IReadOnlyList<LedgerTaxLot> openLots,
        DateOnly asOf,
        decimal priorFactor = 1m,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(openLots);

        var adjustments = new List<LedgerTaxLotBasisAdjustment>();
        AddCorporateActionAdjustments(adjustments, await GetEffectiveActionsAsync(securityId, asOf, ct).ConfigureAwait(false), openLots, securityId, asOf);

        var security = await _queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        if (security is not null)
        {
            // One typed term resolve shared with the cash-flow projection path, so factor and
            // day-count reads cannot diverge from the terms the projections themselves use.
            var terms = StructuredCashFlowTermsResolver.Resolve(security);
            AddFactorAdjustment(adjustments, terms, security, asOf, priorFactor);
            AddAmortizationAdjustments(adjustments, security, terms, openLots, securityId, asOf);
        }

        return adjustments;
    }

    /// <inheritdoc />
    public async Task<LedgerTaxLotReliefProjection> ProjectReliefAsync(
        LedgerTaxLotReliefInput baseInput,
        Guid securityId,
        decimal priorFactor = 1m,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseInput);

        var adjustments = await BuildAdjustmentsAsync(securityId, baseInput.OpenLots, baseInput.SaleDate, priorFactor, ct)
            .ConfigureAwait(false);

        // Preserve any adjustments already carried on the base input (explicit caller overrides)
        // ahead of the ones sourced from the Security Master.
        var combined = baseInput.BasisAdjustments.Concat(adjustments).ToArray();

        // Every field of the base input has to be carried forward, not just the adjustments: the
        // wash-sale policy and replacement acquisitions were previously dropped here, so a caller
        // that resolved replacements lost them the moment it routed through Security Master
        // enrichment and silently recognized a loss the policy meant to defer.
        var enrichedInput = new LedgerTaxLotReliefInput(
            baseInput.Account,
            baseInput.SaleDate,
            baseInput.QuantitySold,
            baseInput.SalePrice,
            baseInput.ReliefMethod,
            baseInput.OpenLots,
            baseInput.FinancialAccountId,
            baseInput.SpecificLotIds,
            combined,
            baseInput.WashSalePolicy,
            baseInput.ReplacementAcquisitions)
        { ProceedsDecimals = baseInput.ProceedsDecimals };

        return LedgerTaxLotReliefProjector.Project(enrichedInput);
    }

    private async Task<IReadOnlyList<CorporateActionDto>> GetEffectiveActionsAsync(
        Guid securityId, DateOnly asOf, CancellationToken ct)
    {
        var actions = await _queryService.GetCorporateActionsAsync(securityId, ct).ConfigureAwait(false);
        if (actions is null || actions.Count == 0)
            return [];

        return CorporateActionEffectiveStateProjector.ProjectEffectiveActions(actions, EndOfDay(asOf));
    }

    private void AddCorporateActionAdjustments(
        List<LedgerTaxLotBasisAdjustment> adjustments,
        IReadOnlyList<CorporateActionDto> effectiveActions,
        IReadOnlyList<LedgerTaxLot> openLots,
        Guid securityId,
        DateOnly asOf)
    {
        foreach (var action in effectiveActions)
        {
            if (action.ExDate > asOf)
                continue;

            var reference = $"corp-action:{action.CorpActId:D}";

            // Read through the typed corporate-action terms: a return of capital whose per-unit
            // amount is recorded only in its payload relieves basis like one recorded in the column.
            var terms = CorporateActionTerms.From(action);
            if (terms is SplitCorporateActionTerms { Ratio: { } ratio } && ratio > 0m)
            {
                adjustments.Add(new LedgerTaxLotBasisAdjustment(
                    LedgerTaxLotBasisAdjustmentKind.Split, ratio, action.ExDate, securityId, LotId: null, reference).EnsureValid());
            }
            else if (terms is CashDistributionCorporateActionTerms { EventType: CorporateActionEventTypes.ReturnOfCapital, PositiveAmountPerUnit: { } perShare })
            {
                AddReturnOfCapitalAdjustments(adjustments, perShare, action, openLots, securityId, reference);
            }
        }
    }

    /// <summary>
    /// A per-unit return of capital relieves basis only on lots counted in shares or fund units: a
    /// commitment, face, notional or contract lot has no per-unit reading of the distribution, so
    /// those lots are left unadjusted and reported rather than having their basis silently reduced.
    /// </summary>
    private void AddReturnOfCapitalAdjustments(
        List<LedgerTaxLotBasisAdjustment> adjustments,
        decimal perUnit,
        CorporateActionDto action,
        IReadOnlyList<LedgerTaxLot> openLots,
        Guid securityId,
        string reference)
    {
        var securityLots = openLots
            .Where(lot => lot.SecurityId is null || lot.SecurityId == securityId)
            .ToArray();
        var incompatible = securityLots
            .Where(static lot => !IsUnitCounted(lot))
            .ToArray();
        if (incompatible.Length == 0)
        {
            adjustments.Add(new LedgerTaxLotBasisAdjustment(
                LedgerTaxLotBasisAdjustmentKind.ReturnOfCapital, perUnit, action.ExDate, securityId, LotId: null, reference).EnsureValid());
            return;
        }

        foreach (var lot in securityLots.Where(IsUnitCounted))
        {
            adjustments.Add(new LedgerTaxLotBasisAdjustment(
                LedgerTaxLotBasisAdjustmentKind.ReturnOfCapital, perUnit, action.ExDate, securityId, lot.LotId, reference).EnsureValid());
        }

        _logger.LogWarning(
            "Return of capital {CorporateActionId} for {SecurityId} left {LotCount} lot(s) unadjusted: lots measured in {UnitKinds} have no per-unit reading of the distribution.",
            action.CorpActId,
            securityId,
            incompatible.Length,
            string.Join(", ", incompatible.Select(static lot => lot.UnitKind).Distinct()));
    }

    private static bool IsUnitCounted(LedgerTaxLot lot)
        => lot.UnitKind is SecurityLotUnitKind.Shares or SecurityLotUnitKind.Units;

    private void AddFactorAdjustment(
        List<LedgerTaxLotBasisAdjustment> adjustments,
        StructuredCashFlowTerms terms,
        SecurityDetailDto security,
        DateOnly asOf,
        decimal priorFactor)
    {
        var securityId = security.SecurityId;
        if (priorFactor <= 0m)
        {
            _logger.LogDebug("Skipping factor adjustment for {SecurityId}: prior factor {PriorFactor} is not positive.", securityId, priorFactor);
            return;
        }

        // The dated factor schedule (factor in effect on asOf) takes priority over the scalar
        // currentFactor — the same sourcing rule the cash-flow projector applies — so cost-basis
        // relief and projected paydowns read one factor for the same date.
        var (currentFactor, _, fromSchedule) = SecurityPrincipalBalance.ResolveFactor(security, terms, asOf);
        if (currentFactor is not > 0m)
            return;

        var ratio = currentFactor.Value / priorFactor;
        if (ratio >= 1m)
            return; // No paydown (factor unchanged or increased): nothing to relieve from basis.

        var reference = fromSchedule
            ? "factor-schedule"
            : "current-factor";
        adjustments.Add(new LedgerTaxLotBasisAdjustment(
            LedgerTaxLotBasisAdjustmentKind.Factor, ratio, asOf, securityId, LotId: null, reference).EnsureValid());
    }

    private void AddAmortizationAdjustments(
        List<LedgerTaxLotBasisAdjustment> adjustments,
        SecurityDetailDto security,
        StructuredCashFlowTerms terms,
        IReadOnlyList<LedgerTaxLot> openLots,
        Guid securityId,
        DateOnly asOf)
    {
        // Registry-driven: amortization applies exactly to the classes the shared catalog marks as
        // par-priced (canonical names and vendor aliases like "MBS" both resolve there).
        if (!SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).AmortizesTowardPar)
            return;
        if (terms.MaturityDate is not DateOnly maturity)
            return;

        var context = new DayCountPeriodContext([], null, TerminationDate: maturity);

        // Relief unit cost is money per recorded quantity, not a market quote. The lot's shared
        // quantity states how much face one recorded unit carries, whether one or one hundred.
        // Amortization moves that monetary unit cost toward the face per recorded unit.
        var amortizeTo = asOf < maturity ? asOf : maturity;

        foreach (var lot in openLots)
        {
            // Reference-data amortization only applies to lots explicitly linked to this security;
            // unlinked lots (no SecurityId) relieve at their recorded basis.
            if (lot.SecurityId != securityId)
                continue;
            if (lot.UnitKind != SecurityLotUnitKind.FaceValue)
                throw new InvalidOperationException(
                    $"Lot '{lot.LotId}' is measured in {lot.UnitKind}; par amortization requires a face-value lot.");
            if (lot.AcquiredDate >= amortizeTo || lot.AcquiredDate >= maturity)
                continue;

            var parPerUnit = LotQuantity.Of(lot).EconomicUnits / lot.Quantity;
            var premiumOrDiscount = lot.UnitCost - parPerUnit;
            if (premiumOrDiscount == 0m)
                continue;

            // Only a premium or discount needs a basis convention. Never silently replace
            // ICMA reference periods or a BUS/252 calendar with an analytics approximation.
            if (!DayCountConventions.TryParseTerm(terms.DayCountConvention, out var convention))
                throw new InvalidOperationException($"Lot '{lot.LotId}' requires a recognized day count for amortization.");
            if (!DayCountConventions.TryFraction(convention, lot.AcquiredDate, amortizeTo, context, out var elapsed, out var reason)
                || !DayCountConventions.TryFraction(convention, lot.AcquiredDate, maturity, context, out var life, out reason))
                throw new InvalidOperationException($"Lot '{lot.LotId}' cannot apply day count '{terms.DayCountConvention}': {reason}");
            if (life <= 0m)
                continue;

            var fraction = elapsed / life;
            if (fraction <= 0m)
                continue;
            if (fraction > 1m)
                fraction = 1m;

            // Signed per-unit delta that moves basis toward par: premium (unit cost > par) yields a
            // negative delta (write-down); discount (unit cost < par) yields a positive delta.
            // Keep decimal precision until monetary relief is rounded. Rounding a per-face delta
            // here loses cents on large holdings and depends on the lot's chosen quantity unit.
            var delta = (parPerUnit - lot.UnitCost) * fraction;
            if (delta == 0m)
                continue;

            adjustments.Add(new LedgerTaxLotBasisAdjustment(
                LedgerTaxLotBasisAdjustmentKind.Amortization, delta, asOf, securityId, lot.LotId, "straight-line-amortization").EnsureValid());
        }
    }

    private static DateTimeOffset EndOfDay(DateOnly date)
        => new(date.ToDateTime(new TimeOnly(23, 59, 59)), TimeSpan.Zero);
}
