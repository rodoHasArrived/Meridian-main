using System.Collections.Concurrent;
using Meridian.Core.Logging;
using Meridian.Contracts.RuleEvaluation;
using Meridian.FSharp.Operations;
using Serilog;

namespace Meridian.DataIntegration.Monitoring;

/// <summary>
/// Computes a composite health/degradation score per provider by combining
/// latency, error rate, missed heartbeats, reconnect frequency, and data quality signals.
/// Implements Roadmap H4: Graceful Provider Degradation Scoring.
/// </summary>
public sealed class ProviderDegradationScorer : IDisposable
{
    internal const string DecisionSchemaVersion = "1.0.0";
    internal const string KernelVersion = "provider-degradation-fsharp-v1";
    private readonly ILogger _log = LoggingSetup.ForContext<ProviderDegradationScorer>();
    private readonly ConnectionHealthMonitor _healthMonitor;
    private readonly ProviderLatencyService _latencyService;
    private readonly ProviderDegradationConfig _config;
    private readonly ProviderDegradationPolicy _policy;
    private readonly ConcurrentDictionary<string, ProviderErrorTracker> _errorTrackers = new();
    private readonly Timer _scoringTimer;
    private volatile bool _isDisposed;

    private readonly ConcurrentDictionary<string, bool> _previouslyDegraded = new();

    /// <summary>
    /// Raised when a provider's degradation score crosses the configured threshold.
    /// </summary>
    public event Action<ProviderDegradedEvent>? OnProviderDegraded;

    /// <summary>
    /// Raised when a provider recovers from a degraded state.
    /// </summary>
    public event Action<ProviderRecoveredEvent>? OnProviderRecovered;

    public ProviderDegradationScorer(
        ConnectionHealthMonitor healthMonitor,
        ProviderLatencyService latencyService,
        ProviderDegradationConfig? config = null)
    {
        _healthMonitor = healthMonitor ?? throw new ArgumentNullException(nameof(healthMonitor));
        _latencyService = latencyService ?? throw new ArgumentNullException(nameof(latencyService));
        _config = config ?? ProviderDegradationConfig.Default;
        _policy = _config.ToPolicy();

        _scoringTimer = new Timer(
            EvaluateScores,
            null,
            TimeSpan.FromSeconds(_config.EvaluationIntervalSeconds),
            TimeSpan.FromSeconds(_config.EvaluationIntervalSeconds));

        _log.Information(
            "ProviderDegradationScorer initialized with evaluation interval {Interval}s, degradation threshold {Threshold}",
            _config.EvaluationIntervalSeconds, _config.DegradationThreshold);
    }

    /// <summary>
    /// Records an error for a provider.
    /// </summary>
    public void RecordError(string providerName, string errorType)
    {
        if (_isDisposed || !ProviderMonitoringIdentity.TryNormalize(providerName, out var normalizedProvider))
            return;

        var tracker = _errorTrackers.GetOrAdd(normalizedProvider, _ => new ProviderErrorTracker(_config.ErrorWindowSeconds));
        tracker.RecordError(errorType);
    }

    /// <summary>
    /// Records a successful operation for a provider (reduces error rate).
    /// </summary>
    public void RecordSuccess(string providerName)
    {
        if (_isDisposed || !ProviderMonitoringIdentity.TryNormalize(providerName, out var normalizedProvider))
            return;

        var tracker = _errorTrackers.GetOrAdd(normalizedProvider, _ => new ProviderErrorTracker(_config.ErrorWindowSeconds));
        tracker.RecordSuccess();
    }

    /// <summary>
    /// Gets the degradation score for a specific provider.
    /// Score ranges from 0.0 (fully healthy) to 1.0 (fully degraded).
    /// </summary>
    public ProviderDegradationScore GetScore(string providerName)
    {
        if (!ProviderMonitoringIdentity.TryNormalize(providerName, out var normalizedProvider))
        {
            return ComputeScore(providerName ?? string.Empty, null, null, null);
        }

        var connectionStatus = _healthMonitor.GetConnectionStatusByProvider(normalizedProvider);
        var latencyHistogram = _latencyService.GetHistogram(normalizedProvider);
        _errorTrackers.TryGetValue(normalizedProvider, out var errorTracker);

        return ComputeScore(normalizedProvider, connectionStatus, latencyHistogram, errorTracker);
    }

