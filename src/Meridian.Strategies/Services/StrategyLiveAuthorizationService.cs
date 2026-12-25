using System.Text.Json;
using Meridian.Contracts.Integrity;
using Meridian.Execution.OrderManagement;
using Meridian.Execution.Sdk;
using Meridian.Storage.Archival;
using Meridian.Strategies.Artifacts;
using Meridian.Strategies.Interfaces;
using Meridian.Strategies.Models;
using Meridian.Strategies.Promotions;
using Meridian.Strategies.Storage;

namespace Meridian.Strategies.Services;

/// <summary>Resolves immutable promotion scope and serializes a run's revocation with dispatch.</summary>
/// <param name="retirements">
/// Retirement post-mortems. A retired run's authorization is withdrawn even when its revocation
/// was never written (a retirement interrupted between the two). Null on hosts without retirement.
/// </param>
public sealed class StrategyLiveAuthorizationService(
    string dataRoot,
    IStrategyRepository runs,
    IPromotionRecordStore promotions,
    StrategyArtifactRegistry artifacts,
    IExecutionGateway? gateway,
    TimeProvider clock,
    Func<Guid, CancellationToken, Task<bool>> accountIsCurrent,
    IStrategyRetirementStore? retirements = null) : ILiveStrategyOrderAuthorization
{
    private readonly string _directory = Path.GetFullPath(Path.Combine(dataRoot, "strategies", "authorization-revocations"));
    private IStrategyRunExposureSource? _runExposure;
    private Action<string, string>? _authorityDrift;

    /// <summary>
    /// Supplies the active runs' own holdings and working orders for capital budgets. Until one is
    /// attached, an order under a grant with a budget is refused as unmeasurable.
    /// </summary>
    public void AttachRunExposureSource(IStrategyRunExposureSource source) =>
        Volatile.Write(ref _runExposure, source ?? throw new ArgumentNullException(nameof(source)));

    /// <summary>
    /// Supplies what to do with a live run whose authority has drifted: its grant expired, or the
    /// artifact it runs is no longer the one the grant authorized. Called with the run id and the
    /// reason while the order is refused, under the run's authority lock, so the handler must only
    /// schedule its work (the engine schedules a lifecycle pause) and never wait on it. Until one is
    /// attached, a drifted run is left running with every order refused, as before.
    /// </summary>
    public void AttachAuthorityDriftHandler(Action<string, string> handler) =>
        Volatile.Write(ref _authorityDrift, handler ?? throw new ArgumentNullException(nameof(handler)));

    public async Task<(StrategyLiveAuthorization? Grant, string? Failure)> PrepareGrantAsync(
        StrategyRunEntry source, StrategyLiveAuthorizationRequest? request, CancellationToken ct)
    {
        if (source.StrategyArtifactId is not { } artifactId || request is null ||
            !string.Equals(artifactId, request.ExpectedStrategyArtifactId, StringComparison.Ordinal))
            return (null, "Live approval requires the expected artifact ID of the reviewed Paper run.");
        if (source.FundAccountId is not { } account || account == Guid.Empty ||
            gateway is not IBrokerageConnectionState { ScopeIdentity: { } brokerScope } ||
            !await accountIsCurrent(account, ct).ConfigureAwait(false))
            return (null, "Live approval requires a retained fund account and a verified broker account connection.");
        if (!string.Equals(request.Currency, "USD", StringComparison.OrdinalIgnoreCase) ||
            request.MaxOrderNotional <= 0m || request.ExpiresAt <= clock.GetUtcNow())
            return (null, "Enter a positive USD per-order ceiling and a future expiry.");
        if (request.MaxGrossExposure is <= 0m)
            return (null, "Enter a positive USD run capital budget, or leave it blank for none.");
        if (request.MaxRunLoss is <= 0m)
            return (null, "Enter a positive USD run loss limit, or leave it blank for none.");
        if (await artifacts.GetAsync(artifactId, ct).ConfigureAwait(false) is not { } artifact ||
            !string.Equals(artifact.StrategyId, source.StrategyId, StringComparison.Ordinal) ||
            artifact.Route is StrategyAuthoringRoute.QuantScript or StrategyAuthoringRoute.ComposedResearch)
            return (null, "The reviewed strategy artifact is missing or its runtime is deferred.");

        var symbols = (request.AllowedSymbols ?? [])
            .Where(symbol => !string.IsNullOrWhiteSpace(symbol))
            .Select(symbol => symbol.Trim().ToUpperInvariant()).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        if (symbols.Length == 0 || symbols.Any(symbol => !artifact.Universe.Contains(symbol, StringComparer.OrdinalIgnoreCase)))
            return (null, "Authorize at least one symbol from the retained strategy universe.");

        var grant = new StrategyLiveAuthorization(account, gateway.GatewayId, Sha256Digest.ComputeUtf8(brokerScope), symbols,
            request.MaxOrderNotional, "USD", request.ExpiresAt.ToUniversalTime())
        {
            MaxGrossExposure = request.MaxGrossExposure,
            MaxRunLoss = request.MaxRunLoss
        };
        return (grant, null);
    }

    public async Task<StrategyLiveAuthorizationStatus> CheckRunAsync(StrategyRunEntry run, CancellationToken ct)
    {
        var promotion = await FindPromotionAsync(run.RunId, ct).ConfigureAwait(false);
        return await EvaluateAsync(run, promotion, ct).ConfigureAwait(false);
    }

    public async Task<LiveStrategyOrderAuthorizationLease> AcquireAsync(
        string runId, string? strategyArtifactId, Guid? fundAccountId, string symbol, Func<decimal?> measureUsdNotional,
        CancellationToken ct, LiveStrategyOrderTerms? terms = null)
    {
        var authorityLock = await LockAsync(runId, ct).ConfigureAwait(false);
        try
        {
            var run = await runs.GetRunByIdAsync(runId, ct).ConfigureAwait(false);
            var promotion = await FindPromotionAsync(runId, ct).ConfigureAwait(false);
            var status = await EvaluateAsync(run, promotion, ct).ConfigureAwait(false);
            var grant = promotion?.LiveAuthorization;
            if (grant is null || status.State != "Active")
            {
                if (grant is not null && DescribeDrift(run, promotion!, grant, status) is { } drift)
                    SignalDrift(runId, drift);
                return new(status.Reason, authorityLock);
            }
            if (run!.TerminalStatus == Meridian.Contracts.Workstation.StrategyRunStatus.Paused ||
                run.FundAccountId != fundAccountId)
                return new("The order differs from the active run's retained account or strategy artifact.", authorityLock);
            if (!string.Equals(run.StrategyArtifactId, strategyArtifactId, StringComparison.Ordinal))
            {
                // The session is executing an artifact other than the one the grant authorized.
                SignalDrift(runId,
                    $"The run is executing strategy artifact {strategyArtifactId ?? "(none)"}, not the authorized artifact {promotion!.StrategyArtifactId}.");
                return new("The order differs from the active run's retained account or strategy artifact.", authorityLock);
            }
            if (!grant.AllowedSymbols.Contains(symbol, StringComparer.OrdinalIgnoreCase))
                return new("The symbol is outside the live strategy authorization.", authorityLock);
            var usdNotional = measureUsdNotional();
            if (usdNotional is not > 0m || usdNotional > grant.MaxOrderNotional)
                return new("The order exceeds the live strategy authorization's per-order notional ceiling.", authorityLock);
            if (clock.GetUtcNow() >= grant.ExpiresAt)
            {
                SignalDrift(runId, ExpiredDrift(grant));
                return new("The live strategy authorization has expired.", authorityLock);
            }
            // The run's own book, read once under the run's authority lock for both checks. A run
            // without one is given the holdings it observes, which only tell its reductions apart.
            if (grant.MaxRunLoss is not null || grant.MaxGrossExposure is not null)
            {
                var source = Volatile.Read(ref _runExposure);
                var exposure = source?.CaptureRunExposure(runId);
                var reductionBasis = exposure is null ? source?.CaptureRunReductionBasis(runId) : null;
                // Without a limit the grant is unchanged; with one, a result that cannot be
                // measured refuses an opening order.
                if (grant.MaxRunLoss is { } lossLimit &&
                    StrategyRunLossLimit.Evaluate(lossLimit, exposure, symbol, terms?.Side, terms?.Quantity ?? 0m, terms?.OrderId,
                        terms?.MarkUsdPrice, terms?.MarkUsdPriceForSide, reductionBasis) is { } lossRefusal)
                    return new(lossRefusal.Reason, authorityLock, lossRefusal.Code);
                // Without a budget the grant is unchanged; with one, an exposure that cannot be
                // measured refuses an opening order.
                if (grant.MaxGrossExposure is { } budget &&
                    StrategyRunCapitalBudget.Evaluate(budget, exposure, symbol, terms?.Side, terms?.Quantity ?? 0m, terms?.OrderId,
                        usdNotional.Value, terms?.MarkUsdPrice, reductionBasis) is { } refusal)
                    return new(refusal.Reason, authorityLock, refusal.Code);
            }

            return new(null, authorityLock);
        }
        catch
        {
            await authorityLock.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<StrategyLiveAuthorizationStatus> DescribeAsync(StrategyPromotionRecord promotion, CancellationToken ct)
    {
        var run = promotion.TargetRunId is { } id ? await runs.GetRunByIdAsync(id, ct).ConfigureAwait(false) : null;
        return await EvaluateAsync(run, promotion, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Revokes the live authorization granted to <paramref name="run"/> (or to the approved run it
    /// recovers), with <paramref name="reason"/> retained on the revocation. Returns null when no
    /// live authorization was granted to it; an earlier revocation is returned unchanged.
    /// </summary>
    public async Task<StrategyLiveAuthorizationRevocation?> RevokeForRunAsync(
        StrategyRunEntry run, string actor, string reason, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(run);
        foreach (var runId in new[] { run.RunId, run.CorrelationId }.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal))
        {
            if (await FindPromotionAsync(runId!, ct).ConfigureAwait(false) is { LiveAuthorization: not null } promotion)
                return await RevokeAsync(promotion, actor, reason, ct).ConfigureAwait(false);
        }
        return null;
    }

    internal async Task<StrategyLiveAuthorizationRevocation> RevokeAsync(
        StrategyPromotionRecord promotion, string actor, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var runId = promotion.TargetRunId!;
        await using var authorityLock = await LockAsync(runId, ct).ConfigureAwait(false);
        if (await ReadRevocationAsync(promotion, ct).ConfigureAwait(false) is { } previous)
            return previous;

        var receipt = new StrategyLiveAuthorizationRevocation(promotion.PromotionId, actor, reason.Trim(), clock.GetUtcNow());
        var payload = JsonSerializer.Serialize(receipt, StrategyLiveAuthorizationJsonContext.Default.StrategyLiveAuthorizationRevocation);
        await AtomicFileWriter.WriteAsync(RevocationPath(runId), payload, ct).ConfigureAwait(false);
        return receipt;
    }

    internal async Task<StrategyLiveAuthorizationStatus?> GetWithdrawalAsync(StrategyPromotionRecord promotion, CancellationToken ct)
    {
        if (promotion.LiveAuthorization is not { } grant)
            return null;
        if (await ReadRevocationAsync(promotion, ct).ConfigureAwait(false) is not null)
            return new("Revoked", "The live strategy authorization has been revoked.");
        return clock.GetUtcNow() >= grant.ExpiresAt
            ? new("Expired", "The live strategy authorization has expired.")
            : null;
    }

    private async Task<StrategyLiveAuthorizationStatus> EvaluateAsync(
        StrategyRunEntry? run, StrategyPromotionRecord? promotion, CancellationToken ct)
    {
        if (promotion?.LiveAuthorization is not { } grant)
            return new("Blocked", "No live authorization is recorded for the promoted run.");
        if (await GetWithdrawalAsync(promotion, ct).ConfigureAwait(false) is { } withdrawal)
            return withdrawal;
        if (await ReadRetirementAsync(promotion.TargetRunId, run?.RunId, ct).ConfigureAwait(false) is { } retirement)
            return retirement;
        if (run is not { RunType: RunType.Live, EndedAt: null, StrategyArtifactId: { } artifactId } ||
            run.FundAccountId != grant.FundAccountId ||
            !string.Equals(run.AuditReference, promotion.AuditReference, StringComparison.Ordinal) ||
            !string.Equals(run.ParentRunId, promotion.SourceRunId, StringComparison.Ordinal) ||
            !string.Equals(artifactId, promotion.StrategyArtifactId, StringComparison.Ordinal) ||
            await artifacts.GetAsync(artifactId, ct).ConfigureAwait(false) is not { } artifact ||
            !string.Equals(artifact.StrategyId, run.StrategyId, StringComparison.Ordinal))
            return new("Blocked", "The live authorization no longer matches the retained run and strategy artifact.");
        if (!await accountIsCurrent(grant.FundAccountId, ct).ConfigureAwait(false) ||
            !string.Equals(gateway?.GatewayId, grant.GatewayId, StringComparison.OrdinalIgnoreCase) ||
            gateway is not IBrokerageConnectionState { ScopeIdentity: { } brokerScope } ||
            !string.Equals(Sha256Digest.ComputeUtf8(brokerScope), grant.BrokerScope, StringComparison.Ordinal))
            return new("Blocked", "The verified broker account differs from the live authorization.");

        return clock.GetUtcNow() >= grant.ExpiresAt
            ? new("Expired", "The live strategy authorization has expired.")
            : new("Active", null);
    }

    /// <summary>
    /// Why a refused live run's authority has drifted rather than merely being refused: its grant
    /// expired, or it no longer runs the authorized artifact. Null for every other refusal, and for
    /// a run that is no longer open or is already paused.
    /// </summary>
    private static string? DescribeDrift(
        StrategyRunEntry? run, StrategyPromotionRecord promotion, StrategyLiveAuthorization grant, StrategyLiveAuthorizationStatus status)
    {
        if (run is not { RunType: RunType.Live, EndedAt: null } ||
            run.TerminalStatus == Meridian.Contracts.Workstation.StrategyRunStatus.Paused)
            return null;
        if (status.State == "Expired")
            return ExpiredDrift(grant);
        return status.State == "Blocked" && !string.Equals(run.StrategyArtifactId, promotion.StrategyArtifactId, StringComparison.Ordinal)
            ? $"The run's strategy artifact {run.StrategyArtifactId ?? "(none)"} is not the authorized artifact {promotion.StrategyArtifactId}."
            : null;
    }

    private static string ExpiredDrift(StrategyLiveAuthorization grant) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"The live strategy authorization expired at {grant.ExpiresAt:u}.");

    private void SignalDrift(string runId, string reason)
    {
        if (Volatile.Read(ref _authorityDrift) is not { } handler)
            return;
        try
        {
            handler(runId, reason);
        }
        catch (Exception)
        {
            // The order is refused either way; a failed pause request must not change that.
        }
    }

    /// <summary>
    /// Revoked when a post-mortem marks the run retired. Like a revocation record, the marker fails
    /// closed: while any retirement line cannot be read, retirement of the run cannot be ruled out
    /// and its authorization is blocked until the retirement store is restored.
    /// </summary>
    private async Task<StrategyLiveAuthorizationStatus?> ReadRetirementAsync(string? targetRunId, string? runId, CancellationToken ct)
    {
        if (retirements is null)
            return null;
        var load = await retirements.LoadAsync(ct).ConfigureAwait(false);
        if (load.PostMortems.Any(postMortem =>
                string.Equals(postMortem.RunId, targetRunId, StringComparison.Ordinal) ||
                string.Equals(postMortem.RunId, runId, StringComparison.Ordinal)))
            return new("Revoked", "The run was retired, so its live strategy authorization is withdrawn.");
        return load.UnreadableLines > 0
            ? new("Blocked", StrategyRetirementMarker.UnverifiableReason(load.UnreadableLines))
            : null;
    }

    private async Task<StrategyPromotionRecord?> FindPromotionAsync(string runId, CancellationToken ct) =>
        (await promotions.LoadAllAsync(ct).ConfigureAwait(false)).LastOrDefault(record =>
            record.TargetRunType == RunType.Live && record.Decision == PromotionDecisionKinds.Approved &&
            string.Equals(record.TargetRunId, runId, StringComparison.Ordinal));

    private async Task<StrategyLiveAuthorizationRevocation?> ReadRevocationAsync(StrategyPromotionRecord promotion, CancellationToken ct)
    {
        // An inaccessible or malformed record must never be interpreted as lack of revocation.
        string payload;
        try
        {
            payload = await File.ReadAllTextAsync(RevocationPath(promotion.TargetRunId!), ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }

        var receipt = JsonSerializer.Deserialize(payload, StrategyLiveAuthorizationJsonContext.Default.StrategyLiveAuthorizationRevocation);
        if (receipt is null || receipt.AuthorizationId != promotion.PromotionId ||
            string.IsNullOrWhiteSpace(receipt.Actor) || string.IsNullOrWhiteSpace(receipt.Reason))
            throw new InvalidDataException("The live authorization revocation could not be verified.");
        return receipt;
    }

    private Task<FileStream> LockAsync(string runId, CancellationToken ct) =>
        JsonlPromotionRecordStore.AcquireAuthorityLockAsync(RevocationPath(runId) + ".lock", ct);

    private string RevocationPath(string runId) => Path.Combine(_directory, Sha256Digest.ComputeUtf8(runId) + ".json");
}
