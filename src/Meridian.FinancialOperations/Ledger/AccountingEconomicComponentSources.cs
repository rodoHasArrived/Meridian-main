using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.Ledger;
using Meridian.Ledger;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>
/// Turns existing server calculations into economic components, and records which component each posted
/// journal line carries. Measurement stays with the calculation; this only names its parts.
/// </summary>
public static class AccountingEconomicComponentSources
{
    /// <summary>Prefix of <see cref="RuleDryRunRequestDto.EconomicComponentSource"/> for a bond settlement receipt.</summary>
    public const string BondSettlementSourcePrefix = "bond-settlement-consideration:";

    /// <summary>Lineage source for a line supplied by the event's caller rather than a server calculation.</summary>
    public const string EventSuppliedSource = "event-supplied";

    /// <summary>
    /// The components of a bond acquisition settled under a verified settlement receipt:
    /// <list type="bullet">
    /// <item><c>component.principal</c>: clean consideration plus any fee the retained bond-income terms
    /// classify as an eligible direct acquisition cost, i.e. the lot's cost. The settlement posting guard
    /// already forbids posting such a fee as an expense.</item>
    /// <item><c>component.accruedInterest</c>: purchased accrued interest (a receivable).</item>
    /// <item><c>component.fee</c>: the remaining, expensed fees.</item>
    /// </list>
    /// They sum to the receipt's dirty consideration, the cash paid. Returns null when the mutation is not a
    /// settlement-backed acquisition.
    /// </summary>
    public static (IReadOnlyDictionary<string, decimal> Components, string Source)? FromBondSettlement(
        AssetLotMutationInstructionDto? mutation)
    {
        if (mutation is not { Intent: AssetLotMutationIntentDto.Acquire, Acquisition: { SettlementConsideration: { } receipt } acquisition })
            return null;

        var capitalized = acquisition.BondIncome?.Fees
            .Where(static fee => fee.Treatment == BondIncomeFeeTreatment.EligibleDirectAcquisitionCost)
            .Sum(static fee => fee.Amount) ?? 0m;
        var components = new Dictionary<string, decimal>(StringComparer.Ordinal)
        {
            [AccountingEconomicComponents.Principal] = receipt.CleanConsideration + capitalized,
            [AccountingEconomicComponents.AccruedInterest] = receipt.PurchasedAccruedInterest,
            [AccountingEconomicComponents.Fee] = receipt.Fees - capitalized,
        };
        return (components, BondSettlementSourcePrefix + receipt.ModelVersion);
    }

    /// <summary>
    /// The component a coupon-recognition line carries, from the account role the coupon calculation bound
    /// it to: income is <c>component.interest</c>; the receivable and payable carry
    /// <c>component.accruedInterest</c> (accrued, collected or both, netted); withholding is
    /// <c>component.withholdingTax</c>; fees are <c>component.fee</c>. Cash is the settlement, not a
    /// component. An instruction without retained account mappings yields nothing rather than a guess.
    /// </summary>
    public static string? ForCouponLine(BondCouponRecognitionInstructionDto coupon, string accountPath)
    {
        if (coupon.AccountMappings is not { } roles)
            return null;
        var path = accountPath.Trim();
        if (path == roles.Income)
            return AccountingEconomicComponents.Interest;
        if (path == roles.Receivable || path == roles.Payable)
            return AccountingEconomicComponents.AccruedInterest;
        if (path == roles.Tax)
            return AccountingEconomicComponents.WithholdingTax;
        if (path == roles.Fees)
            return AccountingEconomicComponents.Fee;
        return null;
    }

    /// <summary>
    /// Builds the versioned lineage for a journal whose lines were generated, in order, from
    /// <paramref name="generated"/>. Returns null when no line carries a known component or when the
    /// journal's lines no longer correspond one-to-one with the generated lines.
    /// </summary>
    public static JournalEconomicComponentLineage? BuildLineage(
        IReadOnlyList<GeneratedPostingLineDto> generated,
        IReadOnlyList<LedgerEntry> journalLines,
        Func<GeneratedPostingLineDto, (string ComponentId, string MeasuredBy)?> resolve)
    {
        ArgumentNullException.ThrowIfNull(generated);
        ArgumentNullException.ThrowIfNull(journalLines);
        ArgumentNullException.ThrowIfNull(resolve);
        if (generated.Count != journalLines.Count)
            return null;

        var lines = new List<JournalLineEconomicComponent>();
        for (var index = 0; index < generated.Count; index++)
        {
            if (resolve(generated[index]) is not { } component)
                continue;
            var journalLine = journalLines[index];
            var isDebit = journalLine.Debit != 0m;
            var amount = journalLine.Currency is { } currency
                ? (isDebit ? currency.TransactionDebit : currency.TransactionCredit)
                : (isDebit ? journalLine.Debit : journalLine.Credit);
            lines.Add(new JournalLineEconomicComponent(index, component.ComponentId, isDebit, amount, component.MeasuredBy));
        }

        return lines.Count == 0 ? null : new JournalEconomicComponentLineage(AccountingEconomicComponents.LineageSchemaVersion, lines);
    }
}