    /// <summary>
    /// Gets degradation scores for all known providers.
    /// </summary>
    public IReadOnlyList<ProviderDegradationScore> GetAllScores()
    {
        var healthSnapshot = _healthMonitor.GetSnapshot();
        var providerNames = new HashSet<string>();

        foreach (var conn in healthSnapshot.Connections)
        {
            if (ProviderMonitoringIdentity.TryNormalize(conn.ProviderName, out var normalizedProvider))
            {
                providerNames.Add(normalizedProvider);
            }
        }
        foreach (var histogram in _latencyService.GetAllHistograms())
        {
            if (ProviderMonitoringIdentity.TryNormalize(histogram.Provider, out var normalizedProvider))
            {
                providerNames.Add(normalizedProvider);
            }
        }
        foreach (var key in _errorTrackers.Keys)
        {
            if (ProviderMonitoringIdentity.TryNormalize(key, out var normalizedProvider))
            {
                providerNames.Add(normalizedProvider);
            }
        }

        var scores = new List<ProviderDegradationScore>();
        foreach (var name in providerNames)
        {
            scores.Add(GetScore(name));
        }

        return scores.OrderByDescending(s => s.CompositeScore).ToList();
    }

    /// <summary>
    /// Gets providers ranked by health (least degraded first).
    /// </summary>
    public IReadOnlyList<string> GetProvidersByHealth()
    {
        return GetAllScores()
            .OrderBy(s => s.CompositeScore)
            .Select(s => s.ProviderName)
            .ToList();
    }

    /// <summary>
    /// Returns true if the provider is considered degraded.
    /// </summary>
    public bool IsDegraded(string providerName)
    {
        return GetScore(providerName).IsDegraded;
    }

    private ProviderDegradationScore ComputeScore(
        string providerName,
        ConnectionStatus? connectionStatus,
        ProviderLatencyHistogram? latencyHistogram,
        ProviderErrorTracker? errorTracker)
    {
        ProviderConnectionEvidence? connection = connectionStatus is { } status
            ? new ProviderConnectionEvidence(
                status.IsConnected, status.MissedHeartbeats, status.ReconnectCount, status.UptimeDuration.TotalHours)
            : null;
        var errorRate = errorTracker?.GetErrorRate();
        var result = ProviderDegradationScoring.Evaluate(connection, latencyHistogram?.P95Ms, errorRate, _policy);
        var decisionReasons = BuildDecisionReasons(
            providerName, connectionStatus, latencyHistogram?.P95Ms ?? 0, errorRate ?? 0, result);

        var decision = new DecisionResult<double>(
            Score: result.Composite,
            Reasons: decisionReasons,
            Trace: new DecisionTrace(
                SchemaVersion: DecisionSchemaVersion,
                KernelVersion: KernelVersion,
                EvaluatedAt: DateTimeOffset.UtcNow,
                CorrelationId: null,
                Metadata: new Dictionary<string, string?>
                {
                    ["kernel"] = "provider-degradation",
                    ["provider"] = providerName,
                    ["scoring-mode"] = result.ScoringMode
                }));

        var scoreReasons = BuildReasons(
            result.Contributions.Connection,
            result.Contributions.Latency,
            result.Contributions.ErrorRate,
            result.Contributions.Reconnect);

        return new ProviderDegradationScore(
            ProviderName: providerName,
            CompositeScore: decision.Score,
            ConnectionScore: result.Scores.Connection,
            LatencyScore: result.Scores.Latency,
            ErrorRateScore: result.Scores.ErrorRate,
            ReconnectScore: result.Scores.Reconnect,
            ErrorRate: errorRate ?? 0,
            IsDegraded: result.IsDegraded,
            P95LatencyMs: latencyHistogram?.P95Ms ?? 0,
            IsConnected: connectionStatus?.IsConnected ?? false,
            Reasons: scoreReasons,
            EvaluatedAt: decision.Trace.EvaluatedAt,
            Decision: decision);
    }

