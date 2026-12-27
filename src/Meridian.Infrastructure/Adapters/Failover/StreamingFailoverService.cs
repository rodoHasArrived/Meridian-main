using System.Collections.Concurrent;
using Meridian.Core.Config;
using Meridian.Core.Logging;
using Meridian.Core.Monitoring;
using Meridian.Infrastructure.Adapters.Core;
using Meridian.Infrastructure.Contracts;
using Serilog;

namespace Meridian.Infrastructure.Adapters.Failover;

/// <summary>
/// Orchestrates automatic failover between streaming market data providers.
/// Monitors provider health via <see cref="IConnectionHealthMonitor"/>, evaluates
/// configured <see cref="FailoverRuleConfig"/> rules, and triggers switchover
/// when consecutive failures exceed the threshold.
/// </summary>
/// <remarks>
/// Implements ADR-001 provider abstraction with runtime failover coordination
/// that was previously missing for streaming providers.
/// </remarks>
[ImplementsAdr("ADR-001", "Runtime streaming provider failover orchestration")]
[ImplementsAdr("ADR-004", "All async methods support CancellationToken")]
public sealed partial class StreamingFailoverService : IDisposable
{
    private readonly ILogger _log = LoggingSetup.ForContext<StreamingFailoverService>();
    private readonly ConcurrentDictionary<string, ProviderHealthState> _providerHealth = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FailoverRuleState> _ruleStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Action<FailoverTransitionRequest>> _transitionHandlers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<Guid, FailoverTransitionRequest> _pendingTransitions = new();
    private readonly ConcurrentDictionary<string, Func<string, StreamingTransportLiveness>> _transportProbes =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly IConnectionHealthMonitor _healthMonitor;
    private readonly object _failoverGate = new();
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly ConcurrentDictionary<string, byte> _disabledProviders = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _returningPrimaries = new(StringComparer.Ordinal);
    private Timer? _evaluationTimer;
    private int _evaluationIntervalSeconds;
    private volatile bool _isDisposed;

    /// <summary>
    /// Raised when a failover is triggered, providing the rule ID, the failed provider, and the new active provider.
    /// </summary>
    public event Action<FailoverTriggeredEvent>? OnFailoverTriggered;

    /// <summary>
    /// Raised when a provider recovers and becomes the active provider again.
    /// </summary>
    public event Action<FailoverRecoveredEvent>? OnFailoverRecovered;

    /// <summary>Raised with the normalized provider ID when a provider is excluded from failover.</summary>
    internal event Action<string>? ProviderExcluded;

    public StreamingFailoverService(IConnectionHealthMonitor healthMonitor)
    {
        _healthMonitor = healthMonitor ?? throw new ArgumentNullException(nameof(healthMonitor));

        _healthMonitor.OnConnectionLost += HandleConnectionLost;
        _healthMonitor.OnConnectionRecovered += HandleConnectionRecovered;
        _healthMonitor.OnHeartbeatMissed += HandleHeartbeatMissed;
    }

    /// <summary>
    /// Starts periodic health evaluation based on the configured interval.
    /// </summary>
    public void Start(
        DataSourcesConfig config,
        IReadOnlyDictionary<string, string>? initialActiveProviderIds = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!config.EnableFailover)
        {
            _log.Information("Streaming failover is disabled in configuration");
            return;
        }

        var rules = config.FailoverRules ?? Array.Empty<FailoverRuleConfig>();
        if (rules.Length == 0)
        {
            _log.Information("No failover rules configured; streaming failover will not activate");
            return;
        }

        var requestedInitialProviders = initialActiveProviderIds?.ToDictionary(
            static entry => entry.Key,
            static entry => entry.Value,
            StringComparer.OrdinalIgnoreCase);
        if (requestedInitialProviders is not null)
        {
            foreach (var ruleId in requestedInitialProviders.Keys)
            {
                if (!rules.Any(rule => string.Equals(rule.Id, ruleId, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new ArgumentException(
                        $"Initial active provider was supplied for unknown failover rule '{ruleId}'.",
                        nameof(initialActiveProviderIds));
                }
            }
        }

        foreach (var rule in rules)
        {
            var initialProviderId = rule.PrimaryProviderId;
            if (requestedInitialProviders?.TryGetValue(rule.Id, out var requestedProviderId) == true)
            {
                var configuredProviderIds = new[] { rule.PrimaryProviderId }
                    .Concat(rule.BackupProviderIds);
                if (!configuredProviderIds.Any(providerId =>
                        ProviderIdentity.EqualsId(providerId, requestedProviderId)))
                {
                    throw new ArgumentException(
                        $"Initial active provider '{requestedProviderId}' is not configured for failover rule '{rule.Id}'.",
                        nameof(initialActiveProviderIds));
                }

                initialProviderId = requestedProviderId;
            }

            _ruleStates[rule.Id] = new FailoverRuleState(rule, initialProviderId);
            _log.Information("Loaded failover rule {RuleId}: primary={Primary}, backups=[{Backups}], threshold={Threshold}",
                rule.Id, rule.PrimaryProviderId, string.Join(", ", rule.BackupProviderIds), rule.FailoverThreshold);
        }

        _evaluationIntervalSeconds = Math.Max(config.HealthCheckIntervalSeconds, 1);
        var interval = TimeSpan.FromSeconds(_evaluationIntervalSeconds);
        _evaluationTimer = new Timer(OnEvaluationTimer, null, interval, interval);

        _log.Information("Streaming failover started with {RuleCount} rules, evaluation interval {Interval}s",
            rules.Length, config.HealthCheckIntervalSeconds);
    }

    /// <summary>
    /// Registers a provider for health tracking.
    /// </summary>
    public void RegisterProvider(string providerId)
    {
        var key = ProviderIdentity.NormalizeId(providerId);
        _providerHealth.GetOrAdd(key, _ => new ProviderHealthState(key));
        _healthMonitor.RegisterConnection(key, key);
        _log.Debug("Registered provider {ProviderId} for failover monitoring", key);
    }

    /// <summary>
    /// Registers the runtime that can execute provider switches for a rule. Rule state is committed
    /// only after that runtime confirms the connection and subscription hand-off completed.
    /// </summary>
    public IDisposable RegisterTransitionHandler(
        string ruleId,
        Action<FailoverTransitionRequest> handler)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentNullException.ThrowIfNull(handler);

        lock (_failoverGate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);

            if (!_transitionHandlers.TryAdd(ruleId, handler))
            {
                throw new InvalidOperationException(
                    $"A streaming failover transition handler is already registered for rule '{ruleId}'.");
            }
        }

