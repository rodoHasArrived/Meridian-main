using Meridian.Contracts.Workstation;
using Meridian.Strategies.Services;

namespace Meridian.Strategies.Models;

/// <summary>
/// Why a run was retired. Every retirement names one; <see cref="Other"/> requires the free text
/// to carry the reason, as every retirement does.
/// </summary>
public static class StrategyRetirementReasons
{
    /// <summary>The edge faded: realized behaviour drifted away from the research.</summary>
    public const string Decay = "Decay";

    /// <summary>The data the strategy depends on became unreliable or unavailable.</summary>
    public const string Data = "Data";

    /// <summary>Costs or slippage consumed the return.</summary>
    public const string ExecutionCost = "ExecutionCost";

    /// <summary>The strategy cannot absorb the capital or liquidity it would need.</summary>
    public const string Capacity = "Capacity";

    /// <summary>The operator chose to stop it (risk appetite, focus, error).</summary>
    public const string Operator = "Operator";

    public const string Other = "Other";

    public static readonly IReadOnlyList<string> All = [Decay, Data, ExecutionCost, Capacity, Operator, Other];

    /// <summary>The canonical token for <paramref name="value"/>, matched without regard to case; null when it is not one.</summary>
    public static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : All.FirstOrDefault(reason => string.Equals(reason, value.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>A request to retire a paper or live run permanently.</summary>
public sealed record RetireStrategyRunRequest(string? ReasonCode, string? ReasonText);

/// <summary>What the run had realized when it was retired, as retained on the run.</summary>
/// <param name="NetPnl">Null when the run's figures are withheld (for example, a whole-account paper session).</param>
public sealed record StrategyRunRealizedSummary(
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    string? TerminalStatus,
    decimal? NetPnl,
    decimal? TotalReturn,
    decimal? MaxDrawdown,
    double? SharpeRatio,
    int FillCount,
    decimal? TotalCommissions);

/// <summary>
/// The retained record of a retirement: why, by whom, and what was known about the run at that
/// moment. Written once per run and never rewritten. Its presence marks the run retired.
/// </summary>
/// <param name="StoppedByRetirement">True when the run was still open and the retirement stopped it.</param>
/// <param name="Theses">The investment theses the run was researched under, as read at retirement.</param>
/// <param name="ExpectedBehaviour">The run read against its promotion envelope at retirement; null when none could be read.</param>
public sealed record StrategyRunPostMortem(
    string PostMortemId,
    string RunId,
    string StrategyId,
    string StrategyName,
    string RunMode,
    string? StrategyArtifactId,
    string? TenantId,
    string? CompanyId,
    string ReasonCode,
    string ReasonText,
    string RetiredBy,
    DateTimeOffset RetiredAt,
    bool StoppedByRetirement,
    string? StopOperationId,
    IReadOnlyList<StrategyRunThesisLinkDto> Theses,
    StrategyRunExpectedBehaviourDto? ExpectedBehaviour,
    StrategyRunRealizedSummary Realized)
{
    /// <summary>
    /// The live authorization the retirement revoked, with the retirement reason on its revocation.
    /// Null when the run had none, and on every post-mortem retained before retirement revoked.
    /// </summary>
    public string? RevokedLiveAuthorizationId { get; init; }
}

/// <summary>The post-mortems the store holds and how many stored lines could not be read.</summary>
public sealed record StrategyRunPostMortemLoad(IReadOnlyList<StrategyRunPostMortem> PostMortems, int UnreadableLines);

/// <summary>The post-mortems retained in the caller's scope, newest first.</summary>
public sealed record StrategyRunPostMortemListDto(IReadOnlyList<StrategyRunPostMortem> PostMortems, int UnreadableRecords);