    private IReadOnlyList<DecisionReason> BuildDecisionReasons(
        string providerName,
        ConnectionStatus? connectionStatus,
        double p95LatencyMs,
        double errorRate,
        ProviderDegradationResult result)
    {
        var (scores, weights, contributions) = (result.Scores, result.Weights, result.Contributions);
        var decisionReasons = new List<DecisionReason>(capacity: 4);

        if (scores.Connection > 0 && connectionStatus.HasValue)
        {
            var isDisconnected = !connectionStatus.Value.IsConnected;
            decisionReasons.Add(new DecisionReason(
                RuleId: isDisconnected
                    ? "provider-degradation.connection-connectivity"
                    : "provider-degradation.connection-heartbeats",
                Weight: contributions.Connection,
                ReasonCode: isDisconnected ? "CONNECTION_DISCONNECTED" : "MISSED_HEARTBEATS",
                HumanExplanation: isDisconnected
                    ? "Provider connection is disconnected."
                    : $"Provider missed {connectionStatus.Value.MissedHeartbeats} heartbeat(s).",
                Severity: isDisconnected ? DecisionSeverity.Critical : DecisionSeverity.Warning,
                EvidenceRefs:
                [
                    $"provider:{providerName}",
                    $"component-score:{scores.Connection:F4}",
                    $"coefficient:{weights.Connection:F4}",
                    $"scoring-mode:{result.ScoringMode}"
                ]));
        }

        if (scores.Latency > 0)
        {
            decisionReasons.Add(new DecisionReason(
                RuleId: "provider-degradation.latency-p95",
                Weight: contributions.Latency,
                ReasonCode: "LATENCY_P95_HIGH",
                HumanExplanation: $"P95 latency {p95LatencyMs:F1}ms exceeded threshold {_config.LatencyThresholdMs:F1}ms.",
                Severity: DecisionSeverity.Warning,
                EvidenceRefs:
                [
                    $"provider:{providerName}",
                    $"p95-latency-ms:{p95LatencyMs:F1}",
                    $"component-score:{scores.Latency:F4}",
                    $"coefficient:{weights.Latency:F4}",
                    $"scoring-mode:{result.ScoringMode}"
                ]));
        }

        if (scores.ErrorRate > 0)
        {
            decisionReasons.Add(new DecisionReason(
                RuleId: "provider-degradation.error-rate",
                Weight: contributions.ErrorRate,
                ReasonCode: "ERROR_RATE_HIGH",
                HumanExplanation: $"Error rate {errorRate:P1} exceeded threshold {_config.ErrorRateThreshold:P1}.",
                Severity: DecisionSeverity.Error,
                EvidenceRefs:
                [
                    $"provider:{providerName}",
                    $"error-rate:{errorRate:F4}",
                    $"component-score:{scores.ErrorRate:F4}",
                    $"coefficient:{weights.ErrorRate:F4}",
                    $"scoring-mode:{result.ScoringMode}"
                ]));
        }

        if (scores.Reconnect > 0)
        {
            decisionReasons.Add(new DecisionReason(
                RuleId: "provider-degradation.reconnect-frequency",
                Weight: contributions.Reconnect,
                ReasonCode: "RECONNECT_RATE_HIGH",
                HumanExplanation: $"Reconnect frequency {result.ReconnectsPerHour:F2}/hr indicates unstable connectivity.",
                Severity: DecisionSeverity.Warning,
                EvidenceRefs:
                [
                    $"provider:{providerName}",
                    $"reconnects-per-hour:{result.ReconnectsPerHour:F2}",
                    $"component-score:{scores.Reconnect:F4}",
                    $"coefficient:{weights.Reconnect:F4}",
                    $"scoring-mode:{result.ScoringMode}"
                ]));
        }

        return decisionReasons;
    }

