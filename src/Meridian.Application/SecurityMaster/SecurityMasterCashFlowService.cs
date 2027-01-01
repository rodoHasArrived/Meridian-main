using Meridian.Application.SecurityMaster.CashFlow;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Contracts.SecurityMaster.Schedules;
using Meridian.Instruments;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;



namespace Meridian.Application.SecurityMaster;

/// <summary>
/// Manages structured cash flow source assignments and delegates projections to
/// <see cref="IStructuredCashFlowProvider"/> implementations.
/// Client-provided sources take precedence and remain until explicitly changed,
/// consistent with the cash flow source governance model.
/// </summary>
/// <remarks>
/// Economic terms are resolved once, up front, into a typed <see cref="StructuredCashFlowTerms"/> via
/// <see cref="StructuredCashFlowTermsResolver"/> rather than probed inline; source freshness is
/// surfaced as a typed <see cref="StructuredCashFlowStaleness"/> on every projection. Governed recurring
/// accruals use the amortization bridge's explicit accrual window. A record that declares
/// schedule conventions (ADR-025) projects through the schedule kernel instead of the legacy coupon
/// walk (SecurityMasterCashFlowService.DeclaredConventions.cs).
/// </remarks>
public sealed partial class SecurityMasterCashFlowService : ISecurityMasterCashFlowService
{
    private readonly ISecurityMasterCashFlowStore _store;
    private readonly IReadOnlyList<IStructuredCashFlowProvider> _providers;
    private readonly ISecurityMasterQueryService _queryService;
    private readonly ILogger<SecurityMasterCashFlowService> _logger;
    private readonly ISecurityForwardCurveProvider? _forwardCurves;
    private readonly IBusinessDayCalendarSource? _calendars;
    private readonly IBondCalculationPolicy? _bondPolicy;
    private readonly ISecurityCashFlowReceiptStore? _receiptStore;
    private readonly InstrumentProjectionRegistry _instruments;
    private readonly TimeProvider _clock;
    private readonly ISecurityTermsValidTimeReader? _validTime;
    private readonly ISecurityFactorObservationStore? _factorObservations;

    private static readonly TimeSpan StalenessThreshold = TimeSpan.FromDays(7);

    public SecurityMasterCashFlowService(
        ISecurityMasterCashFlowStore store,
        IEnumerable<IStructuredCashFlowProvider> providers,
        ISecurityMasterQueryService queryService,
        ILogger<SecurityMasterCashFlowService> logger,
        ISecurityForwardCurveProvider? forwardCurves = null,
        IBondCalculationPolicy? bondPolicy = null,
        ISecurityCashFlowReceiptStore? receiptStore = null,
        InstrumentProjectionRegistry? instruments = null)
        : this(null, store, providers, queryService, logger, forwardCurves, bondPolicy, receiptStore, instruments: instruments)
    {
    }

    /// <summary>Composes declared schedules with the host's explicit calendar source.</summary>
    public SecurityMasterCashFlowService(
        IBusinessDayCalendarSource? calendars,
        ISecurityMasterCashFlowStore store,
        IEnumerable<IStructuredCashFlowProvider> providers,
        ISecurityMasterQueryService queryService,
        ILogger<SecurityMasterCashFlowService> logger,
        ISecurityForwardCurveProvider? forwardCurves = null,
        IBondCalculationPolicy? bondPolicy = null,
        ISecurityCashFlowReceiptStore? receiptStore = null,
        TimeProvider? clock = null,
        ISecurityTermsValidTimeReader? validTime = null,
        ISecurityFactorObservationStore? factorObservations = null,
        InstrumentProjectionRegistry? instruments = null)
    {
        _instruments = instruments ?? InstrumentProjectionRegistry.Default;
        _clock = clock ?? TimeProvider.System;
        // ADR-034: with a valid-time reader the calculated schedule is period-correct; without one
        // (hosts without the PostgreSQL event store) it projects from the latest recorded terms.
        _validTime = validTime;
        _store = store;
        _providers = providers?.ToList() ?? [];
        _queryService = queryService;
        _logger = logger;
        _forwardCurves = forwardCurves;
        _calendars = calendars;
        _bondPolicy = bondPolicy;
        _receiptStore = receiptStore;
        _factorObservations = factorObservations;
    }

    /// <summary>
    /// The business-day calendars declared schedule conventions resolve against (ADR-025), or null when
    /// the host composed none; an unknown calendar id never falls back to weekends only.
    /// </summary>
    internal IBusinessDayCalendarSource? CalendarSource => _calendars;
    internal SecurityMasterOptions? ImpactGuardOptions => (_store as ISecurityMasterImpactGuardParticipant)?.ImpactGuardOptions;

    public Task<SecurityCashFlowSourceDto?> GetCashFlowSourceAsync(Guid securityId, CancellationToken ct = default)
        => _store.GetSourceAsync(securityId, ct);

    public async Task<bool> UpsertCashFlowSourceAsync(UpsertCashFlowSourceRequest request, CancellationToken ct = default)
    {
        var existing = await _store.GetSourceAsync(request.SecurityId, ct).ConfigureAwait(false);

        // Client-provided sources remain authoritative against automated provider refreshes; an
        // operator can still clear them with an explicit Force update (e.g. when the client source
        // is stale or expired).
        if (existing is { IsClientOverride: true } && !request.IsClientOverride && !request.Force)
        {
            _logger.LogWarning(
                "Skipped cash flow source update for {SecurityId}: existing client-provided source is authoritative (use Force to override).",
                request.SecurityId);
            return false;
        }

        var record = new SecurityCashFlowSourceDto(
            request.SecurityId,
            request.SourceKind,
            _clock.GetUtcNow(),
            request.IsClientOverride,
            request.ClientConfirmedBy,
            request.IsClientOverride ? _clock.GetUtcNow() : null)
        {
            RecordedBy = string.IsNullOrWhiteSpace(request.Actor) ? null : request.Actor.Trim()
        };

        await _store.UpsertSourceAsync(record, ct).ConfigureAwait(false);
        return true;
    }

    public Task<StructuredCashFlowProjectionDto?> GetProjectionAsync(
        Guid securityId, StructuredCashFlowScenario scenario, CancellationToken ct = default)
        => GetLiveProjectionAsync(securityId, scenario, null, ct);

    public Task<StructuredCashFlowProjectionDto?> GetProjectionAsOfAsync(
        Guid securityId, StructuredCashFlowScenario scenario, DateTimeOffset asOf, CancellationToken ct = default)
        => GetLiveProjectionAsync(securityId, scenario, asOf, ct);

