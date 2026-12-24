using System.Diagnostics;
using Prometheus;

namespace Meridian.Execution.OrderManagement;

/// <summary>Part of an order submission that is timed on its own.</summary>
internal enum OrderSubmitPhase
{
    /// <summary>Waiting for other submissions to leave the serialized pre-trade section.</summary>
    GateWait,

    /// <summary>The pre-trade risk validator.</summary>
    Risk,

    /// <summary>Durable writes that must finish before dispatch: journal intents and the broker recovery store.</summary>
    Journal,

    /// <summary>From the gateway call until it acknowledges, refuses or fails.</summary>
    Dispatch,
}

/// <summary>Prometheus registration for order submission latency.</summary>
internal static class OrderSubmitMetrics
{
    /// <summary>
    /// Labels are fixed sets. Order, account and symbol identity must never become labels.
    /// </summary>
    public static readonly Histogram Duration = Create(Metrics.DefaultFactory);

    public static Histogram Create(IMetricFactory factory) => factory.CreateHistogram(
        "mdc_order_submit_duration_seconds",
        "Order submission time in the order management system by phase (gate_wait, risk, journal, dispatch, total) and outcome of the submission (accepted, rejected, error)",
        new HistogramConfiguration
        {
            LabelNames = ["phase", "outcome"],
            Buckets = [0.0001, 0.00025, 0.0005, 0.001, 0.0025, 0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10]
        });
}

/// <summary>
/// Accumulates one submission's phase times and records them once its outcome is known. A phase the
/// submission never reached is not recorded. Used by one submission at a time; not thread-safe.
/// </summary>
internal sealed class OrderSubmitTiming(Histogram? histogram = null)
{
    public const string Accepted = "accepted";
    public const string Rejected = "rejected";
    public const string Error = "error";

    private static readonly string[] PhaseLabels = ["gate_wait", "risk", "journal", "dispatch"];

    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly long?[] _phases = new long?[PhaseLabels.Length];
    private bool _faulted;

    /// <summary>Adds the time until the returned scope is disposed to <paramref name="phase"/>.</summary>
    public Scope Measure(OrderSubmitPhase phase) => new(this, phase);

    /// <summary>The submission failed for a reason other than a refusal, even if it still returns a result.</summary>
    public void MarkFaulted() => _faulted = true;

    /// <summary>
    /// Records the submission. A null result means it threw. An order parked for approval did not
    /// route, so it counts as rejected; a result that needs reconciliation counts as an error.
    /// Never throws: the order outcome is already decided.
    /// </summary>
    public void Complete(Sdk.OrderResult? result)
    {
        try
        {
            var total = Stopwatch.GetTimestamp() - _started;
            var outcome = result switch
            {
                { Success: true } => Accepted,
                null or { RequiresOrderReconciliation: true } => Error,
                _ => _faulted ? Error : Rejected
            };
            var duration = histogram ?? OrderSubmitMetrics.Duration;
            for (var phase = 0; phase < _phases.Length; phase++)
            {
                if (_phases[phase] is { } elapsed)
                    duration.WithLabels(PhaseLabels[phase], outcome).Observe(Seconds(elapsed));
            }

            duration.WithLabels("total", outcome).Observe(Seconds(total));
        }
        catch (Exception)
        {
            // Losing a latency sample must not change what the caller learns about its order.
        }
    }

    private static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;

    /// <summary>A default scope measures nothing.</summary>
    internal readonly struct Scope(OrderSubmitTiming timing, OrderSubmitPhase phase) : IDisposable
    {
        private readonly OrderSubmitTiming? _timing = timing;
        private readonly long _entered = Stopwatch.GetTimestamp();

        public void Dispose()
        {
            if (_timing is not null)
                _timing._phases[(int)phase] = (_timing._phases[(int)phase] ?? 0) + Stopwatch.GetTimestamp() - _entered;
        }
    }
}
