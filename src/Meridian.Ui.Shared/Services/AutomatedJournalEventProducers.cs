using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;

using static Meridian.Contracts.Ledger.LedgerCurrencyRounding;

namespace Meridian.Ui.Shared.Services;

/// <summary>
/// One position an automated producer did not turn into an event, with the reason. An
/// <paramref name="IsInformational"/> entry records a correct absence (nothing was owed), so it is
/// shown but never blocks a scheduled run.
/// </summary>
public sealed record AutomatedJournalEventProductionSkip(string Subject, string Reason, bool IsInformational = false)
{
    /// <summary>The payment in lieu this account owes because it was short before the ex-date; null for any other skip.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ShortDividendObligation? PaymentInLieu { get; init; }
}

/// <summary>
/// Events produced for automated journal intake plus the skips that need attention.
/// </summary>
public sealed record AutomatedJournalEventProduction(
    IReadOnlyList<AutomatedJournalEvent> Events,
    IReadOnlyList<AutomatedJournalEventProductionSkip> Skipped,
    IReadOnlyDictionary<string, AutomatedJournalEvidenceAssessmentDto>? EvidenceAssessments = null)
{
    public IReadOnlyDictionary<string, AutomatedJournalEvidenceAssessmentDto> EvidenceAssessments { get; init; } =
        EvidenceAssessments ?? new Dictionary<string, AutomatedJournalEvidenceAssessmentDto>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// One held position eligible for dividend accrual production.
/// </summary>
public sealed record DividendAccrualPosition(
    string Symbol,
    decimal Quantity,
    Guid? SecurityId = null,
    string? FinancialAccountId = null,
    DateTimeOffset? PositionAsOfUtc = null,
    IReadOnlyList<JournalEvidenceReference>? PositionEvidenceReferences = null)
{
    public IReadOnlyList<JournalEvidenceReference> PositionEvidenceReferences { get; init; } =
        PositionEvidenceReferences ?? [];
}

/// <summary>
/// Request to produce dividend-declared events from Security Master corporate actions
/// whose ex-date falls inside the window. A positive <paramref name="WithholdingTaxRate"/>
/// additionally accrues withholding tax against each declared dividend.
/// </summary>
public sealed record CorporateActionDividendRequest(
    IReadOnlyList<DividendAccrualPosition> Positions,
    string Currency,
    DateOnly WindowStart,
    DateOnly WindowEnd,
    DateTimeOffset AsOf,
    decimal WithholdingTaxRate = 0m,
    decimal MinimumEvidenceConfidence = 0.75m,
    int MaximumPositionAgeDays = 7);

/// <summary>
/// Produces <see cref="AutomatedJournalEventKind.DividendDeclared"/> events from the
/// Security Master's corporate-action store: effective (non-cancelled, amendment-collapsed)
/// dividend actions with an ex-date in the window, multiplied by the quantity held when the ex-date
/// begins to trade on the listing market (<see cref="DividendEntitlementCutoff"/>).
/// Unresolvable symbols and failed lookups surface as skips, never silently.
/// </summary>
public sealed class CorporateActionDividendEventProducer
{
    private readonly ISecurityMasterQueryService _securityMaster;

    public CorporateActionDividendEventProducer(ISecurityMasterQueryService securityMaster)
    {
        _securityMaster = securityMaster ?? throw new ArgumentNullException(nameof(securityMaster));
    }

    public async Task<AutomatedJournalEventProduction> ProduceAsync(
        CorporateActionDividendRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Positions.Count == 0)
            throw new ArgumentException("At least one position is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Currency))
            throw new ArgumentException("Dividend accounting currency is required.", nameof(request));
        if (request.WindowEnd < request.WindowStart)
            throw new ArgumentException("Dividend window end must not precede its start.", nameof(request));
        if (request.WithholdingTaxRate is < 0m or >= 1m)
            throw new ArgumentOutOfRangeException(nameof(request), "Withholding tax rate must be at least 0 and below 1.");
        if (request.MinimumEvidenceConfidence is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(request), "Minimum evidence confidence must be between 0 and 1.");
        if (request.MaximumPositionAgeDays < 0)
            throw new ArgumentOutOfRangeException(nameof(request), "Maximum position age cannot be negative.");

        var expectedCurrency = request.Currency.Trim().ToUpperInvariant();
        var events = new List<AutomatedJournalEvent>();
        var skipped = new List<AutomatedJournalEventProductionSkip>();
        var evidenceAssessments = new Dictionary<string, AutomatedJournalEvidenceAssessmentDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var blank in request.Positions.Where(static position => string.IsNullOrWhiteSpace(position.Symbol)))
        {
            skipped.Add(new AutomatedJournalEventProductionSkip("(blank)", "Position symbol is required."));
        }

        var positionGroups = request.Positions
            .Where(static position => !string.IsNullOrWhiteSpace(position.Symbol))
            .GroupBy(position => string.Join(
                '|',
                position.Symbol.Trim().ToUpperInvariant(),
                position.SecurityId?.ToString("D") ?? string.Empty,
                position.FinancialAccountId?.Trim() ?? string.Empty), StringComparer.OrdinalIgnoreCase);
        foreach (var positionGroup in positionGroups)
        {
            ct.ThrowIfCancellationRequested();
            var representative = positionGroup.First();
            var symbol = representative.Symbol.Trim().ToUpperInvariant();

            try
            {
                // A ticker without a security id is resolved as of the production instant, so the
                // journal names the security that carried the ticker then.
                var resolvedByTicker = representative.SecurityId is null
                    ? await _securityMaster
                        .GetByIdentifierAsync(SecurityIdentifierKind.Ticker, symbol, provider: null, ct, request.AsOf)
                        .ConfigureAwait(false)
                    : null;
                var securityId = representative.SecurityId ?? resolvedByTicker?.SecurityId;
                if (securityId is null)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol, "Ticker is unresolved in the Security Master."));
                    continue;
                }

                var actions = await _securityMaster
                    .GetCorporateActionsAsync(securityId.Value, ct)
                    .ConfigureAwait(false);
                // The amount comes from the typed cash-distribution terms, not the wide per-event
                // column, so every consumer reads one definition of "amount per unit".
                var effectiveDividends = CorporateActionEffectiveStateProjector
                    .Project(actions, request.AsOf)
                    .Where(static state => !state.IsCancelled)
                    .Select(static state => (State: state, Terms: CorporateActionTerms.From(state.Effective) as CashDistributionCorporateActionTerms))
                    .Where(candidate =>
                        candidate.Terms is { EventType: CorporateActionEventTypes.Dividend or CorporateActionEventTypes.SpecialDividend, PositiveAmountPerUnit: not null } &&
                        candidate.State.Effective.ExDate >= request.WindowStart &&
                        candidate.State.Effective.ExDate <= request.WindowEnd)
                    .ToArray();
                if (effectiveDividends.Length == 0)
                    continue;

                // The held quantity is unitized through the asset-class registry, so a dividend is
                // paid on economic units and only on lots counted in shares or fund units. An
                // ID-keyed position reads the record as of the run, like a ticker-resolved one, so a
                // later reclassification cannot change how a historical dividend is unitized.
                var security = resolvedByTicker
                    ?? await _securityMaster.GetByIdAsOfAsync(securityId.Value, request.AsOf, ct).ConfigureAwait(false);
                if (security is null)
                {
                    skipped.Add(new AutomatedJournalEventProductionSkip(
                        symbol, "The Security Master record is unavailable, so the held quantity cannot be unitized."));
                    continue;
                }

                foreach (var (effectiveState, terms) in effectiveDividends)
                {
                    var dividend = effectiveState.Effective;
                    var amountPerUnit = terms!.PositiveAmountPerUnit!.Value;
                    var entitlement = DividendEntitlementCutoff.For(dividend.ExDate, request.MaximumPositionAgeDays,
                        DividendEntitlementCutoff.ListingMarketOf(security, dividend.ExDate));
                    var datedSamples = positionGroup
                        .Where(static position => position.PositionAsOfUtc.HasValue)
                        .ToArray();
                    var position = datedSamples.Length == 0
                        ? representative
                        : datedSamples
                            .Where(sample => entitlement.Covers(sample.PositionAsOfUtc!.Value))
                            .OrderByDescending(static sample => sample.PositionAsOfUtc)
                            .FirstOrDefault();
                    if (position is null)
                    {
                        var opening = entitlement.ListingMic is { } mic
                            ? $"the ex-date opens on {mic}"
                            : "the ex-date begins in UTC, because the listing market or its hours are not recorded";
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            FormattableString.Invariant(
                                $"No authoritative position snapshot from before ex-date {dividend.ExDate:yyyy-MM-dd} (before {entitlement.CutoffUtc:yyyy-MM-dd HH:mm}Z, when {opening}) falls within the {request.MaximumPositionAgeDays}-day freshness window.")));
                        continue;
                    }

                    // Without a listing market nobody knows which of these snapshots precede the opening.
                    // Deciding on one of them could drop a dividend that is owed, or accrue one that is not.
                    var candidates = datedSamples.Where(sample => entitlement.IsUncertain(sample.PositionAsOfUtc!.Value));
                    if (position.PositionAsOfUtc is { } decided && entitlement.IsUncertain(decided)
                        && datedSamples.Where(sample => entitlement.Covers(sample.PositionAsOfUtc!.Value) && sample.PositionAsOfUtc < entitlement.UncertainFromUtc)
                            .MaxBy(static sample => sample.PositionAsOfUtc) is { } lastCertain)
                        candidates = candidates.Append(lastCertain);
                    string? uncertainty = null;
                    DividendAccrualPosition? other = null;
                    if (candidates.FirstOrDefault(sample => sample.Quantity != position.Quantity) is { } contradicting)
                    {
                        other = contradicting;
                        uncertainty = FormattableString.Invariant(
                            $"the snapshot at {position.PositionAsOfUtc!.Value.ToUniversalTime():yyyy-MM-dd HH:mm}Z holds {position.Quantity:0.########} and the one at {contradicting.PositionAsOfUtc!.Value.ToUniversalTime():yyyy-MM-dd HH:mm}Z holds {contradicting.Quantity:0.########}. Record the security's primaryListingMic with a supported market, so the opening of the ex-date is known.");
                    }
                    // The next snapshot can show that the deciding one missed a trade made before the ex-date.
                    else if (position.PositionAsOfUtc is { } decidedAsOf
                        && datedSamples.Where(sample => sample.PositionAsOfUtc >= entitlement.CutoffUtc).MinBy(static sample => sample.PositionAsOfUtc) is { } next
                        && entitlement.DoubtFrom(decidedAsOf, position.Quantity, next.PositionAsOfUtc!.Value, next.Quantity) is { } doubt)
                    {
                        other = next;
                        uncertainty = FormattableString.Invariant(
                            $"the snapshot at {decidedAsOf.ToUniversalTime():yyyy-MM-dd HH:mm}Z holds {position.Quantity:0.########} and the next one at {next.PositionAsOfUtc.Value.ToUniversalTime():yyyy-MM-dd HH:mm}Z holds {next.Quantity:0.########}; {doubt}. Confirm the quantity held before the ex-date.");
                    }

                    var basis = position.PositionAsOfUtc is { } snapshotAsOf
                        ? FormattableString.Invariant($"in the latest snapshot before the ex-date ({snapshotAsOf.ToUniversalTime():yyyy-MM-dd HH:mm}Z)")
                        : "as supplied";
                    // A short holder owes the dividend to the lender, so it is work to do, not a note. A short
                    // that may have existed is named too, because the obligation is what keeps the month open.
                    var shortPosition = position.Quantity < 0m ? position : other is { Quantity: < 0m } ? other : null;
                    if (shortPosition is not null)
                    {
                        if (!ReferenceEquals(shortPosition, position))
                            basis = FormattableString.Invariant($"in the snapshot at {shortPosition.PositionAsOfUtc!.Value.ToUniversalTime():yyyy-MM-dd HH:mm}Z");
                        skipped.Add(OwePaymentInLieu(symbol, securityId.Value, security, shortPosition, dividend, terms, basis, uncertainty));
                        continue;
                    }

                    if (uncertainty is not null)
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            FormattableString.Invariant(
                                $"The position held before ex-date {dividend.ExDate:yyyy-MM-dd} is uncertain on account {position.FinancialAccountId ?? "-"}: {uncertainty}")));
                        continue;
                    }

                    // A zero quantity in the latest authoritative pre-ex-date snapshot means no dividend
                    // receivable is due for this account. It is not an evidence gap, so the note is
                    // informational: visible, but not something to investigate.
                    if (position.Quantity == 0m)
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            FormattableString.Invariant(
                                $"No dividend is receivable for ex-date {dividend.ExDate:yyyy-MM-dd} on account {position.FinancialAccountId ?? "-"}: the position is zero {basis}."),
                            IsInformational: true));
                        continue;
                    }

                    if (datedSamples.Length > 0 && position.PositionEvidenceReferences.Count == 0)
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            $"The authoritative position held before ex-date {dividend.ExDate:yyyy-MM-dd} has no retained snapshot evidence."));
                        continue;
                    }

                    // Retained actions can carry a provider's spelling; "GBp" is pence, not pounds.
                    var actionCurrency = ProviderCurrencyCodes.Canonicalize(dividend.Currency);
                    if (!string.Equals(actionCurrency, expectedCurrency, StringComparison.Ordinal))
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            actionCurrency is null
                                ? FormattableString.Invariant(
                                    $"Corporate action {dividend.CorpActId:N} has no currency and cannot enter the exact {expectedCurrency} accounting scope.")
                                : FormattableString.Invariant(
                                    $"Corporate action {dividend.CorpActId:N} currency {actionCurrency} does not match the exact {expectedCurrency} accounting scope.")));
                        continue;
                    }

                    var currencySuffix = dividend.Currency is null ? "" : " " + dividend.Currency;
                    if (!LotQuantity.TryFor(security.AssetClass, position.Quantity, security.AssetSpecificTerms, out var holding, out var unitError))
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(symbol, unitError));
                        continue;
                    }

                    if (terms.GrossAmountFor(holding) is not { } grossAmount)
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            FormattableString.Invariant(
                                $"Corporate action {dividend.CorpActId:N} pays per unit, but {security.AssetClass} lots are measured in {holding.UnitKind}, which has no per-unit reading.")));
                        continue;
                    }

                    // Round to the dividend currency's minor unit (verified equal to the scope
                    // currency above): a JPY dividend is posted in whole yen, a KWD one in fils.
                    var amount = RoundCurrency(grossAmount, expectedCurrency);
                    if (amount <= 0m)
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            FormattableString.Invariant(
                                $"Corporate action {dividend.CorpActId:N} rounds to a non-positive amount.")));
                        continue;
                    }

                    var evidenceReferences = new[]
                        {
                        new JournalEvidenceReference(
                            EvidenceId: FormattableString.Invariant($"corp-act:{dividend.CorpActId:N}"),
                            Uri: FormattableString.Invariant(
                                $"/api/workstation/security-master/securities/{securityId.Value:D}/corporate-actions/{dividend.CorpActId:D}"),
                            Kind: "corporate-action",
                            SourceSystem: "security-master",
                            RetainedAtUtc: request.AsOf,
                            RetainedBy: "automated-journal",
                            SubjectId: symbol)
                        }
                        .Concat(position.PositionEvidenceReferences)
                        .DistinctBy(static evidence => $"{evidence.EvidenceId}|{evidence.Uri}", StringComparer.OrdinalIgnoreCase)
                        .ToArray();

                    var dividendIdempotencyKey = FormattableString.Invariant(
                        $"corp-act-dividend|{dividend.CorpActId:N}|{position.FinancialAccountId ?? "-"}");
                    var assessment = AssessEvidence(
                        effectiveState,
                        evidenceReferences.Select(static evidence => evidence.Uri).ToArray(),
                        request.MinimumEvidenceConfidence);
                    events.Add(new AutomatedJournalEvent(
                        AutomatedJournalEventKind.DividendDeclared,
                        symbol,
                        amount,
                        new DateTimeOffset(dividend.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        FinancialAccountId: position.FinancialAccountId,
                        Description: FormattableString.Invariant(
                            $"Dividend declared for {symbol}: {holding.EconomicUnits} × {amountPerUnit}{currencySuffix} (ex {dividend.ExDate:yyyy-MM-dd})"),
                        SecurityId: securityId,
                        SourceEventId: dividend.CorpActId.ToString("N"),
                        EffectiveDate: dividend.ExDate,
                        IdempotencyKey: dividendIdempotencyKey,
                        EvidenceReferences: evidenceReferences));
                    evidenceAssessments[dividendIdempotencyKey] = assessment;

                    if (request.WithholdingTaxRate <= 0m)
                        continue;

                    var withholding = RoundCurrency(amount * request.WithholdingTaxRate, expectedCurrency);
                    if (withholding <= 0m)
                    {
                        skipped.Add(new AutomatedJournalEventProductionSkip(
                            symbol,
                            FormattableString.Invariant(
                                $"Withholding on corporate action {dividend.CorpActId:N} rounds to a non-positive amount.")));
                        continue;
                    }

                    var withholdingIdempotencyKey = FormattableString.Invariant(
                        $"{AutomatedJournalEvent.DividendWithholdingAccrualKeyPrefix}{dividend.CorpActId:N}|{position.FinancialAccountId ?? "-"}");
                    events.Add(new AutomatedJournalEvent(
                        AutomatedJournalEventKind.WithholdingTaxAccrued,
                        symbol,
                        withholding,
                        new DateTimeOffset(dividend.ExDate.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                        FinancialAccountId: position.FinancialAccountId,
                        Description: FormattableString.Invariant(
                            $"Withholding tax accrued for {symbol}: {request.WithholdingTaxRate:P2} of dividend {amount}{currencySuffix} (ex {dividend.ExDate:yyyy-MM-dd})"),
                        SecurityId: securityId,
                        SourceEventId: dividend.CorpActId.ToString("N"),
                        EffectiveDate: dividend.ExDate,
                        IdempotencyKey: withholdingIdempotencyKey,
                        EvidenceReferences: evidenceReferences));
                    evidenceAssessments[withholdingIdempotencyKey] = assessment;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                skipped.Add(new AutomatedJournalEventProductionSkip(
                    symbol, $"Security Master lookup failed: {ex.Message}"));
            }
        }

        return new AutomatedJournalEventProduction(events, skipped, evidenceAssessments);
    }

    private static AutomatedJournalEventProductionSkip OwePaymentInLieu(
        string symbol, Guid securityId, SecurityDetailDto security, DividendAccrualPosition position,
        CorporateActionDto dividend, CashDistributionCorporateActionTerms terms, string basis, string? uncertainty)
    {
        var currency = ProviderCurrencyCodes.Canonicalize(dividend.Currency);
        decimal? amount = currency is not null
            && LotQuantity.TryFor(security.AssetClass, -position.Quantity, security.AssetSpecificTerms, out var borrowed, out _)
            && terms.GrossAmountFor(borrowed) is { } gross
                ? RoundCurrency(gross, currency) : null;
        var owed = new ShortDividendObligation(
            securityId, dividend.CorpActId, symbol, position.FinancialAccountId, dividend.ExDate, dividend.PayDate, amount, currency)
        { IsUncertain = uncertainty is not null };
        var payment = amount is { } value ? $"a payment in lieu of {ShortDividendObligation.Money(currency, value)}" : "a payment in lieu whose amount could not be resolved";
        var nothingOwed = amount == 0m && uncertainty is null;
        var note = uncertainty is null ? "" : $" The position is uncertain: {uncertainty}";
        return new AutomatedJournalEventProductionSkip(
            symbol,
            FormattableString.Invariant(
                $"Account {position.FinancialAccountId ?? "-"} is short {-position.Quantity:0.########} {basis}, so {payment} {(uncertainty is null ? "is" : "may be")} owed for ex-date {dividend.ExDate:yyyy-MM-dd} (pay date {(dividend.PayDate is { } payDate ? payDate.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : "not declared")}).{note}"),
            IsInformational: nothingOwed)
        { PaymentInLieu = nothingOwed ? null : owed };
    }

    private static AutomatedJournalEvidenceAssessmentDto AssessEvidence(
        CorporateActionEffectiveState state,
        IReadOnlyList<string> evidenceLinks,
        decimal minimumConfidence)
    {
        var action = state.Effective;
        var reasons = new List<string>();
        var confidence = 0.35m;

        confidence += state.LifecycleState switch
        {
            CorporateActionLifecycleStates.Paid => 0.35m,
            CorporateActionLifecycleStates.Ex => 0.30m,
            CorporateActionLifecycleStates.Confirmed => 0.20m,
            CorporateActionLifecycleStates.Announced => 0.05m,
            _ => 0m
        };

        if (string.IsNullOrWhiteSpace(action.Currency))
            reasons.Add("Corporate-action currency is missing.");
        else
            confidence += 0.10m;

        if (action.PayDate is null)
            reasons.Add("Corporate-action pay date is missing.");
        else
            confidence += 0.10m;

        if (action.RecordDate is null)
            reasons.Add("Corporate-action record date is missing.");
        else
            confidence += 0.05m;

        if (CorporateActionTerms.From(action) is CashDistributionCorporateActionTerms { PositiveAmountPerUnit: not null })
            confidence += 0.10m;

        confidence = Math.Min(1m, confidence);
        if (state.LifecycleState == CorporateActionLifecycleStates.Announced)
            reasons.Add("Corporate action is announced but not yet confirmed or ex-date effective.");

        var requiresInvestigation = confidence < minimumConfidence;
        var quality = confidence >= 0.85m
            ? AutomatedJournalEvidenceQualityDto.High
            : confidence >= minimumConfidence
                ? AutomatedJournalEvidenceQualityDto.Medium
                : AutomatedJournalEvidenceQualityDto.Low;
        var summary = requiresInvestigation
            ? FormattableString.Invariant(
                $"Needs investigation: corporate-action evidence confidence {confidence:P0} is below the configured {minimumConfidence:P0} threshold.")
            : FormattableString.Invariant(
                $"Corporate-action evidence confidence {confidence:P0} satisfies the configured {minimumConfidence:P0} threshold.");

        return new AutomatedJournalEvidenceAssessmentDto(
            AssessmentCode: "corporate-action-confidence",
            ConfidenceScore: confidence,
            Quality: quality,
            RequiresInvestigation: requiresInvestigation,
            Summary: summary,
            Reasons: reasons,
            EvidenceLinks: evidenceLinks);
    }
}

