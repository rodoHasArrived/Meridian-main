using System.Collections.Concurrent;
using System.Net;
using Meridian.ProviderSdk;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>Why a vendor refused a historical request. A rate limit is not one: it passes by itself.</summary>
public enum HistoricalAccessRefusal
{
    /// <summary>HTTP 401: the vendor did not accept the key.</summary>
    CredentialsRefused = 0,

    /// <summary>HTTP 403: the key is known but the request is not permitted. The vendor does not say whether the plan, the symbol or the dates are the reason.</summary>
    NotPermitted = 1,

    /// <summary>HTTP 402, or a vendor message that says so: the plan does not include the data.</summary>
    PlanLimit = 2
}

/// <summary>The last answer and the last refusal of one kind of historical request made with one connection's key.</summary>
/// <param name="Request">The adapter's own name for the request, such as <c>daily bars</c>. Never vendor text.</param>
public sealed record HistoricalAccessObservation(
    ProviderCapabilityKind Capability,
    string Request,
    DateTimeOffset? AnsweredAt,
    DateTimeOffset? RefusedAt,
    HistoricalAccessRefusal? Refusal)
{
    /// <summary>The vendor explicitly marked the last admitted answer as delayed.</summary>
    public bool AnswerWasDelayed { get; init; }

    /// <summary>True when the latest thing the vendor said about this request was no.</summary>
    public bool IsRefused => RefusedAt is { } refused && (AnsweredAt is null || refused >= AnsweredAt);
}

/// <summary>
/// What vendors last said to historical requests, kept per connection apart from the error rate: a lost
/// subscription otherwise looks like a run of failures. An entry is made only for an adapter that was
/// built from a known connection, under that connection's opaque label. It is held in memory, so it
/// covers the time since the host started, and it changes no route, retry or health status.
/// </summary>
public sealed class ProviderHistoricalAccessLog
{
    private readonly ConcurrentDictionary<(string Connection, string Request), HistoricalAccessObservation> _entries = new();

    /// <summary>The log every adapter in this process writes to. Backfills build their own adapter instances, so it is not held by one.</summary>
    public static ProviderHistoricalAccessLog Shared { get; } = new();

    /// <summary>The observations for the connection with this label (<c>ProviderProvenanceLabels.ConnectionId</c>).</summary>
    public IReadOnlyList<HistoricalAccessObservation> ForConnection(string connectionLabel)
        => _entries.Where(entry => string.Equals(entry.Key.Connection, connectionLabel, StringComparison.Ordinal))
            .Select(static entry => entry.Value)
            .OrderBy(static entry => entry.Request, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// The capability a request name belongs to. Null for a request that is not for bars, quotes or trades,
    /// such as an availability probe or a dividend list: a refusal there says nothing about those.
    /// </summary>
    public static ProviderCapabilityKind? CapabilityOf(string request)
        => request.Contains("quote", StringComparison.OrdinalIgnoreCase) ? ProviderCapabilityKind.HistoricalQuotes
            : request.Contains("trade", StringComparison.OrdinalIgnoreCase) ? ProviderCapabilityKind.HistoricalTrades
            : request.Equals("history", StringComparison.OrdinalIgnoreCase)
                || request.Equals("candles", StringComparison.OrdinalIgnoreCase)
                || request.EndsWith("bars", StringComparison.OrdinalIgnoreCase) ? ProviderCapabilityKind.HistoricalBars
            : null;

    /// <summary>The refusal a status code states, or null when it states none.</summary>
    public static HistoricalAccessRefusal? RefusalOf(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized => HistoricalAccessRefusal.CredentialsRefused,
        HttpStatusCode.PaymentRequired => HistoricalAccessRefusal.PlanLimit,
        HttpStatusCode.Forbidden => HistoricalAccessRefusal.NotPermitted,
        _ => null
    };

    internal void Record(object adapter, string request, HistoricalAccessRefusal? refusal, DateTimeOffset at, bool delayed = false)
    {
        if (CapabilityOf(request) is not { } capability || ProviderRuntimeProvenance.Find(adapter)?.Id is not { } connection)
            return;

        _entries.AddOrUpdate((connection, request),
            _ => refusal is null
                ? new(capability, request, at, null, null) { AnswerWasDelayed = delayed }
                : new(capability, request, null, at, refusal),
            (_, current) =>
            {
                // Parsing and evidence retention can finish in a different order
                // from receipt. On a tied clock keep any explicit delay warning.
                if (refusal is not null)
                    return current.RefusedAt > at ? current : current with { RefusedAt = at, Refusal = refusal };
                if (current.AnsweredAt > at || current.AnsweredAt == at && (!delayed || current.AnswerWasDelayed))
                    return current;
                return current with { AnsweredAt = at, AnswerWasDelayed = delayed };
            });
    }
}