        return new TransitionHandlerRegistration(_transitionHandlers, ruleId, handler);
    }

    /// <summary>
    /// Returns whether a live runtime is registered to execute transitions for the rule.
    /// </summary>
    public bool HasLiveTransitionHandler(string ruleId)
    {
        if (string.IsNullOrWhiteSpace(ruleId))
            return false;

        lock (_failoverGate)
            return !_isDisposed && _transitionHandlers.ContainsKey(ruleId);
    }

    /// <summary>
    /// Registers the runtime's view of its current transport for a rule. The health monitor only
    /// infers liveness from recorded activity, so a quiet feed looks identical to a dead one;
    /// the probe lets inferred silence be checked against the connection that actually exists.
    /// </summary>
    internal IDisposable RegisterTransportProbe(
        string ruleId,
        Func<string, StreamingTransportLiveness> probe)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentNullException.ThrowIfNull(probe);
        ObjectDisposedException.ThrowIf(_isDisposed, this);

        if (!_transportProbes.TryAdd(ruleId, probe))
        {
            throw new InvalidOperationException(
                $"A streaming transport probe is already registered for rule '{ruleId}'.");
        }

        return new TransportProbeRegistration(_transportProbes, ruleId, probe);
    }

    /// <summary>
    /// Records transport-level liveness for a provider's current connection. This keeps the
    /// connection's inactivity window open without counting as a successful operation, so a quiet
    /// but connected feed stays healthy and recovery evidence is not inflated by heartbeats.
    /// </summary>
    public void RecordHeartbeat(string providerId)
    {
        if (_isDisposed)
            return;

        var key = ProviderIdentity.NormalizeId(providerId);

        // A provider that sat on standby long enough is marked lost by the monitor, and a
        // heartbeat alone does not reverse that. Re-registering (a no-op while it is still
        // monitored) restores timeout-based monitoring once its transport is live again.
        if (_providerHealth.ContainsKey(key))
            _healthMonitor.RegisterConnection(key, key);

        _healthMonitor.RecordHeartbeat(key);
    }

    /// <summary>
    /// Records a successful operation for a provider (resets failure counter, increments success counter).
    /// </summary>
    public void RecordSuccess(string providerId)
    {
        var key = ProviderIdentity.NormalizeId(providerId);
        if (_providerHealth.TryGetValue(key, out var state))
        {
            state.RecordSuccess();
        }
        _healthMonitor.RecordDataReceived(key);

        EvaluateHealth(null);
    }

    /// <summary>
    /// Records a failure for a provider.
    /// </summary>
    public void RecordFailure(string providerId, string reason)
    {
        var key = ProviderIdentity.NormalizeId(providerId);
        if (_providerHealth.TryGetValue(key, out var state))
        {
            state.RecordFailure(reason);
            _log.Warning("Provider {ProviderId} failure recorded: {Reason} (consecutive: {Count})",
                key, reason, state.ConsecutiveFailures);
        }

        EvaluateHealth(null);
    }

    /// <summary>
    /// Records latency for a provider. If latency exceeds the configured threshold for any rule,
    /// it counts as a failure for that rule.
    /// </summary>
    public void RecordLatency(string providerId, double latencyMs)
    {
        var key = ProviderIdentity.NormalizeId(providerId);
        if (_providerHealth.TryGetValue(key, out var state))
        {
            state.RecordLatency(latencyMs);
        }

        EvaluateHealth(null);
    }

    /// <summary>
    /// Forces failover for a specific rule to a target provider.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the transition was handed to the live runtime. Use
    /// <see cref="ForceFailoverAsync"/> to await the committed outcome.
    /// </returns>
    public bool ForceFailover(string ruleId, string targetProviderId)
    {
        FailoverTransitionRequest transition;
        if (_isDisposed)
            return false;

        if (!_ruleStates.TryGetValue(ruleId, out var ruleState))
        {
            _log.Warning("Force failover requested for unknown rule {RuleId}", ruleId);
            return false;
        }

        lock (_failoverGate)
        {
            if (_isDisposed)
                return false;

            var allProviderIds = new[] { ruleState.Rule.PrimaryProviderId }
                .Concat(ruleState.Rule.BackupProviderIds);

            var targetKey = ProviderIdentity.NormalizeId(targetProviderId);
            if (!allProviderIds.Any(id => ProviderIdentity.EqualsId(id, targetKey)))
            {
                _log.Warning("Target provider {TargetProviderId} is not in rule {RuleId} provider list",
                    targetKey, ruleId);
                return false;
            }

            var previousProviderId = ruleState.CurrentActiveProviderId;
            if (ProviderIdentity.EqualsId(previousProviderId, targetKey) || ruleState.HasPendingTransition)
                return false;
            if (!_transitionHandlers.ContainsKey(ruleId))
                return false;

            transition = CreateTransitionLocked(
                ruleState,
                previousProviderId,
                targetKey,
                isRecovery: ProviderIdentity.EqualsId(targetKey, ruleState.Rule.PrimaryProviderId),
                reason: "Manual force failover",
                cancellationToken: CancellationToken.None,
                reevaluateOnRejection: false);
        }

        return DispatchTransition(transition);
    }

    /// <summary>
    /// Forces a failover and waits until the registered runtime either commits or rejects the
    /// provider hand-off. A <see langword="false"/> result never changes the active provider.
    /// </summary>
    public async Task<bool> ForceFailoverAsync(
        string ruleId,
        string targetProviderId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (_isDisposed)
            return false;

        FailoverTransitionRequest transition;
        if (!_ruleStates.TryGetValue(ruleId, out var ruleState))
            return false;

        lock (_failoverGate)
        {
            if (_isDisposed)
                return false;

            var targetKey = ProviderIdentity.NormalizeId(targetProviderId);
            var allProviderIds = new[] { ruleState.Rule.PrimaryProviderId }
                .Concat(ruleState.Rule.BackupProviderIds);
            if (!allProviderIds.Any(id => ProviderIdentity.EqualsId(id, targetKey)) ||
                ProviderIdentity.EqualsId(ruleState.CurrentActiveProviderId, targetKey) ||
                ruleState.HasPendingTransition ||
                !_transitionHandlers.ContainsKey(ruleId))
            {
                return false;
            }

            transition = CreateTransitionLocked(
                ruleState,
                ruleState.CurrentActiveProviderId,
                targetKey,
                isRecovery: ProviderIdentity.EqualsId(targetKey, ruleState.Rule.PrimaryProviderId),
                reason: "Manual force failover",
                cancellationToken: ct,
                reevaluateOnRejection: false);
        }

        if (!DispatchTransition(transition))
            return false;

        try
        {
            return await transition.Completion.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            transition.TryCancel("The provider transition request was cancelled.");
            throw;
        }
    }

    /// <summary>
    /// Records an active-provider connection failure and performs an immediate, coordinator-owned
    /// hand-off to the next configured healthy provider. Each candidate transition remains
    /// two-phase: the coordinator commits its active provider only after the runtime confirms the
    /// connection and subscription hand-off.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the rule has a working provider: another one took over, or the failed
    /// provider's own transport came back while a candidate was being tried.
    /// </returns>
    public async Task<bool> FailoverAfterConnectionFailureAsync(
        string ruleId,
        string failedProviderId,
        string reason,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(failedProviderId);
        ct.ThrowIfCancellationRequested();

        var tried = new HashSet<string>(StringComparer.Ordinal);
        var failedProviderKey = ProviderIdentity.NormalizeId(failedProviderId);
        if (_providerHealth.TryGetValue(failedProviderKey, out var failedHealth))
        {
            failedHealth.RecordFailure(reason);
            _log.Warning(
                "Provider {ProviderId} connection failure recorded: {Reason} (consecutive: {Count})",
                failedProviderKey,
                reason,
                failedHealth.ConsecutiveFailures);
        }

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            FailoverTransitionRequest transition;
            var dispatch = false;
            lock (_failoverGate)
            {
                if (_isDisposed || !_ruleStates.TryGetValue(ruleId, out var ruleState))
                    return false;

                if (!ProviderIdentity.EqualsId(ruleState.CurrentActiveProviderId, failedProviderKey))
                    return true;
                if (!_transitionHandlers.ContainsKey(ruleId))
                    return false;

                if (ruleState.PendingTransitionId is { } pendingTransitionId &&
                    _pendingTransitions.TryGetValue(pendingTransitionId, out var pendingTransition))
                {
                    transition = pendingTransition;
                }
                else if (IsTransportLive(ruleId, failedProviderKey))
                {
                    // It reconnected while a candidate was being tried. The failure recorded for it may
                    // be newer than its restoration, so the stale failures are cleared here as well.
                    RecordTransportRestored(ruleId, failedProviderKey);
                    _log.Information(
                        "Provider {ProviderId} reconnected before a backup took over on rule {RuleId}; no failover needed",
                        failedProviderKey,
                        ruleId);
                    return true;
                }
                else
                {
                    var nextProvider = FindNextHealthyProvider(
                        ruleState.Rule,
                        failedProviderKey,
                        includePrimary: false,
                        exclude: tried);
                    if (nextProvider is null)
                    {
                        RequestFailoverWhenCandidateReturns(ruleState.Rule, failedProviderKey);
                        return false;
                    }

                    tried.Add(nextProvider);

                    transition = CreateTransitionLocked(
                        ruleState,
                        failedProviderKey,
                        nextProvider,
                        isRecovery: false,
                        reason,
                        ct,
                        reevaluateOnRejection: false);
                    dispatch = true;
                }
            }

            if (dispatch && !DispatchTransition(transition))
                return false;

            try
            {
                if (await transition.Completion.WaitAsync(ct).ConfigureAwait(false))
                    return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                transition.TryCancel("The provider connection failover request was cancelled.");
                throw;
            }

            // A rejected candidate is marked unavailable by CompleteTransition. Loop so the same
            // connection attempt can try the next configured provider without bypassing state.
        }
    }

    /// <summary>
    /// Applies a saved failover configuration to the running coordinator without a restart.
    /// </summary>
    /// <remarks>
    /// <para>Threshold, latency and health-check-interval edits take effect on the next evaluation and
    /// keep each rule's active provider, failover state and counters. A rule's provider list can change
    /// only to providers that already have a live client (registered with <see cref="RegisterProvider"/>)
    /// and must still contain the active provider.</para>
    /// <para>Adding a rule, removing a rule that a live runtime drives, or referencing a provider without
    /// a live client cannot be applied in-process; those rules are reported as deferred and keep their
    /// previous runtime behaviour until the host restarts.</para>
    /// </remarks>
    public IReadOnlyList<FailoverRuleApplyOutcome> ApplyConfiguration(DataSourcesConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var outcomes = new List<FailoverRuleApplyOutcome>();
        lock (_failoverGate)
        {
            ObjectDisposedException.ThrowIf(_isDisposed, this);
            var nextRules = config.FailoverRules ?? Array.Empty<FailoverRuleConfig>();
            var nextIds = new HashSet<string>(nextRules.Select(rule => rule.Id), StringComparer.OrdinalIgnoreCase);

            foreach (var rule in nextRules)
            {
                if (!_ruleStates.TryGetValue(rule.Id, out var state))
                {
                    outcomes.Add(FailoverRuleApplyOutcome.Defer(rule.Id,
                        "New failover rules take effect after a host restart."));
                    continue;
                }

                if (SameRule(state.Rule, rule))
                    continue;

                var providers = new[] { rule.PrimaryProviderId }.Concat(rule.BackupProviderIds ?? []).ToArray();
                var missing = providers.FirstOrDefault(id => !_providerHealth.ContainsKey(ProviderIdentity.NormalizeId(id)));
                if (missing is not null)
                {
                    outcomes.Add(FailoverRuleApplyOutcome.Defer(rule.Id,
                        $"Provider '{ProviderIdentity.NormalizeId(missing)}' has no live streaming client; restart the host to add it."));
                    continue;
                }

                if (!providers.Any(id => ProviderIdentity.EqualsId(id, state.CurrentActiveProviderId)))
                {
                    outcomes.Add(FailoverRuleApplyOutcome.Defer(rule.Id,
                        $"The active provider '{state.CurrentActiveProviderId}' was removed from the rule; restart the host or fail over first."));
                    continue;
                }

                if (state.HasPendingTransition)
                {
                    outcomes.Add(FailoverRuleApplyOutcome.Defer(rule.Id,
                        "A provider transition is in progress; save again once it completes or restart the host."));
                    continue;
                }

                state.ReplaceRule(rule);
                outcomes.Add(FailoverRuleApplyOutcome.Apply(rule.Id));
                _log.Information(
                    "Applied failover rule {RuleId} live: primary={Primary}, backups=[{Backups}], failoverThreshold={FailoverThreshold}, recoveryThreshold={RecoveryThreshold}, maxLatencyMs={MaxLatencyMs}",
                    rule.Id, rule.PrimaryProviderId, string.Join(", ", rule.BackupProviderIds ?? []),
                    rule.FailoverThreshold, rule.RecoveryThreshold, rule.MaxLatencyMs);
            }

            foreach (var ruleId in _ruleStates.Keys.Where(id => !nextIds.Contains(id)).ToArray())
            {
                if (_transitionHandlers.ContainsKey(ruleId))
                {
                    outcomes.Add(FailoverRuleApplyOutcome.Defer(ruleId,
                        "This rule drives the live streaming client; removing it takes effect after a host restart."));
                    continue;
                }

                _ruleStates.TryRemove(ruleId, out _);
                outcomes.Add(FailoverRuleApplyOutcome.Apply(ruleId));
                _log.Information("Removed failover rule {RuleId} live", ruleId);
            }

            var intervalSeconds = Math.Max(config.HealthCheckIntervalSeconds, 1);
            if (_evaluationTimer is not null && intervalSeconds != _evaluationIntervalSeconds)
            {
                var interval = TimeSpan.FromSeconds(intervalSeconds);
                _evaluationTimer.Change(interval, interval);
                _log.Information("Failover health-check interval changed live from {Previous}s to {Next}s",
                    _evaluationIntervalSeconds, intervalSeconds);
                _evaluationIntervalSeconds = intervalSeconds;
            }
        }

        EvaluateHealth(null);
        return outcomes;
    }

    private static bool SameRule(FailoverRuleConfig a, FailoverRuleConfig b)
        => a with { BackupProviderIds = Array.Empty<string>() } == b with { BackupProviderIds = Array.Empty<string>() }
            && (a.BackupProviderIds ?? []).SequenceEqual(b.BackupProviderIds ?? [], StringComparer.OrdinalIgnoreCase);

    /// <summary>Current health-evaluation interval in seconds (0 before <see cref="Start"/>).</summary>
    public int EvaluationIntervalSeconds
    {
        get { lock (_failoverGate) return _evaluationIntervalSeconds; }
    }

    /// <summary>
    /// Excludes a provider from (or re-includes it in) failover candidate selection and automatic
    /// recovery. Excluding the active provider does not switch away from it; call
    /// <see cref="MoveOffDisabledProviderAsync"/> for that.
    /// </summary>
    /// <returns><see langword="true"/> when the enabled state changed.</returns>
    public bool SetProviderEnabled(string providerId, bool enabled)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(providerId);
        var key = ProviderIdentity.NormalizeId(providerId);
        var changed = enabled
            ? _disabledProviders.TryRemove(key, out _)
            : _disabledProviders.TryAdd(key, 0);
        if (changed)
        {
            _log.Information("Streaming provider {ProviderId} {State} for failover", key,
                enabled ? "re-included" : "excluded");
            if (!enabled)
                ProviderExcluded?.Invoke(key);
        }

        return changed;
    }

    /// <summary>Whether a provider is currently eligible for failover selection.</summary>
    public bool IsProviderEnabled(string providerId)
        => !_disabledProviders.ContainsKey(ProviderIdentity.NormalizeId(providerId));

    /// <summary>
    /// When a rule's active provider has been disabled, hands the rule off to the next enabled, healthy
    /// provider through the normal two-phase transition so subscriptions move with it.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the active provider is enabled (nothing to do), <see langword="true"/>
    /// when the hand-off committed, and <see langword="false"/> when no enabled provider could take over.
    /// </returns>
    public async Task<bool?> MoveOffDisabledProviderAsync(string ruleId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ruleId);
        string? target;
        lock (_failoverGate)
        {
            if (_isDisposed || !_ruleStates.TryGetValue(ruleId, out var state))
                return false;
            if (IsProviderEnabled(state.CurrentActiveProviderId))
                return null;

            target = FindNextHealthyProvider(state.Rule, state.CurrentActiveProviderId, includePrimary: true);
        }

        if (target is null)
            return false;

        return await ForceFailoverAsync(ruleId, target, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the current active provider ID for a given rule.
    /// </summary>
    public string? GetActiveProviderId(string ruleId)
    {
        lock (_failoverGate)
            return _ruleStates.TryGetValue(ruleId, out var state) ? state.CurrentActiveProviderId : null;
    }

    /// <summary>
    /// Gets the current failover state for all rules.
    /// </summary>
    public IReadOnlyList<FailoverRuleSnapshot> GetRuleSnapshots()
    {
        lock (_failoverGate)
            return _ruleStates.Values.Select(s => s.GetSnapshot()).ToList();
    }

    /// <summary>
    /// Gets the health state for all registered providers.
    /// </summary>
    public IReadOnlyList<ProviderHealthSnapshot> GetProviderHealthSnapshots()
    {
        return _providerHealth.Values.Select(p => p.GetSnapshot()).ToList();
    }

    private void OnEvaluationTimer(object? state)
    {
        ObserveReturnedPrimaries();
        EvaluateHealth(state);
    }

    /// <summary>
    /// Counts one success per evaluation for a failed-over primary whose kept connection is up, so
    /// the rule's recovery threshold means that many consecutive evaluations with the feed back.
    /// Without this nothing ever records a success for a provider that is not active.
    /// </summary>
    internal void ObserveReturnedPrimaries()
    {
        if (_isDisposed)
            return;

        string[] primaries;
        lock (_failoverGate)
        {
            primaries = _ruleStates.Values
                .Where(static state => state.IsInFailoverState && !state.HasPendingTransition)
                .Select(static state => ProviderIdentity.NormalizeId(state.Rule.PrimaryProviderId))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        foreach (var primaryId in primaries)
        {
            if (!_providerHealth.TryGetValue(primaryId, out var health))
                continue;
            if (ProbeTransport(primaryId) == StreamingTransportLiveness.StandbyConnected)
            {
                _returningPrimaries[primaryId] = 0;
                health.RecordSuccess();
            }
            else if (_returningPrimaries.TryRemove(primaryId, out _))
            {
                // It came back and dropped again; the evidence has to start over.
                health.ResetSuccessStreak();
            }
        }
    }

    /// <summary>Whether <paramref name="providerId"/> is the primary of the given rule.</summary>
    internal bool IsPrimaryProvider(string ruleId, string providerId)
    {
        lock (_failoverGate)
            return _ruleStates.TryGetValue(ruleId, out var state) &&
                ProviderIdentity.EqualsId(state.Rule.PrimaryProviderId, providerId);
    }

    private void EvaluateHealth(object? state)
    {
        if (_isDisposed)
            return;

        try
        {
            List<FailoverTransitionRequest> transitions = [];
            lock (_failoverGate)
            {
                foreach (var kvp in _ruleStates)
                {
                    if (EvaluateRule(kvp.Value) is { } transition)
                        transitions.Add(transition);
                }
            }

            foreach (var transition in transitions)
                DispatchTransition(transition);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error during failover health evaluation");
        }
    }

    private FailoverTransitionRequest? EvaluateRule(FailoverRuleState ruleState)
    {
        if (ruleState.HasPendingTransition)
            return null;

        var rule = ruleState.Rule;
        var activeId = ruleState.CurrentActiveProviderId;

        // Check if the active provider is unhealthy
        if (_providerHealth.TryGetValue(activeId, out var activeHealth))
        {
            var failoverReason = $"Consecutive failures ({activeHealth.ConsecutiveFailures}) exceeded threshold ({rule.FailoverThreshold})";
            var shouldFailover = activeHealth.ConsecutiveFailures >= rule.FailoverThreshold;

            // Also check latency threshold if configured
            if (!shouldFailover && rule.MaxLatencyMs > 0 && activeHealth.AverageLatencyMs > rule.MaxLatencyMs)
            {
                _log.Warning("Provider {ProviderId} exceeds latency threshold: {Latency:F1}ms > {Max:F1}ms",
                    activeId, activeHealth.AverageLatencyMs, rule.MaxLatencyMs);
                failoverReason = $"Latency ({activeHealth.AverageLatencyMs:F1}ms) exceeded threshold ({rule.MaxLatencyMs:F1}ms)";
                shouldFailover = true;
            }

            if (shouldFailover)
            {
                // Try to failover to the next healthy backup
                var nextProvider = FindNextHealthyProvider(
                    rule,
                    activeId,
                    includePrimary: !ruleState.IsInFailoverState);
                if (nextProvider != null)
                {
                    var previousId = activeId;
                    _log.Warning("Automatic failover requested for rule {RuleId}: {From} -> {To} (failures: {Failures})",
                        rule.Id, previousId, nextProvider, activeHealth.ConsecutiveFailures);
                    return CreateTransitionLocked(
                        ruleState,
                        previousId,
                        nextProvider,
                        isRecovery: false,
                        reason: failoverReason,
                        cancellationToken: CancellationToken.None,
                        reevaluateOnRejection: true);
                }
                else if (ruleState.ReportExhausted())
                {
                    // Checked on every evaluation, so it is only logged when it starts.
                    _log.Error("All providers exhausted for rule {RuleId}; no healthy backup available", rule.Id);
                }
            }
        }

        // Check for recovery: if primary is not active and has recovered, switch back
        if (ruleState.IsInFailoverState && rule is { } r)
        {
            var primaryId = ProviderIdentity.NormalizeId(r.PrimaryProviderId);
            if (!_disabledProviders.ContainsKey(primaryId) &&
                _providerHealth.TryGetValue(primaryId, out var primaryHealth))
            {
                if (primaryHealth.ConsecutiveSuccesses >= r.RecoveryThreshold &&
                    IsLatencyWithinRule(primaryHealth, r))
                {
                    var previousId = ruleState.CurrentActiveProviderId;
                    _log.Information("Auto-recovery requested for rule {RuleId}: {From} -> {To} (primary recovered with {Successes} consecutive successes)",
                        r.Id, previousId, primaryId, primaryHealth.ConsecutiveSuccesses);
                    return CreateTransitionLocked(
                        ruleState,
                        previousId,
                        primaryId,
                        isRecovery: true,
                        reason: "Primary provider met the configured recovery threshold.",
                        cancellationToken: CancellationToken.None,
                        reevaluateOnRejection: true);
                }
            }
        }

        return null;
    }

    private FailoverTransitionRequest CreateTransitionLocked(
        FailoverRuleState ruleState,
        string fromProviderId,
        string toProviderId,
        bool isRecovery,
        string reason,
        CancellationToken cancellationToken,
        bool reevaluateOnRejection)
    {
        var transitionId = Guid.NewGuid();
        var transition = new FailoverTransitionRequest(
            transitionId,
            ruleState.Rule.Id,
            fromProviderId,
            toProviderId,
            isRecovery,
            reason,
            cancellationToken,
            _shutdownCts.Token,
            reevaluateOnRejection,
            CompleteTransition);
        ruleState.MarkTransitionPending(transitionId);
        _pendingTransitions[transitionId] = transition;
        return transition;
    }

    private bool DispatchTransition(FailoverTransitionRequest transition)
    {
        if (_isDisposed)
        {
            transition.TryCancel("Streaming failover service is shutting down.");
            return false;
        }

        if (!_transitionHandlers.TryGetValue(transition.RuleId, out var handler))
        {
            transition.TryCancel(
                $"No live streaming provider runtime is registered for failover rule '{transition.RuleId}'.");
            return false;
        }

        try
        {
            handler(transition);
            // Dispatch acceptance and transition outcome are intentionally distinct. A provider
            // can reject synchronously (for example, an immediate connection failure); callers
            // awaiting the ticket must still observe that rejection and, where applicable, try
            // the next candidate.
            return true;
        }
        catch (Exception ex)
        {
            _log.Error(
                ex,
                "Streaming failover transition handler failed synchronously for rule {RuleId}",
                transition.RuleId);
            transition.TryReject("The provider transition handler failed.");
            return false;
        }
    }

    private bool CompleteTransition(
        FailoverTransitionRequest transition,
        bool succeeded,
        string? rejectionReason,
        Action? commitRuntimeState)
    {
        FailoverTriggeredEvent? triggered = null;
        FailoverRecoveredEvent? recovered = null;
        var reevaluate = false;

        lock (_failoverGate)
        {
            if (!_ruleStates.TryGetValue(transition.RuleId, out var ruleState) ||
                !ruleState.IsPendingTransition(transition.TransitionId))
            {
                return false;
            }

            if (_isDisposed || transition.CancellationToken.IsCancellationRequested)
            {
                _pendingTransitions.TryRemove(transition.TransitionId, out _);
                ruleState.ClearPendingTransition();
                return false;
            }

            if (succeeded && commitRuntimeState is not null)
            {
                try
                {
                    // The runtime supplies a non-blocking local state swap. Executing it while the
                    // coordinator gate is held makes local and coordinator commit indivisible with
                    // respect to shutdown and competing transition requests.
                    commitRuntimeState();
                }
                catch (Exception ex)
                {
                    _log.Error(
                        ex,
                        "Streaming failover runtime commit failed for rule {RuleId}: {From} -> {To}",
                        transition.RuleId,
                        transition.FromProviderId,
                        transition.ToProviderId);
                    succeeded = false;
                    rejectionReason = "The provider runtime could not commit the prepared hand-off.";
                }
            }

            _pendingTransitions.TryRemove(transition.TransitionId, out _);
            ruleState.ClearPendingTransition();

            if (!succeeded)
            {
                var rejectedProviderId = ProviderIdentity.NormalizeId(transition.ToProviderId);
                var rejectedHealth = _providerHealth.GetOrAdd(
                    rejectedProviderId,
                    static providerId => new ProviderHealthState(providerId));
                rejectedHealth.MarkUnavailable(
                    rejectionReason ?? "Provider transition was rejected.",
                    ruleState.Rule.FailoverThreshold);

                _log.Warning(
                    "Streaming failover transition rejected for rule {RuleId}: {From} -> {To}. {Reason}",
                    transition.RuleId,
                    transition.FromProviderId,
                    transition.ToProviderId,
                    rejectionReason);
                reevaluate = transition.ReevaluateOnRejection;
            }
            else
            {
                if (!transition.IsRecovery)
                {
                    var primaryProviderId = ProviderIdentity.NormalizeId(
                        ruleState.Rule.PrimaryProviderId);
                    if (_providerHealth.TryGetValue(primaryProviderId, out var primaryHealth))
                    {
                        // Recovery evidence is epoch-scoped. Successes observed before entering
                        // failover cannot justify an immediate switch back to the primary.
                        primaryHealth.ResetSuccessStreak();
                    }
                }

                ruleState.ClearExhausted();
                ruleState.SwitchTo(transition.ToProviderId);
                ruleState.MarkFailoverState(!transition.IsRecovery);

                if (transition.IsRecovery)
                {
                    recovered = new FailoverRecoveredEvent(
                        transition.RuleId,
                        transition.FromProviderId,
                        transition.ToProviderId,
                        DateTimeOffset.UtcNow);
                }
                else
                {
                    triggered = new FailoverTriggeredEvent(
                        transition.RuleId,
                        transition.FromProviderId,
                        transition.ToProviderId,
                        transition.Reason,
                        DateTimeOffset.UtcNow);
                }
            }
        }

        if (triggered is { } failover)
            RaiseFailoverTriggered(failover);
        if (recovered is { } recovery)
            RaiseFailoverRecovered(recovery);
        if (reevaluate)
            EvaluateHealth(null);

        return succeeded;
    }

    private string? FindNextHealthyProvider(
        FailoverRuleConfig rule,
        string currentActiveId,
        bool includePrimary,
        IReadOnlySet<string>? exclude = null)
    {
        var currentActiveKey = ProviderIdentity.NormalizeId(currentActiveId);

        // Build the ordered list: primary first, then backups in order
        var allProviders = new[] { rule.PrimaryProviderId }
            .Concat(rule.BackupProviderIds)
            .Select(ProviderIdentity.NormalizeId)
            .Where(id => !string.Equals(id, currentActiveKey, StringComparison.Ordinal))
            .Where(id => includePrimary || !ProviderIdentity.EqualsId(id, rule.PrimaryProviderId))
            .Where(id => !_disabledProviders.ContainsKey(id) && exclude?.Contains(id) != true);

        foreach (var providerId in allProviders)
        {
            if (_providerHealth.TryGetValue(providerId, out var health))
            {
                if (IsUsableCandidate(health, rule) &&
                    IsLatencyWithinRule(health, rule))
                {
                    return providerId;
                }
            }
            else
            {
                // Provider not tracked yet — assume healthy (it hasn't failed yet)
                return providerId;
            }
        }

        return null;
    }

    private static bool IsLatencyWithinRule(ProviderHealthState health, FailoverRuleConfig rule)
        => rule.MaxLatencyMs <= 0 ||
            health.AverageLatencyMs <= 0 ||
            health.AverageLatencyMs <= rule.MaxLatencyMs;

    private void HandleConnectionLost(ConnectionLostEvent evt)
    {
        switch (ProbeTransport(evt.ConnectionId))
        {
            case StreamingTransportLiveness.Live:
                // The monitor inferred the loss from silence, but the transport is still up.
                // Re-registering restores the monitored connection without raising a recovery.
                _healthMonitor.RegisterConnection(evt.ConnectionId, evt.ProviderName);
                _healthMonitor.RecordHeartbeat(evt.ConnectionId);
                return;
            case StreamingTransportLiveness.NotCurrent:
            case StreamingTransportLiveness.StandbyConnected:
                return;
        }

        RecordFailure(evt.ConnectionId, evt.Reason ?? "Connection lost");
    }

    private void HandleConnectionRecovered(ConnectionRecoveredEvent evt)
    {
        RecordSuccess(evt.ConnectionId);
    }

    private void HandleHeartbeatMissed(HeartbeatMissedEvent evt)
    {
        switch (ProbeTransport(evt.ConnectionId))
        {
            case StreamingTransportLiveness.Live:
                // Quiet but connected: the transport itself is the heartbeat.
                _healthMonitor.RecordHeartbeat(evt.ConnectionId);
                return;
            case StreamingTransportLiveness.NotCurrent:
            case StreamingTransportLiveness.StandbyConnected:
                // A standby (or superseded) provider has no transport to go quiet; its silence
                // must not consume the failure budget it needs to be a viable failover target.
                return;
        }

        if (evt.MissedCount >= 2)
        {
            RecordFailure(evt.ConnectionId, $"Heartbeat missed ({evt.MissedCount} consecutive)");
        }
    }

    /// <summary>
    /// Resolves the registered runtimes' view of a provider's transport. With no runtime
    /// registered the answer is <see cref="StreamingTransportLiveness.Unknown"/> and the monitor's
    /// inference stands unchanged.
    /// </summary>
    private StreamingTransportLiveness ProbeTransport(string providerId)
    {
        var result = StreamingTransportLiveness.Unknown;
        foreach (var probe in _transportProbes.Values)
        {
            var observed = Probe(probe, providerId);
            if (observed > result)
                result = observed;
        }

        return result;
    }

    /// <summary>Whether this rule's own connection to its active provider is up.</summary>
    private bool IsTransportLive(string ruleId, string providerId)
        => _transportProbes.TryGetValue(ruleId, out var probe) &&
            Probe(probe, providerId) == StreamingTransportLiveness.Live;

    private StreamingTransportLiveness Probe(Func<string, StreamingTransportLiveness> probe, string providerId)
    {
        try
        {
            return probe(providerId);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Streaming transport probe failed for provider {ProviderId}", providerId);
            return StreamingTransportLiveness.Unknown;
        }
    }

    private void RaiseFailoverTriggered(FailoverTriggeredEvent evt)
    {
        try
        {
            OnFailoverTriggered?.Invoke(evt);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error in failover triggered event handler");
        }
    }

    private void RaiseFailoverRecovered(FailoverRecoveredEvent evt)
    {
        try
        {
            OnFailoverRecovered?.Invoke(evt);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error in failover recovered event handler");
        }
    }

    public void Dispose()
    {
        FailoverTransitionRequest[] pendingTransitions;
        lock (_failoverGate)
        {
            if (_isDisposed)
                return;

            _isDisposed = true;
            pendingTransitions = _pendingTransitions.Values.ToArray();
        }

        _evaluationTimer?.Dispose();
        _transitionHandlers.Clear();
        _transportProbes.Clear();
        _healthMonitor.OnConnectionLost -= HandleConnectionLost;
        _healthMonitor.OnConnectionRecovered -= HandleConnectionRecovered;
        _healthMonitor.OnHeartbeatMissed -= HandleHeartbeatMissed;

        _shutdownCts.Cancel();
        foreach (var transition in pendingTransitions)
            transition.TryCancel("Streaming failover service is shutting down.");
        _shutdownCts.Dispose();
    }

    private sealed class TransitionHandlerRegistration(
        ConcurrentDictionary<string, Action<FailoverTransitionRequest>> handlers,
        string ruleId,
        Action<FailoverTransitionRequest> handler) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            if (handlers.TryGetValue(ruleId, out var registered) && ReferenceEquals(registered, handler))
                handlers.TryRemove(ruleId, out _);
        }
    }

    private sealed class TransportProbeRegistration(
        ConcurrentDictionary<string, Func<string, StreamingTransportLiveness>> probes,
        string ruleId,
        Func<string, StreamingTransportLiveness> probe) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            probes.TryRemove(
                new KeyValuePair<string, Func<string, StreamingTransportLiveness>>(ruleId, probe));
        }
    }
}

