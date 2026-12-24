using System.Globalization;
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
    string Detail);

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

        return ReadAgainst(run, promotion.PromotionId, envelope, realized);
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