    /// <summary>
    /// Computes score and reason-code deltas between two score snapshots.
    /// </summary>
    public static ProviderDegradationScoreDelta ComputeDelta(
        in ProviderDegradationScore previous,
        in ProviderDegradationScore current)
    {
        var reasonDeltas = BuildReasonDeltas(previous.Reasons, current.Reasons);
        return new ProviderDegradationScoreDelta(
            ProviderName: current.ProviderName,
            PreviousCompositeScore: previous.CompositeScore,
            CurrentCompositeScore: current.CompositeScore,
            CompositeScoreDelta: current.CompositeScore - previous.CompositeScore,
            ReasonDeltas: reasonDeltas);
    }

    private static IReadOnlyList<ProviderScoreReason> BuildReasons(
        double connectionContribution,
        double latencyContribution,
        double errorContribution,
        double reconnectContribution)
    {
        var reasons = new List<ProviderScoreReason>(4);

        AddReason(reasons, ProviderReasonCodes.ConnectionUnstable, connectionContribution);
        AddReason(reasons, ProviderReasonCodes.LatencySpike, latencyContribution);
        AddReason(reasons, ProviderReasonCodes.ErrorRateElevated, errorContribution);
        AddReason(reasons, ProviderReasonCodes.ReconnectBurst, reconnectContribution);

        return reasons
            .OrderByDescending(r => Math.Abs(r.Contribution))
            .ThenBy(r => r.Code, StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyList<ProviderReasonDelta> BuildReasonDeltas(
        IReadOnlyList<ProviderScoreReason> previous,
        IReadOnlyList<ProviderScoreReason> current)
    {
        var previousByCode = previous.ToDictionary(r => r.Code, r => r.Contribution, StringComparer.Ordinal);
        var currentByCode = current.ToDictionary(r => r.Code, r => r.Contribution, StringComparer.Ordinal);

        var allCodes = previousByCode.Keys
            .Concat(currentByCode.Keys)
            .Distinct(StringComparer.Ordinal);

        return allCodes
            .Select(code =>
            {
                var oldValue = previousByCode.GetValueOrDefault(code, 0.0);
                var newValue = currentByCode.GetValueOrDefault(code, 0.0);
                return new ProviderReasonDelta(code, oldValue, newValue, newValue - oldValue);
            })
            .Where(delta => Math.Abs(delta.Delta) > 1e-12)
            .OrderByDescending(delta => Math.Abs(delta.Delta))
            .ThenBy(delta => delta.Code, StringComparer.Ordinal)
            .ToList();
    }

    private static void AddReason(ICollection<ProviderScoreReason> reasons, string code, double contribution)
    {
        if (Math.Abs(contribution) <= 1e-12)
            return;

        reasons.Add(new ProviderScoreReason(code, contribution));
    }

    /// <summary>
    /// Triggers an immediate scoring evaluation. Exposed for testing purposes.
    /// </summary>
    internal void EvaluateNow() => EvaluateScores(null);

    private void EvaluateScores(object? state)
    {
        if (_isDisposed)
            return;

        try
        {
            var scores = GetAllScores();

            foreach (var score in scores)
            {
                var wasDegrade = _previouslyDegraded.GetValueOrDefault(score.ProviderName, false);

                if (score.IsDegraded)
                {
                    _log.Warning(
                        "Provider {Provider} is degraded: composite={Score:F3} (connection={Connection:F3}, latency={Latency:F3}, errors={Errors:F3}, reconnects={Reconnects:F3})",
                        score.ProviderName, score.CompositeScore,
                        score.ConnectionScore, score.LatencyScore,
                        score.ErrorRateScore, score.ReconnectScore);

                    if (!wasDegrade)
                    {
                        try
                        {
                            OnProviderDegraded?.Invoke(new ProviderDegradedEvent(
                                score.ProviderName, score.CompositeScore, DateTimeOffset.UtcNow));
                        }
                        catch (Exception ex)
                        {
                            _log.Error(ex, "Error in provider degraded event handler");
                        }
                    }

                    _previouslyDegraded[score.ProviderName] = true;
                }
                else if (wasDegrade)
                {
                    _log.Information(
                        "Provider {Provider} has recovered: composite={Score:F3}",
                        score.ProviderName, score.CompositeScore);

                    try
                    {
                        OnProviderRecovered?.Invoke(new ProviderRecoveredEvent(
                            score.ProviderName, score.CompositeScore, DateTimeOffset.UtcNow));
                    }
                    catch (Exception ex)
                    {
                        _log.Error(ex, "Error in provider recovered event handler");
                    }

                    _previouslyDegraded[score.ProviderName] = false;
                }
                else
                {
                    _previouslyDegraded[score.ProviderName] = false;
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Error evaluating provider degradation scores");
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
            return;
        _isDisposed = true;
        _scoringTimer.Dispose();
        _errorTrackers.Clear();
        _previouslyDegraded.Clear();
    }

    /// <summary>
    /// Tracks errors and successes within a sliding window for error rate calculation.
    /// </summary>
    private sealed class ProviderErrorTracker
    {
        private readonly int _windowSeconds;
        private readonly ConcurrentQueue<(DateTimeOffset Timestamp, bool IsError)> _events = new();

        public ProviderErrorTracker(int windowSeconds)
        {
            _windowSeconds = windowSeconds;
        }

        public void RecordError(string errorType)
        {
            _events.Enqueue((DateTimeOffset.UtcNow, true));
            PruneOldEntries();
        }

        public void RecordSuccess()
        {
            _events.Enqueue((DateTimeOffset.UtcNow, false));
            PruneOldEntries();
        }

        public double GetErrorRate()
        {
            PruneOldEntries();

            var entries = _events.ToArray();
            if (entries.Length == 0)
                return 0.0;

            var errorCount = entries.Count(e => e.IsError);
            return (double)errorCount / entries.Length;
        }

        private void PruneOldEntries()
        {
            var cutoff = DateTimeOffset.UtcNow.AddSeconds(-_windowSeconds);
            while (_events.TryPeek(out var oldest) && oldest.Timestamp < cutoff)
            {
                _events.TryDequeue(out _);
            }
        }
    }
}

/// <summary>
/// Degradation score for a single provider.
/// </summary>
public readonly record struct ProviderDegradationScore(
    string ProviderName,
    double CompositeScore,
    double ConnectionScore,
    double LatencyScore,
    double ErrorRateScore,
    double ReconnectScore,
    double ErrorRate,
    bool IsDegraded,
    double P95LatencyMs,
    bool IsConnected,
    IReadOnlyList<ProviderScoreReason> Reasons,
    DateTimeOffset EvaluatedAt,
    DecisionResult<double> Decision);

/// <summary>Defines stable reason codes used to explain provider degradation assessments.</summary>
public static class ProviderReasonCodes
{
    public const string LatencySpike = "LATENCY_SPIKE";
    public const string GapBurst = "GAP_BURST";
    public const string SequenceDuplicate = "SEQUENCE_DUPLICATE";
    public const string ManualOverride = "MANUAL_OVERRIDE";
    public const string ConnectionUnstable = "CONNECTION_UNSTABLE";
    public const string ErrorRateElevated = "ERROR_RATE_ELEVATED";
    public const string ReconnectBurst = "RECONNECT_BURST";
}

public readonly record struct ProviderScoreReason(
    string Code,
    double Contribution);

public readonly record struct ProviderReasonDelta(
    string Code,
    double PreviousContribution,
    double CurrentContribution,
    double Delta);

public readonly record struct ProviderDegradationScoreDelta(
    string ProviderName,
    double PreviousCompositeScore,
    double CurrentCompositeScore,
    double CompositeScoreDelta,
    IReadOnlyList<ProviderReasonDelta> ReasonDeltas);

/// <summary>
/// Event raised when a provider becomes degraded.
/// </summary>
public readonly record struct ProviderDegradedEvent(
    string ProviderName,
    double CompositeScore,
    DateTimeOffset Timestamp);

/// <summary>
/// Event raised when a provider recovers from degradation.
/// </summary>
public readonly record struct ProviderRecoveredEvent(
    string ProviderName,
    double CompositeScore,
    DateTimeOffset Timestamp);