/// <summary>
/// A streaming runtime's view of one provider's transport, ordered so that the strongest
/// evidence wins when several runtimes are asked about the same provider.
/// </summary>
internal enum StreamingTransportLiveness
{
    /// <summary>No runtime is registered, so nothing is known beyond the monitor's inference.</summary>
    Unknown = 0,

    /// <summary>The provider is not the runtime's current connection (standby or superseded).</summary>
    NotCurrent = 1,

    /// <summary>
    /// The provider is not the current connection, but it was kept retrying after a failover and its
    /// transport is connected again.
    /// </summary>
    StandbyConnected = 2,

    /// <summary>The provider is the current connection and its transport is not connected.</summary>
    Down = 3,

    /// <summary>The provider is the current connection and its transport is connected.</summary>
    Live = 4
}

/// <summary>
/// Mutable state tracking for a single provider's health.
/// </summary>
internal sealed class ProviderHealthState
{
    private readonly object _gate = new();
    private readonly List<string> _recentIssues = new();
    private const int MaxRecentIssues = 20;
    private const int MaxRecentLatencySamples = 20;
    private readonly Queue<double> _recentLatencySamples = new();

    public string ProviderId { get; }
    public int ConsecutiveFailures { get; private set; }
    public int ConsecutiveSuccesses { get; private set; }
    public DateTimeOffset? LastFailureTime { get; private set; }
    public DateTimeOffset? LastSuccessTime { get; private set; }
    public double AverageLatencyMs { get; private set; }