    private async Task<StructuredCashFlowProjectionDto?> GetLiveProjectionAsync(
        Guid securityId, StructuredCashFlowScenario scenario, DateTimeOffset? economicDate, CancellationToken ct)
    {
        EnsureDefinedScenario(scenario);
        var knownAt = _clock.GetUtcNow();
        var asOf = economicDate ?? knownAt;
        var assignment = await _store.GetSourceAsync(securityId, ct).ConfigureAwait(false);
        if (assignment is null)
        {
            _logger.LogDebug("No cash flow source assigned for security {SecurityId}.", securityId);
            return null;
        }

        var staleness = EvaluateStaleness(assignment.LastUpdatedUtc, knownAt);
        if (staleness == StructuredCashFlowStaleness.Stale)
        {
            _logger.LogWarning(
                "Cash flow source for security {SecurityId} was last updated {DaysAgo} days ago and is marked stale; ledger posting is gated.",
                securityId,
                (int)(knownAt - assignment.LastUpdatedUtc!.Value).TotalDays);
        }

        // Client-provided source: no external provider delegation; caller must supply projections directly.
        if (assignment.SourceKind == StructuredCashFlowSourceKind.ClientProvided)
        {
            _logger.LogDebug(
                "Security {SecurityId} uses client-provided cash flows; no provider projection available.",
                securityId);
            return null;
        }

        var security = await _queryService.GetByIdAsync(securityId, ct).ConfigureAwait(false);
        if (security is null)
        {
            _logger.LogWarning(
                "Security {SecurityId} not found when retrieving cash flow projections.", securityId);
            return null;
        }

        // A malformed stored schedule blocks the projection with its path, as every other refusal does.
        StructuredCashFlowProjectionDto InvalidSchedule(SecurityScheduleValidationException exception)
            => new(securityId, assignment.SourceKind, scenario, asOf, [], staleness, assignment.LastUpdatedUtc,
                BlockedReason: exception.Message)
            { Blocker = new SecurityCashFlowBlockerDto("InvalidEconomicSchedule", exception.Message) };

        try
        {
            if (_bondPolicy is not null && await _bondPolicy.GetBlockerAsync(security, ct).ConfigureAwait(false) is { } policyReason)
                return new StructuredCashFlowProjectionDto(securityId, assignment.SourceKind, scenario, asOf, [], BlockedReason: policyReason);
        }
        catch (SecurityScheduleValidationException exception) { return InvalidSchedule(exception); }

        if (assignment.SourceKind is StructuredCashFlowSourceKind.CalculatedBullet
            or StructuredCashFlowSourceKind.CalculatedSinker)
        {
            // Curves are read as of the projection date, not the wall clock, so a valuation as of
            // another date projects floating legs from the curve in force on that date.
            IReadOnlyDictionary<string, SecurityForwardCurve> forwardCurves;
            try
            {
                forwardCurves = await LoadForwardCurvesAsync(security, DateOnly.FromDateTime(asOf.UtcDateTime.Date), ct).ConfigureAwait(false);
            }
            catch (SecurityScheduleValidationException exception) { return InvalidSchedule(exception); }

            // AsOf selects payment dates. The live view uses the factors known now, including
            // corrections to past dates. Every valid-time period must see the same revisions.
            IReadOnlyList<StructuredFactorScheduleEntry>? factors = null;
            if (_factorObservations is not null)
            {
                var observed = await BondPrincipalEvidence.ReadFactorsAsync(_factorObservations, securityId, knownAt, ct)
                    .ConfigureAwait(false);
                if (observed.Blocker is { } invalid)
                    return new StructuredCashFlowProjectionDto(securityId, assignment.SourceKind, scenario, asOf, [],
                        staleness, assignment.LastUpdatedUtc, BlockedReason: invalid)
                    { Blocker = new("InvalidFactorObservations", invalid) };
                factors = observed.Entries;
            }

            // Also called for earlier term periods, whose schedules can be malformed after the latest is repaired.
            StructuredCashFlowProjectionDto Project(SecurityDetailDto terms)
            {
                try
                {
                    return SecurityCashFlowScheduleRowCodec.Current(_instruments.Project(new InstrumentProjectionInput(
                        terms, assignment.SourceKind, scenario, staleness, assignment.LastUpdatedUtc, asOf,
                        _calendars, forwardCurves, RetainLegIntervals: _validTime is not null)
                    { FactorObservations = factors }));
                }
                catch (SecurityScheduleValidationException exception) { return InvalidSchedule(exception); }
            }

            var projection = await ComposeValidTimeProjectionAsync(security, Project(security), asOf, Project, ct)
                .ConfigureAwait(false);
            if (projection.BlockedReason is not null && projection.TermsUsed is null)
                return projection;
            if (projection.ScheduleEvidence is { CoverageGaps.Count: > 0 } evidence)
            {
                // Coverage gaps are informational (ADR-025 decision 2): the schedule still projects.
                var firstGap = evidence.CoverageGaps[0];
                _logger.LogDebug(
                    "Declared schedule for {SecurityId} used calendar dates outside coverage: {CoverageGapCount} calendar(s), first {FirstCalendarId} from {FirstDate}",
                    securityId,
                    evidence.CoverageGaps.Count,
                    firstGap.CalendarId,
                    firstGap.FirstDate);
            }

            return UsesNormalizedBasis(projection.TermsUsed!) ? projection with
            {
                IsNormalizedPer100 = true,
                BlockedReason = projection.BlockedReason ?? "Schedule is normalized per 100 units; retained principal or leg notional is required before ledger posting."
            } : projection;
        }

        var isin = security.Identifiers
            .FirstOrDefault(i => i.Kind == SecurityIdentifierKind.Isin)?.Value;

        var provider = _providers.FirstOrDefault(
            p => MapSourceKindToProviderId(assignment.SourceKind) == p.ProviderId);

        if (provider is null)
        {
            _logger.LogDebug(
                "No registered provider for source kind {SourceKind} for security {SecurityId}.",
                assignment.SourceKind, securityId);
            return null;
        }

        var providerProjection = await provider.GetProjectedCashFlowsAsync(
            securityId, isin, asOf, scenario, ct).ConfigureAwait(false);

        if (providerProjection is not null && providerProjection.Scenario != scenario)
        {
            var reason = $"Provider '{provider.ProviderId}' returned scenario '{providerProjection.Scenario}' for requested scenario '{scenario}'.";
            return new StructuredCashFlowProjectionDto(securityId, assignment.SourceKind, scenario, asOf, [],
                staleness, assignment.LastUpdatedUtc, BlockedReason: reason)
            { Blocker = new SecurityCashFlowBlockerDto("ProviderScenarioMismatch", reason) };
        }

        // Stamp freshness onto provider projections too so every consumer sees a consistent gate.
        return providerProjection is null
            ? null
            : providerProjection with
            {
                Staleness = staleness,
                SourceLastUpdatedUtc = assignment.LastUpdatedUtc
            };
    }

    private static StructuredCashFlowStaleness EvaluateStaleness(DateTimeOffset? lastUpdatedUtc, DateTimeOffset knownAt)
    {
        if (lastUpdatedUtc is not DateTimeOffset lastUpdated)
        {
            return StructuredCashFlowStaleness.Unknown;
        }

        return knownAt - lastUpdated > StalenessThreshold
            ? StructuredCashFlowStaleness.Stale
            : StructuredCashFlowStaleness.Fresh;
    }

