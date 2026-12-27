using System.Globalization;
using Meridian.Contracts.Ledger;
using static Meridian.Contracts.Text.TextPrimitives;

namespace Meridian.FinancialOperations.Ledger;

/// <summary>
/// The single definition of which <see cref="LedgerDimensionSetDto"/> dimensions a posting rule's
/// <c>Scope</c> constrains. Rule selection (dry run), activation conflict detection, and rule
/// condition fields all read this table, so a dimension cannot be honored by one and ignored by another.
/// </summary>
/// <remarks>
/// <para>
/// Before this table, rule matching and conflict detection each listed fourteen dimensions by hand.
/// A rule scoped only by a dimension they omitted (portfolio, book, account, organization, project,
/// customer, vendor, accounting arrangement, account binding, intercompany transaction) matched every
/// event, and the rule's scope value was then merged into the generated lines of an event outside it.
/// </para>
/// <para>
/// Semantics: a scope dimension with no value does not constrain. A scope dimension with a value
/// matches only an event that carries the same value (trimmed, case-insensitive); an event that lacks
/// the dimension does not match, because absent information is not a match. External GL dimensions
/// follow the same rule key by key.
/// </para>
/// </remarks>
public static class PostingRuleScope
{
    /// <summary>One scalar dimension a rule scope may constrain.</summary>
    /// <param name="Name">The camel-case name shown in explanations and accepted as a condition field.</param>
    /// <param name="PropertyName">The <see cref="LedgerDimensionSetDto"/> property it reads.</param>
    /// <param name="Read">Reads the dimension as normalized text, or null when absent.</param>
    public sealed record Dimension(string Name, string PropertyName, Func<LedgerDimensionSetDto, string?> Read);

    /// <summary>
    /// Every scalar dimension of <see cref="LedgerDimensionSetDto"/>, in a fixed order. External GL
    /// dimensions are a keyed map and are evaluated separately.
    /// </summary>
    public static IReadOnlyList<Dimension> Dimensions { get; } =
    [
        Text("fundId", nameof(LedgerDimensionSetDto.FundId), static d => d.FundId),
        Text("entityId", nameof(LedgerDimensionSetDto.EntityId), static d => d.EntityId),
        Text("sleeveId", nameof(LedgerDimensionSetDto.SleeveId), static d => d.SleeveId),
        Text("strategyId", nameof(LedgerDimensionSetDto.StrategyId), static d => d.StrategyId),
        Text("investorId", nameof(LedgerDimensionSetDto.InvestorId), static d => d.InvestorId),
        Text("capitalAccountId", nameof(LedgerDimensionSetDto.CapitalAccountId), static d => d.CapitalAccountId),
        Text("instrumentId", nameof(LedgerDimensionSetDto.InstrumentId), static d => FormatGuid(d.InstrumentId)),
        Text("positionId", nameof(LedgerDimensionSetDto.PositionId), static d => FormatGuid(d.PositionId)),
        Text("taxLotId", nameof(LedgerDimensionSetDto.TaxLotId), static d => d.TaxLotId),
        Text("costCenterId", nameof(LedgerDimensionSetDto.CostCenterId), static d => d.CostCenterId),
        Text("counterpartyId", nameof(LedgerDimensionSetDto.CounterpartyId), static d => d.CounterpartyId),
        Text("organizationId", nameof(LedgerDimensionSetDto.OrganizationId), static d => d.OrganizationId),
        Text("portfolioId", nameof(LedgerDimensionSetDto.PortfolioId), static d => d.PortfolioId),
        Text("bookId", nameof(LedgerDimensionSetDto.BookId), static d => d.BookId),
        Text("accountId", nameof(LedgerDimensionSetDto.AccountId), static d => d.AccountId),
        Text("customerId", nameof(LedgerDimensionSetDto.CustomerId), static d => d.CustomerId),
        Text("vendorId", nameof(LedgerDimensionSetDto.VendorId), static d => d.VendorId),
        Text("projectId", nameof(LedgerDimensionSetDto.ProjectId), static d => d.ProjectId),
        Text("accountingArrangementId", nameof(LedgerDimensionSetDto.AccountingArrangementId), static d => d.AccountingArrangementId),
        Text("accountingArrangementRevisionId", nameof(LedgerDimensionSetDto.AccountingArrangementRevisionId), static d => d.AccountingArrangementRevisionId),
        Text("chartAccountNodeId", nameof(LedgerDimensionSetDto.ChartAccountNodeId), static d => d.ChartAccountNodeId),
        Text("accountBindingRevisionId", nameof(LedgerDimensionSetDto.AccountBindingRevisionId), static d => d.AccountBindingRevisionId),
        Text("intercompanyTransactionId", nameof(LedgerDimensionSetDto.IntercompanyTransactionId), static d => d.IntercompanyTransactionId),
        Text("intercompanyAgreementId", nameof(LedgerDimensionSetDto.IntercompanyAgreementId), static d => FormatGuid(d.IntercompanyAgreementId)),
        Text("intercompanyAgreementVersion", nameof(LedgerDimensionSetDto.IntercompanyAgreementVersion),
            static d => d.IntercompanyAgreementVersion?.ToString(CultureInfo.InvariantCulture))
    ];

    /// <summary>The <see cref="LedgerDimensionSetDto"/> property holding keyed external GL dimensions.</summary>
    public const string ExternalGlPropertyName = nameof(LedgerDimensionSetDto.ExternalGlDimensions);