    private double _latencySum;

    public ProviderHealthState(string providerId)
    {
        ProviderId = providerId;
    }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            ConsecutiveSuccesses++;
            ConsecutiveFailures = 0;
            LastSuccessTime = DateTimeOffset.UtcNow;
        }
    }

    public void RecordFailure(string reason)
    {
        lock (_gate)
        {
            ConsecutiveFailures++;
            ConsecutiveSuccesses = 0;
            LastFailureTime = DateTimeOffset.UtcNow;

            _recentIssues.Add($"[{DateTimeOffset.UtcNow:HH:mm:ss}] {reason}");
            if (_recentIssues.Count > MaxRecentIssues)
                _recentIssues.RemoveAt(0);
        }
    }

    public void MarkUnavailable(string reason, int failureThreshold)
    {
        lock (_gate)
        {
            ConsecutiveFailures = Math.Max(ConsecutiveFailures + 1, Math.Max(failureThreshold, 1));
            ConsecutiveSuccesses = 0;
            LastFailureTime = DateTimeOffset.UtcNow;
            _recentIssues.Add($"[{DateTimeOffset.UtcNow:HH:mm:ss}] {reason}");
            if (_recentIssues.Count > MaxRecentIssues)
                _recentIssues.RemoveAt(0);
        }
    }

    public void RaiseFailuresTo(int threshold)
    {
        lock (_gate)
            ConsecutiveFailures = Math.Max(ConsecutiveFailures, threshold);
    }

    public void ClearFailures()
    {
        lock (_gate)
            ConsecutiveFailures = 0;
    }

    public void ResetSuccessStreak()
    {
        lock (_gate)
            ConsecutiveSuccesses = 0;
    }

    public void RecordLatency(double latencyMs)
    {
        if (!double.IsFinite(latencyMs) || latencyMs < 0)
            return;

        lock (_gate)
        {
            _recentLatencySamples.Enqueue(latencyMs);
            _latencySum += latencyMs;

            while (_recentLatencySamples.Count > MaxRecentLatencySamples)
            {
                _latencySum -= _recentLatencySamples.Dequeue();
            }

            AverageLatencyMs = _recentLatencySamples.Count == 0
                ? 0
                : _latencySum / _recentLatencySamples.Count;
        }
    }

    public ProviderHealthSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new ProviderHealthSnapshot(
                ProviderId,
                ConsecutiveFailures,
                ConsecutiveSuccesses,
                LastFailureTime,
                LastSuccessTime,
                AverageLatencyMs,
                _recentIssues.ToArray());
        }
    }
}

