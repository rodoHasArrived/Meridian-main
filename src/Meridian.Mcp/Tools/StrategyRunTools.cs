using System.Globalization;

namespace Meridian.Mcp.Tools;

/// <summary>
/// Read-only strategy-run investigation: which runs exist, how a paper or live run is behaving
/// beside the backtest it descends from, what changed between strategy versions and whether the
/// change was assessed, where a run's P&amp;L came from, the run's review packet, the reviews retained
/// for a run, and which runs need a reviewer. Every tool is a
/// GET through the operator's own workstation session, so the API's permissions, tenant and company
/// scope and per-run access decide what is visible. No tool starts, stops, promotes, approves or
/// submits anything.
/// </summary>
[McpServerToolType]
public sealed class StrategyRunTools(LedgerApiClient api)
{
    /// <summary>Names of <c>StrategyRunMode</c>; the server drops an unknown mode and returns every run, so it is refused here.</summary>
    internal static readonly string[] RunModes = ["Backtest", "Paper", "Live"];

    /// <summary>Names of <c>StrategyRunStatus</c>; an unknown status fails model binding with an unexplained 400, so it is refused here.</summary>
    internal static readonly string[] RunStatuses = ["Pending", "Running", "Paused", "Completed", "Failed", "Cancelled", "Stopped"];

