using Meridian.Contracts.Operations;
using Meridian.Contracts.Workstation;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Microsoft.Extensions.Logging;

namespace Meridian.Strategies.Services;

public enum StrategyRetirementOutcome
{
    Ok,
    NotFound,
    Invalid,
    Conflict,
    StopFailed,

    /// <summary>The run's live authorization could not be revoked, so the run was not retired.</summary>
    RevocationFailed
}

/// <summary>The retained post-mortem, or why none was written.</summary>
public sealed record StrategyRetirementResult(
    StrategyRetirementOutcome Outcome,
    StrategyRunPostMortem? PostMortem,
    IReadOnlyList<string> Errors);

/// <summary>
/// Retires a paper or live run permanently and retains a post-mortem of it: the strategy version,
/// the theses it was researched under, how it compared with the envelope recorded at its
/// promotion, what it realized, and a reason from a fixed taxonomy with the operator's words.
/// </summary>
/// <remarks>
/// A run that is still open is stopped first, through the same lifecycle stop the operator uses;
/// if the stop does not close the run, nothing is retained and the retirement is refused. The
/// post-mortem is written once per run under the store's lock and its presence marks the run
/// retired. A live authorization granted to the run is revoked, with the retirement reason
/// retained on the revocation, before the post-mortem is written; if it cannot be revoked nothing
/// is retained and the retirement is refused. The live authorization also reads the post-mortem,
/// so a retired run is never re-authorized even if the revocation were lost. Retiring an
/// already-retired run revokes any authorization still standing.
/// </remarks>
public sealed class StrategyRetirementService
{
    public const int MaxReasonTextLength = 4000;

    private readonly IStrategyRepository _repository;
    private readonly IStrategyRetirementStore _store;
    private readonly IPromotionRecordStore? _promotions;
    private readonly InvestmentThesisService? _theses;
    private readonly Func<string, string, CancellationToken, Task<VerifiedOperationOutcome?>>? _stopRun;
    private readonly ILogger<StrategyRetirementService>? _logger;
    private readonly TimeProvider _time;
    private readonly StrategyLiveAuthorizationService? _liveAuthorizations;
    private readonly Func<string, IDisposable>? _holdRetiring;

    /// <param name="stopRun">
    /// Stops an open run given its strategy id and run id (the lifecycle manager's run-scoped
    /// stop). It returns null, stopping nothing, when the run is not the one the strategy holds,
    /// so retiring an orphaned run never halts another run of the same strategy. Null when the
    /// host has no lifecycle manager: an open run is then refused, never marked retired while trading.
    /// </param>
    /// <param name="liveAuthorizations">
    /// Revokes the live authorization bound to a retired run. Null on hosts without live
    /// authorization, where a run has none to revoke.
    /// </param>
    /// <param name="holdRetiring">
    /// Marks a run as being retired until the returned handle is disposed (the lifecycle manager's
    /// <see cref="StrategyLifecycleManager.HoldRetirement"/>). It is taken before the stop and
    /// released after the post-mortem is retained or the retirement is refused, so a lifecycle
    /// recovery cannot start the run again between its stop and its retired marker. Null on hosts
    /// without a lifecycle manager, where nothing can recover the run.
    /// </param>
    public StrategyRetirementService(
        IStrategyRepository repository,
        IStrategyRetirementStore store,
        IPromotionRecordStore? promotions = null,
        InvestmentThesisService? theses = null,
        Func<string, string, CancellationToken, Task<VerifiedOperationOutcome?>>? stopRun = null,
        ILogger<StrategyRetirementService>? logger = null,
        TimeProvider? timeProvider = null,
        StrategyLiveAuthorizationService? liveAuthorizations = null,
        Func<string, IDisposable>? holdRetiring = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _promotions = promotions;
        _theses = theses;
        _stopRun = stopRun;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _liveAuthorizations = liveAuthorizations;
        _holdRetiring = holdRetiring;
    }

    /// <summary>Retires <paramref name="runId"/> in <paramref name="scope"/> and retains its post-mortem.</summary>
    public async Task<StrategyRetirementResult> RetireAsync(
        string runId,
        RetireStrategyRunRequest request,
        StrategyRunReadScope scope,
        string actor,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actor);

        var errors = new List<string>();
        var reasonCode = StrategyRetirementReasons.Normalize(request.ReasonCode);
        if (reasonCode is null)
            errors.Add($"Choose a retirement reason: one of {string.Join(", ", StrategyRetirementReasons.All)}.");
        var reasonText = request.ReasonText?.Trim();
        if (string.IsNullOrEmpty(reasonText))
            errors.Add("Say in your own words why the run is being retired.");
        else if (reasonText.Length > MaxReasonTextLength)
            errors.Add($"The retirement reason is longer than {MaxReasonTextLength} characters.");
        if (errors.Count > 0)
            return new(StrategyRetirementOutcome.Invalid, null, errors);

