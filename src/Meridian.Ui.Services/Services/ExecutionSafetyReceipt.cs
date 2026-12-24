using System.Globalization;
using System.Text.Json;
using Meridian.Core.Diagnostics;
using Meridian.Execution.Sdk;
using Meridian.Ui.Shared.Endpoints;

namespace Meridian.Ui.Services;

/// <summary>
/// Read-only presentation of a desk command's receipt. Breaker state, local cancellation,
/// broker verification and incident retention are independent observations.
/// </summary>
public sealed record ExecutionSafetyReceipt(bool Succeeded, string Headline, string Message, string Details)
{
    // A legacy Stop response can report the breaker without a sweep. Use nullable projections
    // so omission of a count, the verdict or the breaker cannot turn into closed or zero.
    public sealed record StopResponse(BreakerState? CircuitBreaker, DateTimeOffset? AsOf, Sweep? Sweep)
    {
        /// <summary>False when the halt is in force but could not be saved. Absent on older hosts.</summary>
        public bool? HaltPersisted { get; init; }

        /// <summary>Set only when the halt was not saved: whether a restart will still come up halted.</summary>
        public bool? HaltPendingTripMarkerWritten { get; init; }
    }
    public sealed record BreakerState(bool? IsOpen);

    // Opening the breaker does not prove permission to read the entire configured book.
    // Never retain its order IDs, symbols, failure reasons or incident ID. The synthetic
    // "unknown" entry from KillSwitchSweepResult.Unestablished is not a countable order.
    public sealed class StopOrder
    {
        public string? OrderId { init => IsIdentified = Identified(value); }
        internal bool IsIdentified { get; private set; }
    }

    public sealed record Sweep(
        int? Requested,
        int? Cancelled,
        bool? BrokerVerified,
        bool? LocalBookOnly,
        bool? BrokerViewUnavailable,
        string? BrokerViewError,
        bool? EvidenceRetained,
        string? EvidenceError)
    {
        public IReadOnlyList<StopOrder?>? StillWorking { get; init; }
        public bool? BrokerListingUncertified { get; init; }
        public JsonElement Outcome { get; init; }
    }

    public static ExecutionSafetyReceipt FromCancelAll(ApiResponse<TradingActionResult> response)
    {
        if (!response.Success || response.Data is not { } result)
            return Unconfirmed("Cancel All", response.StatusCode);

        var sweep = new Sweep(result.Requested, result.Cancelled,
            result.BrokerVerified, result.LocalBookOnly, result.BrokerViewUnavailable, result.BrokerViewError,
            result.EvidenceRetained, result.EvidenceError);
        return Describe(sweep, result.Status, result.OccurredAt, authorizedCancellation: result);
    }

    public static ExecutionSafetyReceipt FromStop(ApiResponse<StopResponse> response)
    {
        if (!response.Success || response.Data is not { } result)
            return Unconfirmed("Stop", response.StatusCode);

        // An unsaved halt is in force now but is not a confirmed halt: say which restart outcome
        // applies, and never present it as a full success.
        var unsaved = result.CircuitBreaker?.IsOpen == true && result.HaltPersisted == false;
        var breaker = result.CircuitBreaker?.IsOpen switch
        {
            true when unsaved && result.HaltPendingTripMarkerWritten == true =>
                "Circuit breaker open but not saved; a restart reopens it from its recovery marker.",
            true when unsaved => "Circuit breaker open in memory only; a restart would resume submissions.",
            true => "Circuit breaker open.",
            false => "Circuit breaker closed. New submissions may continue.",
            _ => "Circuit breaker state unknown."
        };
        if (result.Sweep is not { } sweep)
        {
            var headline = $"{breaker} No cancellation receipt.";
            return new(false, headline, headline,
                "Check working orders and verify the broker book before relying on the halt.");
        }

        // The host may serialize this enum by name or number. A missing field is unknown,
        // never the enum's zero value (Completed).
        var status = sweep.Outcome.ValueKind switch
        {
            JsonValueKind.String => sweep.Outcome.GetString(),
            JsonValueKind.Number when sweep.Outcome.TryGetInt32(out var number)
                && Enum.IsDefined((KillSwitchSweepOutcome)number) => ((KillSwitchSweepOutcome)number).ToString(),
            _ => null
        };
        var receipt = Describe(sweep, status, result.AsOf, breaker: breaker, breakerOpen: result.CircuitBreaker?.IsOpen == true);
        return unsaved
            ? receipt with
            {
                Succeeded = false,
                Details = receipt.Details + Environment.NewLine
                    + "The halt could not be saved. Check the execution controls store and open the breaker again."
            }
            : receipt;
    }

    public static ExecutionSafetyReceipt Unconfirmed(string command, int statusCode = 0)
    {
        var headline = statusCode switch
        {
            401 or 403 => $"{command} request denied. Check operator access.",
            400 or 429 => $"{command} request rejected (HTTP {statusCode}).",
            _ => $"{command} outcome unknown. No confirmation received."
        };
        return new(false, headline, headline,
            "Check the execution controls, working orders and broker book before retrying. Orders may still fill.");
    }

