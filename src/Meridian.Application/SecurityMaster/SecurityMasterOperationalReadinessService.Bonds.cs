using System.Text.Json;
using Meridian.Application.SecurityMaster.Valuation;
using Meridian.Contracts.Calendars;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.SecurityMaster;
using Meridian.Storage.SecurityMaster;
using Microsoft.Extensions.Logging;
using Status = Meridian.Contracts.SecurityMaster.SecurityBondReadinessStatus;

namespace Meridian.Application.SecurityMaster;

public sealed partial class SecurityMasterOperationalReadinessService
{
    private readonly ISecurityTermsValidTimeReader? _terms;
    private readonly ISecurityMasterCashFlowService? _cashFlows;
    private readonly ISecurityMasterPricingService? _pricing;
    private readonly ISecurityFactorObservationStore? _factors;
    private readonly IBusinessDayCalendarSource? _calendars;
    private readonly ILogger<SecurityMasterOperationalReadinessService>? _logger;

    public async Task<SecurityBondReadinessDto> GetBondReadinessAsync(Guid securityId, DateTimeOffset asOf,
        DateTimeOffset knownAt, string? fundProfileId, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (securityId == Guid.Empty || asOf == default || knownAt == default
            || asOf.Offset != TimeSpan.Zero || knownAt.Offset != TimeSpan.Zero)
            throw new ArgumentException("A security and explicit UTC economic and knowledge cutoffs are required.");

        SecurityTermsValidTimeSegment? period = null;
        SecurityDetailDto security;
        StructuredCashFlowTerms terms;
        string? coupon = null;
        bool spansTerms;
        if (_terms is null)
            return Both(Status.Unavailable, "TermsHistoryUnavailable", "This host cannot verify dated security terms.");

        try
        {
            var timeline = await _terms.GetTimelineAsync(securityId, knownAt, ct).ConfigureAwait(false);
            period = SecurityMasterValidTimeQuery.GoverningPeriod(timeline, securityId, asOf, knownAt);
            if (period is null)
                return Both(Status.Blocked, "NoEligibleTerms", "No terms were effective on this date and recorded by the knowledge cutoff.");
            if (period.StreamVersion < 1 || period.RecordedAt == default)
                throw new InvalidOperationException("The governing terms have no recorded revision.");
            // A base projection from a single revision cannot establish the opening principal
            // or future payments across an amendment. Display-only changes do not split economics.
            spansTerms = SecurityMasterCashFlowService.MergeEconomicallyEqualPeriods(timeline).Count > 1;
            security = SecurityMasterValidTimeQuery.ToDetail(period.Definition);
            if (security.Status != SecurityStatusDto.Active || security.EffectiveFrom > asOf || security.EffectiveTo <= asOf)
                return Both(Status.Blocked, "InactiveSecurity", "This revision is outside the bond's active period.");
            var descriptor = SecurityAssetClassCatalog.GetOrDefault(security.AssetClass);
            if (!descriptor.CarriesBondCouponStructure)
                return Both(Status.Unsupported, "UnsupportedAssetClass", "This check covers fixed and floating rate bonds only.");
            if (SecurityBondCalculationSupport.UnsupportedStructure(security) is { } unsupported)
                return Both(Status.Unsupported, unsupported.Code, unsupported.Reason);
            SecurityTermsEnvelope.EnsureReadableAsAssetSpecificTerms(security.AssetClass, security.AssetSpecificTerms);
            if (!_assetClassValidators.TryGetValidator(descriptor.AssetClass, out var validator))
                return Both(Status.Unavailable, "ValidationUnavailable", "A bond terms validator is required.");
            var definition = SecurityEconomicDefinitionAdapter.ToProjection(period.Definition);
            var issue = validator.Validate(new Validation.SecurityValidationContext(definition, asOf))
                .FirstOrDefault(i => i.Severity >= SecurityValidationSeverityDto.Error);
            if (issue is not null)
                return Both(Status.Blocked, issue.Code, issue.Message);
            if (Meridian.Contracts.CashFlows.SecurityContractualCashFlowTerms.IsDeclared(security.AssetClass, security.AssetSpecificTerms))
                return Both(Status.Unsupported, "ContractualLegs", "Use the contractual leg workflow for this bond.");
            terms = StructuredCashFlowTermsResolver.Resolve(security);
            if (terms.CouponKind is not (SecurityCouponKind.Fixed or SecurityCouponKind.Floating))
                return Both(Status.Unsupported, "UnsupportedCoupon", "The terms must identify a fixed or floating coupon.");
            coupon = terms.CouponKind.ToString();
            var date = DateOnly.FromDateTime(asOf.UtcDateTime);
            if (terms.MaturityDate is not { } maturity || maturity < date || terms.IssueDate is not { } issued || issued > date || issued >= maturity)
                return Both(Status.Blocked, "BondOutsideTerm", "Check the issue date, maturity and economic date.");
            if (terms.CouponKind == SecurityCouponKind.Fixed && terms.CouponRate is null)
                return Both(Status.Blocked, "CouponRateRequired", "The fixed coupon must be stated, including an explicit zero rate.");
            if (terms.PrincipalFace is not > 0m)
                return Both(Status.Blocked, "PrincipalRequired", "A positive contractual face amount is required.");
        }
        catch (Exception ex) when (ex is SecurityScheduleValidationException or JsonException or SecurityTermsFormatUndeclaredException)
        {
            return Both(Status.Blocked, "InvalidBondTerms", "Review the retained economic terms and schedule declarations.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogWarning(ex, "Could not establish the bond revision for {SecurityId}", securityId);
            period = null;
            return Both(Status.Unavailable, "TermsHistoryUnavailable", "The governing revision could not be verified.");
        }

        var income = spansTerms
            ? new SecurityBondWorkflowAssessmentDto(SecurityBondWorkflow.ContractualIncomeProjection, Status.Unsupported,
                "HistoricalProjectionSpansTerms", "The projection spans amended terms. Review the payment schedule across revisions.")
            : await AssessAsync(SecurityBondWorkflow.ContractualIncomeProjection, () =>
                IncomeAsync(security, terms, asOf, knownAt, ct)).ConfigureAwait(false);
        var valuation = await AssessAsync(SecurityBondWorkflow.QuotedValuation, () =>
            QuoteAsync(security, fundProfileId, asOf, knownAt, ct)).ConfigureAwait(false);
        return Result(income, valuation);

        SecurityBondReadinessDto Result(SecurityBondWorkflowAssessmentDto incomeCheck, SecurityBondWorkflowAssessmentDto quoteCheck)
            => new(securityId, period?.StreamVersion, asOf, knownAt, fundProfileId, coupon,
                period?.ValidFrom, period?.RecordedAt, [incomeCheck, quoteCheck]);

        SecurityBondReadinessDto Both(Status status, string code, string reason)
            => Result(new(SecurityBondWorkflow.ContractualIncomeProjection, status, code, reason),
                new(SecurityBondWorkflow.QuotedValuation, status, code, reason));

        async Task<SecurityBondWorkflowAssessmentDto> AssessAsync(SecurityBondWorkflow workflow, Func<Task<SecurityBondWorkflowAssessmentDto>> read)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Could not verify {Workflow} inputs for {SecurityId}", workflow, securityId);
                return new(workflow, Status.Unavailable, "EvidenceUnavailable", "The required evidence could not be verified. Retry the check.");
            }
        }
    }

    private async Task<SecurityBondWorkflowAssessmentDto> IncomeAsync(SecurityDetailDto security, StructuredCashFlowTerms terms,
        DateTimeOffset asOf, DateTimeOffset knownAt, CancellationToken ct)
    {
        const SecurityBondWorkflow workflow = SecurityBondWorkflow.ContractualIncomeProjection;
        if (terms.CouponKind == SecurityCouponKind.Floating
            && SecurityAssetTermsSchema.Field("Bond", "bondWorkflow") is { } field
            && SecurityVersionedTerms.Decoding("Bond", security.AssetSpecificTerms, writeMode: false).Decodes(field)
            && security.AssetSpecificTerms.TryGetProperty("bondWorkflow", out var conventions)
            && conventions.ValueKind == JsonValueKind.Object
            && conventions.TryGetProperty("floatingMethod", out var method) && method.ValueEquals("CompoundedOvernight"))
            return new(workflow, Status.Unsupported, "OvernightObservationsRequired",
                "Use the bond workflow to verify the daily observations and calendar for a compounded overnight coupon.");
        if (_cashFlows is null)
            return new(workflow, Status.Unavailable, "CashFlowServiceUnavailable", "The projection service is unavailable.");
        var source = await _cashFlows.GetCashFlowSourceAsync(security.SecurityId, ct).ConfigureAwait(false);
        if (source is null)
            return new(workflow, Status.Blocked, "CashFlowSourceMissing", "Assign a calculated cash-flow source to the bond.");
        if (source.SecurityId != security.SecurityId || source.LastUpdatedUtc is not { } updated || updated > knownAt)
            return new(workflow, Status.Blocked, "CashFlowSourceIneligible", "No matching source assignment can be verified at this knowledge cutoff.");
        if (source.SourceKind is not (StructuredCashFlowSourceKind.CalculatedBullet or StructuredCashFlowSourceKind.CalculatedSinker))
            return new(workflow, Status.Unsupported, "ExternalSchedule", "A provider or client schedule needs its own evidence.", updated);
        if (terms.CouponKind == SecurityCouponKind.Floating
            && SecurityMasterCashFlowService.FloatingResetBlocker(security, terms, asOf, _calendars) is { } missing)
            return new(workflow, Status.Blocked, missing.Code, missing.Reason, updated);

        var context = new BondCalculationContext(asOf, KnownAt: knownAt, SecurityVersion: security.Version);
        var calculation = await _cashFlows.EvaluateProjectionAsync(security, source, StructuredCashFlowScenario.Base, context, ct)
            .ConfigureAwait(false);
        var projection = calculation.Projection;
        if (calculation.Security.SecurityId != security.SecurityId || calculation.Security.Version != security.Version
            || calculation.Context.AsOf != asOf || calculation.Context.KnownAt != knownAt || calculation.Context.SecurityVersion != security.Version
            || calculation.Source != source || projection.SecurityId != security.SecurityId
            || projection.AsOf != asOf || projection.SourceKind != source.SourceKind || projection.Scenario != StructuredCashFlowScenario.Base)
            return new(workflow, Status.Unavailable, "CalculationContextMismatch", "The projection did not match the requested terms and cutoffs.");
        if (projection.Blocker is { } blocker)
            return new(workflow, Status.Blocked, blocker.Code, blocker.Reason, updated, calculation.ModelVersion);
        if (projection.BlockedReason is { } reason)
            return new(workflow, Status.Blocked, "CashFlowProjectionBlocked", reason, updated, calculation.ModelVersion);
        if (projection.Schedule.Count == 0)
            return new(workflow, Status.Blocked, "NoProjectedFlows", "No payment remains on the contractual schedule.", updated, calculation.ModelVersion);
        if (projection.ScheduleEvidence?.CoverageGaps.Count > 0)
            return new(workflow, Status.Blocked, "CalendarCoverageGap", "The schedule uses dates outside the retained calendar coverage.", updated, calculation.ModelVersion);
        return new(workflow, Status.Ready, "ScheduleCalculated", "The base contractual schedule can be calculated.", updated, calculation.ModelVersion);
    }

    private async Task<SecurityBondWorkflowAssessmentDto> QuoteAsync(SecurityDetailDto security, string? fundProfileId,
        DateTimeOffset asOf, DateTimeOffset knownAt, CancellationToken ct)
    {
        const SecurityBondWorkflow workflow = SecurityBondWorkflow.QuotedValuation;
        if (_pricing is null)
            return new(workflow, Status.Unavailable, "PricingUnavailable", "The pricing service is unavailable.");
        var price = await _pricing.PreviewGoldenCopyPriceAsync(security, fundProfileId, asOf, knownAt, ct).ConfigureAwait(false);
        if (price is null)
            return new(workflow, Status.Blocked, "NoPriceSelection", "No eligible price is available. Check the hierarchy and dated observations.");
        if (price.SecurityId != security.SecurityId || price.EvaluatedAsOf != asOf || price.KnowledgeAsOf != knownAt
            || price.PriceAsOf == default || price.PriceAsOf > asOf || price.HierarchySnapshot is not { } hierarchy
            || hierarchy.AsOf != price.HierarchyAsOf || !StaleMarkPolicy.MatchesReceipt(price, fundProfileId))
            return new(workflow, Status.Unavailable, "PriceContextMismatch", "The price does not match the requested security, hierarchy and cutoffs.");
        var observed = price.PriceAsOf;
        var freshness = StaleMarkPolicy.Evaluate(security.SecurityId, fundProfileId, hierarchy, price.SelectedSource, observed, asOf);
        if (freshness.Outcome == MarkFreshness.Blocked)
            return new(workflow, Status.Unavailable, "PriceContextMismatch", "The quote has no verifiable source and age limit.");
        if (price.IsStaleFallback || freshness.Outcome == MarkFreshness.Stale)
            return new(workflow, Status.Blocked, "StalePrice", "A fresh price within the source's age limit is required.", observed);
        if (price.Unit != SecurityPriceUnit.PercentOfPar || price.GoldenCopyPrice <= 0m)
            return new(workflow, Status.Blocked, "InvalidBondQuote", "A positive price quoted as a percentage of par is required.", observed);

        // A unit check per 100 of face exercises the actual principal, currency and quotation rules.
        // No position is read, no market value is published and no selection receipt is issued.
        var request = new SecurityValuationRequest(security.SecurityId, asOf, knownAt, fundProfileId, Quantity: 100m);
        var result = await new QuotedPriceValuationModel(_pricing, _factors)
            .EvaluateSelectionAsync(request, security, price, knownAt, ct).ConfigureAwait(false);
        if (result.Blockers.FirstOrDefault() is { } blocker)
            return new(workflow, Status.Blocked, blocker.Code, blocker.Reason, observed, result.ModelVersion);
        if (result.MarketValue is null)
            return new(workflow, Status.Blocked, "MarketValueUnavailable", "The quote cannot be applied to contractual face.", observed, result.ModelVersion);
        return new(workflow, Status.Ready, "QuoteEligible", "A fresh quote supports valuation per 100 of face.", observed, result.ModelVersion);
    }
}
