using System.Text.Json.Serialization;

namespace Meridian.Backtesting.Sdk.Strategies.Composed;

/// <summary>
/// A named set of instruments that expressions can range over: the members of a
/// <see cref="SeriesDefinition.ForEach"/> series, the values a cross-sectional function such as
/// <c>cs_rank</c> compares, and the candidates of a <see cref="SelectionRule"/>.
/// </summary>
public sealed record InstrumentGroup
{
    /// <summary>Most members one group may have; the cross-section is evaluated in full every day.</summary>
    public const int MaxMembers = 200;

    /// <summary>Name expressions and selections refer to.</summary>
    public string Name { get; set; } = "";

    /// <summary>Members, in the order that breaks ranking ties.</summary>
    public IReadOnlyList<GroupMember> Members { get; set; } = [];
}

/// <summary>One member of a group, with the dates it belongs to it.</summary>
/// <remarks>
/// Dates let a backtest use the membership that held at the time, so a name that joined an index
/// later is not selected before it did. Outside them the member is absent from every
/// cross-section and cannot be selected; its own series still advance, so their windows are
/// already full on the day it joins.
/// </remarks>
public sealed record GroupMember
{
    /// <summary>Alias of the instrument.</summary>
    public string Instrument { get; set; } = "";

    /// <summary>First day of membership; from the start when omitted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? From { get; set; }

    /// <summary>Last day of membership; without end when omitted.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateOnly? To { get; set; }

    internal bool Includes(DateOnly date) => (From is not { } from || date >= from) && (To is not { } to || date <= to);
}

/// <summary>
/// A reusable expression with named arguments, called like a function. It is expanded where it is
/// used, so it can stand for anything an expression can, including rolling functions in a series.
/// </summary>
/// <remarks>
/// An argument may be a value (<c>x</c>) or an instrument (read in the body as <c>x.close</c>).
/// A component may call only components declared before it, so expansion always ends.
/// </remarks>
public sealed record ExpressionComponent
{
    /// <summary>Name it is called by.</summary>
    public string Name { get; set; } = "";

    /// <summary>What it measures.</summary>
    public string Description { get; set; } = "";

    /// <summary>Argument names, in call order.</summary>
    public IReadOnlyList<string> Parameters { get; set; } = [];

    /// <summary>The expression, written in terms of the arguments.</summary>
    public string Expression { get; set; } = "";
}

/// <summary>What a named parameter means and which values it may take.</summary>
public sealed record ParameterSpecification
{
    /// <summary>What the parameter controls.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; set; }

    /// <summary>
    /// Financial unit of the value: <c>ratio</c>, <c>money</c>, <c>shares</c>, <c>price</c>, or
    /// <c>days</c>. Undeclared means unknown, which is never reported as a mismatch.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Unit { get; set; }

    /// <summary>Smallest value allowed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Min { get; set; }

    /// <summary>Largest value allowed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? Max { get; set; }

    /// <summary>True when only whole numbers make sense, such as a window length.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WholeNumber { get; set; }
}

/// <summary>
/// A relation the parameters must satisfy, such as <c>fast_days &lt; slow_days</c>. A parameter
/// sweep reports a combination that breaks one as not runnable instead of ranking it.
/// </summary>
public sealed record ParameterConstraint
{
    /// <summary>Shown when the relation does not hold.</summary>
    public string Reason { get; set; } = "";

    /// <summary>Condition over parameters and numbers only.</summary>
    public string Require { get; set; } = "";
}

/// <summary>Which end of the ranking a selection buys.</summary>
public enum SelectionPreference
{
    /// <summary>The highest scores are bought (and the lowest sold short, if any are).</summary>
    Highest,

    /// <summary>The lowest scores are bought (and the highest sold short, if any are).</summary>
    Lowest
}

/// <summary>What happens to exposure when fewer members qualify than a selection may hold.</summary>
public enum UnfilledSlots
{
    /// <summary>The members that qualified share the whole exposure.</summary>
    Redistribute,

    /// <summary>Each empty slot's equal share of the exposure stays in cash.</summary>
    Cash
}