    private static readonly Dictionary<string, Dimension> ByConditionKey = Dimensions
        .SelectMany(static dimension => ConditionKeys(dimension).Select(key => (key, dimension)))
        .GroupBy(static pair => pair.key, StringComparer.Ordinal)
        .ToDictionary(static group => group.Key, static group => group.First().dimension, StringComparer.Ordinal);

    /// <summary>The event-side values a dry run supplies outside <see cref="LedgerDimensionSetDto"/>.</summary>
    /// <param name="CounterpartyId">The request's counterparty, used when the event dimensions carry none.</param>
    /// <param name="LedgerBookId">The target ledger book, used as the event's book when its dimensions carry none.</param>
    public sealed record EventFallbacks(string? CounterpartyId = null, Guid? LedgerBookId = null);

    /// <summary>
    /// Returns one explanation per scope dimension the event does not satisfy; empty when the rule applies.
    /// </summary>
    public static IReadOnlyList<string> Mismatches(
        LedgerDimensionSetDto? ruleScope,
        LedgerDimensionSetDto? eventScope,
        EventFallbacks? fallbacks = null)
    {
        if (ruleScope is null)
            return [];

        var mismatches = new List<string>();
        foreach (var dimension in Dimensions)
        {
            var expected = NormalizeOptional(dimension.Read(ruleScope));
            if (expected is null)
                continue;

            var actual = EventValue(dimension, eventScope, fallbacks);
            if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                mismatches.Add(actual is null
                    ? $"Rule scope {dimension.Name} '{expected}' requires an event {dimension.Name}, but the event has none."
                    : $"Rule scope {dimension.Name} '{expected}' does not match event {dimension.Name} '{actual}'.");
        }

        foreach (var (key, value) in ruleScope.ExternalGlDimensions)
        {
            if (NormalizeOptional(key) is not { } expectedKey || NormalizeOptional(value) is not { } expectedValue)
                continue;

            var actual = eventScope?.ExternalGlDimensions is { } eventGl && eventGl.TryGetValue(expectedKey, out var raw)
                ? NormalizeOptional(raw)
                : null;
            if (!string.Equals(expectedValue, actual, StringComparison.OrdinalIgnoreCase))
                mismatches.Add(actual is null
                    ? $"Rule scope external GL dimension '{expectedKey}' = '{expectedValue}' requires that dimension on the event, but the event has none."
                    : $"Rule scope external GL dimension '{expectedKey}' = '{expectedValue}' does not match event value '{actual}'.");
        }

        return mismatches;
    }

    /// <summary>Whether a rule scope applies to an event.</summary>
    public static bool Matches(LedgerDimensionSetDto? ruleScope, LedgerDimensionSetDto? eventScope, EventFallbacks? fallbacks = null)
        => Mismatches(ruleScope, eventScope, fallbacks).Count == 0;

    /// <summary>
    /// Whether one event could satisfy both scopes: true unless some dimension (or external GL key)
    /// is constrained by both to different values. Used to detect same-priority rule conflicts.
    /// </summary>
    public static bool Overlap(LedgerDimensionSetDto? left, LedgerDimensionSetDto? right)
    {
        if (left is null || right is null)
            return true;

        foreach (var dimension in Dimensions)
        {
            var leftValue = NormalizeOptional(dimension.Read(left));
            var rightValue = NormalizeOptional(dimension.Read(right));
            if (leftValue is not null && rightValue is not null &&
                !string.Equals(leftValue, rightValue, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        foreach (var (key, value) in left.ExternalGlDimensions)
        {
            if (NormalizeOptional(key) is not { } leftKey || NormalizeOptional(value) is not { } leftValue)
                continue;
            if (right.ExternalGlDimensions.TryGetValue(leftKey, out var rightRaw) &&
                NormalizeOptional(rightRaw) is { } rightValue &&
                !string.Equals(leftValue, rightValue, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Resolves a rule condition field naming a scope dimension (for example <c>portfolio</c>,
    /// <c>portfolioId</c> or <c>portfolio_id</c>). Returns false when the field names no scope dimension.
    /// </summary>
    public static bool TryResolveConditionField(
        string field,
        LedgerDimensionSetDto? eventScope,
        EventFallbacks? fallbacks,
        out string? value)
    {
        value = null;
        if (!ByConditionKey.TryGetValue(ConditionKey(field), out var dimension))
            return false;

        value = EventValue(dimension, eventScope, fallbacks);
        return true;
    }

    private static string? EventValue(Dimension dimension, LedgerDimensionSetDto? eventScope, EventFallbacks? fallbacks)
    {
        var value = eventScope is null ? null : NormalizeOptional(dimension.Read(eventScope));
        if (value is not null || fallbacks is null)
            return value;

        return dimension.PropertyName switch
        {
            nameof(LedgerDimensionSetDto.CounterpartyId) => NormalizeOptional(fallbacks.CounterpartyId),
            nameof(LedgerDimensionSetDto.BookId) => FormatGuid(fallbacks.LedgerBookId),
            _ => null
        };
    }

    private static IEnumerable<string> ConditionKeys(Dimension dimension)
    {
        yield return ConditionKey(dimension.Name);
        if (dimension.Name.EndsWith("Id", StringComparison.Ordinal) && dimension.Name.Length > 2)
            yield return ConditionKey(dimension.Name[..^2]);
    }

    private static string ConditionKey(string field)
        => string.Concat(field.Where(static ch => char.IsLetterOrDigit(ch))).ToLowerInvariant();

    private static Dimension Text(string name, string propertyName, Func<LedgerDimensionSetDto, string?> read)
        => new(name, propertyName, read);

    private static string? FormatGuid(Guid? value) => value?.ToString("D", CultureInfo.InvariantCulture);

}
