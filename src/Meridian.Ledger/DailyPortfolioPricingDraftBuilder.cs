using System.Globalization;
using System.Text;
using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;

namespace Meridian.Ledger;

/// <summary>
/// Converts a <see cref="DailyPortfolioPricingProjection"/> into governed
/// <see cref="AutomatedJournalDraft"/> instances so daily fair-value marks flow through
/// <see cref="AutomatedJournalApproval"/> before posting to the books.
/// </summary>
public static class DailyPortfolioPricingDraftBuilder
{
    /// <summary>
    /// Builds one balanced draft per security/account scope. Splitting the valuation batch keeps
    /// Security Master identity unambiguous for posting controls and gives each corrected mark its
    /// own deterministic idempotency key.
    /// </summary>
    public static IReadOnlyList<AutomatedJournalDraft> BuildDrafts(DailyPortfolioPricingProjection projection)
    {
        ArgumentNullException.ThrowIfNull(projection);
        if (!projection.IsBalanced)
            throw new InvalidOperationException("Daily portfolio pricing projection produced unbalanced journal lines.");

        var groups = projection.Lines
            .Where(static line => line.MarkAdjustment != 0m)
            .GroupBy(static line => new DraftScope(
                line.SecurityId,
                line.Symbol,
                line.FinancialAccountId ?? string.Empty))
            .OrderBy(static group => group.Key.SecurityId)
            .ThenBy(static group => group.Key.Symbol, StringComparer.Ordinal)
            .ThenBy(static group => group.Key.FinancialAccountId, StringComparer.Ordinal)
            .ToArray();

        if (groups.Length == 0)
            return [];

        var drafts = new List<AutomatedJournalDraft>(groups.Length);
        foreach (var group in groups)
        {
            var lines = group
                .OrderBy(static line => line.EvidenceReference, StringComparer.Ordinal)
                .ThenBy(static line => line.Quantity)
                .ThenBy(static line => line.CostPrice)
                .ThenBy(static line => line.MarkPrice)
                .ToArray();
            drafts.Add(BuildDraft(projection, group.Key, lines));
        }

        return drafts;
    }

