using Meridian.Contracts.Domain.Models;
using Meridian.Domain.Models;
using Meridian.Core.Config;

namespace Meridian.Infrastructure.Adapters.Core;

/// <summary>
/// Shared provider-boundary validation for normalized market-data updates before
/// they enter collectors and downstream pipelines.
/// </summary>
public static class ProviderDataQualityValidator
{
    private static readonly TimeSpan DefaultFutureSkew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Check the source clock before a notice changes the trade tape or a ticker sequence.
    /// An amendment can refer to an old execution and a partial bar to the start of the day.
    /// Those timestamps do not measure delivery latency.
    /// </summary>
    internal static IReadOnlyList<ProviderDataQualityIssue> ValidateObservationClock(
        string providerName, string symbol, DateTimeOffset timestamp, ProviderValidationProfile profile,
        bool enforceLatency)
    {
        var issues = new List<ProviderDataQualityIssue>(capacity: 2);
        ValidateCommon(providerName, symbol, timestamp, null, null, issues, profile: profile,
            enforceLatency: enforceLatency);
        return issues;
    }

    public static IReadOnlyList<ProviderDataQualityIssue> ValidateTrade(
        string providerName,
        MarketTradeUpdate update,
        DateTimeOffset? now = null,
        TimeSpan? staleThreshold = null,
        ProviderValidationProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(update);

        var issues = new List<ProviderDataQualityIssue>(capacity: 2);
        ValidateCommon(providerName, update.Symbol, update.Timestamp, now, staleThreshold, issues, profile: profile);

        if (update.Price < 0)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "price",
                update.Symbol,
                "Trade price must be non-negative.",
                "Drop the event and inspect provider mapping or source feed quality."));
        }

        if (update.Size < 0)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "size",
                update.Symbol,
                "Trade size must be non-negative.",
                "Drop the event and inspect provider mapping or source feed quality."));
        }

        return issues.Count == 0 ? Array.Empty<ProviderDataQualityIssue>() : issues;
    }

    public static IReadOnlyList<ProviderDataQualityIssue> ValidateQuote(
        string providerName,
        MarketQuoteUpdate update,
        DateTimeOffset? now = null,
        TimeSpan? staleThreshold = null,
        ProviderValidationProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(update);

        var issues = new List<ProviderDataQualityIssue>(capacity: 2);
        ValidateCommon(providerName, update.Symbol, update.Timestamp, now, staleThreshold, issues, profile: profile);

        if (update.BidPrice < 0)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "bidPrice",
                update.Symbol,
                "Bid price must be non-negative.",
                "Drop the event and inspect provider mapping or source feed quality."));
        }

        if (update.AskPrice < 0)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "askPrice",
                update.Symbol,
                "Ask price must be non-negative.",
                "Drop the event and inspect provider mapping or source feed quality."));
        }

        if (update.BidSize < 0)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "bidSize",
                update.Symbol,
                "Bid size must be non-negative.",
                "Drop the event and inspect provider mapping or source feed quality."));
        }

        if (update.AskSize < 0)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "askSize",
                update.Symbol,
                "Ask size must be non-negative.",
                "Drop the event and inspect provider mapping or source feed quality."));
        }

        if (update.BidPrice > 0 && update.AskPrice > 0 && update.AskPrice < update.BidPrice)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "askPrice",
                update.Symbol,
                "Ask price is below bid price.",
                "Drop the event unless the provider supplies a documented crossed-market condition."));
        }

        return issues.Count == 0 ? Array.Empty<ProviderDataQualityIssue>() : issues;
    }

    public static IReadOnlyList<ProviderDataQualityIssue> ValidateAggregate(
        string providerName,
        AggregateBar update,
        DateTimeOffset? now = null,
        TimeSpan? staleThreshold = null,
        ProviderValidationProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(update);

        // AggregateBar enforces price, volume and window ordering invariants at construction.
        // Source window boundaries also need the same clock checks as trades and quotes.
        var issues = new List<ProviderDataQualityIssue>(capacity: 2);
        // Window duration is not delivery latency; only the completed end owns that check.
        ValidateCommon(providerName, update.Symbol, update.StartTime, now, staleThreshold, issues, "startTime", profile,
            enforceLatency: false);
        ValidateTimestamp(providerName, update.Symbol, update.EndTime, now, staleThreshold, issues, "endTime", profile);
        return issues.Count == 0 ? Array.Empty<ProviderDataQualityIssue>() : issues;
    }

    private static void ValidateCommon(
        string providerName,
        string? symbol,
        DateTimeOffset timestamp,
        DateTimeOffset? now,
        TimeSpan? staleThreshold,
        List<ProviderDataQualityIssue> issues,
        string timestampField = "timestamp",
        ProviderValidationProfile? profile = null,
        bool enforceLatency = true)
    {
        if (string.IsNullOrWhiteSpace(symbol))
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                "symbol",
                null,
                "Symbol is required.",
                "Drop the event and inspect provider symbol mapping."));
        }

        ValidateTimestamp(providerName, symbol, timestamp, now, staleThreshold, issues, timestampField, profile, enforceLatency);
    }

    private static void ValidateTimestamp(
        string providerName,
        string? symbol,
        DateTimeOffset timestamp,
        DateTimeOffset? now,
        TimeSpan? staleThreshold,
        List<ProviderDataQualityIssue> issues,
        string fieldPath,
        ProviderValidationProfile? profile = null,
        bool enforceLatency = true)
    {
        if (timestamp == default)
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                fieldPath,
                symbol,
                "Timestamp is required.",
                "Drop the event and inspect provider timestamp mapping."));
            return;
        }

        var referenceTime = now ?? DateTimeOffset.UtcNow;
        if (timestamp > referenceTime.Add(profile is null ? DefaultFutureSkew : TimeSpan.FromSeconds(profile.FutureSkewSeconds)))
        {
            issues.Add(ProviderDataQualityIssue.Error(
                providerName,
                fieldPath,
                symbol,
                "Timestamp is too far in the future.",
                "Drop the event and inspect provider clock, timezone, or timestamp unit mapping."));
        }

        staleThreshold ??= profile?.StaleThresholdSeconds is { } seconds ? TimeSpan.FromSeconds(seconds) : null;
        if (enforceLatency && profile is { MaxLatencyMs: > 0 } && (referenceTime - timestamp).TotalMilliseconds > profile.MaxLatencyMs)
        {
            issues.Add(ProviderDataQualityIssue.Error(providerName, fieldPath, symbol,
                "Provider event latency exceeds the configured validation profile.",
                "Inspect provider latency and subscription recovery state."));
        }

        if (staleThreshold is { } threshold && referenceTime - timestamp > threshold)
        {
            issues.Add(ProviderDataQualityIssue.Warning(
                providerName,
                fieldPath,
                symbol,
                "Timestamp is stale for the configured provider boundary.",
                "Flag the event and inspect provider latency, replay handoff, or subscription recovery state."));
        }
    }
}

public enum ProviderDataQualitySeverity
{
    Warning = 0,
    Error = 1
}

public sealed record ProviderDataQualityIssue(
    ProviderDataQualitySeverity Severity,
    string ProviderName,
    string FieldPath,
    string? Entity,
    string Message,
    string SuggestedRecovery)
{
    public static ProviderDataQualityIssue Error(
        string providerName,
        string fieldPath,
        string? entity,
        string message,
        string suggestedRecovery)
        => new(
            ProviderDataQualitySeverity.Error,
            providerName,
            fieldPath,
            entity,
            message,
            suggestedRecovery);

    public static ProviderDataQualityIssue Warning(
        string providerName,
        string fieldPath,
        string? entity,
        string message,
        string suggestedRecovery)
        => new(
            ProviderDataQualitySeverity.Warning,
            providerName,
            fieldPath,
            entity,
            message,
            suggestedRecovery);
}
