namespace Meridian.FSharp.Operations

open System

/// Connection telemetry for one provider. Absent for request-only providers.
[<Struct>]
type ProviderConnectionEvidence =
    { IsConnected: bool
      MissedHeartbeats: int
      ReconnectCount: int64
      UptimeHours: float }

/// Coefficients applied to the four component scores.
[<Struct>]
type ProviderDegradationWeights =
    { Connection: float
      Latency: float
      ErrorRate: float
      Reconnect: float }

type ProviderDegradationPolicy =
    { DegradationThreshold: float
      LatencyThresholdMs: float
      LatencyMaxMs: float
      ErrorRateThreshold: float
      MaxMissedHeartbeats: int
      MaxReconnectsPerHour: float
      Weights: ProviderDegradationWeights }

/// Scores run from 0 (healthy) to 1 (fully degraded). A contribution is a score times its weight.
type ProviderDegradationResult =
    { Scores: ProviderDegradationWeights
      Weights: ProviderDegradationWeights
      Contributions: ProviderDegradationWeights
      ReconnectsPerHour: float
      Composite: float
      IsDegraded: bool
      /// "connection-aware", "request-only" or "no-evidence".
      ScoringMode: string }

/// Pure provider degradation rules. Telemetry, timers, events and explanations stay with the C# caller.
[<AbstractClass; Sealed>]
type ProviderDegradationScoring private () =

    static let excess (value: float) (threshold: float) (maximum: float) =
        if value > threshold then Math.Min(1.0, (value - threshold) / (maximum - threshold)) else 0.0

    /// Weighted sum of the component scores, held within 0 and 1.
    static member Composite(scores: ProviderDegradationWeights, weights: ProviderDegradationWeights) =
        Math.Clamp(
            scores.Connection * weights.Connection
            + scores.Latency * weights.Latency
            + scores.ErrorRate * weights.ErrorRate
            + scores.Reconnect * weights.Reconnect,
            0.0,
            1.0)

    /// Pass null for each kind of evidence that was never observed.
    static member Evaluate
        (connection: Nullable<ProviderConnectionEvidence>, p95LatencyMs: Nullable<float>,
         errorRate: Nullable<float>, policy: ProviderDegradationPolicy) =

        let connectionScore, reconnectsPerHour =
            if not connection.HasValue then
                0.0, 0.0
            else
                let evidence = connection.Value
                let score =
                    if not evidence.IsConnected then 1.0
                    // The limit can be zero, so this must not divide.
                    elif evidence.MissedHeartbeats = 0 then 0.0
                    else Math.Min(1.0, float evidence.MissedHeartbeats / float policy.MaxMissedHeartbeats)
                let rate =
                    if evidence.ReconnectCount > 0L && evidence.UptimeHours > 0.0 then
                        float evidence.ReconnectCount / evidence.UptimeHours
                    else
                        0.0
                score, rate

        let scores =
            { Connection = connectionScore
              Latency =
                if p95LatencyMs.HasValue then excess p95LatencyMs.Value policy.LatencyThresholdMs policy.LatencyMaxMs else 0.0
              ErrorRate = if errorRate.HasValue then excess errorRate.Value policy.ErrorRateThreshold 1.0 else 0.0
              Reconnect =
                if reconnectsPerHour > 0.0 then Math.Min(1.0, reconnectsPerHour / policy.MaxReconnectsPerHour) else 0.0 }

        // Request-only providers have no connection signal, so the latency and error weights are
        // rescaled to the evidence present; otherwise severe failures could never reach the threshold.
        let weights, mode =
            if connection.HasValue then
                policy.Weights, "connection-aware"
            else
                let latency = if p95LatencyMs.HasValue then policy.Weights.Latency else 0.0
                let errors = if errorRate.HasValue then policy.Weights.ErrorRate else 0.0
                let available = latency + errors
                if available <= 0.0 then
                    { Connection = 0.0; Latency = 0.0; ErrorRate = 0.0; Reconnect = 0.0 }, "no-evidence"
                else
                    { Connection = 0.0; Latency = latency / available; ErrorRate = errors / available; Reconnect = 0.0 },
                    "request-only"

        let composite = ProviderDegradationScoring.Composite(scores, weights)

        { Scores = scores
          Weights = weights
          Contributions =
            { Connection = scores.Connection * weights.Connection
              Latency = scores.Latency * weights.Latency
              ErrorRate = scores.ErrorRate * weights.ErrorRate
              Reconnect = scores.Reconnect * weights.Reconnect }
          ReconnectsPerHour = reconnectsPerHour
          Composite = composite
          IsDegraded = composite >= policy.DegradationThreshold
          ScoringMode = mode }