    private static AutomatedJournalDraft BuildDraft(
        DailyPortfolioPricingProjection projection,
        DraftScope scope,
        IReadOnlyList<DailyPortfolioPricingLine> pricingLines)
    {
        var input = projection.Input;
        var effectiveDate = DateOnly.FromDateTime(input.AsOf.UtcDateTime);
        var fingerprint = BuildFingerprint(input, scope, pricingLines);
        var idempotencyKey = FormattableString.Invariant(
            $"fair-value|fund={Escape(input.Policy.FundId)}|period={Escape(input.PeriodId)}|date={effectiveDate:yyyy-MM-dd}|security={Escape(SecurityKey(scope))}|account={Escape(AccountKey(scope))}|fp={fingerprint[..32]}");

        var journalLines = projection.JournalLines
            .Where(line => MatchesScope(line.PricingLine, scope))
            .Select(static line => (line.account, line.debit, line.credit, line.dimensions))
            .ToArray();
        var totalDebits = journalLines.Sum(static line => line.debit);
        var totalCredits = journalLines.Sum(static line => line.credit);
        if (journalLines.Length == 0 || totalDebits != totalCredits)
        {
            throw new InvalidOperationException(
                $"Daily portfolio pricing draft for {scope.Symbol} produced unbalanced journal lines.");
        }

        var evidence = BuildEvidence(input, scope, pricingLines, fingerprint);
        var marketValue = pricingLines.Sum(static line => line.MarketValue);
        var costBasis = pricingLines.Sum(static line => line.CostBasis);
        var priorCarryingValue = pricingLines.Sum(static line => line.PriorCarryingValue);
        var unrealizedGainOrLoss = pricingLines.Sum(static line => line.UnrealizedGainOrLoss);
        var markAdjustment = pricingLines.Sum(static line => line.MarkAdjustment);
        var securityLabel = scope.SecurityId?.ToString("D") ?? scope.Symbol;
        var accountLabel = string.IsNullOrEmpty(scope.FinancialAccountId)
            ? "unscoped account"
            : $"account {scope.FinancialAccountId}";
        var description = FormattableString.Invariant(
            $"Daily fair-value mark for {scope.Symbol} ({securityLabel}), {accountLabel}, fund {input.Policy.FundId}, period {input.PeriodId} as of {effectiveDate:yyyy-MM-dd}");
        if (input.ExcludedHoldings.Count > 0)
            description = $"{description}. {DailyValuationExcludedHoldingDto.DescribePartialCoverage(input.ExcludedHoldings)}";

        var journalEvent = new AutomatedJournalEvent(
            AutomatedJournalEventKind.FairValueMarkAdjustment,
            scope.Symbol,
            markAdjustment,
            input.AsOf,
            FinancialAccountId: NullIfEmpty(scope.FinancialAccountId),
            Description: description,
            SecurityId: scope.SecurityId,
            SourceEventId: $"fair-value-mark:{fingerprint}",
            EffectiveDate: effectiveDate,
            IdempotencyKey: idempotencyKey,
            EvidenceReferences: evidence);

        var fairValueLevels = string.Join(
            ",",
            pricingLines
                .Select(static line => line.FairValueLevel)
                .Distinct()
                .OrderBy(static level => level)
                .Select(static level => level.ToString()));
        var stalePricedCount = pricingLines.Count(static line => line.IsStalePriced);
        // A draft that mixes real and fabricated marks is never reported as entirely real.
        var draftProvenance = DataProvenanceExtensions.Strongest(
            pricingLines.Select(static line => line.Provenance));

        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [ValuationMarkEvidenceGuard.EvidenceTag] = JsonSerializer.Serialize(pricingLines.Select(line =>
                new ValuationMarkEvidence(input.Policy.FundId, line.Symbol, line.SecurityId,
                    line.FinancialAccountId, effectiveDate, line.PriceObservedOn, line.MarkPrice,
                    line.Confidence, input.Policy.FreshnessPolicy.MaximumAgeDays,
                    input.Policy.FreshnessPolicy.MinimumConfidence, input.Policy.FreshnessPolicy.Version,
                    line.EvidenceReference, input.EntityId)).ToArray()),
            ["valuation.freshnessPolicyVersion"] = input.Policy.FreshnessPolicy.Version,
            ["valuation.policyId"] = input.Policy.PolicyId,
            ["valuation.method"] = input.Policy.ValuationMethod,
            ["valuation.periodId"] = input.PeriodId,
            ["valuation.baseCurrency"] = input.BaseCurrency,
            ["valuation.fundId"] = input.Policy.FundId,
            ["valuation.entityId"] = input.EntityId ?? string.Empty,
            ["valuation.symbol"] = scope.Symbol,
            ["valuation.securityId"] = scope.SecurityId?.ToString("D") ?? string.Empty,
            ["valuation.financialAccountId"] = scope.FinancialAccountId,
            ["valuation.totalCostBasis"] = Format(costBasis),
            ["valuation.totalMarketValue"] = Format(marketValue),
            ["valuation.priorCarryingValue"] = Format(priorCarryingValue),
            ["valuation.hasPriorCarryingValue"] = pricingLines.All(static line => line.HasPriorCarryingValue).ToString(CultureInfo.InvariantCulture),
            ["valuation.netUnrealizedGainOrLoss"] = Format(unrealizedGainOrLoss),
            ["valuation.markAdjustment"] = Format(markAdjustment),
            ["valuation.markFingerprintSha256"] = fingerprint,
            ["valuation.fairValueLevels"] = fairValueLevels,
            [ValuationProvenanceTag.Key] = draftProvenance.Token(),
            ["valuation.stalePricedCount"] = stalePricedCount.ToString(CultureInfo.InvariantCulture),
            ["valuation.carryingValueSources"] = string.Join(",", pricingLines
                .Select(static line => line.CarryingValueSource)
                .Where(static source => !string.IsNullOrWhiteSpace(source))
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal))
        };

        if (pricingLines.Any(static line => StructuredNoteAccountingTemplate.AppliesTo(line.InstrumentType)))
        {
            if (!pricingLines.All(static line => StructuredNoteAccountingTemplate.AppliesTo(line.InstrumentType)))
                throw new InvalidOperationException("One security/account valuation scope cannot mix accounting treatments.");

            tags["accounting.template"] = StructuredNoteAccountingTemplate.TemplateId;
            tags["accounting.classification"] = "FairValueThroughProfitOrLoss";
            tags["valuation.quoteConvention"] = Meridian.Contracts.SecurityMaster.LotQuantity
                .QuoteConventionFor(pricingLines[0].InstrumentType).ToString();
            tags["valuation.quantityUnit"] = Meridian.Contracts.SecurityMaster.LotQuantity
                .UnitFor(pricingLines[0].InstrumentType).UnitKind.ToString();
        }

        if (input.ExcludedHoldings.Count > 0)
        {
            tags["valuation.batchCoverage"] = "Partial";
            tags["valuation.excludedHoldingCount"] = input.ExcludedHoldings.Count.ToString(CultureInfo.InvariantCulture);
            tags["valuation.excludedHoldings"] = string.Join(",", input.ExcludedHoldings
                .Select(static holding => holding.Symbol).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal));
        }

        tags[ValuationMarkEvidenceGuard.DigestTag] = Sha256Digest.ComputeUtf8(tags[ValuationMarkEvidenceGuard.EvidenceTag]);

        var metadata = new JournalEntryMetadata(
            ActivityType: "fair-value-mark",
            Symbol: scope.Symbol,
            SecurityId: scope.SecurityId,
            FinancialAccountId: NullIfEmpty(scope.FinancialAccountId),
            EffectiveDate: effectiveDate,
            IdempotencyKey: idempotencyKey,
            Tags: tags,
            EvidenceReferences: evidence);

        return new AutomatedJournalDraft(journalEvent, description, journalLines, metadata);
    }

    private static IReadOnlyList<JournalEvidenceReference> BuildEvidence(
        DailyPortfolioPricingInput input,
        DraftScope scope,
        IReadOnlyList<DailyPortfolioPricingLine> lines,
        string fingerprint)
    {
        var evidence = new List<JournalEvidenceReference>(lines.Count * 2);
        var index = 0;
        foreach (var line in lines)
        {
            evidence.Add(new JournalEvidenceReference(
                EvidenceId: FormattableString.Invariant(
                    $"fair-value-mark:{SecurityKey(scope)}:{input.PeriodId}:{fingerprint[..16]}:{index++}"),
                Uri: line.EvidenceReference,
                Kind: "price-mark",
                SourceSystem: line.PriceSource,
                RetainedAtUtc: input.AsOf,
                RetainedBy: input.Policy.ApprovedBy,
                SubjectId: scope.SecurityId?.ToString("D") ?? line.Symbol,
                Description: FormattableString.Invariant(
                    $"{line.Symbol} marked at {Format(line.MarkPrice)} via {line.PriceSource}; observed {(line.PriceObservedOn.HasValue ? line.PriceObservedOn.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "unknown")}; confidence {line.Confidence}; origin {line.Provenance.Token()}")).Normalize());

            foreach (var skipped in line.SkippedStaleMarks)
            {
                evidence.Add(new JournalEvidenceReference(
                    EvidenceId: FormattableString.Invariant(
                        $"fair-value-skipped:{SecurityKey(scope)}:{input.PeriodId}:{fingerprint[..16]}:{index++}"),
                    Uri: skipped.EvidenceReference,
                    Kind: "rejected-stale-mark",
                    SourceSystem: skipped.Source,
                    RetainedAtUtc: input.AsOf,
                    RetainedBy: input.Policy.ApprovedBy,
                    SubjectId: scope.SecurityId?.ToString("D") ?? line.Symbol,
                    EffectiveDate: skipped.ObservedOn,
                    Description: FormattableString.Invariant(
                        $"{line.Symbol} skipped {skipped.Tier} at {Format(skipped.Price)} observed {skipped.ObservedOn:yyyy-MM-dd} with {skipped.Confidence} confidence under the {input.Policy.FreshnessPolicy.MaximumAgeDays}-day age limit.")).Normalize());
            }

            if (!string.IsNullOrWhiteSpace(line.CarryingValueEvidenceReference))
            {
                evidence.Add(new JournalEvidenceReference(
                    EvidenceId: FormattableString.Invariant(
                        $"fair-value-carrying:{SecurityKey(scope)}:{input.PeriodId}:{fingerprint[..16]}:{index++}"),
                    Uri: line.CarryingValueEvidenceReference,
                    Kind: "prior-carrying-value",
                    SourceSystem: line.CarryingValueSource ?? "ledger",
                    RetainedAtUtc: line.CarryingValueCapturedAtUtc ?? input.AsOf,
                    RetainedBy: input.Policy.ApprovedBy,
                    SubjectId: scope.SecurityId?.ToString("D") ?? line.Symbol,
                    Description: FormattableString.Invariant(
                        $"Prior carrying value {Format(line.PriorCarryingValue)} for {line.Symbol}; account {(line.HasPriorCarryingValue ? "present" : "absent")}")).Normalize());
            }
        }

        foreach (var excluded in input.ExcludedHoldings)
        {
            evidence.Add(new JournalEvidenceReference(
                EvidenceId: FormattableString.Invariant(
                    $"fair-value-excluded:{excluded.SecurityId:D}:{input.PeriodId}:{fingerprint[..16]}:{index++}"),
                Uri: excluded.EvidenceReference,
                Kind: "valuation-exclusion",
                SourceSystem: "daily-valuation-schedule",
                RetainedAtUtc: excluded.AuthorizedAtUtc ?? input.AsOf,
                RetainedBy: excluded.AuthorizedBy ?? input.Policy.ApprovedBy,
                SubjectId: excluded.SecurityId.ToString("D"),
                Description: FormattableString.Invariant(
                    $"{excluded.Symbol} ({excluded.Quantity} held) is valued elsewhere and not marked in this batch: {excluded.Rationale}")).Normalize());
        }

        return evidence;
    }

    private static string BuildFingerprint(
        DailyPortfolioPricingInput input,
        DraftScope scope,
        IReadOnlyList<DailyPortfolioPricingLine> lines)
    {
        var canonical = new StringBuilder(512)
            .Append("v1|")
            .Append(input.Policy.FundId).Append('|')
            .Append(input.Policy.PolicyId).Append('|')
            .Append(input.Policy.FreshnessPolicy.Version).Append('|')
            .Append(input.Policy.FreshnessPolicy.MaximumAgeDays).Append('|')
            .Append(input.Policy.FreshnessPolicy.MinimumConfidence).Append('|')
            .Append(input.Policy.ValuationMethod).Append('|')
            .Append(input.PeriodId).Append('|')
            .Append(DateOnly.FromDateTime(input.AsOf.UtcDateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append('|')
            .Append(input.BaseCurrency).Append('|')
            .Append(scope.SecurityId?.ToString("D") ?? "none").Append('|')
            .Append(scope.Symbol).Append('|')
            .Append(scope.FinancialAccountId);

        if (input.EntityId is not null)
            canonical.Append("|entity=").Append(Escape(input.EntityId));

        foreach (var line in lines)
        {
            // New note economics have their own retry identity; historical generic valuations keep
            // their existing fingerprints. Retain the convention as well as the template version.
            if (StructuredNoteAccountingTemplate.AppliesTo(line.InstrumentType))
                canonical.Append("|template=").Append(StructuredNoteAccountingTemplate.TemplateId)
                    .Append("|quote=").Append(Meridian.Contracts.SecurityMaster.LotQuantity.QuoteConventionFor(line.InstrumentType));

            canonical
                .Append("||").Append(Format(line.Quantity))
                .Append('|').Append(Format(line.CostPrice))
                .Append('|').Append(Format(line.MarkPrice))
                .Append('|').Append(Format(line.CostBasis))
                .Append('|').Append(Format(line.MarketValue))
                .Append('|').Append(Format(line.PriorCarryingValue))
                .Append('|').Append(line.HasPriorCarryingValue ? "present" : "absent")
                .Append('|').Append(Format(line.MarkAdjustment))
                .Append('|').Append(line.PriceSource)
                .Append('|').Append(line.EvidenceReference)
                .Append('|').Append(line.PriceObservedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "unknown")
                .Append('|').Append(line.Confidence)
                .Append('|').Append(line.FairValueLevel)
                .Append('|').Append(line.IsStalePriced ? "stale" : "current")
                .Append('|').Append(line.CarryingValueSource ?? "unknown")
                .Append('|').Append(line.CarryingValueEvidenceReference ?? "none")
                // Origin participates in the fingerprint so a simulated valuation run can never
                // share an idempotency key with the real run for the same scope and period.
                .Append('|').Append(line.Provenance.Token());

            // Historical drafts without an age override keep their original retry identity.
            foreach (var skipped in line.SkippedStaleMarks)
                canonical.Append("|skipped-stale-v1=").Append(Escape(skipped.Tier))
                    .Append('|').Append(Escape(skipped.Source)).Append('|').Append(Escape(skipped.EvidenceReference))
                    .Append('|').Append(Format(skipped.Price))
                    .Append('|').Append(skipped.ObservedOn.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    .Append('|').Append(skipped.Confidence);
        }

        return Sha256Digest.ComputeUtf8(canonical.ToString());
    }

    private static bool MatchesScope(DailyPortfolioPricingLine line, DraftScope scope)
        => line.SecurityId == scope.SecurityId
            && string.Equals(line.Symbol, scope.Symbol, StringComparison.Ordinal)
            && string.Equals(line.FinancialAccountId ?? string.Empty, scope.FinancialAccountId, StringComparison.Ordinal);

    private static string SecurityKey(DraftScope scope)
        => scope.SecurityId?.ToString("D") ?? scope.Symbol;

    private static string AccountKey(DraftScope scope)
        => string.IsNullOrEmpty(scope.FinancialAccountId) ? "unscoped" : scope.FinancialAccountId;

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static string Format(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    private readonly record struct DraftScope(
        Guid? SecurityId,
        string Symbol,
        string FinancialAccountId);
}
