using System.Collections.Immutable;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Ledger;
using Meridian.Reporting;
using Meridian.Storage.Ledger;

namespace Meridian.Ui.Shared.Services;

public static partial class FinancialCorrectionSimulator
{
    /// <summary>
    /// A simple long acquisition may affect several later partial disposals. Only carry an
    /// acquisition correction into a schedule that reproduces its own parcel basis exactly.
    /// Never distribute an unexplained remainder or guess the security from a ticker.
    /// </summary>
    private static void TraceAcquisition(LedgerJournalEntryRecord purchase, decimal corrected,
        ReportingLedgerPopulationSnapshot population, List<(LedgerJournalEntryRecord Prior, JournalEntry? Replacement)> replacements,
        ImmutableArray<LedgerTaxLotReliefProjection>.Builder disposals,
        ImmutableArray<FinancialCorrectionEffectDto>.Builder effects, ImmutableArray<FinancialCorrectionIssueDto>.Builder issues,
        CancellationToken ct)
    {
        var entry = purchase.Entry;
        var asset = entry.Lines.Single(line => line.Debit > 0m);
        var paid = entry.Lines.Single(line => line.Credit > 0m);
        if (paid.Account != LedgerAccounts.CashFor(paid.Account.FinancialAccountId)
            || asset.Account.AccountType != LedgerAccountType.Asset)
            return;
        var security = asset.Account.SecurityId ?? asset.Dimensions?.InstrumentId ?? entry.Metadata.SecurityId;
        if (asset.Dimensions?.TaxLotId is not { Length: > 0 } id || security is null)
        {
            if (security is not null || asset.Dimensions?.TaxLotId is not null)
                issues.Add(new("Lot", "Potential", "Missing lot or security identity. Review acquisition basis and later disposals separately."));
            return;
        }
        effects.Add(new("Lot", $"{id} · Acquisition basis", "Retained carrying leg", "Exact", asset.Debit, corrected));
        var count = 0;
        var oldBasis = asset.Debit;
        var newBasis = corrected;
        var proposals = new List<(int Index, LedgerJournalEntryRecord Prior, LedgerTaxLotReliefProjection Replacement)>();
        foreach (var (item, index) in population.TaxLotReliefProjections.Select((item, index) => (item, index)))
        {
            ct.ThrowIfCancellationRequested();
            var input = item.Input;
            if (input.Account != asset.Account || !item.Selections.Any(selection => selection.Lot.LotId == id))
                continue;
            var known = item.CanonicalOpenLots.Where(lot => lot.LotId == id && lot.SecurityId == security
                && lot.LedgerBookId == population.Scope.LedgerBookId).ToArray();
            var original = input.OpenLots.Where(lot => lot.LotId == id && lot.SecurityId == security).ToArray();
            if (known.Length != 1 || original.Length != 1 || known[0].Acquisition.Direction != OpenLotDirection.Long
                || known[0].Acquisition.QuantityBasis != LotQuantityBasis.Units || known[0].OriginalQuantity <= 0m
                || known[0].AcquiredDate != JournalAccountingDate.For(entry)
                || known[0].Acquisition.FunctionalCostBasis != asset.Debit
                || known[0].Acquisition.FunctionalCurrency != population.Request.BaseCurrency
                || original[0].Multiplier != 1m || original[0].UnitCost * known[0].OriginalQuantity != asset.Debit
                || known[0].OpenFunctionalCostBasis != known[0].OpenQuantity * original[0].UnitCost
                || input.ReliefMethod is LedgerTaxLotReliefMethod.Hifo or LedgerTaxLotReliefMethod.AverageCost)
                throw new UnsupportedCorrection("The downstream lot basis, currency or selection order cannot be verified. Recompute the complete relief pool.");
            var sold = population.Journals.Where(record => record.GlobalSequence > purchase.GlobalSequence
                && MatchesDisposal(record.Entry, item)).ToArray();
            if (sold.Length != 1 || sold[0].Entry.Lines.Any(line => !LedgerDimensionScope.Matches(line.Dimensions, population.Request.LineDimensions))
                || FindDisposal(sold[0].Entry, population) != index)
                throw new UnsupportedCorrection("A subsequent disposal lacks unique retained journal support.");
            var lot = original[0];
            var unitCost = corrected / known[0].OriginalQuantity;
            if (unitCost * known[0].OriginalQuantity != corrected)
                throw new UnsupportedCorrection("The corrected acquisition needs a retained rounding allocation across partial disposals.");
            var revised = new LedgerTaxLot(id, lot.AcquiredDate, lot.Quantity, unitCost, security,
                lot.HoldingPeriodStartDate, costBasis: lot.Quantity * unitCost)
            { UnitKind = lot.UnitKind, Multiplier = lot.Multiplier };
            var changed = Recompute(item, input.OpenLots.Select(value => value == lot ? revised : value).ToArray(), input.SalePrice);
            oldBasis -= item.Selections.Where(selection => selection.Lot.LotId == id).Sum(selection => selection.CostBasis);
            newBasis -= changed.Selections.Where(selection => selection.Lot.LotId == id).Sum(selection => selection.CostBasis);
            if (oldBasis < 0m || newBasis < 0m)
                throw new UnsupportedCorrection("Cumulative disposal relief exceeds the acquisition basis.");
            proposals.Add((index, sold[0], changed));
        }

        foreach (var (index, prior, revised) in proposals.OrderBy(item => item.Prior.GlobalSequence))
        {
            replacements.Add((prior, DisposalJournal(prior.Entry, revised)));
            AddRelief(disposals[index], revised, effects, $"Disposal {++count}");
            disposals[index] = revised;
        }
        if (count > 0)
            effects.Add(new("Lot", $"{id} · Basis after retained disposals", "Retained relief", "Exact", oldBasis, newBasis));
        issues.Add(new("Lot", "Potential", "Only linked disposals through the selected cutoff were replayed. Check subsequent lot activity and tax elections."));
    }
}
