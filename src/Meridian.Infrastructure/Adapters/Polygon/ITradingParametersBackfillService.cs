namespace Meridian.Infrastructure.Adapters.Polygon;

public interface ITradingParametersBackfillService
{
    Task<TradingParametersBackfillReport> BackfillAllAsync(string initiatedBy, CancellationToken ct = default);
    Task<TradingParametersBackfillResult> BackfillTickerAsync(string ticker, Guid securityId, string initiatedBy, CancellationToken ct = default);
}

public enum TradingParametersBackfillOutcome
{
    Applied,
    Unchanged,
    Unsupported,
    Unmatched,
    Ambiguous,
    Conflict,
    InvalidData,
    Unavailable,
    Refused,
    Unverified
}

/// <summary>Only Applied confirms a new version by canonical readback. Reconcile Unverified before retrying.</summary>
public sealed record TradingParametersBackfillResult(
    Guid SecurityId,
    string? Ticker,
    TradingParametersBackfillOutcome Outcome,
    long? Version = null,
    int? RoundLotSize = null);

public sealed record TradingParametersBackfillReport(
    IReadOnlyList<TradingParametersBackfillResult> Results,
    string? IncompleteReason = null)
{
    public int Applied => Results.Count(r => r.Outcome == TradingParametersBackfillOutcome.Applied);
    public int Unchanged => Results.Count(r => r.Outcome == TradingParametersBackfillOutcome.Unchanged);
    public int Unsupported => Results.Count(r => r.Outcome == TradingParametersBackfillOutcome.Unsupported);
    public int NeedsReview => Results.Count - Applied - Unchanged - Unsupported;
}