/// <summary>
/// Ranks the members of a group and holds the best of them at target weights: cross-sectional
/// rotation, ranking and long-short selection.
/// </summary>
/// <remarks>
/// <para>
/// A selection owns the positions in its group: a member it does not choose is sold in full.
/// <see cref="Eligible"/>, <see cref="Score"/> and <see cref="WeightBy"/> are evaluated once per
/// member, which they read as <c>member</c>; the other expressions are evaluated once.
/// </para>
/// <para>
/// A member whose eligibility, score or price is missing is never bought. One already held is
/// left as it is, occupying its slot, because a gap in the data is not a reason to trade.
/// </para>
/// </remarks>
public sealed record SelectionRule
{
    /// <summary>Name recorded in the journal.</summary>
    public string Name { get; set; } = "";

    /// <summary>Group to choose from.</summary>
    public string Group { get; set; } = "";

    /// <summary>Condition that permits a new selection, for example <c>new_month</c>.</summary>
    public string When { get; set; } = "true";

    /// <summary>Minimum trading days between selections.</summary>
    public int EveryDays { get; set; }

    /// <summary>Condition a member must meet to be ranked; every member when empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Eligible { get; set; }

    /// <summary>Value members are ranked by. Equal scores keep the group's order.</summary>
    public string Score { get; set; } = "";

    /// <summary>Whether high or low scores are bought.</summary>
    public SelectionPreference Prefer { get; set; }

    /// <summary>How many members to hold long; an expression, so a parameter sweep can vary it.</summary>
    public string Count { get; set; } = "1";

    /// <summary>
    /// Rank down to which a member already held is kept in preference to a better-ranked new one,
    /// which trades less when ranks are close. Defaults to <see cref="Count"/>: no preference.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? KeepWithin { get; set; }

    /// <summary>How many members from the other end of the ranking to sell short; needs short selling allowed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortCount { get; set; }

    /// <summary>Relative size of each chosen member, for example <c>1 / member.volatility</c>; equal when empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WeightBy { get; set; }

    /// <summary>Fraction of portfolio value held long across the chosen members.</summary>
    public string Exposure { get; set; } = "1";

    /// <summary>Fraction of portfolio value sold short; the same as <see cref="Exposure"/> when empty.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ShortExposure { get; set; }

    /// <summary>
    /// Largest weight one member may have. What it cuts goes to the other chosen members, and to
    /// cash once all are at the limit.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? MaxWeight { get; set; }

    /// <summary>What happens to exposure when fewer members qualify than may be held.</summary>
    public UnfilledSlots Unfilled { get; set; }

    /// <summary>Fewest rankable members for a ranking to mean anything; below it nothing is traded.</summary>
    public int MinimumMembers { get; set; } = 1;

    /// <summary>
    /// Smallest change worth trading, as a fraction of portfolio value. A member no longer chosen
    /// is always sold in full.
    /// </summary>
    public decimal Tolerance { get; set; } = 0.01m;

    /// <summary>How orders are priced.</summary>
    public OrderStyle Order { get; set; } = new();
}

/// <summary>Adds to an open trade once, on the first day its condition holds.</summary>
public sealed record ScaleInStage
{
    /// <summary>Reason recorded when it adds.</summary>
    public string Reason { get; set; } = "";

    /// <summary>Condition; it may read <c>holding_days</c>, <c>trade_return</c> and the other trade variables.</summary>
    public string When { get; set; } = "";

    /// <summary>Dollar size added, split across the rule's legs like the entry.</summary>
    public string Notional { get; set; } = "";
}

/// <summary>Closes part of an open trade once, on the first day its condition holds.</summary>
public sealed record ScaleOutStage
{
    /// <summary>Reason recorded when it reduces the trade.</summary>
    public string Reason { get; set; } = "";

    /// <summary>Condition; it may read <c>holding_days</c>, <c>trade_return</c> and the other trade variables.</summary>
    public string When { get; set; } = "";

    /// <summary>Fraction of what is still open to close, above 0 and below 1.</summary>
    public string Fraction { get; set; } = "0.5";
}
