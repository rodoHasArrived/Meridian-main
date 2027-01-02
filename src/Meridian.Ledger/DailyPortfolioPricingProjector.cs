using Meridian.Contracts.Operations;
using Meridian.FSharp.Ledger;
using static Meridian.Contracts.Ledger.LedgerCurrencyRounding;

namespace Meridian.Ledger;

/// <summary>
/// Projects daily position marks into audited valuation rows and balanced fair-value adjustments.
/// </summary>
public static class DailyPortfolioPricingProjector
{
    public static DailyPortfolioPricingProjection Project(DailyPortfolioPricingInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var valuationDate = DateOnly.FromDateTime(input.AsOf.UtcDateTime);
        foreach (var mark in input.Marks)
        {
            // Zero units are worth zero at any price, so a sold holding of any class can be released.
            if (mark.Quantity != 0m && DailyMarkInstrumentSupport.RefusalFor(mark.InstrumentType, mark.ContractMultiplier) is { } refusal)
                throw new InvalidOperationException($"{mark.Symbol}: {refusal}");
            var assessment = input.Policy.FreshnessPolicy.Assess(mark.Symbol, mark.SecurityId,
                mark.FinancialAccountId, valuationDate, mark.PriceObservedOn, mark.Confidence, mark.MarkPrice);
            if (assessment.BlockReason is not null || mark.IsStalePriced)
                throw new InvalidOperationException($"{mark.Symbol}: {assessment.BlockReason ?? "Stale marks require renewed source evidence."}");
        }

        var lines = input.Marks
            .Select(mark => BuildLine(input, mark))
            .OrderBy(static line => line.SecurityId)
            .ThenBy(static line => line.Symbol, StringComparer.Ordinal)
            .ThenBy(static line => line.FinancialAccountId, StringComparer.Ordinal)
            .ThenBy(static line => line.EvidenceReference, StringComparer.Ordinal)
            .ToList();
        var journalLines = BuildJournalLines(input, lines);

        var projection = new DailyPortfolioPricingProjection(input, lines, journalLines);
        if (!projection.IsBalanced)
            throw new InvalidOperationException("Daily valuation produced an unbalanced fair-value adjustment.");
        return projection;
    }