/// <summary>
/// Request to produce period fee accruals from fund fee terms. Amount conventions match
/// <see cref="PartnershipInvestorAccountingProjector"/>: the management fee is the period
/// rate applied to beginning NAV; the performance fee applies to the high-water-mark
/// excess net of the management fee. Both round to the minor unit of <paramref name="Currency"/>.
/// </summary>
public sealed record FeeScheduleAccrualRequest(
    string FundId,
    string PeriodId,
    DateTimeOffset AsOf,
    decimal BeginningNav,
    decimal EndingNavBeforeFees,
    decimal HighWaterMark,
    decimal ManagementFeeRate,
    decimal PerformanceFeeRate,
    string Currency);

/// <summary>
/// Produces <see cref="AutomatedJournalEventKind.ManagementFeeAccrued"/> and
/// <see cref="AutomatedJournalEventKind.PerformanceFeeAccrued"/> events for a period.
/// Zero-amount fees produce no event; that is a correct outcome, not a gap.
/// </summary>
public sealed class FeeScheduleAccrualEventProducer
{
    public AutomatedJournalEventProduction Produce(FeeScheduleAccrualRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.FundId))
            throw new ArgumentException("Fund identifier is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.PeriodId))
            throw new ArgumentException("Period identifier is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Currency))
            throw new ArgumentException("Currency is required.", nameof(request));
        if (request.BeginningNav < 0m || request.EndingNavBeforeFees < 0m || request.HighWaterMark < 0m)
            throw new ArgumentOutOfRangeException(nameof(request), "NAV figures cannot be negative.");
        if (request.ManagementFeeRate is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(request), "Management fee rate must be between 0 and 1.");
        if (request.PerformanceFeeRate is < 0m or > 1m)
            throw new ArgumentOutOfRangeException(nameof(request), "Performance fee rate must be between 0 and 1.");

        var fundId = request.FundId.Trim();
        var periodId = request.PeriodId.Trim();
        var effectiveDate = DateOnly.FromDateTime(request.AsOf.UtcDateTime);
        var managementFee = RoundCurrency(request.BeginningNav * request.ManagementFeeRate, request.Currency);
        var incentiveBase = Math.Max(0m, request.EndingNavBeforeFees - request.HighWaterMark - managementFee);
        var performanceFee = RoundCurrency(incentiveBase * request.PerformanceFeeRate, request.Currency);

        var events = new List<AutomatedJournalEvent>(2);
        if (managementFee > 0m)
        {
            events.Add(new AutomatedJournalEvent(
                AutomatedJournalEventKind.ManagementFeeAccrued,
                fundId,
                managementFee,
                request.AsOf,
                Description: FormattableString.Invariant(
                    $"Management fee accrued for {fundId} period {periodId} ({request.ManagementFeeRate:P2} of beginning NAV {request.BeginningNav})"),
                EffectiveDate: effectiveDate,
                IdempotencyKey: FormattableString.Invariant($"mgmt-fee|{fundId}|{periodId}")));
        }

        if (performanceFee > 0m)
        {
            events.Add(new AutomatedJournalEvent(
                AutomatedJournalEventKind.PerformanceFeeAccrued,
                fundId,
                performanceFee,
                request.AsOf,
                Description: FormattableString.Invariant(
                    $"Performance fee accrued for {fundId} period {periodId} ({request.PerformanceFeeRate:P2} of high-water excess {incentiveBase})"),
                EffectiveDate: effectiveDate,
                IdempotencyKey: FormattableString.Invariant($"perf-fee|{fundId}|{periodId}")));
        }

        return new AutomatedJournalEventProduction(events, []);
    }
}
