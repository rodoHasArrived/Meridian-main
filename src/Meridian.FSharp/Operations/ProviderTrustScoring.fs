namespace Meridian.FSharp.Operations

open System
open Meridian.Contracts.RuleEvaluation

[<Struct>]
type ProviderTrustCertification =
    { Status: string
      ExpiresAt: Nullable<DateTimeOffset> }

type ProviderTrustFacts =
    { ConnectionId: string
      IsEnabled: bool
      IsProductionReady: bool
      IsHealthKnown: bool
      IsHealthy: bool
      HealthStatus: string
      /// Null when no certification run is recorded for the connection.
      Certification: Nullable<ProviderTrustCertification> }

type ProviderTrustResult =
    { Score: float
      IsCertificationFresh: bool
      Reasons: DecisionReason array }

/// Pure provider trust rules: every connection starts at 100 and each failed rule deducts points.
[<AbstractClass; Sealed>]
type ProviderTrustScoring private () =

    static let deduct rule points code explanation severity evidence =
        DecisionReason("provider-trust." + rule, -points, code, explanation, severity, [| evidence |])

    static member Evaluate(facts: ProviderTrustFacts, unverifiedStatus: string, now: DateTimeOffset) =
        let connection = "connection:" + facts.ConnectionId
        let health = "health-status:" + facts.HealthStatus
        let certification = Option.ofNullable facts.Certification

        let isFresh =
            match certification with
            | None -> false
            | Some value -> not value.ExpiresAt.HasValue || value.ExpiresAt.Value >= now

        let reasons =
            [| if not facts.IsEnabled then
                   deduct "connection-enabled" 60.0 "CONNECTION_DISABLED" "Connection is disabled." DecisionSeverity.Critical connection
               if not facts.IsHealthKnown then
                   deduct "health-unknown" 10.0 "HEALTH_UNKNOWN" "Health is unknown: no telemetry measures this connection."
                       DecisionSeverity.Warning health
               if not facts.IsHealthy then
                   deduct "health-status" 35.0 "HEALTH_NOT_HEALTHY" ("Health check status is " + facts.HealthStatus + ".")
                       DecisionSeverity.Error health
               if not facts.IsProductionReady then
                   deduct "production-ready" 10.0 "PRODUCTION_READY_FALSE" "Connection has not been marked production ready."
                       DecisionSeverity.Warning connection
               match certification with
               | None ->
                   deduct "certification-presence" 15.0 "CERTIFICATION_MISSING" "No certification run has been recorded."
                       DecisionSeverity.Warning connection
               | Some value ->
                   if String.Equals(value.Status, unverifiedStatus, StringComparison.OrdinalIgnoreCase) then
                       deduct "verification" 15.0 "CERTIFICATION_UNVERIFIED"
                           "Unverified: certification made no vendor contact with this connection's credentials."
                           DecisionSeverity.Warning ("certification-status:" + value.Status)
                   if not isFresh then
                       deduct "certification-freshness" 20.0 "CERTIFICATION_EXPIRED" "Certification has expired."
                           DecisionSeverity.Error ("certification-expiry:" + value.ExpiresAt.Value.ToString "O") |]

        { Score = Math.Clamp(100.0 + (reasons |> Array.sumBy (fun reason -> reason.Weight)), 0.0, 100.0)
          IsCertificationFresh = isFresh
          Reasons = reasons }