/// <summary>
/// Mutable state tracking for a single failover rule.
/// </summary>
internal sealed class FailoverRuleState
{
    public FailoverRuleConfig Rule { get; private set; }
    public string CurrentActiveProviderId { get; private set; }
    public bool IsInFailoverState { get; private set; }
    public DateTimeOffset? LastFailoverTime { get; private set; }
    public int FailoverCount { get; private set; }
    public Guid? PendingTransitionId { get; private set; }
    public bool HasPendingTransition => PendingTransitionId.HasValue;
    private bool _exhausted;

    /// <summary>True the first time no provider is left to fail over to.</summary>
    public bool ReportExhausted() => !_exhausted && (_exhausted = true);

    public void ClearExhausted() => _exhausted = false;

    public FailoverRuleState(FailoverRuleConfig rule, string? initialActiveProviderId = null)
    {
        Rule = rule;
        CurrentActiveProviderId = ProviderIdentity.NormalizeId(
            initialActiveProviderId ?? rule.PrimaryProviderId);
        IsInFailoverState = !ProviderIdentity.EqualsId(
            CurrentActiveProviderId,
            rule.PrimaryProviderId);
    }

    public void SwitchTo(string providerId)
    {
        CurrentActiveProviderId = providerId;
        LastFailoverTime = DateTimeOffset.UtcNow;
        FailoverCount++;
    }