    private static ExecutionSafetyReceipt Describe(
        Sweep sweep, string? status, DateTimeOffset? observedAt,
        TradingActionResult? authorizedCancellation = null, string? breaker = null, bool breakerOpen = false)
    {
        var orders = authorizedCancellation?.StillWorking;
        var reported = orders?.Count ?? sweep.StillWorking?.Count;
        var conflicting = sweep.BrokerVerified == true && sweep.LocalBookOnly == true;
        var coverageMissing = conflicting || sweep.BrokerViewUnavailable == true || sweep.BrokerListingUncertified == true
            || !string.IsNullOrWhiteSpace(sweep.BrokerViewError);
        var paperOnly = !coverageMissing && sweep.LocalBookOnly == true;
        // The host's fallback for an unreported sweep with a pre-count of zero is
        // indistinguishable from 0/0 without book evidence. Neither proves an empty book.
        var emptyBookConfirmed = status == "Completed" && reported == 0 && !coverageMissing
            && (paperOnly || sweep.BrokerVerified == true);
        var unestablished = orders?.Any(static order => !Identified(order.OrderId)) == true
            || sweep.StillWorking?.Any(static order => order?.IsIdentified != true) == true
            || (sweep.Requested == 0 && sweep.Cancelled == 0 && !emptyBookConfirmed);
        if (unestablished)
        {
            status = "Unknown";
            reported = null;
        }
        var countsKnown = !unestablished && sweep.Requested >= 0 && sweep.Cancelled >= 0 && sweep.Cancelled <= sweep.Requested;
        var locallyComplete = status == "Completed" && reported == 0
            && countsKnown && sweep.Cancelled == sweep.Requested;
        var verified = locallyComplete && !coverageMissing && sweep.BrokerVerified == true;
        var success = locallyComplete && (verified || paperOnly)
            && (breaker is not null ? breakerOpen : !string.IsNullOrWhiteSpace(authorizedCancellation?.ActionId));
        var headline = (breaker is null ? "Cancel All · " : $"{breaker} ") + (status switch
        {
            _ when reported > 0 || status == "Partial" => "Orders require verification.",
            "Failed" => "Cancellation failed.",
            "Rejected" => "Cancellation rejected.",
            "Accepted" => "Cancellation pending.",
            "Completed" when success => paperOnly ? "Paper cancellation complete." : "Broker book verified at the sweep.",
            "Completed" when locallyComplete && !verified && !paperOnly => "Local sweep complete. Verify broker orders.",
            "Completed" => "Cancellation evidence requires review.",
            _ => "Cancellation outcome unknown."
        });

        var lines = new List<string>();
        if (observedAt is { } time && time != default)
            lines.Add("Service snapshot · " + time.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        else
            lines.Add("Service time unavailable.");
        var verdict = status is "Accepted" or "Completed" or "Partial" or "Failed" or "Rejected" ? status : "Unknown";
        lines.Add($"Reported sweep outcome · {verdict}");
        lines.Add(countsKnown ? $"Cancelled {sweep.Cancelled} of {sweep.Requested} requested orders."
            : "Cancellation counts unavailable or inconsistent.");
        lines.Add(paperOnly ? "Paper execution uses only the local book."
            : verified ? "Broker verification applies to this sweep only."
            : conflicting ? "The broker and paper book claims conflict. Verify order status at the broker."
            : sweep.BrokerListingUncertified == true ? "Broker listing completeness is uncertified. Verify at the broker."
            : "Broker verification required. Other working orders may exist.");
        if (!success)
            lines.Add("Verify order status and fills before retrying. For account-bound books select the affected account in Web Trading.");

        // Only the dedicated Cancel All route checks lifetime read authority over the book.
        if (!string.IsNullOrWhiteSpace(authorizedCancellation?.ActionId))
            lines.Add($"Action ID · {Clean(authorizedCancellation.ActionId)}");
        var incident = Clean(authorizedCancellation?.IncidentId);
        var retentionFailed = sweep.EvidenceRetained == false || !string.IsNullOrWhiteSpace(sweep.EvidenceError);
        if (retentionFailed)
            headline += " Evidence retention incomplete.";
        lines.Add(retentionFailed ? "Incident evidence was not fully retained. Keep the receipt for reconciliation."
            : sweep.EvidenceRetained == true ? "Incident evidence retained." : "Incident retention unknown.");
        if (incident.Length > 0)
        {
            lines.Add($"Incident ID · {incident}");
            lines.Add("For retained observations, select each affected account in Web Trading → Cancel-all incident history.");
        }

        lines.Add(reported is { } count ? $"Orders requiring verification · {count}"
            : "Number of orders requiring verification unavailable.");
        if (orders is not null)
        {
            foreach (var order in orders.Where(static order => Identified(order.OrderId)))
                lines.Add($"{Clean(order.OrderId)} · {Clean(order.Symbol, "Symbol unavailable")} · {Clean(order.Reason, "Reason unavailable")}");
        }
        else if (breaker is not null)
        {
            lines.Add("Stop shows the summary only. Review authorized account evidence in Web Trading → Cancel-all incident history.");
        }

        var serviceMessage = unestablished ? headline : Clean(authorizedCancellation?.Message, headline);
        if (serviceMessage != headline)
            lines.Add($"Service message · {serviceMessage}");
        return new(success, headline, serviceMessage, string.Join(Environment.NewLine, lines));
    }

    private static bool Identified(string? orderId) =>
        !string.IsNullOrWhiteSpace(orderId) && !string.Equals(orderId.Trim(), "unknown", StringComparison.OrdinalIgnoreCase);

    private static string Clean(string? text, string fallback = "") =>
        string.IsNullOrWhiteSpace(text) ? fallback : RuntimeDiagnosticRedactor.SanitizeText(text.Trim()).ReplaceLineEndings(" ");
}