    // Validate the exact snapshot copied to the line. A direct ledger caller
    // cannot describe a fresh or disputed mark as an age-only rejection.
    private static IReadOnlyList<SkippedStaleMark> ValidateSkippedMarks(DailyPortfolioPriceMark mark,
        ValuationFreshnessPolicy policy, DateOnly valuationDate)
    {
        var skipped = mark.SkippedStaleMarks?.ToArray()
            ?? throw new InvalidOperationException($"{mark.Symbol}: Missing skipped mark evidence.");
        foreach (var item in skipped)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Tier) || string.IsNullOrWhiteSpace(item.Source)
                || string.IsNullOrWhiteSpace(item.EvidenceReference) || mark.Provenance != DataProvenance.Real)
                throw new InvalidOperationException($"{mark.Symbol}: Age-only fallback requires a real price and documented source evidence.");
            var decision = policy.EvaluateTier(valuationDate, item.ObservedOn, item.Confidence, item.Price,
                allowStaleFallback: true, supportedEvidence: true);
            if (decision.Assessment.Status != MarkStatus.Stale || decision.Action != MarkTierAction.Advance)
                throw new InvalidOperationException($"{mark.Symbol}: Only a mark disqualified by age alone may be skipped.");
        }
        return skipped.Length == 0 ? [] : Array.AsReadOnly(skipped);
    }

    private static DailyPortfolioPricingLine BuildLine(DailyPortfolioPricingInput input, DailyPortfolioPriceMark mark)
    {
        var structuredNote = StructuredNoteAccountingTemplate.AppliesTo(mark.InstrumentType);
        var costBasis = RoundCurrency(structuredNote
            ? StructuredNoteAccountingTemplate.ValueAtQuote(mark, mark.CostPrice)
            : mark.Quantity * mark.CostPrice, input.BaseCurrency);
        var marketValue = RoundCurrency(structuredNote
            ? StructuredNoteAccountingTemplate.ValueAtQuote(mark, mark.MarkPrice)
            : mark.Quantity * mark.MarkPrice, input.BaseCurrency);
        var hasPriorCarryingValue = mark.PriorCarryingValue.HasValue;
        // Until December 2026 values were rounded to 2 decimals in every currency, so the ledger can
        // carry a fraction of a yen. Keeping it here lets this adjustment clear it; rounding it away
        // would leave it in the account for good.
        var priorCarryingValue = structuredNote || Meridian.Contracts.Ledger.CurrencyMinorUnits.GetPrecision(input.BaseCurrency) >= 2
            ? RoundCurrency(mark.PriorCarryingValue ?? costBasis, input.BaseCurrency)
            : RoundCurrency(mark.PriorCarryingValue ?? costBasis);
        var changes = PortfolioValuation.Changes(marketValue, costBasis, priorCarryingValue);

        return new DailyPortfolioPricingLine(
            mark.Symbol,
            mark.Quantity,
            mark.CostPrice,
            mark.MarkPrice,
            costBasis,
            marketValue,
            changes.UnrealizedGain,
            priorCarryingValue,
            hasPriorCarryingValue,
            changes.CarryingAdjustment,
            mark.PriceSource,
            mark.EvidenceReference,
            input.Policy.PolicyId,
            input.Policy.ValuationMethod,
            mark.FinancialAccountId,
            mark.InstrumentType,
            // Clamped against the mark's origin: the fund's default level may classify an
            // unclassified real mark, but can never raise a fabricated one to an observable tier.
            FairValueLevel: FairValueLevelPolicy.Resolve(
                mark.FairValueLevel,
                input.Policy.DefaultFairValueLevel,
                mark.Provenance),
            IsStalePriced: mark.IsStalePriced,
            PriceObservedOn: mark.PriceObservedOn,
            Confidence: mark.Confidence,
            SecurityId: mark.SecurityId,
            CarryingValueSource: mark.CarryingValueSource,
            CarryingValueCapturedAtUtc: mark.CarryingValueCapturedAtUtc,
            CarryingValueEvidenceReference: mark.CarryingValueEvidenceReference,
            Provenance: mark.Provenance)
        {
            SkippedStaleMarks = ValidateSkippedMarks(mark, input.Policy.FreshnessPolicy,
                DateOnly.FromDateTime(input.AsOf.UtcDateTime))
        };
    }

    private static IReadOnlyList<DailyPortfolioPricingJournalLine> BuildJournalLines(
        DailyPortfolioPricingInput input,
        IReadOnlyList<DailyPortfolioPricingLine> lines)
    {
        var journalLines = new List<DailyPortfolioPricingJournalLine>();

        foreach (var line in lines)
        {
            if (line.MarkAdjustment == 0m)
                continue;

            var securitiesAccount = LedgerAccounts.Securities(LedgerSecurityKey.From(line.SecurityId, line.Symbol), line.FinancialAccountId);
            var scope = line.FinancialAccountId ?? line.Symbol;
            var dimensions = new LedgerLineDimensionSet(
                FundId: input.Policy.FundId,
                EntityId: input.EntityId,
                InstrumentId: line.SecurityId,
                AccountId: line.FinancialAccountId);

            if (StructuredNoteAccountingTemplate.AppliesTo(line.InstrumentType))
            {
                var template = StructuredNoteAccountingTemplate.Create(line.Symbol,
                    line.SecurityId ?? throw new InvalidOperationException("Structured-note valuation requires a canonical Security Master identity."),
                    line.FinancialAccountId,
                    gain: line.MarkAdjustment > 0m);
                var instance = template.Instantiate(new JournalTemplateInstantiation(input.AsOf,
                    new Dictionary<string, decimal> { ["markAdjustment"] = Math.Abs(line.MarkAdjustment) }, dimensions));
                journalLines.AddRange(instance.Lines.Select(posting => new DailyPortfolioPricingJournalLine(
                    line, posting.account, posting.debit, posting.credit, posting.dimensions)));
                continue;
            }

            if (line.MarkAdjustment > 0m)
            {
                journalLines.Add(new DailyPortfolioPricingJournalLine(line, securitiesAccount, line.MarkAdjustment, 0m, dimensions));
                journalLines.Add(new DailyPortfolioPricingJournalLine(line, LedgerAccounts.UnrealizedGainFor(scope), 0m, line.MarkAdjustment, dimensions));
            }
            else
            {
                var loss = Math.Abs(line.MarkAdjustment);
                journalLines.Add(new DailyPortfolioPricingJournalLine(line, LedgerAccounts.UnrealizedLossFor(scope), loss, 0m, dimensions));
                journalLines.Add(new DailyPortfolioPricingJournalLine(line, securitiesAccount, 0m, loss, dimensions));
            }
        }

        return journalLines;
    }
}