    public void MarkFailoverState(bool inFailover)
    {
        IsInFailoverState = inFailover;
    }

    /// <summary>Swaps in an edited rule, keeping the active provider and counters.</summary>
    public void ReplaceRule(FailoverRuleConfig rule)
    {
        Rule = rule;
        IsInFailoverState = !ProviderIdentity.EqualsId(CurrentActiveProviderId, rule.PrimaryProviderId);
    }

    public void MarkTransitionPending(Guid transitionId) => PendingTransitionId = transitionId;

    public bool IsPendingTransition(Guid transitionId) => PendingTransitionId == transitionId;

    public void ClearPendingTransition() => PendingTransitionId = null;

    public FailoverRuleSnapshot GetSnapshot()
    {
        return new FailoverRuleSnapshot(
            Rule.Id,
            Rule.PrimaryProviderId,
            Rule.BackupProviderIds,
            CurrentActiveProviderId,
            IsInFailoverState,
            LastFailoverTime,
            FailoverCount,
            Rule.FailoverThreshold,
            Rule.RecoveryThreshold);
    }
}

// --- Event and snapshot records ---

/// <summary>Whether one failover rule edit was applied to the running coordinator.</summary>
public sealed record FailoverRuleApplyOutcome(string RuleId, bool Applied, string? Reason)
{
    internal static FailoverRuleApplyOutcome Apply(string ruleId) => new(ruleId, true, null);

