module Meridian.FSharp.Tests.ProviderScoringTests

open System
open Xunit
open FsCheck.Xunit
open Meridian.Contracts.RuleEvaluation
open Meridian.FSharp.Operations

let private policy =
    { DegradationThreshold = 0.6
      LatencyThresholdMs = 200.0
      LatencyMaxMs = 2000.0
      ErrorRateThreshold = 0.05
      MaxMissedHeartbeats = 5
      MaxReconnectsPerHour = 10.0
      Weights = { Connection = 0.35; Latency = 0.25; ErrorRate = 0.25; Reconnect = 0.15 } }

let private healthy = { IsConnected = true; MissedHeartbeats = 0; ReconnectCount = 0L; UptimeHours = 24.0 }
let private noConnection = Nullable<ProviderConnectionEvidence>()
let private noValue = Nullable<float>()

let private score connection latency errors =
    ProviderDegradationScoring.Evaluate(connection, latency, errors, policy)

[<Fact>]
let ``Components start above their threshold and stop at one`` () =
    let latency value = (score (Nullable healthy) (Nullable value) noValue).Scores.Latency
    Assert.Equal(0.0, latency 200.0)
    Assert.Equal(0.5, latency 1100.0)
    Assert.Equal(1.0, latency 9000.0)

    let errors value = (score (Nullable healthy) noValue (Nullable value)).Scores.ErrorRate
    Assert.Equal(0.0, errors 0.05)
    Assert.Equal(1.0, errors 1.0)

[<Fact>]
let ``Disconnection outranks heartbeats and reconnects need uptime`` () =
    let result connection = (score (Nullable connection) noValue noValue).Scores
    Assert.Equal(0.4, (result { healthy with MissedHeartbeats = 2 }).Connection)
    Assert.Equal(1.0, (result { healthy with IsConnected = false }).Connection)
    Assert.Equal(0.5, (result { healthy with ReconnectCount = 10L; UptimeHours = 2.0 }).Reconnect)
    Assert.Equal(0.0, (result { healthy with ReconnectCount = 10L; UptimeHours = 0.0 }).Reconnect)

[<Fact>]
let ``A heartbeat limit of zero still scores a provider that has missed none`` () =
    let result missed =
        ProviderDegradationScoring.Evaluate(
            Nullable { healthy with MissedHeartbeats = missed }, Nullable 9000.0, Nullable 1.0,
            { policy with MaxMissedHeartbeats = 0; DegradationThreshold = 0.5 })
    Assert.Equal(0.0, (result 0).Scores.Connection)
    Assert.Equal(0.5, (result 0).Composite)
    Assert.True (result 0).IsDegraded
    Assert.Equal(1.0, (result 1).Scores.Connection)

[<Fact>]
let ``Request-only providers rescale weights to the evidence present`` () =
    let both = score noConnection (Nullable 2000.0) (Nullable 1.0)
    Assert.Equal("request-only", both.ScoringMode)
    Assert.Equal({ Connection = 0.0; Latency = 0.5; ErrorRate = 0.5; Reconnect = 0.0 }, both.Weights)
    Assert.Equal(1.0, both.Composite)
    Assert.True both.IsDegraded

    let latencyOnly = score noConnection (Nullable 2000.0) noValue
    Assert.Equal(1.0, latencyOnly.Weights.Latency)

    let nothing = score noConnection noValue noValue
    Assert.Equal("no-evidence", nothing.ScoringMode)
    Assert.Equal(0.0, nothing.Composite)

[<Fact>]
let ``Composite equal to the threshold is degraded`` () =
    let result =
        ProviderDegradationScoring.Evaluate(
            Nullable { healthy with IsConnected = false }, noValue, noValue, { policy with DegradationThreshold = 0.35 })
    Assert.Equal(0.35, result.Composite)
    Assert.True result.IsDegraded

[<Property>]
let ``Composite stays within zero and one`` (connected: bool) (missed: uint16) (reconnects: uint16) (latency: uint16) (errors: byte) =
    let evidence =
        { IsConnected = connected; MissedHeartbeats = int missed; ReconnectCount = int64 reconnects; UptimeHours = 1.0 }
    let result = score (Nullable evidence) (Nullable(float latency)) (Nullable(float errors / 255.0))
    result.Composite >= 0.0 && result.Composite <= 1.0

let private now = DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)

let private trusted =
    { ConnectionId = "alpha"
      IsEnabled = true
      IsProductionReady = true
      IsHealthKnown = true
      IsHealthy = true
      HealthStatus = "healthy"
      Certification = Nullable { Status = "Passed"; ExpiresAt = Nullable now } }

let private trust facts = ProviderTrustScoring.Evaluate(facts, "Unverified", now)

[<Fact>]
let ``Trusted connection scores one hundred and certification is fresh at its expiry instant`` () =
    let result = trust trusted
    Assert.Equal(100.0, result.Score)
    Assert.True result.IsCertificationFresh
    Assert.Empty result.Reasons

[<Fact>]
let ``Each failed trust rule deducts its own points`` () =
    let check facts points code severity =
        let result = trust facts
        let reason = Assert.Single result.Reasons
        Assert.Equal(100.0 - points, result.Score)
        Assert.Equal(-points, reason.Weight)
        Assert.Equal(code, reason.ReasonCode)
        Assert.Equal(severity, reason.Severity)

    check { trusted with IsEnabled = false } 60.0 "CONNECTION_DISABLED" DecisionSeverity.Critical
    check { trusted with IsHealthKnown = false } 10.0 "HEALTH_UNKNOWN" DecisionSeverity.Warning
    check { trusted with IsHealthy = false } 35.0 "HEALTH_NOT_HEALTHY" DecisionSeverity.Error
    check { trusted with IsProductionReady = false } 10.0 "PRODUCTION_READY_FALSE" DecisionSeverity.Warning
    check { trusted with Certification = Nullable() } 15.0 "CERTIFICATION_MISSING" DecisionSeverity.Warning
    check
        { trusted with Certification = Nullable { Status = "UNVERIFIED"; ExpiresAt = Nullable() } }
        15.0 "CERTIFICATION_UNVERIFIED" DecisionSeverity.Warning
    check
        { trusted with Certification = Nullable { Status = "Passed"; ExpiresAt = Nullable(now.AddTicks -1L) } }
        20.0 "CERTIFICATION_EXPIRED" DecisionSeverity.Error

[<Fact>]
let ``Trust score stops at zero and keeps every reason in rule order`` () =
    let result =
        trust
            { trusted with
                IsEnabled = false
                IsHealthKnown = false
                IsHealthy = false
                IsProductionReady = false
                Certification = Nullable { Status = "Unverified"; ExpiresAt = Nullable(now.AddDays -1.0) } }
    Assert.Equal(0.0, result.Score)
    Assert.False result.IsCertificationFresh
    Assert.Equal<string array>(
        [| "CONNECTION_DISABLED"; "HEALTH_UNKNOWN"; "HEALTH_NOT_HEALTHY"; "PRODUCTION_READY_FALSE"
           "CERTIFICATION_UNVERIFIED"; "CERTIFICATION_EXPIRED" |],
        result.Reasons |> Array.map (fun reason -> reason.ReasonCode))
