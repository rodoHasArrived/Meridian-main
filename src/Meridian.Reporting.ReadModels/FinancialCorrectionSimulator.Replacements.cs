using System.Collections.Immutable;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Ledger;
using Meridian.Reporting;

namespace Meridian.Ui.Shared.Services;

public static partial class FinancialCorrectionSimulator
{
    private static JournalEntry? Replacement(
        JournalEntry original,
        FinancialCorrectionRequestDto request,
        ReportingLedgerPopulationSnapshot population,
        ImmutableArray<LedgerTaxLotReliefProjection>.Builder disposals,
        ImmutableArray<FinancialCorrectionEffectDto>.Builder effects,
        ImmutableArray<FinancialCorrectionIssueDto>.Builder issues)
    {
        if (request.Operation == "Reverse")
            return null;
        if (original.Lines.Any(line => line.Currency?.IsFunctionalCurrency == false))
            throw new UnsupportedCorrection("A foreign-currency replacement needs an approved new rate. Preview an exact reversal instead.");
        var amount = request.ProposedAmount!.Value;
        var lines = original.Lines;
        if (request.Operation == "SalePrice")
        {
            var match = FindDisposal(original, population);
            var prior = disposals[match];
            var projection = Recompute(prior, prior.Input.OpenLots, amount);
            disposals[match] = projection;
            AddRelief(prior, projection, effects, "Selected disposal");
            return DisposalJournal(original, projection);
        }
        if (request.Operation == "ShortCoverCost")
        {
            var liability = lines.Where(line => line.Account.AccountType == LedgerAccountType.Liability && line.Debit > 0m).ToArray();
            if (liability.Length != 1)
                throw new UnsupportedCorrection("A short cover requires one retained proceeds liability.");
            var carrying = liability[0];
            var cost = lines.Where(line => line.Account == LedgerAccounts.CashFor(carrying.Account.FinancialAccountId)).Sum(line => line.Credit);
            if (!ShortLotJournalProjector.MatchesExactly(ShortLotJournalProjector.Cover(carrying.Account, carrying.Debit, cost), lines))
                throw new UnsupportedCorrection("The short cover includes additional fees, FX or unsupported terms.");
            var cover = ShortLotJournalProjector.Cover(carrying.Account, carrying.Debit, amount);
            effects.Add(new("Short sale", "Realized gain or loss", "ShortLotJournalProjector", "Exact",
                carrying.Debit - cost, carrying.Debit - amount));
            return Rebuild(original, cover, investing: true);
        }
        if (lines.Count != 2)
            throw new UnsupportedCorrection("Only a single debit and credit can be rebooked by amount. Select a specific model for a disposal or short cover.");
        var debit = lines.Single(line => line.Debit > 0m);
        var credit = lines.Single(line => line.Credit > 0m);
        if (request.Operation == "Amortization")
        {
            var asset = debit.Account.AccountType == LedgerAccountType.Asset ? debit : credit;
            if (asset.Account.AccountType != LedgerAccountType.Asset || (asset.Account.Symbol ?? original.Metadata.Symbol) is not { Length: > 0 } symbol)
                throw new UnsupportedCorrection("An amortization preview requires the retained carrying-value asset and instrument.");
            FixedIncomeAmortizationProjection Accrual(decimal value) => FixedIncomeAmortizationProjector.Project(
                new(symbol, asset.Account, 0m, asset.Debit > 0m ? value : 0m, asset.Credit > 0m ? value : 0m,
                    asset.Account.FinancialAccountId));
            if (!ShortLotJournalProjector.MatchesExactly(Accrual(debit.Debit).Lines, lines))
                throw new UnsupportedCorrection("The retained fixed-income posting is not a single discount accretion or premium amortization.");
            var factor = asset.Debit > 0m ? 1m : -1m;
            effects.Add(new("Fixed income", "Carrying value movement", "FixedIncomeAmortizationProjector",
                "Exact", factor * debit.Debit, factor * amount));
            issues.Add(new("Fixed income", "Potential", "Future effective-yield schedules and subsequent lot relief need recalculation."));
            return Rebuild(original, Accrual(amount).Lines, investing: false);
        }
        if (population.TaxLotReliefProjections.Any(projection => MatchesDisposal(original, projection)))
            throw new UnsupportedCorrection("Use a corrected sale price to recompute lot relief and realized gains.");
        if (debit.Account.AccountType == LedgerAccountType.Liability && credit.Account == LedgerAccounts.CashFor(debit.Account.FinancialAccountId)
            && (debit.Dimensions?.TaxLotId is not null || debit.Account.SecurityId is not null))
            throw new UnsupportedCorrection("Use the short-cover cost model to preserve the retained liability relief.");
        var cash = LedgerFinancialStatementBuilder.ProjectJournalActivity(original, population.Request.LineDimensions, null).Cash;
        var replacement = lines.Select(line => (line.Account, line.Debit > 0 ? amount : 0m, line.Credit > 0 ? amount : 0m)).ToArray();
        return Rebuild(original, replacement, investing: cash.InvestingCashFlow != 0m);
    }