    internal static FailoverRuleApplyOutcome Defer(string ruleId, string reason) => new(ruleId, false, reason);
}

/// <summary>
/// A requested provider transition. The failover coordinator does not change its active-provider
/// state until the registered runtime confirms that connection and subscription restoration
/// succeeded.
/// </summary>
public sealed class FailoverTransitionRequest
{
    private readonly Func<FailoverTransitionRequest, bool, string?, Action?, bool> _complete;
    private readonly TaskCompletionSource<bool> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _linkedCancellation;
    private int _completionState;

    internal FailoverTransitionRequest(
        Guid transitionId,
        string ruleId,
        string fromProviderId,
        string toProviderId,
        bool isRecovery,
        string reason,
        CancellationToken cancellationToken,
        CancellationToken shutdownToken,
        bool reevaluateOnRejection,
        Func<FailoverTransitionRequest, bool, string?, Action?, bool> complete)
    {
        TransitionId = transitionId;
        RuleId = ruleId;
        FromProviderId = fromProviderId;
        ToProviderId = toProviderId;
        IsRecovery = isRecovery;
        Reason = reason;
        ReevaluateOnRejection = reevaluateOnRejection;
        _linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            shutdownToken);
        CancellationToken = _linkedCancellation.Token;
        _complete = complete;
    }

    public Guid TransitionId { get; }
    public string RuleId { get; }
    public string FromProviderId { get; }
    public string ToProviderId { get; }
    public bool IsRecovery { get; }
    public string Reason { get; }
    public CancellationToken CancellationToken { get; }
    public Task<bool> Completion => _completion.Task;
    internal bool ReevaluateOnRejection { get; }

    public bool TryComplete()
        => Finish(succeeded: true, rejectionReason: null, commitRuntimeState: null);

    internal bool TryComplete(Action commitRuntimeState)
    {
        ArgumentNullException.ThrowIfNull(commitRuntimeState);
        return Finish(succeeded: true, rejectionReason: null, commitRuntimeState);
    }

    public bool TryReject(string reason)
        => Finish(succeeded: false, string.IsNullOrWhiteSpace(reason)
            ? "Provider transition was rejected."
            : reason,
            commitRuntimeState: null);

    internal bool TryCancel(string reason)
        => Finish(
            succeeded: false,
            string.IsNullOrWhiteSpace(reason)
                ? "Provider transition was cancelled."
                : reason,
            commitRuntimeState: null,
            cancelBeforeCompletion: true);

    private bool Finish(
        bool succeeded,
        string? rejectionReason,
        Action? commitRuntimeState,
        bool cancelBeforeCompletion = false)
    {
        if (Interlocked.CompareExchange(ref _completionState, 1, 0) != 0)
            return false;

        if (cancelBeforeCompletion)
        {
            try
            {
                _linkedCancellation.Cancel();
            }
            catch (AggregateException)
            {
                // A provider cancellation callback must not strand the coordinator ticket.
            }
        }

        var committed = _complete(this, succeeded, rejectionReason, commitRuntimeState);
        _completion.TrySetResult(committed);
        _linkedCancellation.Dispose();
        return committed;
    }
}