    /// <summary>
    /// Loads the forward curve for each floating leg's index. Without a provider, or for an index
    /// the provider has no curve for, the leg keeps the flat-forward projection.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, SecurityForwardCurve>> LoadForwardCurvesAsync(
        SecurityDetailDto security, DateOnly asOfDate, CancellationToken ct)
    {
        var curves = new Dictionary<string, SecurityForwardCurve>(StringComparer.OrdinalIgnoreCase);
        if (_forwardCurves is null)
        {
            return curves;
        }

        var legs = StructuredCashFlowTermsResolver.Resolve(security).Legs ?? [];
        foreach (var indexName in legs
                     .Where(static leg => leg.RateKind == CashFlowLegRateKind.Floating && !string.IsNullOrWhiteSpace(leg.IndexName))
                     .Select(static leg => leg.IndexName!.Trim())
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var curve = await _forwardCurves.GetForwardCurveAsync(indexName, asOfDate, ct).ConfigureAwait(false);
            if (curve is { Points.Count: > 0 })
            {
                curves[indexName] = curve;
            }
        }

        return curves;
    }

    private static bool UsesNormalizedBasis(StructuredCashFlowTerms terms)
        => terms.PrincipalFace is not > 0m && (!terms.HasLegs || terms.Legs!.Any(leg => leg.Notional is not > 0m));

    private static StructuredCashFlowProjectionDto BuildCalculatedProjection(
        SecurityDetailDto security,
        StructuredCashFlowSourceKind sourceKind,
        StructuredCashFlowScenario scenario,
        StructuredCashFlowStaleness staleness,
        DateTimeOffset? sourceLastUpdatedUtc,
        DateTimeOffset asOf,
        IBusinessDayCalendarSource? calendars,
        IReadOnlyDictionary<string, SecurityForwardCurve>? forwardCurves = null,
        StructuredCashFlowTerms? resolvedTerms = null)
        => BuildCalculatedProjectionCore(security, sourceKind, scenario, staleness, sourceLastUpdatedUtc,
            asOf, calendars, forwardCurves, resolvedTerms, unifiedEconomics: false, rejectNegativeInterest: false,
            factorAwareEconomics: false, requireStatedConventions: false, stripEconomics: false, currentSchedules: false, fixingPolicy: FixingPolicy.LegacyShift);

    // Historical receipts call their pinned kernel directly. A new registration cannot change replay.
    internal static StructuredCashFlowProjectionDto ProjectCurrentSchedule(InstrumentProjectionInput input)
    {
        var terms = StructuredCashFlowTermsResolver.Resolve(input.Security);
        if (input.FactorObservations is { Count: > 0 }
            && BondPrincipalEvidence.FactorProjectionBlocker(input.Security, terms) is { } blocker)
            return new StructuredCashFlowProjectionDto(input.Security.SecurityId, input.SourceKind, input.Scenario,
                input.AsOf, [], input.Staleness, input.SourceLastUpdatedUtc, BlockedReason: blocker.Reason)
            { Blocker = blocker };

        terms = StructuredCashFlowTermsFactorObservations.Apply(terms, input.FactorObservations);
        return BuildCalculatedProjectionCore(input.Security, input.SourceKind, input.Scenario, input.Staleness,
            input.SourceLastUpdatedUtc, input.AsOf, input.Calendars, input.ForwardCurves, terms,
            retainLegIntervals: input.RetainLegIntervals, principalModel: UsesReconciledPrincipal(input.Security, terms)
                ? DeclaredPrincipalModel.Reconciled : DeclaredPrincipalModel.Legacy);
    }

    private static StructuredCashFlowProjectionDto BuildCalculatedProjectionCore(
        SecurityDetailDto security,
        StructuredCashFlowSourceKind sourceKind,
        StructuredCashFlowScenario scenario,
        StructuredCashFlowStaleness staleness,
        DateTimeOffset? sourceLastUpdatedUtc,
        DateTimeOffset asOf,
        IBusinessDayCalendarSource? calendars,
        IReadOnlyDictionary<string, SecurityForwardCurve>? forwardCurves = null,
        StructuredCashFlowTerms? resolvedTerms = null, bool unifiedEconomics = true, bool rejectNegativeInterest = true,
        bool factorAwareEconomics = true, bool reviewedAccrualProfiles = true, bool refuseMixedCurrencyLegs = true,
        bool retainLegIntervals = false, bool requireStatedConventions = true, bool stripEconomics = true, bool currentSchedules = true, FixingPolicy fixingPolicy = FixingPolicy.PerPeriod,
        DeclaredPrincipalModel principalModel = DeclaredPrincipalModel.Legacy)
    {
        var terms = resolvedTerms ?? StructuredCashFlowTermsResolver.Resolve(security);
        if (!unifiedEconomics && terms.Legs is not null)
            terms = terms with
            {
                Legs = terms.Legs.Select(leg => leg with
                { CurrentIndexResetDate = null, CurrentIndexRateSource = null }).ToArray()
            };
        var factorSchedule = terms.FactorSchedule;

        StructuredCashFlowProjectionDto Empty(string? reason = null) => new(
            security.SecurityId, sourceKind, scenario, asOf, [], staleness, sourceLastUpdatedUtc, factorSchedule, terms, BlockedReason: reason);

        if (Meridian.Contracts.CashFlows.SecurityContractualCashFlowTerms.IsDeclared(security.AssetClass, security.AssetSpecificTerms))
            return Empty("This record declares a versioned cashFlowContract; use the contractual cash-flow preview. The legacy projection cannot represent these economics.");

        if (currentSchedules && SecurityBondCalculationSupport.UnsupportedStructure(security) is { } unsupportedBond)
            return Empty(unsupportedBond.Reason) with { Blocker = unsupportedBond };

        if (!SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).SupportsCashflowScheduleByDefault)
            return Empty($"Calculated cash flows are unsupported for {security.AssetClass}; provide an authoritative schedule.");

        // A receipt retained before strips had their own calculation replays the one it captured.
        if (stripEconomics && SecurityStructuredCreditSupport.ResolveStripKind(security) is { } stripKind)
        {
            if (SecurityStructuredCreditSupport.EvaluateStripProjection(stripKind, terms) is { } stripBlocker)
                return Empty(stripBlocker.Reason) with { Blocker = stripBlocker };
            // A principal-only strip has no rate for a scenario to move.
            var principalOnly = stripKind == StructuredCreditStripKind.PrincipalOnly;
            var pool = BuildCalculatedProjectionCore(security, sourceKind,
                principalOnly ? StructuredCashFlowScenario.Base : scenario, staleness, sourceLastUpdatedUtc, asOf,
                calendars, forwardCurves, principalOnly ? terms with { CouponRate = 0m } : terms, unifiedEconomics,
                rejectNegativeInterest, factorAwareEconomics, reviewedAccrualProfiles, refuseMixedCurrencyLegs,
                retainLegIntervals, requireStatedConventions, stripEconomics: false, currentSchedules: currentSchedules, fixingPolicy: fixingPolicy);
            return pool with
            {
                Scenario = scenario,
                TermsUsed = terms,
                StripKind = stripKind,
                Schedule = pool.Schedule
                    .Select(row => principalOnly ? row : row with { PrincipalAmount = 0m })
                    .Where(static row => row.PrincipalAmount != 0m || row.InterestAmount != 0m)
                    .ToArray()
            };
        }

        var accrualPolicy = SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).RecurringAccrualPolicy;
        var reviewedBullet = reviewedAccrualProfiles && SecurityRecurringAccrualPolicies.IsProfileDeclared(security, accrualPolicy);
        if (reviewedBullet)
        {
            // Preserve the scalar unit/range reader's refusal and never infer a different unit.
            // Once the expanded profile is declared, incomplete or supplemental terms cannot
            // quietly fall back to the older normalized analytical walk.
            if (terms.CouponRate is { } rawCoupon)
            {
                var field = SecurityRateFieldUnits.CouponFieldKey(security.AssetClass);
                var normalized = RateUnitNormalizer.Normalize(security.AssetClass, field, rawCoupon, terms.RecordRateUnit);
                if (!normalized.TryGetFraction(out _))
                    return Empty(RateUnitNormalizer.DescribeRefusal(normalized, security.AssetClass, field));
            }
            if (SecurityRecurringAccrualPolicies.EvaluateTerms(security, accrualPolicy) is { } profileBlocker)
                return Empty(profileBlocker.Reason) with { Blocker = profileBlocker };
        }

        if (terms.MaturityDate is not DateOnly maturity)
        {
            return Empty("Maturity is missing; no calculated cash flows may post.");
        }

        // Declared schedule conventions (ADR-025) are resolved before the issue-date fallback below, so
        // a declaring record without its issue date is refused with the reason rather than anchored on
        // its effective-from date. An undeclared record takes every step below exactly as before.
        var declared = Meridian.Contracts.SecurityMaster.ScheduleSpecFactory.Resolve(security, terms, calendars);
        if (declared.Status == DeclaredScheduleStatus.Refused)
        {
            return Empty(declared.Refusal!.Message);
        }

        // The declared walk has no way to retain intra-schedule paydowns. Do not turn a
        // dated factor path into a bullet or silently discard an observed revision.
        if (currentSchedules && declared.IsDeclared && factorSchedule.Count > 0
            && SecurityAssetClassCatalog.GetOrDefault(security.AssetClass).CashFlowBehavior == SecurityCashFlowBehavior.FactorAmortizing)
            return Empty("Declared schedule conventions cannot yet project dated factor changes and paydowns.");

        var issueDate = terms.IssueDate ?? DateOnly.FromDateTime(security.EffectiveFrom.UtcDateTime.Date);
        var asOfDate = DateOnly.FromDateTime(asOf.UtcDateTime.Date);
        if (issueDate > maturity)
        {
            return Empty();
        }

        // Leg-based structures (swaps, floating-rate notes) project per leg; the single-stream
        // coupon walk below cannot represent them and previously produced a meaningless bullet.
        if (terms.HasLegs)
        {
            if (refuseMixedCurrencyLegs && CheckLegCurrencies(security.Currency, terms.Legs!) is { } blocker)
                return Empty(blocker.Reason) with { Blocker = blocker };
            if (declared.IsDeclared)
                return BuildDeclaredBondLegProjection(security, sourceKind, scenario, staleness, sourceLastUpdatedUtc,
                    terms, declared, asOf, asOfDate, forwardCurves, unifiedEconomics, rejectNegativeInterest);
            return BuildLegBasedProjection(
                security, sourceKind, scenario, staleness, sourceLastUpdatedUtc,
                terms, factorSchedule, issueDate, maturity, asOf, asOfDate, forwardCurves, rejectNegativeInterest, retainLegIntervals, currentSchedules, fixingPolicy);
        }

        if (terms.HasStepCouponSchedule || terms.InflationIndex is not null)
            return Empty("Step-coupon or inflation-linked terms require a supported provider schedule; the fixed-rate calculation cannot represent them.");

        if (terms.CouponRate is null)
            return Empty("Contractual coupon rate is missing or unresolved; confirm the rate, including an explicit zero, before projection.");

        var principalBasis = terms.PrincipalFace is > 0m ? terms.PrincipalFace.Value : 100m;

        // A contractual schedule needs a RESOLVABLE principal basis: without par/face/notional
        // (DirectLoan carries none) the 100-unit fallback above would cap a real 1,000,000
        // instalment at 100 and feed that distortion to the ledger bridge — so basis-less records
        // keep the calculated bullet/sinker walk instead of treating the rows as contractual.
        // Schedule PRESENCE is retained separately from row count AND from the principal basis:
        // the resolver keeps an asserted principalSchedule: [] (a contractual bullet claim)
        // distinct from a missing property, and collapsing both to an empty array would let a
        // bullet record misclassified as CalculatedSinker amortize principal its schedule says is
        // not contractually paid. Presence must not require par/face either — DirectLoan requires
        // the schedule but exposes no face amount, and only NONEMPTY contractual amounts need a
        // resolvable basis (without one, the 100-unit fallback would cap real instalments, so
        // basis-less rows keep the calculated walk).
        var hasAssertedPrincipalSchedule = terms.PrincipalSchedule is not null;
        var inWindowContractual = hasAssertedPrincipalSchedule
            ? terms.PrincipalSchedule!
                .Where(entry => entry.PaymentDate >= issueDate && entry.PaymentDate <= maturity)
                .ToArray()
            : [];
        var contractualPrincipal = terms.PrincipalFace is > 0m ? inWindowContractual : [];

        if (declared.IsDeclared)
        {
            return BuildDeclaredProjection(
                security, sourceKind, scenario, staleness, sourceLastUpdatedUtc, asOf, asOfDate, terms,
                declared, principalBasis, contractualPrincipal.Length > 0,
                hasAssertedPrincipalSchedule && inWindowContractual.Length == 0, unifiedEconomics, rejectNegativeInterest,
                principalModel);
        }

        var outstanding = SecurityPrincipalBalance.OpeningOutstanding(security, terms, asOfDate);

        // The coupon's unit is the field's declared default (the record declares none on this legacy
        // path); without one the projection is blocked rather than guessing from the magnitude.
        var couponField = SecurityRateFieldUnits.CouponFieldKey(security.AssetClass);
        var coupon = RateUnitNormalizer.Normalize(security.AssetClass, couponField, terms.CouponRate.Value, terms.RecordRateUnit);
        if (!coupon.TryGetFraction(out var couponFraction))
        {
            return Empty(RateUnitNormalizer.DescribeRefusal(coupon, security.AssetClass, couponField));
        }

        var annualRate = couponFraction + ScenarioRateShift(scenario);
        if (annualRate < 0m)
        {
            if (rejectNegativeInterest)
                return Empty(SecurityInterestSupport.NegativeInterestReason) with { Blocker = SecurityInterestSupport.NegativeInterestBlocker };
            // Frozen v1/v2 receipt replay retains its original arithmetic.
            annualRate = 0m;
        }

        if (requireStatedConventions
            && SecurityStructuredCreditSupport.EvaluateConventions(security.AssetClass, terms) is { } conventionBlocker)
            return Empty(conventionBlocker.Reason) with { Blocker = conventionBlocker };

        var periodMonths = Math.Max(1, 12 / SecurityTermConventions.LegacyCouponPaymentsPerYear(terms.PaymentFrequency));
        var periods = (reviewedBullet
                ? new[] { (AccrualStart: issueDate, PaymentDate: maturity) }
                : BuildPaymentPeriods(issueDate, maturity, periodMonths))
            .Where(period => period.PaymentDate >= asOfDate)
            .ToArray();
        if (periods.Length == 0)
        {
            return Empty();
        }

        if (factorAwareEconomics && (accrualPolicy == SecurityRecurringAccrualPolicies.ExistingFixedIncome
            || reviewedBullet))
        {
            return BuildFactorAwareFixedProjection(security, sourceKind, scenario, staleness,
                sourceLastUpdatedUtc, asOf, asOfDate, terms, periods, principalBasis,
                annualRate, hasAssertedPrincipalSchedule, contractualPrincipal);
        }

        if (contractualPrincipal.Length > 0)
        {
            var contractualEntries = BuildContractualPrincipalSchedule(
                contractualPrincipal,
                periods,
                asOfDate,
                maturity,
                principalBasis,
                outstanding,
                annualRate,
                terms.DayCountConvention);
            return new StructuredCashFlowProjectionDto(
                security.SecurityId, sourceKind, scenario, asOf, contractualEntries, staleness,
                sourceLastUpdatedUtc, factorSchedule, terms);
        }

        // An ASSERTED empty schedule (zero in-window contractual rows on a record that retains
        // the schedule property) is a contractual bullet structure: whatever the assigned source
        // kind says, the record's own terms assert no instalments, so principal pays at maturity —
        // a CalculatedSinker assignment must not synthesize amortization the schedule contradicts.
        // Keyed on the raw in-window rows, not the basis-gated contractual set, so a basis-less
        // record's NONEMPTY schedule (unprojectable rows) still keeps the calculated walk.
        var assertedBulletSchedule = hasAssertedPrincipalSchedule && inWindowContractual.Length == 0;
        var entries = new List<StructuredCashFlowScheduleEntry>(periods.Length);
        var sinkerPrincipal = sourceKind == StructuredCashFlowSourceKind.CalculatedSinker && !assertedBulletSchedule
            ? RoundCash(outstanding / periods.Length)
            : 0m;
        for (var i = 0; i < periods.Length; i++)
        {
            var (accrualStart, date) = periods[i];
            var interest = annualRate > 0m && outstanding > 0m
                ? RoundCash(outstanding * annualRate * DayCountConventions.Fraction(terms.DayCountConvention, accrualStart, date))
                : 0m;
            var principal = 0m;
            var isLast = i == periods.Length - 1;
            if ((sourceKind == StructuredCashFlowSourceKind.CalculatedBullet || assertedBulletSchedule) && isLast)
            {
                principal = outstanding;
            }
            else if (sourceKind == StructuredCashFlowSourceKind.CalculatedSinker && !assertedBulletSchedule)
            {
                principal = isLast ? outstanding : decimal.Min(outstanding, sinkerPrincipal);
            }

            outstanding = RoundCash(outstanding - principal);
            entries.Add(new StructuredCashFlowScheduleEntry(
                ToUtcDateTimeOffset(date),
                RoundCash(principal),
                interest,
                principalBasis == 0m ? 0m : RoundCash(outstanding / principalBasis))
            {
                // Retained by the current row contract so daily accruals survive receipt replay.
                InterestMeasuredFrom = accrualStart,
                InterestMeasuredTo = date
            });
        }

        return new StructuredCashFlowProjectionDto(
            security.SecurityId, sourceKind, scenario, asOf, entries, staleness, sourceLastUpdatedUtc, factorSchedule, terms);
    }

    private static IReadOnlyList<StructuredCashFlowScheduleEntry> BuildContractualPrincipalSchedule(
        IReadOnlyList<StructuredPrincipalScheduleEntry> contractualPrincipal,
        IReadOnlyList<(DateOnly AccrualStart, DateOnly PaymentDate)> periods,
        DateOnly asOfDate,
        DateOnly maturity,
        decimal principalBasis,
        decimal openingOutstanding,
        decimal annualRate,
        string? dayCountConvention)
    {
        var couponDates = periods
            .Select(static period => period.PaymentDate)
            .ToHashSet();
        var principalByDate = contractualPrincipal
            .Where(entry => entry.PaymentDate >= asOfDate)
            .GroupBy(static entry => entry.PaymentDate)
            .ToDictionary(
                static group => group.Key,
                static group => group.Sum(static entry => entry.Amount));
        var eventDates = couponDates
            .Concat(principalByDate.Keys)
            .Distinct()
            .OrderBy(static date => date)
            .ToArray();

        var entries = new List<StructuredCashFlowScheduleEntry>(eventDates.Length);
        var outstanding = openingOutstanding;
        var accrualCursor = periods[0].AccrualStart;
        var completedInPeriod = contractualPrincipal
            .Where(entry => entry.PaymentDate >= accrualCursor && entry.PaymentDate < asOfDate)
            .OrderBy(static entry => entry.PaymentDate)
            .ToArray();
        var accrualOutstanding = decimal.Min(
            principalBasis,
            openingOutstanding + completedInPeriod.Sum(static entry => entry.Amount));
        var accruedInterest = 0m;
        foreach (var completed in completedInPeriod)
        {
            if (completed.PaymentDate > accrualCursor && annualRate > 0m && accrualOutstanding > 0m)
            {
                accruedInterest += accrualOutstanding * annualRate
                    * DayCountConventions.Fraction(dayCountConvention, accrualCursor, completed.PaymentDate);
            }

            accrualOutstanding = RoundCash(decimal.Max(0m, accrualOutstanding - completed.Amount));
            accrualCursor = completed.PaymentDate;
        }

        outstanding = accrualOutstanding;

        foreach (var date in eventDates)
        {
            if (date > accrualCursor && annualRate > 0m && outstanding > 0m)
            {
                accruedInterest += outstanding * annualRate
                    * DayCountConventions.Fraction(dayCountConvention, accrualCursor, date);
            }

            var isCouponDate = couponDates.Contains(date);
            var interest = isCouponDate ? RoundCash(accruedInterest) : 0m;
            if (isCouponDate)
            {
                accruedInterest = 0m;
            }

            var scheduledPrincipal = principalByDate.TryGetValue(date, out var scheduledAmount)
                ? RoundCash(scheduledAmount)
                : 0m;
            var principal = date == maturity
                ? outstanding
                : decimal.Min(outstanding, scheduledPrincipal);
            principal = RoundCash(principal);
            outstanding = RoundCash(decimal.Max(0m, outstanding - principal));

            if (isCouponDate || principal > 0m)
            {
                entries.Add(new StructuredCashFlowScheduleEntry(
                    ToUtcDateTimeOffset(date),
                    principal,
                    interest,
                    principalBasis == 0m ? 0m : RoundCash(outstanding / principalBasis)));
            }

            // Contractual principal is paid after any coupon accrued through the same date, then
            // the reduced balance accrues from that date forward.
            accrualCursor = date;
        }

        return entries;
    }

    // The projection carries no row currency. A leg without an explicit denomination inherits
    // the security's. Replay only requests this check when the receipt retained the refusal.
    private static SecurityCashFlowBlockerDto? CheckLegCurrencies(string currency, IReadOnlyList<StructuredCashFlowLeg> legs)
    {
        var denomination = currency.Trim().ToUpperInvariant();
        if (legs.All(leg => string.IsNullOrWhiteSpace(leg.Currency) || string.Equals(leg.Currency.Trim(), denomination, StringComparison.OrdinalIgnoreCase)))
            return null;

        var legCurrencies = legs
            .Select(leg => (leg.LegId, Currency: (string.IsNullOrWhiteSpace(leg.Currency) ? denomination : leg.Currency).Trim().ToUpperInvariant()))
            .ToArray();
        // Keep historical mixed-leg refusal text stable for retained receipts.
        return legCurrencies.Select(static leg => leg.Currency).Distinct(StringComparer.Ordinal).Count() > 1
            ? SecurityLegCurrencySupport.MixedCurrencyLegsBlocker(legCurrencies)
            : new SecurityCashFlowBlockerDto(SecurityLegCurrencySupport.MixedCurrencyLegs,
                $"Cash-flow legs in {legCurrencies[0].Currency} cannot be reported in security currency {denomination} without FX conversion.");
    }

    private static StructuredCashFlowProjectionDto BuildLegBasedProjection(
        SecurityDetailDto security,
        StructuredCashFlowSourceKind sourceKind,
        StructuredCashFlowScenario scenario,
        StructuredCashFlowStaleness staleness,
        DateTimeOffset? sourceLastUpdatedUtc,
        StructuredCashFlowTerms terms,
        IReadOnlyList<StructuredFactorScheduleEntry> factorSchedule,
        DateOnly issueDate,
        DateOnly maturity,
        DateTimeOffset asOf,
        DateOnly asOfDate,
        IReadOnlyDictionary<string, SecurityForwardCurve>? forwardCurves, bool rejectNegativeInterest,
        bool retainLegIntervals, bool currentSchedules, FixingPolicy fixingPolicy)
    {
        var legs = terms.Legs!;
        var missingLegRate = false;
        var legSchedules = new List<StructuredCashFlowLegSchedule>(legs.Count);
        try
        {
            foreach (var leg in legs)
            {
                var curve = ResolveCurve(leg, forwardCurves);
                var schedule = BuildLegSchedule(security.AssetClass, leg, terms, scenario, issueDate, maturity,
                    asOfDate, curve, rejectNegativeInterest, retainLegIntervals, currentSchedules, fixingPolicy, out var observedOnly);
                missingLegRate |= schedule is null;
                legSchedules.Add(new StructuredCashFlowLegSchedule(
                    leg.LegId, leg.RateKind, leg.Direction, schedule ?? [],
                    observedOnly && schedule is not null ? "observedFixing" : DescribeRateSource(leg, curve)));
            }
        }
        catch (NegativeInterestUnsupportedException)
        {
            return new StructuredCashFlowProjectionDto(
                security.SecurityId, sourceKind, scenario, asOf, [], staleness,
                sourceLastUpdatedUtc, factorSchedule, terms, BlockedReason: SecurityInterestSupport.NegativeInterestReason)
            { Blocker = SecurityInterestSupport.NegativeInterestBlocker };
        }
        catch (HistoricalFixingMissingException ex)
        {
            return new StructuredCashFlowProjectionDto(
                security.SecurityId, sourceKind, scenario, asOf, [], staleness,
                sourceLastUpdatedUtc, factorSchedule, terms, BlockedReason: ex.Message)
            { Blocker = new SecurityCashFlowBlockerDto(HistoricalFixingMissingException.Code, ex.Message) };
        }
        catch (InvertedCapFloorException ex)
        {
            return new StructuredCashFlowProjectionDto(
                security.SecurityId, sourceKind, scenario, asOf, [], staleness,
                sourceLastUpdatedUtc, factorSchedule, terms, BlockedReason: ex.Message)
            { Blocker = new SecurityCashFlowBlockerDto(InvertedCapFloorException.Code, ex.Message) };
        }
        catch (RateUnitUnavailableException ex)
        {
            // A retained rate without a declared unit blocks every leg: a partial net schedule would
            // post one side of the structure.
            return new StructuredCashFlowProjectionDto(
                security.SecurityId, sourceKind, scenario, asOf, [], staleness,
                sourceLastUpdatedUtc, factorSchedule, terms, BlockedReason: ex.Message);
        }

        // Net receive-minus-pay only when every leg's direction is known (a single directionless
        // leg projects as Receive). A multi-leg structure with an unknown direction cannot be
        // netted honestly, so the flat schedule stays empty (never posted) and consumers read the
        // per-leg schedules instead.
        var netSchedule = !missingLegRate && (legs.Count == 1 || legs.All(static leg => leg.Direction is not null))
            ? BuildNetSchedule(legSchedules)
            : [];

        return new StructuredCashFlowProjectionDto(
            security.SecurityId, sourceKind, scenario, asOf, netSchedule, staleness,
            sourceLastUpdatedUtc, factorSchedule, terms, legSchedules,
            missingLegRate ? "A cash-flow leg is missing its fixed rate or index fixing; zero is not a substitute for missing terms." : null);
    }

    private static SecurityForwardCurve? ResolveCurve(
        StructuredCashFlowLeg leg,
        IReadOnlyDictionary<string, SecurityForwardCurve>? forwardCurves)
        => leg.RateKind == CashFlowLegRateKind.Floating
           && !string.IsNullOrWhiteSpace(leg.IndexName)
           && forwardCurves is not null
           && forwardCurves.TryGetValue(leg.IndexName.Trim(), out var curve)
            ? curve
            : null;

    // Older receipts used a leg-wide gate and could forecast a past reset. V7 and V9 held known
    // fixings under shock, while V1–V6 and V8 shifted even observed fixings.
    private enum FixingPolicy { LegacyShift, LegacyHold, PerPeriod }

    private static string DescribeRateSource(StructuredCashFlowLeg leg, SecurityForwardCurve? curve)
        => leg.RateKind == CashFlowLegRateKind.Fixed
            ? "fixed"
            : curve is not null ? curve.Describe() : "flatForward:lastFixing";

    private static IReadOnlyList<StructuredCashFlowScheduleEntry>? BuildLegSchedule(
        string assetClass,
        StructuredCashFlowLeg leg,
        StructuredCashFlowTerms terms,
        StructuredCashFlowScenario scenario,
        DateOnly issueDate,
        DateOnly maturity,
        DateOnly asOfDate,
        SecurityForwardCurve? curve, bool rejectNegativeInterest, bool retainLegIntervals, bool currentSchedules, FixingPolicy fixingPolicy,
        out bool observedOnly)
    {
        observedOnly = false;
        if (leg.RateKind == CashFlowLegRateKind.Fixed
            ? leg.FixedRate is null
            : fixingPolicy != FixingPolicy.PerPeriod && leg.CurrentIndexRate is null && curve is null)
            return null;

        var notional = leg.Notional ?? terms.PrincipalFace ?? 100m;
        if (notional <= 0m)
        {
            return [];
        }

        var dayCount = leg.DayCountConvention ?? terms.DayCountConvention;
        var periodMonths = Math.Max(1, 12 / SecurityTermConventions.LegacyCouponPaymentsPerYear(leg.PaymentFrequency ?? terms.PaymentFrequency));
        var periods = BuildPaymentPeriods(issueDate, maturity, periodMonths)
            .Where(period => period.PaymentDate >= asOfDate)
            .ToArray();
        if (periods.Length == 0)
        {
            return [];
        }

        observedOnly = fixingPolicy == FixingPolicy.PerPeriod && leg.RateKind == CashFlowLegRateKind.Floating
            && periods[^1].AccrualStart <= asOfDate
            && (leg.ResetSchedule is { Count: > 0 } || leg.CurrentIndexResetDate is not null);
        var entries = new List<StructuredCashFlowScheduleEntry>(periods.Length);
        for (var i = 0; i < periods.Length; i++)
        {
            var (accrualStart, date) = periods[i];
            // A step changes principal, not the fixing or payment date. Round once per coupon.
            var periodNotional = leg.NotionalOn(accrualStart, notional);
            if (ResolveLegAnnualRate(assetClass, leg, scenario, curve, accrualStart, asOfDate,
                rejectNegativeInterest, terms.RecordRateUnit, fixingPolicy) is not { } annualRate)
                return null;
            var cursor = accrualStart;
            var balance = periodNotional;
            var accrued = 0m;
            if (currentSchedules && annualRate > 0m && leg.NotionalSchedule is { Count: > 0 } steps)
            {
                foreach (var step in steps.Where(s => s.EffectiveDate > accrualStart && s.EffectiveDate < date)
                    .OrderBy(s => s.EffectiveDate))
                {
                    accrued += balance * annualRate * DayCountConventions.Fraction(dayCount, cursor, step.EffectiveDate);
                    cursor = step.EffectiveDate;
                    balance = step.Notional;
                }
            }
            var interest = annualRate > 0m
                ? RoundCash(accrued + balance * annualRate * DayCountConventions.Fraction(dayCount, cursor, date))
                : 0m;
            var isLast = i == periods.Length - 1;
            // With principal exchange, a notional step-down between periods pays the reduction at
            // the period end, and the final period returns what is left outstanding.
            var principal = !leg.ExchangesPrincipal
                ? 0m
                : isLast
                    ? RoundCash(periodNotional)
                    : RoundCash(Math.Max(0m, periodNotional - leg.NotionalOn(date, notional)));
            entries.Add(new StructuredCashFlowScheduleEntry(
                ToUtcDateTimeOffset(date),
                principal,
                interest,
                leg.ExchangesPrincipal && isLast ? 0m : 1m)
            {
                // Current valid-time composition needs the accrual key before netting. Frozen
                // receipt models continue to emit their original unmeasured leg rows.
                InterestMeasuredFrom = retainLegIntervals ? accrualStart : null,
                InterestMeasuredTo = retainLegIntervals ? date : null
            });
        }

        return entries;
    }

    private static decimal? ResolveLegAnnualRate(
        string assetClass,
        StructuredCashFlowLeg leg,
        StructuredCashFlowScenario scenario,
        SecurityForwardCurve? curve,
        DateOnly accrualStart,
        DateOnly asOfDate, bool rejectNegativeInterest, RateUnit? recordUnit, FixingPolicy fixingPolicy)
    {
        // Fixed legs pay their contractual rate regardless of scenario; floating legs reset with
        // rates, so the scenario shift applies to them only. A period that has already reset (its
        // accrual started on or before the as-of date) keeps the retained fixing and takes no shift:
        // its coupon is already known. Later resets read the forward curve at the accrual start when
        // one is supplied, and otherwise fall back to the last fixing (flat forward).
        if (leg.RateKind == CashFlowLegRateKind.Fixed)
        {
            var fixedRate = LegRateFraction(assetClass, leg, "fixedRate", leg.FixedRate ?? 0m, recordUnit);
            if (fixedRate < 0m && rejectNegativeInterest)
                throw new NegativeInterestUnsupportedException();
            return fixedRate < 0m ? 0m : fixedRate;
        }

        // Keep the existing inclusive date boundary and undated current-rate fallback.
        // Intraday cutoffs and retiring that fallback require financial-domain approval.
        var reset = accrualStart <= asOfDate;
        var perPeriod = fixingPolicy == FixingPolicy.PerPeriod;
        var recordedFixing = !reset ? null : perPeriod
            ? leg.ResetSchedule?.LastOrDefault(entry => entry.ResetDate == accrualStart)?.FixingRate
            : leg.FixingOn(accrualStart);
        if (reset && recordedFixing is null)
        {
            var declaresResets = leg.HasDeclaredResetSchedule || leg.ResetSchedule is { Count: > 0 };
            var wrongDate = leg.CurrentIndexResetDate is { } date && (perPeriod ? date != accrualStart : date > accrualStart);
            if (declaresResets || wrongDate || (perPeriod && leg.CurrentIndexRate is null))
                throw new HistoricalFixingMissingException(leg.LegId, accrualStart);
        }

        var rateIsFixed = reset && (recordedFixing is not null || leg.CurrentIndexRate is not null);
        var forecast = rateIsFixed ? null : curve?.RateAt(accrualStart);
        if ((recordedFixing ?? forecast ?? leg.CurrentIndexRate) is not { } index)
            return null;

        // A forward-curve rate is a fraction by the curve contract. A retained fixing or current index
        // rate reads through the leg's declared unit, then the field default; otherwise it blocks.
        var indexFraction = forecast is not null ? index
            : LegRateFraction(assetClass, leg, recordedFixing is not null ? "resetSchedule.fixingRate" : "currentIndexRate", index, recordUnit);
        // Receipts captured before the fixing was held replay the shift they applied to it.
        var shift = rateIsFixed && fixingPolicy != FixingPolicy.LegacyShift ? 0m : ScenarioRateShift(scenario);
        var rate = indexFraction + ((leg.SpreadBps ?? 0m) / 10_000m) + shift;
        decimal? capFraction = leg.CapRate is { } cap ? LegRateFraction(assetClass, leg, "capRate", cap, recordUnit) : null;
        decimal? floorFraction = leg.FloorRate is { } floor ? LegRateFraction(assetClass, leg, "floorRate", floor, recordUnit) : null;
        // An inverted collar has no coherent rate: clamping would silently discard the cap.
        if (capFraction is { } capValue && floorFraction is { } floorValue && floorValue > capValue)
            throw new InvertedCapFloorException(leg.LegId);
        if (capFraction is { } capBound)
            rate = Math.Min(rate, capBound);
        if (floorFraction is { } floorBound)
            rate = Math.Max(rate, floorBound);
        if (rate < 0m && rejectNegativeInterest)
            throw new NegativeInterestUnsupportedException();
        return rate < 0m ? 0m : rate;
    }

    private static IReadOnlyList<StructuredCashFlowScheduleEntry> BuildNetSchedule(
        IReadOnlyList<StructuredCashFlowLegSchedule> legSchedules)
    {
        var byDate = new SortedDictionary<DateTimeOffset, (decimal Principal, decimal Interest)>();
        for (var i = 0; i < legSchedules.Count; i++)
        {
            var sign = legSchedules[i].Direction == CashFlowLegDirection.Pay ? -1m : 1m;
            foreach (var entry in legSchedules[i].Schedule)
            {
                var current = byDate.TryGetValue(entry.PeriodDate, out var existing) ? existing : (0m, 0m);
                byDate[entry.PeriodDate] = (
                    current.Item1 + (sign * entry.PrincipalAmount),
                    current.Item2 + (sign * entry.InterestAmount));
            }
        }

        if (byDate.Count == 0)
        {
            return [];
        }

        var lastDate = byDate.Keys.Last();
        return byDate
            .Select(pair => new StructuredCashFlowScheduleEntry(
                pair.Key,
                pair.Value.Principal,
                pair.Value.Interest,
                pair.Key == lastDate ? 0m : 1m))
            .ToList();
    }

    private static string MapSourceKindToProviderId(StructuredCashFlowSourceKind kind) => kind switch
    {
        StructuredCashFlowSourceKind.MIAC => "miac",
        StructuredCashFlowSourceKind.MoodysAnalytics => "moodys-analytics",
        _ => string.Empty
    };

    /// <summary>
    /// Each coupon period's accrual start and payment date, ending on maturity: the kernel's <see cref="ScheduleSpec.IssueAnchoredForward"/> schedule.
    /// </summary>
    private static IEnumerable<(DateOnly AccrualStart, DateOnly PaymentDate)> BuildPaymentPeriods(
        DateOnly issueDate,
        DateOnly maturity,
        int periodMonths)
    {
        // Both callers clamp with Math.Max(1, ...), so this guards the contract rather than a reachable path.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(periodMonths);

        var tenor = ScheduleTenor.Months(periodMonths);
        var schedule = ScheduleGenerator.Generate(ScheduleSpec.IssueAnchoredForward(issueDate, maturity, tenor));
        if (!schedule.Succeeded)
        {
            throw new InvalidOperationException(schedule.Failure.Message);
        }

        // The legacy loop evaluated the grid date that closed the schedule, so a maturity whose
        // closing grid date lies beyond the supported date range (a far-dated or perpetual sentinel
        // such as 9999-12-31 off the grid) threw ArgumentOutOfRangeException. The kernel treats that
        // date as unbounded and closes at maturity instead; evaluate it to keep the legacy failure
        // (SCH-DEF-010). Advance throws the same exception type for an out-of-range date.
        _ = tenor.Advance(issueDate, schedule.Periods.Count);

        return schedule.Periods.Select(static period => (period.AccrualStart, period.PaymentDate));
    }

    /// <summary>
    /// Reads one leg rate member through <see cref="RateUnitNormalizer"/>: the leg's declared unit, then
    /// the field's declared default. Swap legs key their members under <c>legs.</c>; a bond's synthetic
    /// coupon leg keys them flat. A rate without a declared unit throws
    /// <see cref="RateUnitUnavailableException"/>, which blocks the projection with its reason.
    /// </summary>
    private static decimal LegRateFraction(string assetClass, StructuredCashFlowLeg leg, string member, decimal value, RateUnit? recordUnit = null)
    {
        var key = SecurityAssetClassCatalog.GetOrDefault(assetClass).CashFlowBehavior == SecurityCashFlowBehavior.SwapLegs
            ? "legs." + member
            : member;
        var resolution = RateUnitNormalizer.Normalize(assetClass, key, value, RateUnitNormalizer.FromCouponRateUnit(leg.RateUnit) ?? recordUnit);
        return resolution.TryGetFraction(out var fraction)
            ? fraction
            : throw new RateUnitUnavailableException(RateUnitNormalizer.DescribeRefusal(resolution, assetClass, key));
    }

    private sealed class NegativeInterestUnsupportedException : Exception { }

    /// <summary>A period that has already reset has no observed fixing; nothing is substituted.</summary>
    private sealed class HistoricalFixingMissingException(string legId, DateOnly resetDate)
        : Exception($"Leg '{legId}' has no observed fixing for its reset on {resetDate:yyyy-MM-dd}; the latest fixing or a forecast is not a substitute for a historical fixing. No cash flows were generated.")
    {
        /// <summary>Shared with <c>ContractualCashFlowEngine</c>'s refusal code.</summary>
        public const string Code = "HistoricalFixingMissing";
    }

    private sealed class RateUnitUnavailableException(string message) : Exception(message);

    /// <summary>A floating leg whose floor is above its cap; nothing is clamped or substituted.</summary>
    internal sealed class InvertedCapFloorException(string legId)
        : Exception($"Leg '{legId}' declares a floor above its cap; an inverted collar has no coherent floating rate. No cash flows were generated.")
    {
        public const string Code = "InvertedCapFloor";
    }

    private static void EnsureDefinedScenario(StructuredCashFlowScenario scenario)
    {
        if (!Enum.IsDefined(scenario))
            throw new ArgumentOutOfRangeException(nameof(scenario), scenario, "Unknown structured cash-flow scenario.");
    }

    private static decimal ScenarioRateShift(StructuredCashFlowScenario scenario)
        => scenario switch
        {
            StructuredCashFlowScenario.Up100 => 0.01m,
            StructuredCashFlowScenario.Up200 => 0.02m,
            StructuredCashFlowScenario.Up300 => 0.03m,
            StructuredCashFlowScenario.Down100 => -0.01m,
            StructuredCashFlowScenario.Down200 => -0.02m,
            StructuredCashFlowScenario.Down300 => -0.03m,
            StructuredCashFlowScenario.Stress => 0.03m,
            // Live calls validate the scenario at ingress. Frozen receipts replay their original arithmetic.
            _ => 0m
        };

    private static DateTimeOffset ToUtcDateTimeOffset(DateOnly date)
        => new(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

    private static decimal RoundCash(decimal amount)
        => decimal.Round(amount, 4, MidpointRounding.AwayFromZero);
}