    private static JournalEntry Rebuild(JournalEntry original,
        IReadOnlyList<(LedgerAccount account, decimal debit, decimal credit)> amounts, bool investing)
    {
        var id = Guid.NewGuid();
        var lines = amounts.Select(amount =>
        {
            var template = original.Lines.FirstOrDefault(line => line.Account == amount.account);
            // Deserialized dimension dictionaries have distinct object identities. A gain can
            // become a loss when the original scope matches in both directions, but a new
            // account still needs explicit authority for a chart binding or split allocation.
            var common = original.Lines[0].Dimensions;
            if (template is null && original.Lines.Any(line => line.ChartAccount is not null
                    || line.Dimensions?.ChartAccountNodeId is not null || line.Dimensions?.AccountBindingRevisionId is not null
                    || !LedgerDimensionScope.Matches(line.Dimensions, common)
                    || !LedgerDimensionScope.Matches(common, line.Dimensions)))
                throw new UnsupportedCorrection("A newly required account needs an explicit dimensional allocation.");
            return new LedgerEntry(Guid.NewGuid(), id, original.Timestamp, amount.account, amount.debit, amount.credit,
                original.Description, template is null ? common : template.Dimensions)
            { ChartAccount = template?.ChartAccount };
        }).ToArray();
        var replacement = new JournalEntry(id, original.Timestamp, original.Description, lines, original.Metadata with
        {
            Tags = null,
            IdempotencyKey = null,
            EconomicComponentLineage = null,
            PreparerAttestation = null,
            EvidenceReferences = []
        });
        return investing
            ? LedgerCashFlowAttribution.WithClassifiedActivity(replacement, LedgerCashFlowCategory.Investing, "Correction preview")
            : replacement;
    }

    private static int FindDisposal(JournalEntry journal, ReportingLedgerPopulationSnapshot population)
    {
        var matches = population.TaxLotReliefProjections
            .Select((projection, index) => (projection, index))
            .Where(pair => MatchesDisposal(journal, pair.projection)).ToArray();
        if (matches.Length != 1 || population.Journals.Count(item => MatchesDisposal(item.Entry, matches[0].projection)) != 1)
            throw new UnsupportedCorrection("A disposal must reproduce one retained journal and one relief schedule without ambiguity.");
        return matches[0].index;
    }

    private static bool MatchesDisposal(JournalEntry journal, LedgerTaxLotReliefProjection projection) =>
        JournalAccountingDate.For(journal) == projection.Input.SaleDate
        && ShortLotJournalProjector.MatchesExactly(projection.Lines, journal.Lines)
        && journal.Lines.Any(line => line.Account == projection.Input.Account);

    private static LedgerTaxLotReliefProjection Recompute(LedgerTaxLotReliefProjection original,
        IReadOnlyList<LedgerTaxLot> lots, decimal price)
    {
        var input = original.Input;
        if (original.WashSale is not null || input.BasisAdjustments.Count != 0
            || input.ReplacementAcquisitions.Count != 0 || input.ReliefMethod == LedgerTaxLotReliefMethod.AverageCost)
            throw new UnsupportedCorrection("Pooled basis, wash-sale deferrals and governed basis adjustments require a separate lot review.");
        var repeated = LedgerTaxLotReliefProjector.Project(input);
        if (repeated.Proceeds != original.Proceeds || repeated.CostBasis != original.CostBasis
            || repeated.RecognizedGainOrLoss != original.RecognizedGainOrLoss)
            throw new UnsupportedCorrection("The retained tax methodology does not reproduce under this projector version.");
        var projected = LedgerTaxLotReliefProjector.Project(new LedgerTaxLotReliefInput(input.Account, input.SaleDate,
            input.QuantitySold, price, input.ReliefMethod, lots, input.FinancialAccountId, input.SpecificLotIds,
            input.BasisAdjustments, input.WashSalePolicy, input.ReplacementAcquisitions)
        { ProceedsDecimals = input.ProceedsDecimals });
        if (!projected.IsBalanced)
            throw new LedgerValidationException("Simulated disposal relief is out of balance.");
        return projected;
    }

    private static JournalEntry DisposalJournal(JournalEntry prior, LedgerTaxLotReliefProjection revised)
    {
        if (prior.Lines.Any(line => line.Currency?.IsFunctionalCurrency == false))
            throw new UnsupportedCorrection("A later disposal needs separate FX treatment.");
        return Rebuild(prior, revised.Lines, investing: true);
    }

    private static void AddRelief(LedgerTaxLotReliefProjection before, LedgerTaxLotReliefProjection after,
        ImmutableArray<FinancialCorrectionEffectDto>.Builder effects, string label)
    {
        var method = $"LedgerTaxLotReliefProjector · {before.Input.ReliefMethod}";
        effects.Add(new("Lot relief", $"{label} · Proceeds", method, "Exact", before.Proceeds, after.Proceeds));
        effects.Add(new("Lot relief", $"{label} · Cost basis", method, "Exact", before.CostBasis, after.CostBasis));
        effects.Add(new("Lot relief", $"{label} · Realized gain or loss", method, "Exact",
            before.RecognizedGainOrLoss, after.RecognizedGainOrLoss));
    }
}
