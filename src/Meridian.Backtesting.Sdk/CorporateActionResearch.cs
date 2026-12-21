namespace Meridian.Backtesting.Sdk;

/// <summary>One revision boundary for the entire research window, independent of economic dates.</summary>
public sealed record CorporateActionInformation(DateTimeOffset? RecordedThroughUtc)
{
    public static CorporateActionInformation EndOfPeriodRestated { get; } = new(RecordedThroughUtc: null);

    public string Mode => RecordedThroughUtc.HasValue ? "RecordedThrough" : "EndOfPeriodRestated";
}

/// <summary>Disposition of a visible revision chain. Superseded terms never contribute twice.</summary>
public sealed record CorporateActionDecision(
    CorporateActionInformation Information,
    DateTimeOffset EffectiveThroughUtc,
    Guid SecurityId,
    Guid OriginalId,
    Guid RevisionId,
    Guid? SupersedesId,
    DateTimeOffset? RecordedAtUtc,
    DateOnly ExDate,
    string EventType,
    string? LifecycleState,
    decimal? SplitRatio,
    decimal? DividendPerShare,
    string Outcome);

/// <summary>Evidence retained even when the query had no visible actions.</summary>
public sealed record CorporateActionPlanEvidence(
    string Ticker,
    DateTimeOffset EffectiveThroughUtc,
    CorporateActionInformation Information,
    string ContentVersion,
    IReadOnlyList<CorporateActionDecision> Decisions);
