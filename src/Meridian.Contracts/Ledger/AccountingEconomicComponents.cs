namespace Meridian.Contracts.Ledger;

/// <summary>
/// One measured part of a single economic event, such as the principal and interest inside one loan
/// payment. Posting rules map components to accounts; they never measure them.
/// </summary>
/// <param name="ComponentId">The stable formula id a rule references, for example <c>component.interest</c>.</param>
/// <param name="DisplayName">Operator-facing name.</param>
/// <param name="Meaning">What the amount represents and which posting it normally supports.</param>
public sealed record AccountingEconomicComponentDefinitionDto(
    string ComponentId,
    string DisplayName,
    string Meaning);

/// <summary>
/// The closed vocabulary of economic components an <see cref="AccountingRuleFormulaKindDto.EconomicComponent"/>
/// formula may reference.
/// </summary>
/// <remarks>
/// <para>
/// Components are measurements supplied with the event by its calculation owner (a loan servicer
/// statement, a bond settlement calculation, a broker confirmation). A rule decides only which account
/// each component posts to. Changing a rule's account mapping therefore never changes a measured amount.
/// </para>
/// <para>
/// <see cref="Interest"/> and <see cref="AccruedInterest"/> are deliberately separate. <see cref="Interest"/>
/// is interest that has not been recognized before this event, so a rule normally recognizes it as income.
/// <see cref="AccruedInterest"/> is interest already carried in, or being added to, an interest receivable:
/// on a collection the rule relieves the receivable, and on a purchase the rule records the accrued interest
/// bought. Keeping them apart is how a collection avoids recognizing the same income twice. Which of the two
/// applies is a fact about the event's accrual history, so the caller decides it, not the rule.
/// </para>
/// <para>
/// The vocabulary is not extensible at run time. A new component needs a code change and review, because it
/// adds a financial meaning, not just an account mapping.
/// </para>
/// </remarks>
public static class AccountingEconomicComponents
{
    /// <summary>Principal bought, sold or repaid.</summary>
    public const string Principal = "component.principal";

    /// <summary>Interest not previously recognized; recognized by this event.</summary>
    public const string Interest = "component.interest";

    /// <summary>Interest already carried in, or added to, an interest receivable.</summary>
    public const string AccruedInterest = "component.accruedInterest";

    /// <summary>Brokerage commission on the event.</summary>
    public const string Commission = "component.commission";

    /// <summary>Other transaction fee on the event (exchange, clearing, regulatory or servicing fee).</summary>
    public const string Fee = "component.fee";

    /// <summary>Tax withheld at source from income paid or received with the event.</summary>
    public const string WithholdingTax = "component.withholdingTax";

    /// <summary>
    /// Version of the per-line component lineage written to posted journals
    /// (<c>JournalEntryMetadata.EconomicComponentLineage</c>). Bump it when the meaning of a recorded
    /// lineage entry changes; readers keep the version a journal was posted with.
    /// </summary>
    public const int LineageSchemaVersion = 1;

    /// <summary>Every supported component, in a stable display order.</summary>
    public static IReadOnlyList<AccountingEconomicComponentDefinitionDto> Definitions { get; } =
    [
        new(Principal, "Principal", "Principal bought, sold or repaid. On a purchase it is the investment's cost; on a repayment it relieves the principal asset."),
        new(Interest, "Interest", "Interest not recognized before this event. A rule normally credits it to interest income."),
        new(AccruedInterest, "Accrued interest", "Interest already carried in an interest receivable (a collection relieves it) or bought with a purchase (the purchase adds to it). Never recognized as income again."),
        new(Commission, "Commission", "Brokerage commission charged on the event."),
        new(Fee, "Fee", "Another transaction fee charged on the event, such as exchange, clearing, regulatory or servicing fees."),
        new(WithholdingTax, "Withholding tax", "Tax withheld at source from income paid or received with the event. A rule normally posts it to a tax receivable or expense; it is never income."),
    ];

    private static readonly Dictionary<string, string> CanonicalIds = Definitions
        .ToDictionary(static definition => definition.ComponentId, static definition => definition.ComponentId,
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the canonical spelling of a supported component id, ignoring case and surrounding
    /// whitespace, or <see langword="null"/> when the id is not supported.
    /// </summary>
    public static string? Canonicalize(string? componentId)
        => componentId is not null && CanonicalIds.TryGetValue(componentId.Trim(), out var canonical) ? canonical : null;

    /// <summary>Whether the id names a supported component.</summary>
    public static bool IsSupported(string? componentId) => Canonicalize(componentId) is not null;

    public static decimal ResolveAmount(
        string formulaId,
        IReadOnlyDictionary<string, decimal>? economicComponents)
    {
        var canonical = AccountingEconomicComponents.Canonicalize(formulaId);
        if (canonical is null || economicComponents is null)
        {
            return 0m;
        }

        foreach (var (key, amount) in economicComponents)
        {
            if (string.Equals(AccountingEconomicComponents.Canonicalize(key), canonical, StringComparison.Ordinal))
            {
                return amount;
            }
        }

        return 0m;
    }
}