        var run = await _repository.GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false);
        if (run is null)
            return new(StrategyRetirementOutcome.NotFound, null, []);
        if (run.RunType == RunType.Backtest)
            return new(StrategyRetirementOutcome.Invalid, null, ["A backtest is research and is not retired. Retire the paper or live run it was promoted to."]);

        if (await FindAsync(run.RunId, scope, ct).ConfigureAwait(false) is { } earlier)
        {
            // A retirement interrupted after its post-mortem was retained may have left the grant
            // standing; the authorization already refuses it, and this makes the revocation explicit.
            await TryRevokeAsync(run, earlier.ReasonCode, earlier.ReasonText, earlier.RetiredBy, ct).ConfigureAwait(false);
            return new(StrategyRetirementOutcome.Conflict, earlier, [$"The run was already retired at {earlier.RetiredAt:u}."]);
        }

        // From here until the post-mortem is retained (or the retirement is refused), lifecycle
        // recovery treats the run as retired.
        using var retiring = _holdRetiring?.Invoke(run.RunId);
        var stopped = false;
        string? stopOperationId = null;
        if (run.EndedAt is null)
        {
            if (_stopRun is null)
                return new(StrategyRetirementOutcome.Conflict, null, ["The run is still open and this host cannot stop it. Stop the run, then retire it."]);

            VerifiedOperationOutcome? outcome;
            try
            {
                outcome = await _stopRun(run.StrategyId, run.RunId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Stopping strategy {StrategyId} to retire run {RunId} failed.", run.StrategyId, run.RunId);
                return new(StrategyRetirementOutcome.StopFailed, null, [$"The run could not be stopped: {ex.Message}"]);
            }

            if (outcome is null)
            {
                // The lifecycle manager holds another run of this strategy (or none): stopping the
                // strategy would halt that run, so nothing is stopped and nothing is retired.
                return new(StrategyRetirementOutcome.Conflict, null,
                    ["The run is still open but is not the run its strategy is currently running, so it was not stopped or retired. Stop or recover it from the lifecycle controls first."]);
            }

            if (!outcome.IsSuccessful)
            {
                return new(StrategyRetirementOutcome.StopFailed, null,
                    ["The run could not be stopped, so it was not retired.", .. outcome.Issues.Select(static issue => issue.Message)]);
            }

            run = await _repository.GetVisibleRunAsync(runId, scope, CancellationToken.None).ConfigureAwait(false);
            if (run?.EndedAt is null)
                return new(StrategyRetirementOutcome.StopFailed, null, ["The stop completed, but this run is still open, so it was not retired."]);
            stopped = true;
            stopOperationId = outcome.OperationId;
        }

        // The run is closed now, so nothing trades under the grant; revoking it retains why it ended.
        var (revocation, revocationFailure) = await TryRevokeAsync(run, reasonCode!, reasonText!, actor, ct).ConfigureAwait(false);
        if (revocationFailure is not null)
            return new(StrategyRetirementOutcome.RevocationFailed, null,
                ["The run's live authorization could not be revoked, so it was not retired.", revocationFailure]);

        var postMortem = await BuildAsync(run, reasonCode!, reasonText!, actor, scope, stopped, stopOperationId, ct).ConfigureAwait(false);
        if (revocation is not null)
            postMortem = postMortem with { RevokedLiveAuthorizationId = revocation.AuthorizationId };
        var appended = await _store.AppendAsync(run.RunId,
            existing => existing.Any(item => SameScope(item, scope)) ? null : postMortem, ct).ConfigureAwait(false);
        if (appended is null)
        {
            var winner = await FindAsync(run.RunId, scope, CancellationToken.None).ConfigureAwait(false);
            return new(StrategyRetirementOutcome.Conflict, winner, ["The run was retired by another request at the same time."]);
        }

        _logger?.LogInformation(
            "Retired run {RunId} of strategy {StrategyId} for {ReasonCode}; stopped by retirement: {Stopped}",
            run.RunId, run.StrategyId, reasonCode, stopped);
        return new(StrategyRetirementOutcome.Ok, appended, []);
    }

    /// <summary>The post-mortem of <paramref name="runId"/>, or null when the run is not visible or was not retired.</summary>
    public async Task<StrategyRunPostMortem?> GetAsync(string runId, StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runId);
        ArgumentNullException.ThrowIfNull(scope);
        if (await _repository.GetVisibleRunAsync(runId, scope, ct).ConfigureAwait(false) is null)
            return null;
        return await FindAsync(runId, scope, ct).ConfigureAwait(false);
    }

    /// <summary>The post-mortems retained in <paramref name="scope"/>, newest first.</summary>
    public async Task<StrategyRunPostMortemListDto> ListAsync(StrategyRunReadScope scope, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var load = await _store.LoadAsync(ct).ConfigureAwait(false);
        return new StrategyRunPostMortemListDto(
            load.PostMortems
                .Where(item => SameScope(item, scope))
                .OrderByDescending(static item => item.RetiredAt)
                .ThenBy(static item => item.RunId, StringComparer.Ordinal)
                .ToArray(),
            load.UnreadableLines);
    }

    private async Task<StrategyRunPostMortem?> FindAsync(string runId, StrategyRunReadScope scope, CancellationToken ct)
    {
        var load = await _store.LoadAsync(ct).ConfigureAwait(false);
        return load.PostMortems.FirstOrDefault(item =>
            string.Equals(item.RunId, runId, StringComparison.Ordinal) && SameScope(item, scope));
    }

    /// <summary>The retirement's revocation of the run's live authorization, or why it failed.</summary>
    private async Task<(StrategyLiveAuthorizationRevocation? Revocation, string? Failure)> TryRevokeAsync(
        StrategyRunEntry run, string reasonCode, string reasonText, string actor, CancellationToken ct)
    {
        if (_liveAuthorizations is null || run.RunType != RunType.Live)
            return (null, null);
        try
        {
            var revocation = await _liveAuthorizations.RevokeForRunAsync(
                run, actor, $"Run retired ({reasonCode}): {reasonText}", ct).ConfigureAwait(false);
            if (revocation is not null)
            {
                _logger?.LogInformation(
                    "Revoked live authorization {AuthorizationId} of retired run {RunId}",
                    revocation.AuthorizationId, run.RunId);
            }
            return (revocation, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The exception can name host data paths; the caller (and the browser) gets a fixed text.
            _logger?.LogWarning(ex, "Revoking the live authorization of retired run {RunId} failed.", run.RunId);
            return (null, "The revocation record could not be written; see the host logs.");
        }
    }

    private static bool SameScope(StrategyRunPostMortem item, StrategyRunReadScope scope) =>
        string.Equals(item.TenantId, scope.TenantId, StringComparison.Ordinal) &&
        string.Equals(item.CompanyId, scope.CompanyId, StringComparison.Ordinal);

    private async Task<StrategyRunPostMortem> BuildAsync(
        StrategyRunEntry run,
        string reasonCode,
        string reasonText,
        string actor,
        StrategyRunReadScope scope,
        bool stopped,
        string? stopOperationId,
        CancellationToken ct)
    {
        IReadOnlyList<StrategyRunThesisLinkDto> theses = [];
        if (_theses is not null)
        {
            try
            {
                theses = (await _theses.GetForRunAsync(run.RunId, scope, ct).ConfigureAwait(false))?.Theses ?? [];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogWarning(ex, "Theses of run {RunId} could not be read for its post-mortem.", run.RunId);
            }
        }

        StrategyRunExpectedBehaviourDto? expected = null;
        if (_promotions is not null)
        {
            var records = await _promotions.LoadAllAsync(ct).ConfigureAwait(false);
            var promotion = records
                .Where(record => string.Equals(record.TargetRunId, run.RunId, StringComparison.Ordinal) &&
                    string.Equals(record.Decision, PromotionDecisionKinds.Approved, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(static record => record.PromotedAt)
                .FirstOrDefault();
            if (promotion?.ExpectedBehaviour is { } envelope && run.Metrics is { } realized)
                expected = StrategyRunReadService.ReadAgainst(run, promotion.PromotionId, envelope, realized);
            else if (promotion?.ExpectedBehaviour is { } recorded)
                expected = new(run.RunId, run.RunType.ToString(), StrategyRunExpectedBehaviourStatus.NoRealizedResult,
                    promotion.PromotionId, recorded, null, "The run retained no result to read against the envelope.");
        }

        var performance = StrategyRunReadService.ReadRetainedPerformance(run);
        // Whole-account figures of an account-bound session are withheld here as everywhere else.
        var withheld = StrategyRunReadService.TryReadAccountOrImportedPerformance(run, out _);
        var realizedSummary = new StrategyRunRealizedSummary(
            run.StartedAt,
            run.EndedAt,
            run.TerminalStatus?.ToString(),
            performance.NetPnl,
            performance.TotalReturn,
            performance.MaxDrawdown,
            performance.SharpeRatio is { } sharpe && double.IsFinite(sharpe) ? sharpe : null,
            run.RetainedFillCount,
            withheld ? null : run.Metrics?.Metrics.TotalCommissions);

        return new StrategyRunPostMortem(
            $"pm-{Guid.NewGuid():N}",
            run.RunId,
            run.StrategyId,
            run.StrategyName,
            run.RunType.ToString(),
            run.StrategyArtifactId,
            scope.TenantId,
            scope.CompanyId,
            reasonCode,
            reasonText,
            actor,
            _time.GetUtcNow(),
            stopped,
            stopOperationId,
            theses,
            expected,
            realizedSummary);
    }
}

/// <summary>How a run's retired marker is read when the retirement store holds damaged lines.</summary>
internal static class StrategyRetirementMarker
{
    /// <summary>
    /// Why a run cannot be treated as not retired: a damaged line may be its post-mortem, and a
    /// marker that cannot be read must never be taken for no marker.
    /// </summary>
    public static string UnverifiableReason(int unreadableLines) =>
        $"The retirement store holds {unreadableLines} record(s) that cannot be read, so retirement of this run cannot be ruled out. Restore the retirement store before trading or recovering it.";
}