/// <summary>
/// Raised when an automatic or manual failover is triggered.
/// </summary>
public readonly record struct FailoverTriggeredEvent(
    string RuleId,
    string FromProviderId,
    string ToProviderId,
    string Reason,
    DateTimeOffset Timestamp);

/// <summary>
/// Raised when the primary provider recovers and is restored as active.
/// </summary>
public readonly record struct FailoverRecoveredEvent(
    string RuleId,
    string FromProviderId,
    string ToProviderId,
    DateTimeOffset Timestamp);

/// <summary>
/// Point-in-time snapshot of a failover rule's state.
/// </summary>
public readonly record struct FailoverRuleSnapshot(
    string RuleId,
    string PrimaryProviderId,
    string[] BackupProviderIds,
    string CurrentActiveProviderId,
    bool IsInFailoverState,
    DateTimeOffset? LastFailoverTime,
    int FailoverCount,
    int FailoverThreshold,
    int RecoveryThreshold);

/// <summary>
/// Point-in-time snapshot of a provider's health.
/// </summary>
public readonly record struct ProviderHealthSnapshot(
    string ProviderId,
    int ConsecutiveFailures,
    int ConsecutiveSuccesses,
    DateTimeOffset? LastFailureTime,
    DateTimeOffset? LastSuccessTime,
    double AverageLatencyMs,
    string[] RecentIssues);
