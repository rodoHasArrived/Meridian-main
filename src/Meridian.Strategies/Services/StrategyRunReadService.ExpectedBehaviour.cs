using System.Globalization;
using System.Text.Json.Serialization;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;

namespace Meridian.Strategies.Services;

/// <summary>Status tokens of <see cref="StrategyRunExpectedBehaviourDto"/>.</summary>
public static class StrategyRunExpectedBehaviourStatus
{
    /// <summary>The run's realized result was read against the envelope recorded at its promotion.</summary>
    public const string Compared = "compared";

    /// <summary>The run is a backtest: it is research, not a promoted run.</summary>
    public const string NotPromoted = "not-promoted";

    /// <summary>The promotion that created the run recorded no envelope (an earlier record, or none could be read).</summary>
    public const string NoEnvelope = "no-envelope";

    /// <summary>The run has retained no realized result yet.</summary>
    public const string NoRealizedResult = "no-realized-result";

    /// <summary>
    /// The research the promotion read retained only summary figures, so the envelope holds no
    /// distributions (<see cref="ExpectedBehaviourEnvelopeBasis.DetailNotRetained"/>).
    /// </summary>
    public const string EnvelopeDetailNotRetained = "envelope-detail-not-retained";

    /// <summary>
    /// The run's retained figures are not its own measurement (an account-bound paper session
    /// records the whole fund account), so every read model withholds them and so does this one.
    /// </summary>
    public const string FiguresWithheld = "figures-withheld";

    /// <summary>The run retained only summary figures, so there are no realized fills or day-ends to read.</summary>
    public const string RealizedDetailNotRetained = "realized-detail-not-retained";
}

/// <summary>
/// A paper or live run read against the expected-behaviour envelope recorded when it was
/// promoted. Read-only: reading it writes nothing and no control or gate reads it.
/// </summary>
public sealed record StrategyRunExpectedBehaviourDto(
    string RunId,
    string RunMode,
    string Status,
    string? PromotionId,
    ExpectedBehaviourEnvelope? Envelope,
    ExpectedBehaviourComparison? Comparison,
    string Detail)
{
    /// <summary>
    /// The realized run's day-end equity path, read from the same snapshots as
    /// <see cref="Comparison"/>, so a reader can draw it against the envelope. Present only on a
    /// live read whose status is <see cref="StrategyRunExpectedBehaviourStatus.Compared"/>; never
    /// written into a retained post-mortem, whose envelope reading stays as it was recorded.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExpectedBehaviourRealizedPath? RealizedPath { get; init; }
}

/// <summary>
/// One day-end of a realized run against its first day-end with positive equity.
/// </summary>
/// <param name="DayIndex">Day-on-day observations since the first day-end: 0 on the first.</param>
/// <param name="CumulativePnl">Equity change since the first day-end, in the run's currency. Includes any cash moved in or out, as the daily returns do.</param>
/// <param name="CumulativeReturnBps">Equity change since the first day-end, in basis points of its equity.</param>
public sealed record ExpectedBehaviourRealizedDay(
    DateOnly Date,
    int DayIndex,
    decimal Equity,
    decimal CumulativePnl,
    decimal CumulativeReturnBps);

/// <summary>
/// The realized day-end path. A long run is thinned evenly to at most
/// <see cref="StrategyRunReadService.MaxRealizedPathPoints"/> points that always keep the first
/// and last day; <see cref="DayCount"/> is the true number of day-ends read.
/// </summary>
public sealed record ExpectedBehaviourRealizedPath(
    int DayCount,
    bool Thinned,
    IReadOnlyList<ExpectedBehaviourRealizedDay> Days);

public sealed partial class StrategyRunReadService
{
    /// <summary>
    /// Reads <paramref name="runId"/> against the envelope its promotion recorded, or returns null
    /// when the run is not visible in <paramref name="scope"/>.
    /// </summary>
    public async Task<StrategyRunExpectedBehaviourDto?> GetExpectedBehaviourAsync(
        string runId,
        StrategyRunReadScope? scope,
        CancellationToken ct = default)
    {
        var run = await GetRunForScopeAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return null;

        if (run.RunType == RunType.Backtest)
        {
            return new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.NotPromoted,
                null, null, null, "This run is a backtest. An envelope is recorded when a run is promoted and read on the run it created.");
        }

