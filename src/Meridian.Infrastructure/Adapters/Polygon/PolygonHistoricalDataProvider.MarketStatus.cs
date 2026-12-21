using System.Text.Json;
using Meridian.Contracts.Domain.Models;
using Meridian.Contracts.Integrity;
using Meridian.Core.Exceptions;

namespace Meridian.Infrastructure.Adapters.Polygon;

/// <summary>
/// Provider status at its own clock. Missing session flags remain unknown. This observation
/// does not establish feed entitlement, instrument availability or execution permission.
/// </summary>
public sealed record PolygonEquityMarketStatus(string? Market, bool? Overnight, bool? EarlyHours,
    bool? AfterHours, DateTimeOffset? ServerTime, DateOnly? TradingDate, DateTimeOffset ReceivedAt, string ResponseDigest);

public sealed partial class PolygonHistoricalDataProvider
{
    public async Task<PolygonEquityMarketStatus> GetEquityMarketStatusAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        ThrowIfDisposed();
        if (string.IsNullOrWhiteSpace(_apiKey))
            throw new InvalidOperationException("Polygon API key is required.");

        var uri = PolygonPagination.GetAuthenticatedPageUri($"{BaseUrl}/v1/marketstatus/now", _apiKey);
        using var response = await ExecuteGetAsync(uri.AbsoluteUri, "stocks", "market-status", ct,
            maxResponseBytes: 128 * 1024).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await HandleHttpResponseOrThrowAsync(response, "stocks", "market-status", ct).ConfigureAwait(false);
            throw new DataProviderException("Polygon equity market status unavailable.", Name);
        }

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        var received = _clock.GetUtcNow();
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.TryGetProperty("error", out _) ||
                root.TryGetProperty("status", out var status) && status.GetString() != "OK")
                throw new JsonException();

            var market = root.TryGetProperty("market", out var value) ? value.GetString() : null;
            var overnight = Flag("overnight");
            var early = Flag("earlyHours");
            var after = Flag("afterHours");
            if (market is not (null or "open" or "closed" or "extended-hours") ||
                market is null && overnight is null && early is null && after is null ||
                overnight == true && (market is "closed" or "open" || early == true || after == true))
                throw new JsonException();

            DateTimeOffset? server = null;
            DateOnly? date = null;
            if (root.TryGetProperty("serverTime", out var clock))
            {
                // An offset-free wall clock cannot identify a trading date.
                if (clock.GetString() is not { Length: >= 20 } raw ||
                    !raw.EndsWith('Z') && raw[^6] is not ('+' or '-') || !clock.TryGetDateTimeOffset(out var instant))
                    throw new JsonException();
                server = instant;
                var session = UsEquityTradeDate.Resolve(instant);
                if (overnight == true && (session < UsEquityTradeDate.FirstOvernightDate ||
                    session.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ||
                    instant < UsEquityTradeDate.StartUtc(session) ||
                    instant >= UsEquityTradeDate.StartUtc(session).AddHours(7)))
                    throw new JsonException();
                if (market is "open" or "extended-hours" || overnight == true)
                    date = session;
            }
            return new(market, overnight, early, after, server, date, received, "sha256:" + Sha256Digest.Compute(bytes));

            bool? Flag(string key) => root.TryGetProperty(key, out var flag) ? flag.GetBoolean() : null;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentOutOfRangeException)
        {
            throw new DataProviderException("Malformed or inconsistent Polygon equity market status.", Name);
        }
    }
}
