using System.Text.Json.Serialization;

namespace Meridian.Execution.Sdk;

/// <summary>Sizing rules a strategy can report in an <see cref="OrderSizingExplanation"/>.</summary>
public static class OrderSizingRules
{
    /// <summary>A fixed share count.</summary>
    public const string FixedShares = "FixedShares";

    /// <summary>A fixed money amount divided by the sizing price.</summary>
    public const string FixedNotional = "FixedNotional";

    /// <summary>A fraction of the strategy's equity divided by the sizing price.</summary>
    public const string PercentAum = "PercentAUM";

    /// <summary>The order closes the quantity the strategy holds.</summary>
    public const string ClosePosition = "ClosePosition";
}

/// <summary>How a strategy's raw quantity was turned into a whole order quantity.</summary>
public static class OrderSizingRounding
{
    /// <summary>The raw quantity was used unchanged.</summary>
    public const string None = "none";

    /// <summary>The raw quantity was rounded down to a whole unit.</summary>
    public const string Floor = "floor";
}

/// <summary>
/// How a strategy run sized one order: the inputs it read, the rule it applied, the raw and
/// rounded quantity, and any cap that changed it. Only a strategy run records it, and it is
/// evidence only: it never prices, sizes, routes or admits the order, and the OMS does not read it.
/// Null on an order means the run did not report its sizing.
/// </summary>
/// <param name="Rule">One of <see cref="OrderSizingRules"/>.</param>
/// <param name="RawQuantity">Unsigned quantity before rounding and caps.</param>
/// <param name="Rounding">One of <see cref="OrderSizingRounding"/>.</param>
/// <param name="Quantity">Unsigned quantity placed, after rounding and caps.</param>
public sealed record OrderSizingExplanation(string Rule, decimal RawQuantity, string Rounding, decimal Quantity)
{
    /// <summary>The rule's own parameter: a share count, a money amount, or an equity fraction.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? SizingValue { get; init; }

    /// <summary>The sizing price the strategy resolved; a fixed-share rule requires one but does not divide by it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Price { get; init; }

    /// <summary>Where <see cref="Price"/> came from, as the strategy names it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PriceSource { get; init; }

    /// <summary>The strategy's equity the rule used; null when the rule did not use it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Equity { get; init; }

    /// <summary>The strategy's cash the rule used; null when the rule did not use it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Cash { get; init; }

    /// <summary>Caps that changed the quantity, in the order they were applied. Empty when none did.</summary>
    public IReadOnlyList<OrderSizingCap> CapsApplied { get; init; } = [];
}

/// <summary>One cap that changed an order's quantity while it was sized.</summary>
/// <param name="Cap">What the cap limits.</param>
/// <param name="AppliedBy">The rule, cell or control that imposed it.</param>
/// <param name="QuantityBefore">Unsigned quantity before the cap.</param>
/// <param name="QuantityAfter">Unsigned quantity after the cap.</param>
public sealed record OrderSizingCap(string Cap, string AppliedBy, decimal QuantityBefore, decimal QuantityAfter)
{
    /// <summary>The cap's own limit, when it has a numeric one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public decimal? Limit { get; init; }
}
