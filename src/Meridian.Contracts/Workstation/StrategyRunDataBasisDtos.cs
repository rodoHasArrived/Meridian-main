namespace Meridian.Contracts.Workstation;

/// <summary>What a backtest was run on: the dates, instruments, starting capital and data.</summary>
/// <param name="From">First day, inclusive.</param>
/// <param name="To">Last day, inclusive.</param>
/// <param name="Symbols">Instruments, upper case and sorted. Empty when the run did not retain them.</param>
/// <param name="InitialCapital">Starting capital; null when the run did not retain it.</param>
/// <param name="DatasetIdentity">Content identity of the data the run read; null when the data was not sealed.</param>
public sealed record StrategyRunDataBasisDto(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<string> Symbols,
    decimal? InitialCapital,
    string? DatasetIdentity);

/// <summary>One part of what two runs were run on that differs, or that cannot be shown to be the same.</summary>
/// <param name="Key"><c>window</c>, <c>universe</c>, <c>initialCapital</c> or <c>dataset</c>.</param>
/// <param name="Label">Its name for the operator.</param>
/// <param name="BaseValue">The base run's value; null when it is not recorded.</param>
/// <param name="TargetValue">The target run's value; null when it is not recorded.</param>
/// <param name="Established">True when the values are known to differ; false when one is missing, so sameness is not established.</param>
public sealed record StrategyRunBasisIssue(string Key, string Label, string? BaseValue, string? TargetValue, bool Established);

/// <summary>Values of <see cref="StrategyRunDiff.CompatibilityLevel"/>.</summary>
public static class StrategyRunCompatibilityLevels
{
    /// <summary>Same strategy, engine, dates, instruments, starting capital and data, with full detail on both sides.</summary>
    public const string Compatible = "Compatible";
    public const string CrossStrategy = "CrossStrategy";
    public const string CrossEngine = "CrossEngine";

    /// <summary>The dates, instruments, starting capital or data are known to differ.</summary>
    public const string DifferentBasis = "DifferentBasis";
    public const string EvidenceLimited = "EvidenceLimited";

    /// <summary>Nothing is known to differ, but something that matters is not recorded.</summary>
    public const string NotEstablished = "NotEstablished";
}