        var promotion = await FindCreatingPromotionAsync(run.RunId, ct).ConfigureAwait(false);
        if (promotion?.ExpectedBehaviour is not { } envelope)
        {
            return new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.NoEnvelope,
                promotion?.PromotionId, null, null,
                "The promotion that created this run recorded no expected-behaviour envelope.");
        }

        if (run.Metrics is not { } realized)
        {
            return new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.NoRealizedResult,
                promotion.PromotionId, envelope, null,
                "The run has retained no result yet, so nothing realized can be read against the envelope.");
        }

        var reading = ReadAgainst(run, promotion.PromotionId, envelope, realized);
        return string.Equals(reading.Status, StrategyRunExpectedBehaviourStatus.Compared, StringComparison.Ordinal)
            ? reading with { RealizedPath = ReadRealizedPath(realized.Snapshots ?? []) }
            : reading;
    }

    /// <summary>Points beyond which a realized path is thinned before it is returned.</summary>
    public const int MaxRealizedPathPoints = 500;

    /// <summary>
    /// The day-end equity path from the first snapshot with positive equity, ordered by date as the
    /// envelope comparison reads it. Null when no snapshot has positive equity.
    /// </summary>
    internal static ExpectedBehaviourRealizedPath? ReadRealizedPath(
        IReadOnlyList<Meridian.Backtesting.Sdk.PortfolioSnapshot> snapshots,
        int maxPoints = MaxRealizedPathPoints)
    {
        ArgumentNullException.ThrowIfNull(snapshots);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxPoints, 2);
        var days = snapshots
            .OrderBy(static snapshot => snapshot.Date)
            .SkipWhile(static snapshot => snapshot.TotalEquity <= 0m)
            .ToArray();
        if (days.Length == 0)
            return null;

        var start = days[0].TotalEquity;
        var indices = days.Length <= maxPoints
            ? Enumerable.Range(0, days.Length)
            : Enumerable.Range(0, maxPoints)
                .Select(point => (int)Math.Round((double)point * (days.Length - 1) / (maxPoints - 1), MidpointRounding.AwayFromZero))
                .Distinct();
        var path = indices
            .Select(index => new ExpectedBehaviourRealizedDay(
                days[index].Date,
                index,
                days[index].TotalEquity,
                days[index].TotalEquity - start,
                (days[index].TotalEquity - start) / start * 10_000m))
            .ToArray();
        return new ExpectedBehaviourRealizedPath(days.Length, days.Length > maxPoints, path);
    }

    /// <summary>The comparison of a retained run with an envelope, as the read and a retirement record it.</summary>
    internal static StrategyRunExpectedBehaviourDto ReadAgainst(
        StrategyRunEntry run,
        string? promotionId,
        ExpectedBehaviourEnvelope envelope,
        Meridian.Backtesting.Sdk.BacktestResult realized)
    {
        if (string.Equals(envelope.Basis, ExpectedBehaviourEnvelopeBasis.DetailNotRetained, StringComparison.Ordinal))
        {
            return new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.EnvelopeDetailNotRetained,
                promotionId, envelope, null,
                "The research this run was promoted on retained only summary figures, so the promotion recorded no distributions to read against.");
        }

        // The same decision every other read model applies: whole-account figures of an
        // account-bound paper session are not this strategy's, so nothing is placed from them.
        if (TryReadAccountOrImportedPerformance(run, out _))
        {
            return new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.FiguresWithheld,
                promotionId, envelope, null,
                "This run's retained figures describe the whole account it traded in, not the strategy, so they are withheld and not read against the envelope.");
        }

        if (!RetainsBehaviourDetail(run))
        {
            return new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.RealizedDetailNotRetained,
                promotionId, envelope, null,
                "This run retained only summary figures, so there are no realized fills or day-end observations to read against the envelope.");
        }

        var comparison = ExpectedBehaviourCalculator.Compare(envelope, realized.Fills ?? [], realized.Snapshots ?? []);
        return new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.Compared,
            promotionId, envelope, comparison,
            envelope.IsInSample
                ? "Read against an in-sample envelope: the research figures were seen when the strategy was chosen."
                : "Read against the out-of-sample test windows of the research run's walk-forward report.");
    }

    /// <summary>
    /// True when the run retained the fills and day-end snapshots it produced. A research run is
    /// size-bounded before retention (its detail collections are emptied and the true counts kept
    /// in <see cref="StrategyRunEntry.OutputMetadata"/>), and a summary import never had them; either
    /// would read as a run that never traded.
    /// </summary>
    internal static bool RetainsBehaviourDetail(StrategyRunEntry run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Metrics is not { } result || run.HasSummaryOnlyResult)
            return false;
        if (run.RetainedFillCount > (result.Fills?.Count ?? 0))
            return false;
        return !(run.OutputMetadata.TryGetValue("snapshotCount", out var text) &&
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var snapshots) &&
            snapshots > (result.Snapshots?.Count ?? 0));
    }

    private async Task<StrategyPromotionRecord?> FindCreatingPromotionAsync(string runId, CancellationToken ct)
    {
        if (_promotionRecordStore is null)
            return null;
        var records = await _promotionRecordStore.LoadAllAsync(ct).ConfigureAwait(false);
        return records
            .Where(record => string.Equals(record.TargetRunId, runId, StringComparison.Ordinal) &&
                string.Equals(record.Decision, PromotionDecisionKinds.Approved, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static record => record.PromotedAt)
            .FirstOrDefault();
    }
}
