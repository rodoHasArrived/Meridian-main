using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;
using Meridian.Storage.Ledger;

namespace Meridian.FinancialOperations.Ledger;

public sealed partial class AccountingPostingCandidateService
{
    /// <summary>
    /// Records on the journal which measured component each line posts: component-formula lines from the
    /// selected rule, and coupon-calculation lines by the account role the calculation bound. Lives in
    /// journal metadata, not in the candidate result, so drafts retained before lineage existed still post.
    /// </summary>
    private static LedgerJournalEntryWrite WithEconomicComponentLineage(
        LedgerJournalEntryWrite write,
        RuleDryRunResultDto dryRun,
        string? selectedRuleVersion,
        string? componentSource,
        BondCouponRecognitionInstructionDto? coupon)
    {
        var lineage = AccountingEconomicComponentSources.BuildLineage(dryRun.GeneratedPostingLines, write.Entry.Lines, line =>
        {
            if (line.EconomicComponentId is { } ruleComponent)
                return (ruleComponent,
                    $"{componentSource ?? AccountingEconomicComponentSources.EventSuppliedSource} via rule:{dryRun.SelectedRuleId}/{selectedRuleVersion}");
            if (coupon is not null && AccountingEconomicComponentSources.ForCouponLine(coupon, line.AccountPath) is { } couponComponent)
                return (couponComponent, coupon.ModelVersion);
            return null;
        });
        if (lineage is null)
            return write;
        var entry = write.Entry;
        return write with
        {
            Entry = new JournalEntry(entry.JournalEntryId, entry.Timestamp, entry.Description, entry.Lines,
                entry.Metadata with { EconomicComponentLineage = lineage })
        };
    }

    private static bool SameComponents(IReadOnlyDictionary<string, decimal> stated, IReadOnlyDictionary<string, decimal> calculated)
    {
        var canonical = new Dictionary<string, decimal>(StringComparer.Ordinal);
        foreach (var (key, amount) in stated)
        {
            if (AccountingEconomicComponents.Canonicalize(key) is not { } id || !canonical.TryAdd(id, amount))
                return false;
        }

        return canonical.Count == calculated.Count
               && calculated.All(pair => canonical.TryGetValue(pair.Key, out var amount) && amount == pair.Value);
    }
}