    [McpServerTool(Name = "list_strategy_runs")]
    [Description("List retained strategy runs visible to the operator, newest first, optionally filtered by mode (Backtest, Paper, Live; comma-separated for several), status or strategy. Each run carries its identifiers, mode, engine, status, dataset, timestamps, headline metrics and lineage (parent run). Use it to find the run identifiers the other strategy-run tools take. Simulated (Backtest, Paper) and Live results are different kinds of evidence: never add or average them together. The result is a bare list capped at the requested maximum: a result with exactly that many items may be cut short, so raise the maximum or narrow the filter before treating it as complete.")]
    public Task<string> ListStrategyRunsAsync(
        [Description("Optional mode filter: Backtest, Paper or Live, or a comma-separated list such as 'Paper,Live'")] string? mode = null,
        [Description("Optional status: Pending, Running, Paused, Completed, Failed, Cancelled or Stopped")] string? status = null,
        [Description("Optional strategy identifier")] string? strategyId = null,
        [Description("Maximum runs, 1 to 500 (default 50)")] int limit = 50,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 500)
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be between 1 and 500.");
        return ReadAsync("Strategy run history", "api/workstation/runs/history", null, new Dictionary<string, string?>
        {
            ["mode"] = NormalizeModes(mode),
            ["status"] = string.IsNullOrWhiteSpace(status) ? null : RequireOneOf(status, RunStatuses, nameof(status)),
            ["strategyId"] = OptionalBoundedFilter(strategyId, nameof(strategyId)),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
        }, ct);
    }

    [McpServerTool(Name = "compare_run_with_research")]
    [Description("Compare how a paper or live run is trading with the backtest it descends from (the nearest backtest among its parents, or the one named): fills and traded notional per weekday, fill size, commission per unit traded and drawdown, each with the research figure, the observed figure, their ratio, the range read as consistent and a reading (within-range, above-range, below-range, small-sample, not-judged, unavailable). Status says whether a comparison was possible (compared, not-a-deployed-run, no-research-run, observed-result-unavailable, research-result-unavailable). Readings are observations, not a statistical test and not a cause: explain them with the measure's detail and the method, and say when the sample is small. A within-range reading does not mean the strategy will remain profitable.")]
    public Task<string> CompareRunWithResearchAsync(
        [Description("Paper or live strategy run identifier")] string runId,
        [Description("Optional backtest run identifier to compare with instead of the nearest backtest ancestor")] string? researchRunId = null,
        CancellationToken ct = default) =>
        ReadAsync("Research comparison", "api/workstation/runs/{runId}/research-comparison",
            RunRoute(runId), new Dictionary<string, string?> { ["researchRunId"] = OptionalRunId(researchRunId, nameof(researchRunId)) }, ct);

    [McpServerTool(Name = "get_strategy_revision_assessment")]
    [Description("Read the server's assessment of a strategy revision: the strategy version a run used against the version of an earlier run (its parent unless named), whether they are identical, which inputs changed, the retained evidence lines for each version, runs not attributed to either, whether an earlier approval may be reused, and the server's authority statement. Use it after compare_run_with_research reports a different strategy version, before attributing a behaviour difference to the market.")]
    public Task<string> GetStrategyRevisionAssessmentAsync(
        [Description("Strategy run identifier whose revision is assessed")] string runId,
        [Description("Optional earlier run identifier to assess against")] string? againstRunId = null,
        CancellationToken ct = default) =>
        ReadAsync("Strategy revision assessment", "api/workstation/runs/{runId}/revision-assessment",
            RunRoute(runId), new Dictionary<string, string?> { ["againstRunId"] = OptionalRunId(againstRunId, nameof(againstRunId)) }, ct);

    [McpServerTool(Name = "get_strategy_version_diff")]
    [Description("Read the line-level difference between the strategy version a run used and the version of an earlier run (its parent unless named): which parameters and definition lines changed. Use it to see exactly what was edited between research and deployment.")]
    public Task<string> GetStrategyVersionDiffAsync(
        [Description("Strategy run identifier")] string runId,
        [Description("Optional earlier run identifier to compare against")] string? againstRunId = null,
        CancellationToken ct = default) =>
        ReadAsync("Strategy version diff", "api/workstation/runs/{runId}/strategy-version-diff",
            RunRoute(runId), new Dictionary<string, string?> { ["againstRunId"] = OptionalRunId(againstRunId, nameof(againstRunId)) }, ct);

    [McpServerTool(Name = "get_strategy_run_attribution")]
    [Description("Read a run's P&L attribution: total realized P&L, unrealized P&L and commissions, and the same figures by symbol, in the run's own currency. Use it to say which instruments drove a result. Realized and unrealized P&L are different and must not be presented as cash.")]
    public Task<string> GetStrategyRunAttributionAsync(
        [Description("Strategy run identifier")] string runId,
        CancellationToken ct = default) =>
        ReadAsync("Strategy run attribution", "api/workstation/runs/{runId}/attribution", RunRoute(runId), null, ct);

    [McpServerTool(Name = "get_strategy_run_review_packet")]
    [Description("Read a run's review packet: run detail, continuity (lineage, status, warnings), fill summary, attribution, brokerage sync status, the operator work items for the run, warnings and the evidence sources the packet was built from. Optionally scoped to one fund account. The packet reports retained evidence; it does not approve or promote the run.")]
    public Task<string> GetStrategyRunReviewPacketAsync(
        [Description("Strategy run identifier")] string runId,
        [Description("Optional fund account identifier (GUID)")] string? fundAccountId = null,
        CancellationToken ct = default)
    {
        string? account = null;
        if (!string.IsNullOrWhiteSpace(fundAccountId))
        {
            if (!Guid.TryParse(fundAccountId.Trim(), out var parsed) || parsed == Guid.Empty)
                throw new ArgumentException("A non-empty GUID identifier is required.", nameof(fundAccountId));
            account = parsed.ToString("D");
        }
        return ReadAsync("Strategy run review packet", "api/workstation/runs/{runId}/review-packet",
            RunRoute(runId), new Dictionary<string, string?> { ["fundAccountId"] = account }, ct);
    }

    [McpServerTool(Name = "get_strategy_run_reviews")]
    [Description("Read the reviews retained for a paper or live run and whether the latest still describes it: standing (none, current, superseded, stale), what changed since the latest review, the comparison with research as read now, the measures a supporting review would have to acknowledge, whether a live promotion of the run is held and why, and each review's conclusion (supports-next-stage, continue-observing, reassess-research, do-not-proceed), reason, reviewer and the figures it read. A review is one person's reading; it is not a statistical test and it approves, starts and stops nothing. This tool cannot record a review.")]
    public Task<string> GetStrategyRunReviewsAsync(
        [Description("Paper or live strategy run identifier")] string runId,
        [Description("Optional age limit in days, 1 to 3650; a latest review older than this reads as stale")] int? maxAgeDays = null,
        CancellationToken ct = default) =>
        ReadAsync("Strategy run reviews", "api/workstation/runs/{runId}/reviews",
            RunRoute(runId), new Dictionary<string, string?> { ["maxAgeDays"] = OptionalAge(maxAgeDays) }, ct);

    [McpServerTool(Name = "get_strategy_run_review_queue")]
    [Description("List the paper and live runs that need a reviewer, most pressing first, with counts for every deployed run read. States: adverse-review (the latest deciding review concludes against the run; for a paper run a live promotion is held), review-superseded (the run or its research changed since the review), awaiting-review (the run ended and nobody reviewed it), review-stale (older than maxAgeDays), observing (more observation was asked for), running-attention (the run is still open and its monitoring reading asks for attention; runningFindings says why), running-review-due (open longer than maxAgeDays with no review). An adverse item reports what was started for the strategy since the review (none, research-since, deployed-since); a later run does not by itself answer the review. Urgency orders attention and is not a risk measure. A run that is not listed has not been found sound, and an open, unreviewed run whose monitoring reading asks for nothing is counted but not listed. When storeUnreadableReason is set, say so first: every live promotion is held until the store is restored. Reading the queue changes nothing.")]
    public Task<string> GetStrategyRunReviewQueueAsync(
        [Description("Optional age limit in days, 1 to 3650; without it no review is listed as stale")] int? maxAgeDays = null,
        [Description("Maximum items, 1 to 200 (default 50); counts are not cut")] int limit = 50,
        CancellationToken ct = default)
    {
        if (limit is < 1 or > 200)
            throw new ArgumentOutOfRangeException(nameof(limit), "limit must be between 1 and 200.");
        return ReadAsync("Strategy run review queue", "api/workstation/run-reviews/queue", null, new Dictionary<string, string?>
        {
            ["maxAgeDays"] = OptionalAge(maxAgeDays),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture),
        }, ct);
    }

    [McpServerTool(Name = "get_strategy_run_monitoring")]
    [Description("Read what a paper or live run has done so far, while it runs or afterwards: whether the trading engine is running it (activity: active, paused, not-loaded, ended, unknown), its fills, turnover, fill size and largest fall beside the ranges from the backtest it descends from, its largest fall beside the loss tolerance of the deployment draft its promotion cited, and findings with a severity (act: a stated limit was passed; review: something to look at; information). A finding's since is when it arose; one without since is an operational condition a review does not clear. A null figure was not measured, not zero. Falls are measured between day closes, not during a day. Figures are the engine's own and are not reconciled ledger balances. tolerance.onExceeded is what the cited draft chose for a passed tolerance: warn (nothing is stopped) or pause (the trading host pauses the run; open orders and positions stay); the loss-tolerance-exceeded finding says whether that happened. This tool cannot pause, stop or change a run.")]
    public Task<string> GetStrategyRunMonitoringAsync(
        [Description("Paper or live run identifier")] string runId,
        [Description("Optional moment to read the run at, from the observations retained by then")] DateTimeOffset? asOf = null,
        CancellationToken ct = default) =>
        ReadAsync("Strategy run monitoring", "api/workstation/runs/{runId}/monitoring", RunRoute(runId),
            new Dictionary<string, string?> { ["asOf"] = asOf?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) }, ct);

    [McpServerTool(Name = "get_strategy_run_deployment_drafts")]
    [Description("Read the deployment drafts that concern a run: approvedUnder is the draft wording the promotion that created this paper or live run cited (planned capital, loss tolerance, feed, schedule, who wrote it, and whether the draft was revised afterwards), and draftsFromThisRun lists the drafts written to promote this run further. A draft is a record for the approver: the run kept its source run's parameters and fund account, and planned capital, feed and schedule are not enforced. A run with no approvedUnder was promoted without citing a draft, which is allowed. This tool cannot write a draft.")]
    public Task<string> GetStrategyRunDeploymentDraftsAsync(
        [Description("Strategy run identifier")] string runId,
        CancellationToken ct = default) =>
        ReadAsync("Strategy run deployment drafts", "api/workstation/runs/{runId}/deployment-drafts", RunRoute(runId), null, ct);

    [McpServerTool(Name = "get_strategy_deployment_draft")]
    [Description("Read one deployment draft against its source run as retained now: readiness (citable, blocked, gate-blocked, approved, withdrawn), each finding with its severity (blocking refuses a promotion that cites the draft; review and information refuse nothing), planned capital beside the source run's capital and the source run's largest drawdown applied to the planned capital, each requested parameter beside the source run's value, what the promotion gate says of the source run when it could be read, any promotion that cited the draft, and every earlier wording. The drawdown figure is arithmetic on a retained result, not a forecast, and a null figure is not retained, not zero. Citable means a promotion approval may cite the revision; it approves nothing. This tool cannot write, revise or withdraw a draft.")]
    public Task<string> GetStrategyDeploymentDraftAsync(
        [Description("Deployment draft identifier, as listed by get_strategy_run_deployment_drafts")] string draftId,
        CancellationToken ct = default) =>
        ReadAsync("Strategy deployment draft", "api/workstation/deployment-drafts/{draftId}",
            new Dictionary<string, string> { ["draftId"] = draftId }, null, ct);

    private static string? OptionalAge(int? maxAgeDays) => maxAgeDays switch
    {
        null => null,
        < 1 or > 3650 => throw new ArgumentOutOfRangeException(nameof(maxAgeDays), "maxAgeDays must be between 1 and 3650."),
        _ => maxAgeDays.Value.ToString(CultureInfo.InvariantCulture)
    };

    private Task<string> ReadAsync(string subject, string route, IReadOnlyDictionary<string, string>? routeValues,
        IReadOnlyDictionary<string, string?>? query, CancellationToken ct) =>
        WorkstationReads.ReadAsync(api, subject, route, routeValues, query, ct);

    private static Dictionary<string, string> RunRoute(string runId) => new() { ["runId"] = runId };

    private static string? OptionalRunId(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        LedgerApiClient.ValidateSegment(value, parameter);
        if (value.Any(char.IsControl))
            throw new ArgumentException("A run identifier must not contain control characters.", parameter);
        return value.Trim();
    }

    private static string? NormalizeModes(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return null;
        var modes = mode.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(token => RequireOneOf(token, RunModes, nameof(mode)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        // "," has text but names no mode. Sending no filter would return every run, live included.
        if (modes.Length == 0)
            throw new ArgumentException($"Name at least one mode. Accepted values: {string.Join(", ", RunModes)}.", nameof(mode));
        return string.Join(',', modes);
    }

    private static string RequireOneOf(string value, IReadOnlyList<string> allowed, string parameter)
    {
        var match = allowed.FirstOrDefault(candidate => string.Equals(candidate, value.Trim(), StringComparison.OrdinalIgnoreCase));
        return match ?? throw new ArgumentException($"Unsupported value. Accepted values: {string.Join(", ", allowed)}.", parameter);
    }

    private static string? OptionalBoundedFilter(string? value, string parameter)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (value.Length > 256 || value.Any(char.IsControl))
            throw new ArgumentException("Filter values must be at most 256 characters without control characters.", parameter);
        return value.Trim();
    }
}
