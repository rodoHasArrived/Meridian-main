namespace Meridian.Contracts.Workstation;

/// <summary>Asks for the statement run behind a case to be compared again with the books as they are now.</summary>
/// <param name="ExpectedVersion">The case version the operator is looking at.</param>
public sealed record ReconciliationMatchCheckRequest(long ExpectedVersion);

/// <summary>
/// What comparing the statement run again found. It is kept on the case as evidence. It never resolves,
/// closes or signs off the case: the retained run and every disposition stay as they were.
/// </summary>
/// <param name="Break">The case after the result was kept on it.</param>
/// <param name="MatchCount">Statement and ledger entries that match now, across the whole run.</param>
/// <param name="BreakCount">Differences that remain now, across the whole run.</param>
/// <param name="AgreesWithRetainedRun">True when the result is the same as the original run.</param>
/// <param name="CheckedAtUtc">When the comparison ran.</param>
public sealed record ReconciliationMatchCheckResultDto(
    ReconciliationBreakQueueItem Break,
    int MatchCount,
    int BreakCount,
    bool AgreesWithRetainedRun,
    DateTimeOffset CheckedAtUtc);
