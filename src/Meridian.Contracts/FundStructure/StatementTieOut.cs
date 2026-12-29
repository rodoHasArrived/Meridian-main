using System.Text.Json.Serialization;

namespace Meridian.Contracts.FundStructure;

/// <summary>What checking one account against its accepted statement established.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<StatementTieOutStatus>))]
public enum StatementTieOutStatus
{
    /// <summary>Everything the statement lists was compared with a separate record and agrees.</summary>
    Matches,

    /// <summary>At least one amount or quantity differs.</summary>
    Differences,

    /// <summary>Nothing differs, but part of the statement could not be compared.</summary>
    Incomplete,

    /// <summary>The statement is the only record for the date, so it cannot confirm itself.</summary>
    NothingToCompare,

    /// <summary>No statement has been accepted for the date.</summary>
    StatementMissing,

    /// <summary>A balance or statement for the date arrived after the check was recorded.</summary>
    CheckAgain
}

/// <summary>
/// One comparison in a statement check. The result is always derived from the two values: when either is
/// null the check is unverified, never a match and never a break.
/// </summary>
public sealed record StatementTieOutCheck(string Label, string Category, decimal? Recorded, decimal? Stated, string Reason,
    decimal Tolerance = 0m);

public sealed record RecordStatementTieOutRequest(
    Guid AccountId, DateOnly StatementDate, string RequestedBy, IReadOnlyList<StatementTieOutCheck> Checks);

/// <summary>
/// Names the retained checks of a statement tie-out, so a run made by an operator for a declared statement
/// date can be told apart from the runs every sync makes.
/// </summary>
public static class StatementTieOut
{
    private const string Prefix = "Statement:";

    public const string Cash = Prefix + "Cash";
    public const string SecuritiesValue = Prefix + "SecuritiesValue";
    public const string Positions = Prefix + "Positions";
    public const string Missing = Prefix + "Missing";
    public const string OnlyRecord = Prefix + "OnlyRecord";
    private const string PositionPrefix = Prefix + "Position:";

    public static string Position(string symbol) => PositionPrefix + symbol;

    public static string? SymbolOf(string label)
        => label.StartsWith(PositionPrefix, StringComparison.Ordinal) ? label[PositionPrefix.Length..] : null;

    public static bool IsTieOut(string label) => label.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>The outcome of one retained run, or null when the run is not a statement check.</summary>
    public static StatementTieOutStatus? StatusOf(IReadOnlyCollection<AccountReconciliationResultDto> results)
    {
        if (results.Count == 0 || !results.All(static result => IsTieOut(result.CheckLabel)))
            return null;
        if (results.Any(static result => result.CheckLabel == Missing))
            return StatementTieOutStatus.StatementMissing;
        if (results.Any(static result => result.CheckLabel == OnlyRecord))
            return StatementTieOutStatus.NothingToCompare;
        if (results.Any(static result => !result.IsMatch && !string.Equals(result.Status, "Unverified", StringComparison.OrdinalIgnoreCase)))
            return StatementTieOutStatus.Differences;
        return results.All(static result => result.IsMatch) ? StatementTieOutStatus.Matches : StatementTieOutStatus.Incomplete;
    }

    /// <summary>
    /// The most recent statement check, with the date the operator chose. The operator's last choice wins,
    /// even over a check of a later date.
    /// </summary>
    public static (AccountReconciliationRunDto Run, StatementTieOutStatus Status)? Latest(
        IEnumerable<AccountReconciliationRunDto> runs, ILookup<Guid, AccountReconciliationResultDto> resultsByRun)
    {
        foreach (var run in runs.OrderByDescending(static run => run.RequestedAt))
        {
            if (StatusOf([.. resultsByRun[run.ReconciliationRunId]]) is { } status)
                return (run, status);
        }

        return null;
    }

    /// <summary>A balance or statement recorded for the date after the check was not part of it.</summary>
    public static StatementTieOutStatus CurrentStatus(
        AccountReconciliationRunDto run, StatementTieOutStatus status, IEnumerable<AccountBalanceSnapshotDto> history)
        => history.Any(row => row.AsOfDate == run.AsOfDate && row.RecordedAt > run.RequestedAt) ? StatementTieOutStatus.CheckAgain : status;
}
